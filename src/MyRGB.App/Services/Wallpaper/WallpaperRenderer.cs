using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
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

/// <summary>What a screen shows right now: a picture, video or web page and which one, or an effect (no item).</summary>
public sealed record WallpaperShown(WallpaperSource Kind, string? Item);

/// <summary>What one screen (or every screen without its own) is set to show. Only the fields its source uses count.</summary>
public sealed record WallpaperChoice(WallpaperSource Source, string? PresetId, string? Picture, string? Video, string? Web,
    IReadOnlyList<string> Playlist, int PlaylistMinutes, bool PlaylistShuffle)
{
    /// <summary>Pictures, videos and pages fill each screen whole; effects span the screens that share them.</summary>
    public static bool Fills(WallpaperSource kind) => kind is WallpaperSource.Picture or WallpaperSource.Video or WallpaperSource.Web;
}

/// <summary>
/// A screen's own wallpaper, saved in settings by Windows' device name for the screen (\\.\DISPLAY2).
/// Replaced whole on every change: the wallpaper thread reads it.
/// </summary>
public sealed record ScreenWallpaper
{
    public string Screen { get; init; } = "";
    public WallpaperSource Source { get; init; } = WallpaperSource.Lights;
    public string? PresetId { get; init; }
    public string? Picture { get; init; }
    public string? Video { get; init; }
    public string? Web { get; init; }
    public List<string> Playlist { get; init; } = [];
    public int PlaylistMinutes { get; init; } = 10;
    public bool PlaylistShuffle { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public WallpaperChoice Choice => new(Source, PresetId, Picture, Video, Web, Playlist, PlaylistMinutes, PlaylistShuffle);

    public static ScreenWallpaper From(string screen, WallpaperChoice c) => new()
    {
        Screen = screen, Source = c.Source, PresetId = c.PresetId, Picture = c.Picture, Video = c.Video, Web = c.Web,
        Playlist = [.. c.Playlist], PlaylistMinutes = c.PlaylistMinutes, PlaylistShuffle = c.PlaylistShuffle,
    };
}

/// <summary>One screen as the wallpaper sees it: a key that stays put between runs, a name for people, and where it is.</summary>
public sealed record WallpaperScreen(string Key, string Name, PixelRect Bounds, bool Primary);

/// <summary>
/// Draws MyRGB's wallpaper, about 30 times a second on its own thread. Screens without a wallpaper of
/// their own share one <see cref="ScreenGroup"/>; each screen with its own (settings,
/// <see cref="AppSettings.WallpaperScreens"/>) gets a group to itself. A group shows an effect on a coarse
/// grid spanning its screens, a picture, a video, a web page, or a playlist of those. Each frame goes two
/// ways: to the screens (the display scales it up behind the desktop icons) and to <see cref="WallpaperFeed"/>,
/// where the Match Wallpaper effect lights the devices from it. While MyRGB shows no wallpaper of its own,
/// the feed gets a still of Windows' own wallpaper instead, so Match Wallpaper works either way.
/// </summary>
public sealed class WallpaperRenderer : IDisposable
{
    private readonly Func<Preset?> _lightsPreset;
    private readonly PresetLibrary _presets;
    private readonly EffectRegistry _effects;
    private readonly AppSettings _settings;
    private readonly ILogger _log;
    private readonly Thread _thread;
    private volatile bool _running = true;
    private readonly AutoResetEvent _wake = new(false);

    /// <summary>Before the display says which screens there are (and in tools with no screens): one full HD screen.</summary>
    private static readonly WallpaperScreen[] NoScreens = [new("", "Screen", new PixelRect(0, 0, 1920, 1080), true)];

    private volatile WallpaperScreen[] _screens = NoScreens;
    private volatile HashSet<string> _hiddenScreens = [];
    private volatile ScreenGroup[] _groups = [];
    private bool _groupsChanged;
    private volatile bool _feedDirty;

    private string? _windowsPicture;
    private DateTime _windowsCheckedAt;
    private volatile bool _windowsStale = true;
    private DateTime _powerCheckedAt;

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

    /// <summary>Raised after each new frame (or a change in which screens share what), on the wallpaper thread.</summary>
    public event Action? FrameReady;

