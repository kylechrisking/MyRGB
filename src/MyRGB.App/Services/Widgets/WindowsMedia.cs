using System.Runtime.InteropServices;
using MyRGB.Core.Media;

namespace MyRGB.App.Services.Widgets;

/// <summary>
/// What's playing on this PC, from Windows' own media controls (the ones on the volume pop-up). Spotify and
/// most other players and browsers report there, so no sign-in to any of them is needed. Needs Windows 10
/// version 1809. MyRGB targets plain net10.0, so the API (Windows.Media.Control) is reached by hand, the
/// same way as <see cref="Wallpaper.LockScreenPicture"/>: methods by their place in the interface, counted
/// in Windows' own metadata. Every call blocks; use it from one background thread.
/// </summary>
internal sealed class WindowsMedia : IDisposable
{
    private static readonly Guid ManagerStatics = new("2050c4ee-11a0-57de-aed7-c97c70338245");
    private static readonly Guid AsyncInfo = new("00000036-0000-0000-c000-000000000046");
    private static readonly Guid Stream = new("0000000c-0000-0000-c000-000000000046");

    /// <summary>No cover is bigger than this; anything larger is a player gone wrong.</summary>
    private const int MaxCoverBytes = 10 * 1024 * 1024;

    // IInspectable takes places 0 to 5 in each.
    private const int StaticsRequest = 6;
    private const int ManagerCurrentSession = 6;
    private const int SessionApp = 6, SessionMedia = 7, SessionTimeline = 8, SessionPlayback = 9, SessionNext = 16, SessionPrevious = 17, SessionPlayPause = 20;
    private const int MediaTitle = 6, MediaAlbumArtist = 8, MediaArtist = 9, MediaThumbnail = 15;
    private const int TimelineStart = 6, TimelineEnd = 7, TimelinePosition = 10, TimelineUpdated = 11;
    private const int PlaybackControls = 6, PlaybackStatus = 7;
    private const int ControlNext = 12, ControlPrevious = 13, ControlPlayPause = 16;
    private const int StreamReferenceOpen = 6;
    private const int OperationResults = 8;
    private const int StatusPlaying = 4, StatusPaused = 5;

    private IntPtr _manager;

    public WindowsMedia()
    {
        const string name = "Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager";
        Check(WindowsCreateString(name, name.Length, out var hstring), "name the media controls");
        IntPtr statics = IntPtr.Zero;
        try
        {
            var iid = ManagerStatics;
            Check(RoGetActivationFactory(hstring, ref iid, out statics), "reach the media controls");
            _manager = Finish(statics, StaticsRequest, "reach the media controls");
        }
        finally
        {
            Release(statics);
            WindowsDeleteString(hstring);
        }
    }

    /// <summary>What the player Windows counts as current is playing or has paused; null when there's none.</summary>
    public NowPlaying? Read()
    {
        IntPtr session = IntPtr.Zero, media = IntPtr.Zero, timeline = IntPtr.Zero, playback = IntPtr.Zero, controls = IntPtr.Zero;
        try
        {
            session = Object(_manager, ManagerCurrentSession);
            if (session == IntPtr.Zero) return null;
            playback = Object(session, SessionPlayback);
            if (playback == IntPtr.Zero) return null;
            Check(Method<GetInt>(playback, PlaybackStatus)(playback, out int status), "read what's playing");
            if (status is not (StatusPlaying or StatusPaused)) return null;

            media = Finish(session, SessionMedia, "read the song");
            if (media == IntPtr.Zero) return null;
            string title = Text(media, MediaTitle), artist = Text(media, MediaArtist);
            if (title.Length == 0) return null;
            if (artist.Length == 0) artist = Text(media, MediaAlbumArtist);

            var song = new NowPlaying(Text(session, SessionApp), title, artist) { Playing = status == StatusPlaying };

            controls = Object(playback, PlaybackControls);
            if (controls != IntPtr.Zero)
                song = song with { CanPlayPause = Flag(controls, ControlPlayPause), CanNext = Flag(controls, ControlNext), CanPrevious = Flag(controls, ControlPrevious) };

            timeline = Object(session, SessionTimeline);
            if (timeline != IntPtr.Zero)
            {
                long start = Long(timeline, TimelineStart);
                long updated = Long(timeline, TimelineUpdated);
                song = song with
                {
                    Length = TimeSpan.FromTicks(Math.Max(0, Long(timeline, TimelineEnd) - start)),
                    Position = TimeSpan.FromTicks(Math.Max(0, Long(timeline, TimelinePosition) - start)),
                    // Ticks since 1601, like a file time. Players that never report leave it at 0.
                    PositionAt = updated > 0 && updated < DateTime.MaxValue.ToFileTimeUtc() ? DateTime.FromFileTimeUtc(updated) : default,
                };
            }
            return song;
        }
        finally
        {
            Release(controls);
            Release(playback);
            Release(timeline);
            Release(media);
            Release(session);
        }
    }

