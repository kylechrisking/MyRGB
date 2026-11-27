using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Microsoft.Extensions.Logging;
using MyRGB.Core;
using MyRGB.Core.Effects;
using MyRGB.Core.Wallpaper;
using MyRGB.Core.Presets;

namespace MyRGB.App.Services.Wallpaper;

/// <summary>What the desktop wallpaper shows.</summary>
public enum WallpaperSource
{
    /// <summary>Whatever preset the lights are playing, across the screens.</summary>
    Lights,
    /// <summary>One chosen preset, whatever the lights do.</summary>
    Preset,
    /// <summary>A still picture from a file.</summary>
    Picture,
    /// <summary>A video file, looping, without sound.</summary>
    Video,
    /// <summary>A web page, from the internet or an .html file on this PC, without sound.</summary>
    Web,
    /// <summary>Pictures, videos and web pages in turn, a new one every few minutes.</summary>
    Playlist,
}

/// <summary>What the screens show right now: a picture, video or web page and which one, or an effect (no item).</summary>
public sealed record WallpaperShown(WallpaperSource Kind, string? Item);

/// <summary>
/// Draws MyRGB's wallpaper: the chosen preset's effect on a coarse grid that spans every screen,
/// about 30 times a second on its own thread. Each frame goes two ways: to the screens (the
/// display scales the grid up smoothly behind the desktop icons) and to <see cref="WallpaperFeed"/>,
/// where the Match Wallpaper effect lights the devices from it. While MyRGB shows no wallpaper of its
/// own, the feed gets a still of Windows' own wallpaper instead, so Match Wallpaper works either way.
/// </summary>
public sealed class WallpaperRenderer : IDisposable
{
    /// <summary>About this many grid cells across all screens: enough for soft light, cheap to draw.</summary>
    private const int TargetCells = 24_000;

    private readonly Func<Preset?> _lightsPreset;
    private readonly PresetLibrary _presets;
    private readonly EffectRegistry _effects;
    private readonly AppSettings _settings;
    private readonly ILogger _log;
    private readonly Thread _thread;
    private volatile bool _running = true;
    private readonly AutoResetEvent _wake = new(false);

    private PixelRect _canvas = new(0, 0, 1920, 1080);
    private int _cols, _rows;
    private LedPoint[] _points = [];
    private Effect? _effect;
    private Preset? _effectFor;
    private string? _pictureFor;
    private WallpaperFrame? _pictureFrame;
    private string? _windowsPicture;
    private DateTime _windowsCheckedAt;
    private volatile bool _windowsStale = true;

    // Video: decoded on this thread into the back buffer, then swapped to the front under the lock,
    // where the display copies it out. Two buffers, reused, so playing makes no garbage.
    private VideoDecoder? _video;
    private string? _videoFor;
    private byte[] _videoFront = [], _videoBack = [];
    private readonly object _videoGate = new();
    private double _videoClock;
    private TimeSpan _videoNext;
    private int _videoFrames;
    private bool _videoGpu;
    private bool _videoHasFrame;
    private DateTime _powerCheckedAt;

    // Playlist: which item is up and since when (wallpaper thread only).
    private List<string>? _playlistFor;
    private int _playlistIndex = -1;
    private double _playlistSince;
    private volatile bool _skip;
    private readonly Random _random = new();
    private Bitmap? _retiredPicture;

    /// <summary>Biggest frame asked of the decoder: full HD keeps copying cheap; Windows scales it to the screen.</summary>
    private const int VideoMaxWidth = 1920, VideoMaxHeight = 1080;