    /// <summary>Raised when what should be on screen changes (on/off, source, picture), on the caller's thread.</summary>
    public event Action? Changed;

    /// <summary>Raised on the wallpaper thread when what any screen shows changes (a new source, the playlist moved on, screens regrouped).</summary>
    public event Action? ShownChanged;

    /// <summary>Raised (on the wallpaper thread) when a video starts or pauses for the battery, so pages can say what it's doing.</summary>
    public event Action? StatusChanged;

    /// <summary>What each set of screens shows right now. Swapped whole by the wallpaper thread; read it once and keep the copy.</summary>
    public IReadOnlyList<ScreenGroup> Groups => _groups;

    /// <summary>The group drawing the screen with <paramref name="key"/>, if any.</summary>
    public ScreenGroup? GroupFor(string key) => _groups.FirstOrDefault(g => g.Screens.Contains(key));

    /// <summary>The group with this owner: a screen's key for its own wallpaper, null for the one the others share.</summary>
    public ScreenGroup? GroupOwnedBy(string? owner) => _groups.FirstOrDefault(g => g.Owner == owner);

    private ScreenGroup? Main => GroupOwnedBy(null) ?? _groups.FirstOrDefault();

    /// <summary>What the screens without their own wallpaper show right now (for a playlist, its current item).</summary>
    public WallpaperShown Shown => Main?.Shown ?? new(_settings.WallpaperSource, null);

    /// <summary>What the screens of this owner show right now (null: the shared wallpaper).</summary>
    public WallpaperShown ShownFor(string? owner) => GroupOwnedBy(owner)?.Shown ?? (owner is null ? Shown : new(WallpaperSource.Lights, null));

    /// <summary>True while a web page is on any screen; the display then hands the page's colors to the lights.</summary>
    public bool ShowsWeb => _settings.WallpaperOn && _groups.Any(g => g.ShowsWeb);

    /// <summary>The shared group's latest effect frame; null while there is none. For tools and tests.</summary>
    public WallpaperFrame? Latest => Main?.Latest;

    /// <summary>True while any screen plays a video.</summary>
    public bool PlayingVideo => _groups.Any(g => g.VideoSize.Width > 0);

    /// <summary>True while a playing video is decoded by the graphics card.</summary>
    public bool VideoOnGpu => _groups.Any(g => g.VideoOnGpu);

    /// <summary>Why the graphics card couldn't decode a playing video, when it was asked to.</summary>
    public string? VideoGpuProblem => _groups.Select(g => g.VideoGpuProblem).FirstOrDefault(p => p is not null);

    /// <summary>True while videos wait on their current frame because the PC runs on battery.</summary>
    public bool PausedForBattery { get; private set; }

    /// <summary>True while the screensaver was asked to keep moving on battery: videos don't pause for it then.</summary>
    public bool KeepMoving { get; set; }

    /// <summary>True while Windows says the PC runs on battery (checked every few seconds while a video wallpaper plays).</summary>
    public bool OnBattery { get; private set; }

    /// <summary>Size of the first playing video's frame (0 when no video plays).</summary>
    public PixelSize VideoSize => _groups.FirstOrDefault(g => g.VideoSize.Width > 0)?.VideoSize ?? default;

    /// <summary>Count of video frames decoded so far, across every playing video.</summary>
    public int VideoFrameNumber => _groups.Sum(g => g.VideoFrameNumber);

    /// <summary>Why nothing moves somewhere, for the Wallpapers page; null when all is well.</summary>
    public string? Problem => _groups.Select(g => g.Problem).FirstOrDefault(p => p is not null);

    public bool On => _settings.WallpaperOn;
    public WallpaperSource Source => _settings.WallpaperSource;

    /// <summary>What every screen without its own wallpaper is set to show.</summary>
    public WallpaperChoice MainChoice => new(_settings.WallpaperSource, _settings.WallpaperPresetId, _settings.WallpaperPicture, _settings.WallpaperVideo,
        _settings.WallpaperWeb, _settings.WallpaperPlaylist, _settings.WallpaperPlaylistMinutes, _settings.WallpaperPlaylistShuffle);

