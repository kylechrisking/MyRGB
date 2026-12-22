using System.Runtime.InteropServices;

namespace MyRGB.App.Services.Wallpaper;

/// <summary>
/// Reads and sets the picture on the Windows lock screen for the signed-in user, through Windows'
/// own LockScreen API. No admin rights: it is the same setting as Settings, Personalization, Lock
/// screen, Picture. Setting it switches Windows Spotlight off, as picking a picture there does.
/// MyRGB targets plain net10.0, so the API is reached by hand: the activation factory, then the
/// methods by their place in the interface. Every call is blocking; run it off the UI thread.
/// </summary>
internal static class LockScreenPicture
{
    // Windows.System.UserProfile.ILockScreenStatics: after IInspectable's 6 come OriginalImageFile (6),
    // GetImageStream (7), SetImageFileAsync (8) and SetImageStreamAsync (9).
    private static readonly Guid LockScreenStatics = new("3ee9d3ad-b607-40ae-b426-7631d9821269");
    private static readonly Guid RandomAccessStream = new("905a0fe1-bc53-11df-8c49-001e4fc686da");
    private static readonly Guid Stream = new("0000000c-0000-0000-c000-000000000046");
    private static readonly Guid AsyncInfo = new("00000036-0000-0000-c000-000000000046");
    private const int GetImageStreamSlot = 7, SetImageStreamAsyncSlot = 9;

    /// <summary>Put this picture file (PNG or JPEG) on the lock screen. Throws when Windows says no.</summary>
    public static void Set(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        IntPtr statics = Factory(), file = IntPtr.Zero, stream = IntPtr.Zero, action = IntPtr.Zero;
        try
        {
            Check(SHCreateStreamOnFileEx(path, 0 /* STGM_READ */, 0, false, IntPtr.Zero, out file), "open the picture");
            var random = RandomAccessStream;
            Check(CreateRandomAccessStreamOverStream(file, 0 /* BSOS_DEFAULT */, ref random, out stream), "read the picture");
            var set = Method<SetStreamAsync>(statics, SetImageStreamAsyncSlot);
            Check(set(statics, stream, out action), "set the lock screen picture");
            Wait(action);
        }
        finally
        {
            Release(action);
            Release(stream);
            Release(file);
            Release(statics);
        }
    }

    /// <summary>Copy the lock screen's current picture to this file, to put it back later. False if there's none to copy.</summary>
    public static bool SaveCurrent(string path)
    {
        if (!OperatingSystem.IsWindows()) return false;
        IntPtr statics = Factory(), random = IntPtr.Zero, stream = IntPtr.Zero;
        try
        {
            var get = Method<GetStream>(statics, GetImageStreamSlot);
            if (get(statics, out random) < 0 || random == IntPtr.Zero) return false;
            var istream = Stream;
            Check(CreateStreamOverRandomAccessStream(random, ref istream, out stream), "read the lock screen picture");
            var read = Method<StreamRead>(stream, 3); // ISequentialStream::Read
            var buffer = new byte[64 * 1024];
            using var output = File.Create(path);
            while (true)
            {
                int hr = read(stream, buffer, buffer.Length, out int got);
                if (hr < 0) throw new IOException($"Couldn't read the lock screen picture (0x{hr:X8})");
                if (got <= 0) break;
                output.Write(buffer, 0, got);
            }
            return output.Length > 0;
        }
        finally
        {
            Release(stream);
            Release(random);
            Release(statics);
        }
    }

    private static IntPtr Factory()
    {
        const string name = "Windows.System.UserProfile.LockScreen";
        Check(WindowsCreateString(name, name.Length, out var hstring), "name the lock screen");
        try
        {
            var iid = LockScreenStatics;
            Check(RoGetActivationFactory(hstring, ref iid, out var factory), "reach the lock screen settings");
            return factory;
        }
        finally { WindowsDeleteString(hstring); }
    }

    /// <summary>Wait for Windows to finish an IAsyncAction (up to 15 seconds), and throw if it failed.</summary>
    private static void Wait(IntPtr action)
    {
        var iid = AsyncInfo;
        Check(Marshal.QueryInterface(action, in iid, out var info), "follow the change");
        try
        {
            var status = Method<GetInt>(info, 7); // IAsyncInfo::get_Status
            var error = Method<GetInt>(info, 8);  // IAsyncInfo::get_ErrorCode
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (true)
            {
                Check(status(info, out int s), "follow the change");
                if (s == 1) return; // Completed
                if (s == 2) throw new OperationCanceledException("Windows cancelled the lock screen change");
                if (s == 3) { error(info, out int hr); Check(hr, "set the lock screen picture"); }
                if (DateTime.UtcNow > deadline) throw new TimeoutException("Windows didn't finish setting the lock screen picture");
                Thread.Sleep(50);
            }
        }
        finally { Release(info); }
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
    private delegate int SetStreamAsync(IntPtr self, IntPtr stream, out IntPtr action);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetStream(IntPtr self, out IntPtr stream);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetInt(IntPtr self, out int value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int StreamRead(IntPtr self, [Out] byte[] buffer, int count, out int read);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string source, int length, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr classId, ref Guid iid, out IntPtr factory);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateStreamOnFileEx(string file, int mode, int attributes, bool create, IntPtr template, out IntPtr stream);

    [DllImport("shcore.dll")]
    private static extern int CreateRandomAccessStreamOverStream(IntPtr stream, int options, ref Guid iid, out IntPtr result);

    [DllImport("shcore.dll")]
    private static extern int CreateStreamOverRandomAccessStream(IntPtr randomAccessStream, ref Guid iid, out IntPtr result);
}