    /// <summary>The cover picture file of this song (JPEG or PNG bytes), or null if there's none, or the song has changed since.</summary>
    public byte[]? ReadCover(NowPlaying song)
    {
        IntPtr session = IntPtr.Zero, media = IntPtr.Zero, reference = IntPtr.Zero, random = IntPtr.Zero, stream = IntPtr.Zero;
        try
        {
            session = Object(_manager, ManagerCurrentSession);
            if (session == IntPtr.Zero || Text(session, SessionApp) != song.App) return null;
            media = Finish(session, SessionMedia, "read the song");
            if (media == IntPtr.Zero || Text(media, MediaTitle) != song.Title) return null;
            reference = Object(media, MediaThumbnail);
            if (reference == IntPtr.Zero) return null;
            random = Finish(reference, StreamReferenceOpen, "read the cover");
            if (random == IntPtr.Zero) return null;
            var iid = Stream;
            Check(CreateStreamOverRandomAccessStream(random, ref iid, out stream), "read the cover");
            var read = Method<StreamRead>(stream, 3); // ISequentialStream::Read
            var buffer = new byte[64 * 1024];
            using var bytes = new MemoryStream();
            while (bytes.Length < MaxCoverBytes)
            {
                Check(read(stream, buffer, buffer.Length, out int got), "read the cover");
                if (got <= 0) return bytes.Length > 0 ? bytes.ToArray() : null;
                bytes.Write(buffer, 0, got);
            }
            return null;
        }
        finally
        {
            Release(stream);
            Release(random);
            Release(reference);
            Release(media);
            Release(session);
        }
    }

    public void PlayPause() => Press(SessionPlayPause);
    public void Next() => Press(SessionNext);
    public void Previous() => Press(SessionPrevious);

    private void Press(int slot)
    {
        var session = Object(_manager, ManagerCurrentSession);
        if (session == IntPtr.Zero) return;
        IntPtr operation = IntPtr.Zero;
        try
        {
            Check(Method<GetPointer>(session, slot)(session, out operation), "reach the player");
            Wait(operation, "reach the player"); // the player's yes or no doesn't matter: the next read shows what it did
        }
        finally
        {
            Release(operation);
            Release(session);
        }
    }

    public void Dispose()
    {
        Release(_manager);
        _manager = IntPtr.Zero;
    }

    /// <summary>Start an operation that takes no arguments, wait for it, and return the object it gives.</summary>
    private static IntPtr Finish(IntPtr instance, int slot, string what)
    {
        Check(Method<GetPointer>(instance, slot)(instance, out var operation), what);
        try
        {
            Wait(operation, what);
            Check(Method<GetPointer>(operation, OperationResults)(operation, out var result), what);
            return result;
        }
        finally { Release(operation); }
    }

    /// <summary>Wait for Windows to finish (up to 5 seconds; a hung player can keep it from answering), and throw if it failed.</summary>
    private static void Wait(IntPtr operation, string what)
    {
        var iid = AsyncInfo;
        Check(Marshal.QueryInterface(operation, in iid, out var info), what);
        try
        {
            var status = Method<GetInt>(info, 7); // IAsyncInfo::get_Status
            var error = Method<GetInt>(info, 8);  // IAsyncInfo::get_ErrorCode
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (true)
            {
                Check(status(info, out int s), what);
                if (s == 1) return; // Completed
                if (s == 2) throw new COMException($"Couldn't {what}: cancelled");
                if (s == 3)
                {
                    error(info, out int hr);
                    throw new COMException($"Couldn't {what} (0x{hr:X8})", hr);
                }
                if (DateTime.UtcNow > deadline) throw new COMException($"Couldn't {what}: no answer");
                Thread.Sleep(5);
            }
        }
        finally { Release(info); }
    }

    private static IntPtr Object(IntPtr instance, int slot)
    {
        Check(Method<GetPointer>(instance, slot)(instance, out var value), "read what's playing");
        return value;
    }

    private static string Text(IntPtr instance, int slot)
    {
        var hstring = Object(instance, slot);
        if (hstring == IntPtr.Zero) return ""; // Windows' empty string
        try { return Marshal.PtrToStringUni(WindowsGetStringRawBuffer(hstring, out uint length), (int)length).Trim(); }
        finally { WindowsDeleteString(hstring); }
    }

    private static bool Flag(IntPtr instance, int slot)
    {
        Check(Method<GetByte>(instance, slot)(instance, out byte value), "read what's playing");
        return value != 0;
    }

    private static long Long(IntPtr instance, int slot)
    {
        Check(Method<GetLong>(instance, slot)(instance, out long value), "read what's playing");
        return value;
    }

    private static T Method<T>(IntPtr instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    private static void Release(IntPtr p)
    {
        if (p != IntPtr.Zero) Marshal.Release(p);
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0) throw new COMException($"Couldn't {what} (0x{hr:X8})", hr);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetPointer(IntPtr self, out IntPtr value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetInt(IntPtr self, out int value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetLong(IntPtr self, out long value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetByte(IntPtr self, out byte value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int StreamRead(IntPtr self, [Out] byte[] buffer, int count, out int read);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string source, int length, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr classId, ref Guid iid, out IntPtr factory);

    [DllImport("shcore.dll")]
    private static extern int CreateStreamOverRandomAccessStream(IntPtr randomAccessStream, ref Guid iid, out IntPtr result);
}