    /// <summary>The screen's own wallpaper, if it has one.</summary>
    public ScreenWallpaper? OwnOf(string key) => _settings.WallpaperScreens.FirstOrDefault(s => s.Screen == key);

    /// <summary>What the screen with <paramref name="key"/> is set to show: its own choice, or the shared one.</summary>
    public WallpaperChoice ChoiceFor(string key) => OwnOf(key)?.Choice ?? MainChoice;

    internal WallpaperChoice ChoiceOf(string? owner) => owner is not null && OwnOf(owner) is { } own ? own.Choice : MainChoice;

    /// <summary>The display's screens, laid out as they are today.</summary>
    public void SetScreens(IReadOnlyList<WallpaperScreen> screens)
    {
        var list = screens.Where(s => s.Bounds.Width > 0 && s.Bounds.Height > 0).ToArray();
        _screens = list.Length > 0 ? list : NoScreens;
        _wake.Set();
    }

    /// <summary>Set by the display: the screens a game or full-screen app hides. Groups whose screens are all hidden slow right down.</summary>
    public void SetHidden(IEnumerable<string> keys) => _hiddenScreens = [.. keys];

    /// <summary>Settings changed (the page or the API): pick up the new choices now.</summary>
    public void Refresh()
    {
        _windowsStale = true; // read Windows' own picture afresh when MyRGB's goes away
        _wake.Set();
        Changed?.Invoke();
    }

    /// <summary>Move a playlist on to its next item now: the shared one, or a screen's own.</summary>
    public void NextItem(string? owner = null)
    {
        GroupOwnedBy(owner)?.Skip();
        _wake.Set();
    }

    /// <summary>A group has new colors for the lights (a web page's copy): put the lights' frame together again.</summary>
    internal void FeedChanged()
    {
        _feedDirty = true;
        _wake.Set();
    }