    public WallpaperRenderer(Func<Preset?> lightsPreset, PresetLibrary presets, EffectRegistry effects, AppSettings settings, ILogger log)
    {
        _lightsPreset = lightsPreset;
        _presets = presets;
        _effects = effects;
        _settings = settings;
        _log = log;
        _thread = new Thread(Run) { IsBackground = true, Name = "MyRGB wallpaper", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    /// <summary>Raised after each new frame, on the wallpaper thread.</summary>
    public event Action? FrameReady;

    /// <summary>Raised when what should be on screen changes (on/off, source, picture), on the caller's thread.</summary>
    public event Action? Changed;

    /// <summary>
    /// What the screens show right now. Follows the settings, and for a playlist its current item.
    /// Worked out on the wallpaper thread; <see cref="ShownChanged"/> says when it moves.
    /// </summary>
    public WallpaperShown Shown { get; private set; } = new(WallpaperSource.Lights, null);

    /// <summary>Raised on the wallpaper thread when <see cref="Shown"/> changes (a new source, or the playlist moved on).</summary>
    public event Action? ShownChanged;

    /// <summary>True while a web page is on screen; the display then hands the page's colors to the lights.</summary>
    public bool ShowsWeb => _settings.WallpaperOn && Shown.Kind == WallpaperSource.Web && Shown.Item is not null;

    /// <summary>The latest frame drawn for the screens; null while there is none (off, or a picture).</summary>
    public WallpaperFrame? Latest { get; private set; }

    /// <summary>True while the playing video is decoded by the graphics card.</summary>
    public bool VideoOnGpu { get; private set; }

    /// <summary>Why the graphics card couldn't decode the playing video, when it was asked to.</summary>
    public string? VideoGpuProblem { get; private set; }

    /// <summary>True while the video waits on its current frame because the PC runs on battery.</summary>
    public bool PausedForBattery { get; private set; }

    /// <summary>True while Windows says the PC runs on battery (checked every few seconds while a video wallpaper plays).</summary>
    public bool OnBattery { get; private set; }

    /// <summary>Raised (on the wallpaper thread) when a video starts or pauses for the battery, so pages can say what it's doing.</summary>
    public event Action? StatusChanged;

    /// <summary>Size of the current video frame (0 when no video plays).</summary>
    public PixelSize VideoSize { get; private set; }

    /// <summary>Count of video frames decoded so far; the display copies a new one when it changes.</summary>
    public int VideoFrameNumber => Volatile.Read(ref _videoFrames);

    /// <summary>Copy the newest video frame (BGRA) out, under the lock that keeps the decoder off it.</summary>
    public void CopyVideoFrame(Action<byte[]> copy)
    {
        lock (_videoGate) if (_videoFront.Length > 0) copy(_videoFront);
    }

    /// <summary>The picture to show full size, while the source is a picture.</summary>
    public Bitmap? Picture { get; private set; }

    /// <summary>Why nothing moves, for the Wallpapers page; null when all is well.</summary>
    public string? Problem { get; private set; }

    /// <summary>Every screen's area together, in pixels; the grid spans it.</summary>
    public PixelRect Canvas => _canvas;

    /// <summary>Set by the display while games or full-screen apps hide every screen: drawing slows right down.</summary>
    public bool Hidden { get; set; }

    public bool On => _settings.WallpaperOn;
    public WallpaperSource Source => _settings.WallpaperSource;

    public void SetCanvas(PixelRect canvas)
    {
        if (canvas.Width <= 0 || canvas.Height <= 0 || canvas == _canvas) return;
        _canvas = canvas;
        _wake.Set();
    }

    /// <summary>Settings changed (the page or the API): pick up the new source now.</summary>
    public void Refresh()
    {
        _windowsStale = true; // read Windows' own picture afresh when MyRGB's goes away
        _wake.Set();
        Changed?.Invoke();
    }

    /// <summary>Move the playlist on to its next item now.</summary>
    public void NextItem()
    {
        _skip = true;
        _wake.Set();
    }

    /// <summary>Work out what should be on screen now, moving the playlist on when its item's time is up.</summary>
    private void Resolve(double now)
    {
        var shown = _settings.WallpaperSource switch
        {
            WallpaperSource.Picture => new WallpaperShown(WallpaperSource.Picture, _settings.WallpaperPicture),
            WallpaperSource.Video => new WallpaperShown(WallpaperSource.Video, _settings.WallpaperVideo),
            WallpaperSource.Web => new WallpaperShown(WallpaperSource.Web, _settings.WallpaperWeb),
            WallpaperSource.Playlist => PlaylistItem(now),
            var other => new WallpaperShown(other, null),
        };
        if (shown == Shown) return;
        Shown = shown;
        LoadPictureIfNeeded();
        if (shown.Kind == WallpaperSource.Playlist)
            Problem = _settings.WallpaperPlaylist.Count == 0
                ? "The playlist is empty. Add some pictures, videos or web pages to it."
                : "Nothing in the playlist can be shown right now. Its files may have been moved or deleted.";
        else if (shown.Kind == WallpaperSource.Web && shown.Item is null)
            Problem = "Type a web address or choose a page to show.";
        else if (shown.Kind == WallpaperSource.Web)
            Problem = null;
        _log.LogDebug("Wallpaper now shows {Kind} {Item}", shown.Kind, shown.Item);
        ShownChanged?.Invoke();
        StatusChanged?.Invoke();
    }

    /// <summary>The playlist's current item, as what it is. Files that have gone missing are passed over.</summary>
    private WallpaperShown PlaylistItem(double now)
    {
        var list = _settings.WallpaperPlaylist;
        int count = list.Count;
        bool due = _skip || WallpaperPlaylist.Due(TimeSpan.FromSeconds(now - _playlistSince), _settings.WallpaperPlaylistMinutes);
        if (!ReferenceEquals(list, _playlistFor))
        {
            // A new or edited list: carry on with the same item if it's still there, so editing doesn't cut it short.
            string? keep = _playlistFor is { } old && _playlistIndex >= 0 && _playlistIndex < old.Count ? old[_playlistIndex] : null;
            _playlistFor = list;
            _playlistIndex = keep is null ? -1 : list.IndexOf(keep);
            if (_playlistIndex < 0) due = true;
        }
        if (due && count > 0)
        {
            _skip = false;
            _playlistSince = now;
            int start = _playlistIndex;
            for (int tries = 0; tries < count; tries++)
            {
                _playlistIndex = WallpaperPlaylist.Next(_playlistIndex, count, _settings.WallpaperPlaylistShuffle, _random);
                if (Usable(list[_playlistIndex])) break;
                if (_playlistIndex == start) break;
            }
        }
        _skip = false;
        if (count == 0 || _playlistIndex < 0 || _playlistIndex >= count) return new WallpaperShown(WallpaperSource.Playlist, null);
        string item = list[_playlistIndex];
        return WallpaperPlaylist.KindOf(item) switch
        {
            WallpaperItemKind.Picture => new WallpaperShown(WallpaperSource.Picture, item),
            WallpaperItemKind.Video => new WallpaperShown(WallpaperSource.Video, item),
            WallpaperItemKind.Web => new WallpaperShown(WallpaperSource.Web, item),
            _ => new WallpaperShown(WallpaperSource.Playlist, null),
        };
    }

    private static bool Usable(string item) =>
        WallpaperPlaylist.KindOf(item) != WallpaperItemKind.Unknown && (WallpaperPlaylist.IsWebAddress(item) || File.Exists(item));

    private void LoadPictureIfNeeded()
    {
        string? path = Shown.Kind == WallpaperSource.Picture ? Shown.Item : null;
        if (path == _pictureFor) return;
        _pictureFor = path;
        // The screens may be drawing the old picture this very moment (on the UI thread): it is
        // disposed one change later instead of now.
        var old = Picture;
        _retiredPicture?.Dispose();
        _retiredPicture = old;
        Picture = null;
        _pictureFrame = null;
        Problem = null;
        if (path is null) return;
        try
        {
            Picture = new Bitmap(path);
            _pictureFrame = Shrink(Picture, 96);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            _log.LogWarning("Couldn't open the wallpaper picture {Path}: {Reason}", path, ex.Message);
            Problem = $"Couldn't open {Path.GetFileName(path)}.";
        }
    }

    private void Run()
    {
        var clock = Stopwatch.StartNew();
        double last = 0, effectTime = 0;
        while (_running)
        {
            double started = clock.Elapsed.TotalSeconds;
            double dt = Math.Clamp(started - last, 0, 0.25);
            last = started;
            double interval = 1.0 / 30;
            try
            {
                if (_settings.WallpaperOn) Resolve(started);
                var kind = Shown.Kind;
                if (kind != WallpaperSource.Video || !_settings.WallpaperOn) { CloseVideo(); SetPaused(false); }
                if (!_settings.WallpaperOn)
                {
                    Latest = null;
                    PublishWindowsPicture();
                    interval = 0.5;
                }
                else if (kind == WallpaperSource.Picture)
                {
                    Latest = null;
                    WallpaperFeed.Publish(_pictureFrame);
                    interval = 0.5;
                }
                else if (kind is WallpaperSource.Web or WallpaperSource.Playlist)
                {
                    // A web page draws itself (the display also hands its colors to the lights); an empty playlist shows black.
                    Latest = null;
                    if (kind == WallpaperSource.Playlist) WallpaperFeed.Publish(null);
                    interval = 0.5;
                }
                else if (kind == WallpaperSource.Video)
                {
                    Latest = null;
                    CheckPower();
                    if (PausedForBattery && _videoHasFrame && _settings.WallpaperVideo == _videoFor && _settings.VideoUseGpu == _videoGpu)
                        interval = 0.5; // on battery: the video stays on the frame it showed last, decoding nothing
                    else
                    {
                        // Hidden by a game and no lights following: the video waits where it is.
                        if (!Hidden || WallpaperFeed.Wanted(TimeSpan.FromSeconds(2))) PlayVideo(PausedForBattery ? 0 : dt); // paused: just the first frame
                        interval = 1.0 / 60; // check often; frames are only decoded when they're due
                    }
                }
                else if (Hidden && !WallpaperFeed.Wanted(TimeSpan.FromSeconds(2)))
                {
                    interval = 0.25; // nobody can see it and no lights follow it
                }
                else
                {
                    effectTime += dt;
                    DrawEffect(effectTime, dt);
                    if (Hidden) interval = 1.0 / 10; // only the lights see it
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Drawing the wallpaper failed");
                interval = 1;
            }
            double sleep = interval - (clock.Elapsed.TotalSeconds - started);
            if (sleep > 0) _wake.WaitOne(TimeSpan.FromSeconds(sleep));
        }
    }

    /// <summary>Asks Windows about the battery every few seconds and pauses or resumes the video; the setting takes effect at once.</summary>
    private void CheckPower()
    {
        if (DateTime.UtcNow - _powerCheckedAt >= TimeSpan.FromSeconds(5))
        {
            _powerCheckedAt = DateTime.UtcNow;
            bool battery = PowerSource.OnBattery();
            if (battery != OnBattery) _log.LogInformation("The PC is now running on {Power}", battery ? "battery" : "mains power");
            OnBattery = battery;
        }
        SetPaused(_settings.VideoPauseOnBattery && OnBattery);
    }

    private void SetPaused(bool paused)
    {
        if (paused == PausedForBattery) return;
        PausedForBattery = paused;
        if (_video is not null) _log.LogInformation(paused ? "Wallpaper video paused: the PC is on battery" : "Wallpaper video playing again");
        StatusChanged?.Invoke();
    }

    private void PlayVideo(double dt)
    {
        string? path = Shown.Item;
        bool gpu = _settings.VideoUseGpu;
        if (path != _videoFor || gpu != _videoGpu)
        {
            CloseVideo();
            _videoFor = path;
            _videoGpu = gpu;
            if (path is null) { Problem = "Choose a video to play."; return; }
            try
            {
                _video = new VideoDecoder(path, VideoMaxWidth, VideoMaxHeight, gpu);
                VideoOnGpu = _video.OnGpu;
                VideoGpuProblem = _video.GpuProblem;
                int bytes = _video.Width * _video.Height * 4;
                lock (_videoGate) { _videoFront = new byte[bytes]; _videoBack = new byte[bytes]; }
                VideoSize = new PixelSize(_video.Width, _video.Height);
                (_videoClock, _videoNext) = (0, TimeSpan.Zero);
                Problem = null;
                _log.LogInformation("Wallpaper video {Name}: {Width}x{Height}, {Duration}, decoded by the {Where}{Why}", Path.GetFileName(path), _video.Width, _video.Height, _video.Duration,
                    _video.OnGpu ? "graphics card" : "processor", _video.GpuProblem is { } why ? $" (graphics card refused: {why})" : "");
                StatusChanged?.Invoke();
            }
            catch (Exception ex) when (ex is VideoException or COMException or FileNotFoundException or UnauthorizedAccessException)
            {
                _log.LogWarning("Couldn't play the wallpaper video {Path}: {Reason}", path, ex.Message);
                Problem = ex is VideoException ? $"{Path.GetFileName(path)}: {ex.Message}" : $"Couldn't open {Path.GetFileName(path)}.";
                CloseVideo(keepPath: true);
                return;
            }
        }
        if (_video is not { } video) return;

        _videoClock += dt;
        // Decode up to the frame that's due now; at most a few per tick, so a slow PC skips rather than stalls.
        bool fresh = false;
        for (int i = 0; i < 4 && _videoNext.TotalSeconds <= _videoClock; i++)
        {
            var at = video.ReadFrame(_videoBack);
            if (at is null)
            {
                video.Rewind(); // loop
                _videoClock = 0;
                _videoNext = TimeSpan.Zero;
                continue;
            }
            _videoNext = at.Value;
            fresh = true;
            _videoHasFrame = true;
        }
        if (!fresh) return;
        lock (_videoGate) (_videoFront, _videoBack) = (_videoBack, _videoFront);
        Interlocked.Increment(ref _videoFrames);
        lock (_videoGate) WallpaperFeed.Publish(ShrinkBgra(_videoFront, video.Width, video.Height, 64));
        FrameReady?.Invoke();
    }

    private void CloseVideo(bool keepPath = false)
    {
        if (_video is null && _videoFor is null) return;
        _video?.Dispose();
        _video = null;
        if (!keepPath) _videoFor = null;
        VideoSize = default;
        _videoHasFrame = false;
        VideoOnGpu = false;
        VideoGpuProblem = null;
        lock (_videoGate) { _videoFront = []; _videoBack = []; }
    }

    /// <summary>A BGRA frame cut down to <paramref name="width"/> cells across, for the lights: each cell averages a few pixels.</summary>
    internal static WallpaperFrame ShrinkBgra(byte[] bgra, int w, int h, int width)
    {
        int height = Math.Max(1, (int)Math.Round(width * h / (double)w));
        var pixels = new Rgb[width * height];
        for (int cy = 0; cy < height; cy++)
            for (int cx = 0; cx < width; cx++)
            {
                // Four samples per cell, spread inside it.
                int r = 0, g = 0, b = 0;
                for (int s = 0; s < 4; s++)
                {
                    int x = Math.Min(w - 1, (int)((cx + 0.25 + 0.5 * (s & 1)) * w / width));
                    int y = Math.Min(h - 1, (int)((cy + 0.25 + 0.5 * (s >> 1)) * h / height));
                    int o = (y * w + x) * 4;
                    b += bgra[o]; g += bgra[o + 1]; r += bgra[o + 2];
                }
                pixels[cy * width + cx] = new Rgb((byte)(r / 4), (byte)(g / 4), (byte)(b / 4));
            }
        return new WallpaperFrame(width, height, pixels);
    }

    private void DrawEffect(double time, double dt)
    {
        var preset = _settings.WallpaperSource == WallpaperSource.Lights
            ? _lightsPreset()
            : _settings.WallpaperPresetId is { } id ? _presets.Find(id) : null;
        // Mirroring Match Wallpaper would be the wallpaper copying itself, and mirroring Match Screen would
        // copy the screen the wallpaper is on: nothing to show either way.
        if (preset is null || preset.EffectId is WallpaperFeed.EffectId or MyRGB.Core.Screen.ScreenFeed.EffectId || _effects.Find(preset.EffectId) is not { } def)
        {
            Problem = preset?.EffectId switch
            {
                WallpaperFeed.EffectId => "Your lights are matching the wallpaper, so the wallpaper has nothing of theirs to show. Pick a preset for it instead.",
                MyRGB.Core.Screen.ScreenFeed.EffectId => "Your lights are matching your screen, so the wallpaper would only copy itself. Pick a preset for it instead.",
                _ => null,
            };
            Latest = null;
            WallpaperFeed.Publish(null);
            FrameReady?.Invoke();
            return;
        }
        Problem = null;

        BuildGrid();
        if (!ReferenceEquals(preset, _effectFor) || _effect is null)
        {
            _effect = def.Create(new EffectSettings(preset.Settings));
            _effectFor = preset;
        }

        var colors = new Rgb[_points.Length];
        _effect.Render(new FrameContext(time, dt), _points, colors);
        var frame = new WallpaperFrame(_cols, _rows, colors);
        Latest = frame;
        WallpaperFeed.Publish(frame);
        FrameReady?.Invoke();
    }

    private void BuildGrid()
    {
        double cell = Math.Sqrt((double)_canvas.Width * _canvas.Height / TargetCells);
        int cols = Math.Max(16, (int)Math.Round(_canvas.Width / cell)), rows = Math.Max(9, (int)Math.Round(_canvas.Height / cell));
        if (cols == _cols && rows == _rows) return;
        (_cols, _rows) = (cols, rows);
        _points = new LedPoint[cols * rows];
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                _points[r * cols + c] = LedPoint.Whole((c + 0.5f) / cols, (r + 0.5f) / rows);
        _effect = null; // stateful effects (ripples, stars) start over on the new grid
    }

    /// <summary>A still of the picture Windows itself shows, while someone's lights follow it. Checked every 30 s.</summary>
    private void PublishWindowsPicture()
    {
        if (!WallpaperFeed.Wanted(TimeSpan.FromSeconds(5)) || !_windowsStale && DateTime.UtcNow - _windowsCheckedAt < TimeSpan.FromSeconds(30)) return;
        _windowsCheckedAt = DateTime.UtcNow;
        string? path = OperatingSystem.IsWindows() ? DesktopLayer.CurrentWallpaperPath() : null;
        if (!_windowsStale && path == _windowsPicture) return;
        _windowsStale = false;
        _windowsPicture = path;
        try
        {
            // No picture: Windows shows a plain color, so the lights take that.
            if (path is null) { WallpaperFeed.Publish(OperatingSystem.IsWindows() ? new WallpaperFrame(1, 1, [DesktopLayer.DesktopColor()]) : null); return; }
            using var bitmap = new Bitmap(path);
            WallpaperFeed.Publish(Shrink(bitmap, 64));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            _log.LogDebug("Couldn't read the Windows wallpaper {Path}: {Reason}", path, ex.Message);
            WallpaperFeed.Publish(null);
        }
    }

    /// <summary>The picture scaled to <paramref name="width"/> cells across, for the lights to sample.</summary>
    internal static WallpaperFrame Shrink(Bitmap bitmap, int width)
    {
        int height = Math.Max(1, (int)Math.Round(width * bitmap.PixelSize.Height / (double)Math.Max(1, bitmap.PixelSize.Width)));
        using var small = bitmap.CreateScaledBitmap(new PixelSize(width, height), BitmapInterpolationMode.HighQuality);
        var bytes = new byte[width * height * 4];
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try { small.CopyPixels(new PixelRect(0, 0, width, height), handle.AddrOfPinnedObject(), bytes.Length, width * 4); }
        finally { handle.Free(); }
        bool rgba = small.Format is { } f && f == PixelFormat.Rgba8888;
        var pixels = new Rgb[width * height];
        for (int i = 0; i < pixels.Length; i++)
        {
            byte a = bytes[i * 4], b = bytes[i * 4 + 1], c = bytes[i * 4 + 2];
            pixels[i] = rgba ? new Rgb(a, b, c) : new Rgb(c, b, a);
        }
        return new WallpaperFrame(width, height, pixels);
    }

    public void Dispose()
    {
        _running = false;
        _wake.Set();
        WallpaperFeed.Publish(null);
        // A video frame that won't decode can hold the thread past the wait. Then leave the video and the
        // wake event to it: closing them under its feet would throw on that thread and take MyRGB down on exit.
        if (!_thread.Join(TimeSpan.FromSeconds(2)))
        {
            _log.LogWarning("The wallpaper thread didn't stop in time");
            return;
        }
        CloseVideo();
        Picture?.Dispose();
        _retiredPicture?.Dispose();
        _wake.Dispose();
    }
}