    private void Run()
    {
        var clock = Stopwatch.StartNew();
        while (_running)
        {
            double started = clock.Elapsed.TotalSeconds;
            double interval;
            try
            {
                if (!_settings.WallpaperOn)
                {
                    CloseGroups();
                    SetPaused(false);
                    PublishWindowsPicture();
                    interval = 0.5;
                }
                else interval = Draw(started);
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

    /// <summary>One pass: match the groups to the screens and settings, draw each that's due, feed the lights. Returns seconds until the next pass.</summary>
    private double Draw(double now)
    {
        var groups = Regroup();
        if (groups.Any(g => g.Shown.Kind == WallpaperSource.Video)) CheckPower();
        else SetPaused(false);
        var hidden = _hiddenScreens;
        bool wanted = WallpaperFeed.Wanted(TimeSpan.FromSeconds(2));
        bool fresh = _groupsChanged | _feedDirty;
        _groupsChanged = _feedDirty = false;
        double next = 0.5;
        foreach (var g in groups)
        {
            g.Hidden = g.Screens.Count > 0 && g.Screens.All(hidden.Contains);
            if (now >= g.Due)
            {
                var (interval, drew) = g.Tick(now, wanted);
                g.Due = now + interval;
                fresh |= drew;
            }
            next = Math.Min(next, g.Due - now);
        }
        if (fresh)
        {
            PublishFeed(groups);
            FrameReady?.Invoke();
        }
        return Math.Max(0, next);
    }

    /// <summary>
    /// One group for the screens that share the main wallpaper and one for each screen with its own.
    /// Groups that are still wanted are kept as they are, so a playing video or playlist carries on.
    /// </summary>
    private ScreenGroup[] Regroup()
    {
        var wanted = _screens.GroupBy(s => OwnOf(s.Key) is null ? null : s.Key)
            .Select(w => (Owner: w.Key, Keys: w.Select(s => s.Key).ToHashSet(), Canvas: w.Select(s => s.Bounds).Aggregate((a, b) => a.Union(b))))
            .ToList();
        var old = _groups;
        if (old.Length == wanted.Count && wanted.All(w => old.Any(g => g.Owner == w.Owner && g.Canvas == w.Canvas && g.Screens.SetEquals(w.Keys))))
            return old;

        var groups = new List<ScreenGroup>();
        foreach (var w in wanted)
        {
            var group = old.FirstOrDefault(g => g.Owner == w.Owner) ?? new ScreenGroup(w.Owner, this, _log);
            group.Place(w.Keys, w.Canvas);
            groups.Add(group);
        }
        foreach (var gone in old.Where(g => !groups.Contains(g))) gone.Dispose(later: true);
        _groups = [.. groups];
        _groupsChanged = true;
        _log.LogInformation("Wallpaper screens: {Groups}", string.Join("; ", groups.Select(g => $"{g.Owner ?? "shared"} on {string.Join(", ", g.Screens)}")));
        ShownChanged?.Invoke();
        return _groups;
    }

    private void CloseGroups()
    {
        if (_groups.Length == 0) return;
        var old = _groups;
        _groups = [];
        foreach (var g in old) g.Dispose(later: true);
        ShownChanged?.Invoke();
        FrameReady?.Invoke();
    }

    /// <summary>
    /// What the lights see. One group across every screen: its own small frame, as before. Screens
    /// showing different things: one small frame of the whole desktop, each screen's part from its own wallpaper.
    /// </summary>
    private void PublishFeed(ScreenGroup[] groups)
    {
        if (groups.Length == 1) { WallpaperFeed.Publish(groups[0].Thumb); return; }
        var screens = _screens;
        var all = screens.Select(s => s.Bounds).Aggregate((a, b) => a.Union(b));
        var parts = new List<ScreenPart>();
        foreach (var s in screens)
            if (groups.FirstOrDefault(g => g.Screens.Contains(s.Key)) is { } g)
                parts.Add(new ScreenPart(Area(s.Bounds), Area(g.Canvas), g.Thumb, WallpaperChoice.Fills(g.Shown.Kind)));
        WallpaperFeed.Publish(WallpaperComposer.Compose(Area(all), parts));
    }

    private static ScreenArea Area(PixelRect r) => new(r.X, r.Y, r.Width, r.Height);

    /// <summary>Asks Windows about the battery every few seconds and pauses or resumes videos; the setting takes effect at once.</summary>
    private void CheckPower()
    {
        if (DateTime.UtcNow - _powerCheckedAt >= TimeSpan.FromSeconds(5))
        {
            _powerCheckedAt = DateTime.UtcNow;
            bool battery = PowerSource.OnBattery();
            if (battery != OnBattery) _log.LogInformation("The PC is now running on {Power}", battery ? "battery" : "mains power");
            OnBattery = battery;
        }
        SetPaused(_settings.VideoPauseOnBattery && OnBattery && !KeepMoving);
    }

    private void SetPaused(bool paused)
    {
        if (paused == PausedForBattery) return;
        PausedForBattery = paused;
        if (PlayingVideo) _log.LogInformation(paused ? "Wallpaper video paused: the PC is on battery" : "Wallpaper video playing again");
        StatusChanged?.Invoke();
    }

    internal Preset? PresetFor(WallpaperChoice choice) => choice.Source == WallpaperSource.Lights
        ? _lightsPreset()
        : choice.PresetId is { } id ? _presets.Find(id) : null;

    internal EffectRegistry Effects => _effects;
    internal bool UseGpu => _settings.VideoUseGpu;
    internal void RaiseStatusChanged() => StatusChanged?.Invoke();
    internal void RaiseShownChanged() => ShownChanged?.Invoke();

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
        // A video frame that won't decode can hold the thread past the wait. Then leave the videos and the
        // wake event to it: closing them under its feet would throw on that thread and take MyRGB down on exit.
        if (!_thread.Join(TimeSpan.FromSeconds(2)))
        {
            _log.LogWarning("The wallpaper thread didn't stop in time");
            return;
        }
        foreach (var g in _groups) g.Dispose(later: false);
        _groups = [];
        _wake.Dispose();
    }
}

/// <summary>
/// The screens that show the same wallpaper (every screen without its own, or one screen with its own),
/// and everything it takes to show it: an effect on a grid spanning them, a picture, a video, a web
/// page, or a playlist of those. Lives on the wallpaper thread; the display reads its frames.
/// </summary>
public sealed class ScreenGroup
{
    /// <summary>About this many grid cells across the group's screens: enough for soft light, cheap to draw.</summary>
    private const int TargetCells = 24_000;

    /// <summary>Biggest frame asked of the decoder: full HD keeps copying cheap; Windows scales it to the screen.</summary>
    private const int VideoMaxWidth = 1920, VideoMaxHeight = 1080;

    private readonly WallpaperRenderer _renderer;
    private readonly ILogger _log;
    private double _last = -1;

    // Effect
    private int _cols, _rows;
    private LedPoint[] _points = [];
    private Effect? _effect;
    private Preset? _effectFor;
    private double _effectTime;

    // Picture
    private string? _pictureFor;
    private WallpaperFrame? _pictureFrame;
    private Bitmap? _retiredPicture;

    // Video: decoded on the wallpaper thread into the back buffer, then swapped to the front under the
    // lock, where the display copies it out. Two buffers, reused, so playing makes no garbage.
    private VideoDecoder? _video;
    private string? _videoFor;
    private byte[] _videoFront = [], _videoBack = [];
    private readonly object _videoGate = new();
    private double _videoClock;
    private TimeSpan _videoNext;
    private int _videoFrames;
    private bool _videoGpu;
    private bool _videoHasFrame;
    private WallpaperFrame? _videoThumb;

    // Playlist: which item is up and since when.
    private IReadOnlyList<string>? _playlistFor;
    private int _playlistIndex = -1;
    private double _playlistSince;
    private volatile bool _skip;
    private readonly Random _random = new();

    // Web: a small copy of the page, from the display.
    private volatile WallpaperFrame? _webThumb;

    internal ScreenGroup(string? owner, WallpaperRenderer renderer, ILogger log)
    {
        Owner = owner;
        _renderer = renderer;
        _log = log;
    }

    /// <summary>The screen whose own wallpaper this is; null for the one the other screens share.</summary>
    public string? Owner { get; }

    /// <summary>The screens' keys. Replaced whole when screens come or go.</summary>
    public IReadOnlySet<string> Screens { get; private set; } = new HashSet<string>();

    /// <summary>All this group's screens together, in pixels; an effect's grid spans it.</summary>
    public PixelRect Canvas { get; private set; }

    /// <summary>What this group's screens show right now. Follows the settings, and for a playlist its current item.</summary>
    public WallpaperShown Shown { get; private set; } = new(WallpaperSource.Lights, null);

    public bool ShowsWeb => Shown.Kind == WallpaperSource.Web && Shown.Item is not null;

    /// <summary>The latest effect frame; null while there is none (a picture, video, page, or nothing to play).</summary>
    public WallpaperFrame? Latest { get; private set; }

    /// <summary>The picture to show full size, while a picture is up.</summary>
    public Bitmap? Picture { get; private set; }

    public string? Problem { get; private set; }

    public bool VideoOnGpu { get; private set; }
    public string? VideoGpuProblem { get; private set; }
    public PixelSize VideoSize { get; private set; }
    public int VideoFrameNumber => Volatile.Read(ref _videoFrames);

    internal bool Hidden { get; set; }
    internal double Due { get; set; }

    /// <summary>The small frame the lights take this group's colors from.</summary>
    internal WallpaperFrame? Thumb => Shown.Kind switch
    {
        WallpaperSource.Picture => _pictureFrame,
        WallpaperSource.Video => _videoThumb,
        WallpaperSource.Web => _webThumb,
        WallpaperSource.Playlist => null, // nothing in it can be shown
        _ => Latest,
    };

    /// <summary>Copy the newest video frame (BGRA) out, under the lock that keeps the decoder off it.</summary>
    public void CopyVideoFrame(Action<byte[]> copy)
    {
        lock (_videoGate) if (_videoFront.Length > 0) copy(_videoFront);
    }

    /// <summary>The display's copy of the page this group shows, for the lights.</summary>
    internal void SetWebThumb(WallpaperFrame frame)
    {
        if (!ShowsWeb) return;
        _webThumb = frame;
        _renderer.FeedChanged();
    }

    internal void Skip() => _skip = true;

    internal void Place(HashSet<string> screens, PixelRect canvas)
    {
        Screens = screens;
        Canvas = canvas;
    }

    /// <summary>Draw if there's anything new. Returns seconds until the next look, and whether there's something new to show.</summary>
    internal (double Interval, bool Drew) Tick(double now, bool wanted)
    {
        double dt = _last < 0 ? 0 : Math.Clamp(now - _last, 0, 0.25);
        _last = now;
        bool drew = Resolve(now);
        var kind = Shown.Kind;
        if (kind != WallpaperSource.Video) CloseVideo();
        switch (kind)
        {
            case WallpaperSource.Picture:
            case WallpaperSource.Web:
            case WallpaperSource.Playlist:
                // A picture is loaded once; a web page draws itself (the display copies it for the lights); an empty playlist shows black.
                Latest = null;
                return (0.5, drew);
            case WallpaperSource.Video:
                Latest = null;
                bool paused = _renderer.PausedForBattery;
                if (paused && _videoHasFrame && Shown.Item == _videoFor && _renderer.UseGpu == _videoGpu)
                    return (0.5, drew); // on battery: the video stays on the frame it showed last, decoding nothing
                // Hidden by a game and no lights following: the video waits where it is.
                if (!Hidden || wanted) drew |= PlayVideo(paused ? 0 : dt); // paused: just the first frame
                return (1.0 / 60, drew); // check often; frames are only decoded when they're due
            default:
                if (Hidden && !wanted) return (0.25, drew); // nobody can see it and no lights follow it
                _effectTime += dt;
                DrawEffect(_effectTime, dt);
                return (Hidden ? 1.0 / 10 : 1.0 / 30, true); // hidden: only the lights see it
        }
    }

    /// <summary>Work out what should be on screen now, moving the playlist on when its item's time is up. True when it changed.</summary>
    private bool Resolve(double now)
    {
        var choice = _renderer.ChoiceOf(Owner);
        var shown = choice.Source switch
        {
            WallpaperSource.Picture => new WallpaperShown(WallpaperSource.Picture, choice.Picture),
            WallpaperSource.Video => new WallpaperShown(WallpaperSource.Video, choice.Video),
            WallpaperSource.Web => new WallpaperShown(WallpaperSource.Web, choice.Web),
            WallpaperSource.Playlist => PlaylistItem(now, choice),
            var other => new WallpaperShown(other, null),
        };
        if (shown == Shown) return false;
        Shown = shown;
        _webThumb = null;
        LoadPictureIfNeeded();
        if (shown.Kind == WallpaperSource.Playlist)
            Problem = choice.Playlist.Count == 0
                ? "The playlist is empty. Add some pictures, videos or web pages to it."
                : "Nothing in the playlist can be shown right now. Its files may have been moved or deleted.";
        else if (shown.Kind == WallpaperSource.Web && shown.Item is null)
            Problem = "Type a web address or choose a page to show.";
        else if (shown.Kind == WallpaperSource.Web)
            Problem = null;
        _log.LogDebug("Wallpaper ({Owner}) now shows {Kind} {Item}", Owner ?? "shared", shown.Kind, shown.Item);
        _renderer.RaiseShownChanged();
        _renderer.RaiseStatusChanged();
        return true;
    }

    /// <summary>The playlist's current item, as what it is. Files that have gone missing are passed over.</summary>
    private WallpaperShown PlaylistItem(double now, WallpaperChoice choice)
    {
        var list = choice.Playlist;
        int count = list.Count;
        bool due = _skip || WallpaperPlaylist.Due(TimeSpan.FromSeconds(now - _playlistSince), choice.PlaylistMinutes);
        if (!ReferenceEquals(list, _playlistFor))
        {
            // A new or edited list: carry on with the same item if it's still there, so editing doesn't cut it short.
            string? keep = _playlistFor is { } old && _playlistIndex >= 0 && _playlistIndex < old.Count ? old[_playlistIndex] : null;
            _playlistFor = list;
            _playlistIndex = keep is null ? -1 : IndexOf(list, keep);
            if (_playlistIndex < 0) due = true;
        }
        if (due && count > 0)
        {
            _skip = false;
            _playlistSince = now;
            int start = _playlistIndex;
            for (int tries = 0; tries < count; tries++)
            {
                _playlistIndex = WallpaperPlaylist.Next(_playlistIndex, count, choice.PlaylistShuffle, _random);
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

    private static int IndexOf(IReadOnlyList<string> list, string item)
    {
        for (int i = 0; i < list.Count; i++) if (list[i] == item) return i;
        return -1;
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
            _pictureFrame = WallpaperRenderer.Shrink(Picture, 96);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            _log.LogWarning("Couldn't open the wallpaper picture {Path}: {Reason}", path, ex.Message);
            Problem = $"Couldn't open {Path.GetFileName(path)}.";
        }
    }

    private bool PlayVideo(double dt)
    {
        string? path = Shown.Item;
        bool gpu = _renderer.UseGpu;
        if (path != _videoFor || gpu != _videoGpu)
        {
            CloseVideo();
            _videoFor = path;
            _videoGpu = gpu;
            if (path is null) { Problem = "Choose a video to play."; return false; }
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
                _renderer.RaiseStatusChanged();
            }
            catch (Exception ex) when (ex is VideoException or COMException or FileNotFoundException or UnauthorizedAccessException)
            {
                _log.LogWarning("Couldn't play the wallpaper video {Path}: {Reason}", path, ex.Message);
                Problem = ex is VideoException ? $"{Path.GetFileName(path)}: {ex.Message}" : $"Couldn't open {Path.GetFileName(path)}.";
                CloseVideo(keepPath: true);
                return false;
            }
        }
        if (_video is not { } video) return false;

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
        if (!fresh) return false;
        lock (_videoGate) (_videoFront, _videoBack) = (_videoBack, _videoFront);
        Interlocked.Increment(ref _videoFrames);
        lock (_videoGate) _videoThumb = WallpaperRenderer.ShrinkBgra(_videoFront, video.Width, video.Height, 64);
        return true;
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
        _videoThumb = null;
        lock (_videoGate) { _videoFront = []; _videoBack = []; }
    }

    private void DrawEffect(double time, double dt)
    {
        var preset = _renderer.PresetFor(_renderer.ChoiceOf(Owner));
        // Mirroring Match Wallpaper would be the wallpaper copying itself, and mirroring Match Screen would
        // copy the screen the wallpaper is on: nothing to show either way.
        if (preset is null || preset.EffectId is WallpaperFeed.EffectId or MyRGB.Core.Screen.ScreenFeed.EffectId || _renderer.Effects.Find(preset.EffectId) is not { } def)
        {
            Problem = preset?.EffectId switch
            {
                WallpaperFeed.EffectId => "Your lights are matching the wallpaper, so the wallpaper has nothing of theirs to show. Pick a preset for it instead.",
                MyRGB.Core.Screen.ScreenFeed.EffectId => "Your lights are matching your screen, so the wallpaper would only copy itself. Pick a preset for it instead.",
                _ => null,
            };
            Latest = null;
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
        Latest = new WallpaperFrame(_cols, _rows, colors);
    }

    private void BuildGrid()
    {
        var canvas = Canvas.Width > 0 ? Canvas : new PixelRect(0, 0, 1920, 1080);
        double cell = Math.Sqrt((double)canvas.Width * canvas.Height / TargetCells);
        int cols = Math.Max(16, (int)Math.Round(canvas.Width / cell)), rows = Math.Max(9, (int)Math.Round(canvas.Height / cell));
        if (cols == _cols && rows == _rows) return;
        (_cols, _rows) = (cols, rows);
        _points = new LedPoint[cols * rows];
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                _points[r * cols + c] = LedPoint.Whole((c + 0.5f) / cols, (r + 0.5f) / rows);
        _effect = null; // stateful effects (ripples, stars) start over on the new grid
    }

    /// <summary>Let go of the video and pictures. <paramref name="later"/>: the screens may still be drawing the
    /// picture, so it is let go on the UI thread after them.</summary>
    internal void Dispose(bool later)
    {
        CloseVideo();
        var pictures = new[] { Picture, _retiredPicture };
        Picture = _retiredPicture = null;
        foreach (var p in pictures)
        {
            if (p is null) continue;
            if (later) Dispatcher.UIThread.Post(p.Dispose, DispatcherPriority.Background);
            else p.Dispose();
        }
    }
}
