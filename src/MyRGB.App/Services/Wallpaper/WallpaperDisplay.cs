using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using MyRGB.Core.Wallpaper;

namespace MyRGB.App.Services.Wallpaper;

/// <summary>
/// Shows <see cref="WallpaperRenderer"/>'s frames on the desktop: one borderless window per screen, put
/// behind the desktop icons. Each window draws what its screen's <see cref="ScreenGroup"/> shows: its part
/// of an effect's grid (scaled up smoothly), a picture or video filling it, or a web page.
/// Every second it checks that Explorer still holds the windows (it drops them when it restarts) and
/// whether a game or full-screen app hides each screen, so nothing is drawn that nobody can see.
/// </summary>
public sealed class WallpaperDisplay : IDisposable
{
    private readonly WallpaperRenderer _renderer;
    private readonly Func<IReadOnlyList<Screen>> _screens;
    private readonly ILogger _log;
    private readonly List<WallpaperWindow> _windows = [];
    private readonly DispatcherTimer _watch;
    private readonly Dictionary<ScreenGroup, GroupImage> _images = [];
    private int _posted;

    public WallpaperDisplay(WallpaperRenderer renderer, Func<IReadOnlyList<Screen>> screens, ILogger log)
    {
        _renderer = renderer;
        _screens = screens;
        _log = log;
        _renderer.FrameReady += OnFrame;
        _renderer.Changed += () => Dispatcher.UIThread.Post(Update);
        _renderer.ShownChanged += () => Dispatcher.UIThread.Post(ShowContent);
        _watch = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Watch());
        DesktopGuard.CleanUpAfterLastRun();
        Update();
    }

    /// <summary>True while windows are up on the desktop.</summary>
    public bool Showing => _windows.Count > 0;

    /// <summary>Raised when <see cref="Showing"/>, the reason it isn't, or the list of screens changes.</summary>
    public event Action? StatusChanged;

    /// <summary>Why the wallpaper couldn't be put on the desktop, if it couldn't.</summary>
    public string? Problem { get; private set; }

    /// <summary>Today's screens, left to right, whether or not the wallpaper is on.</summary>
    public IReadOnlyList<WallpaperScreen> Screens { get; private set; } = [];

    /// <summary>Open or close the windows to match the settings, and lay them out on today's screens.</summary>
    public void Update()
    {
        Close();
        Screens = Describe(_screens());
        _renderer.SetScreens(Screens);
        if (!_renderer.On || Screens.Count == 0) { _watch.Stop(); StatusChanged?.Invoke(); return; }

        Problem = null;
        foreach (var screen in Screens)
        {
            var window = new WallpaperWindow(this, screen.Key, screen.Bounds);
            window.Open();
            if (window.DesktopParent is null)
            {
                window.CloseNow();
                Problem = "Windows' desktop couldn't be found to draw on. Restarting Explorer (or signing out and in) usually fixes this.";
                _log.LogWarning("Couldn't put the wallpaper behind the desktop icons");
                Close();
                break;
            }
            _windows.Add(window);
        }
        if (_windows.Count > 0)
        {
            _log.LogInformation("Wallpaper showing on {Count} screen(s): {Screens}", _windows.Count,
                string.Join("; ", Screens.Select(s => $"{s.Key} {_renderer.ChoiceFor(s.Key).Source}")));
            DesktopGuard.Showing();
            _watch.Start();
            ShowContent();
        }
        StatusChanged?.Invoke();
    }

    /// <summary>
    /// Each screen with a key that stays the same between runs (Windows' device name, \\.\DISPLAY2) and a
    /// name for people: numbered left to right, with the monitor's own name when Windows knows it.
    /// </summary>
    private static List<WallpaperScreen> Describe(IReadOnlyList<Screen> screens)
    {
        var friendly = OperatingSystem.IsWindows() ? NativeMonitors.FriendlyNames() : new Dictionary<string, string>();
        var list = new List<WallpaperScreen>();
        int n = 0;
        foreach (var s in screens.OrderBy(s => s.Bounds.X).ThenBy(s => s.Bounds.Y))
        {
            n++;
            string key = s.TryGetPlatformHandle()?.Handle is { } h && NativeMonitors.DeviceName(h) is { } device ? device : $"{s.Bounds.X},{s.Bounds.Y}";
            string name = friendly.TryGetValue(key, out var f) && f.Length > 0 ? $"Screen {n} ({f})" : $"Screen {n}";
            list.Add(new WallpaperScreen(key, name, s.Bounds, s.IsPrimary));
        }
        return list;
    }

    /// <summary>
    /// Put what each screen's group shows into its window: a web page where there's one, and a fresh
    /// draw for everything else. Runs when a source changes, a playlist moves on, or screens regroup.
    /// </summary>
    private void ShowContent()
    {
        if (_webFailed) { _webFailed = false; Problem = null; StatusChanged?.Invoke(); } // a new page gets a fresh try
        foreach (var w in _windows)
        {
            var shown = _renderer.GroupFor(w.Key)?.Shown;
            w.ShowPage(_renderer.On && shown?.Kind == WallpaperSource.Web ? shown.Item : null);
            w.Redraw();
        }
    }

    /// <summary>True while the screensaver shows the wallpaper: frames keep coming even with the desktop covered.</summary>
    internal bool Watched { get; set; }

    /// <summary>Raised on the UI thread after new frames are copied in, for the screensaver.</summary>
    internal event Action? Drawn;

    /// <summary>The web page on this screen's desktop, while one shows.</summary>
    internal WebWallpaper? PageFor(string key) => _windows.FirstOrDefault(w => w.Key == key)?.Web;

    private bool _webFailed;
    private bool _capturing;

    /// <summary>A web page couldn't be shown: say so on the Wallpapers page.</summary>
    internal void WebFailed(string why)
    {
        if (_webFailed && Problem == why) return;
        _webFailed = true;
        Problem = why;
        StatusChanged?.Invoke();
    }

    /// <summary>The image a screen draws and the group it belongs to; no image for a page (it draws itself) or an empty playlist.</summary>
    internal (IImage? Image, ScreenGroup? Group) ImageFor(string key)
    {
        if (_renderer.GroupFor(key) is not { } group) return (null, null);
        _images.TryGetValue(group, out var image);
        return (group.Shown.Kind switch
        {
            WallpaperSource.Picture => group.Picture,
            WallpaperSource.Video => image?.Video,
            WallpaperSource.Web or WallpaperSource.Playlist => null,
            _ => image?.Grid,
        }, group);
    }

    private void OnFrame()
    {
        // One frame in flight at a time; a busy UI thread skips frames rather than queue them.
        if (Interlocked.Exchange(ref _posted, 1) == 1) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _posted, 0);
            var groups = _renderer.Groups;
            // Groups that are gone let go of their bitmaps.
            foreach (var gone in _images.Keys.Where(g => !groups.Contains(g)).ToList())
            {
                _images[gone].Dispose();
                _images.Remove(gone);
            }
            if (_windows.Count == 0 || (!Watched && _windows.TrueForAll(w => w.Hidden))) return;
            // Only groups with something new are copied, and only their screens are drawn again: with a
            // different video on each screen, each screen redraws at its own video's pace, not at every video's.
            var fresh = new HashSet<ScreenGroup>();
            foreach (var group in groups)
            {
                if (!Watched && _windows.TrueForAll(w => w.Hidden || !group.Screens.Contains(w.Key))) continue; // nobody can see it (the screensaver can)
                if (!_images.TryGetValue(group, out var image)) _images[group] = image = new GroupImage();
                if (image.Update(group)) fresh.Add(group);
            }
            foreach (var w in _windows)
                if (_renderer.GroupFor(w.Key) is { } g && fresh.Contains(g)) w.Redraw();
            if (fresh.Count > 0) Drawn?.Invoke();
        }, DispatcherPriority.Render);
    }

    private void Watch()
    {
        var hidden = new List<string>();
        foreach (var w in _windows)
        {
            if (!w.StillAttached)
            {
                _log.LogInformation("The desktop was rebuilt (Explorer restarted?); putting the wallpaper back");
                Update();
                return;
            }
            w.Hidden = DesktopLayer.CoveredByFullScreen(w.Area.X, w.Area.Y, w.Area.Width, w.Area.Height);
            w.Web?.SetVisible(!w.Hidden);
            if (w.Hidden) hidden.Add(w.Key);
        }
        _renderer.SetHidden(Watched ? [] : hidden);
        CaptureWebForLights();
    }

    /// <summary>
    /// While web pages show and lights follow the wallpaper, take a small copy of each page about
    /// once a second for them. Guess: once a second is cheap enough and quick enough; untested.
    /// </summary>
    private async void CaptureWebForLights()
    {
        if (_capturing || !_renderer.ShowsWeb || !WallpaperFeed.Wanted(TimeSpan.FromSeconds(5))) return;
        _capturing = true;
        try
        {
            foreach (var group in _renderer.Groups.Where(g => g.ShowsWeb))
            {
                if (_windows.FirstOrDefault(w => w.Web is not null && !w.Hidden && group.Screens.Contains(w.Key))?.Web is not { } web) continue;
                if (await web.CaptureAsync(64) is { } frame) group.SetWebThumb(frame);
            }
        }
        catch (Exception ex)
        {
            _log.LogDebug("Couldn't copy the web wallpaper for the lights: {Reason}", ex.Message);
        }
        finally { _capturing = false; }
    }

    private void Close()
    {
        if (_windows.Count == 0) return;
        foreach (var w in _windows) w.CloseNow();
        _windows.Clear();
        _renderer.SetHidden([]);
        DesktopLayer.RepaintWallpaper();
        DesktopGuard.Clear();
    }

    public void Dispose()
    {
        _watch.Stop();
        _renderer.FrameReady -= OnFrame;
        Close();
        foreach (var image in _images.Values) image.Dispose();
        _images.Clear();
    }

    /// <summary>The bitmaps one group's screens draw from, on the UI thread.</summary>
    private sealed class GroupImage : IDisposable
    {
        public WriteableBitmap? Grid { get; private set; }
        public WriteableBitmap? Video { get; private set; }
        private int _videoShown = -1;
        private WallpaperFrame? _gridShown;
        private object? _otherShown;

        /// <summary>Bring the group's bitmap up to date. True when its screens have something new to draw.</summary>
        public bool Update(ScreenGroup group)
        {
            switch (group.Shown.Kind)
            {
                case WallpaperSource.Video:
                    return CopyVideo(group);
                case WallpaperSource.Lights or WallpaperSource.Preset:
                    if (group.Latest is not { } frame || ReferenceEquals(frame, _gridShown)) return false;
                    _gridShown = frame;
                    CopyGrid(frame);
                    return true;
                default:
                    // A picture, page or empty playlist: draw again only when it changes.
                    object marker = (object?)group.Picture ?? group.Shown;
                    if (Equals(marker, _otherShown)) return false;
                    _otherShown = marker;
                    return true;
            }
        }

        /// <summary>Copy the decoder's newest frame into the bitmap the screens draw; false if there's nothing new.</summary>
        private bool CopyVideo(ScreenGroup group)
        {
            int number = group.VideoFrameNumber;
            var size = group.VideoSize;
            if (number == _videoShown || size.Width <= 0) return false;
            _videoShown = number;
            if (Video is null || Video.PixelSize != size)
            {
                Video?.Dispose();
                Video = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            }
            using var target = Video.Lock();
            group.CopyVideoFrame(bgra =>
            {
                int rowBytes = size.Width * 4;
                if (bgra.Length < rowBytes * size.Height) return; // a frame of the previous video
                if (target.RowBytes == rowBytes) Marshal.Copy(bgra, 0, target.Address, rowBytes * size.Height);
                else for (int y = 0; y < size.Height; y++) Marshal.Copy(bgra, y * rowBytes, target.Address + y * target.RowBytes, rowBytes);
            });
            return true;
        }

        private void CopyGrid(WallpaperFrame frame)
        {
            if (Grid is null || Grid.PixelSize.Width != frame.Width || Grid.PixelSize.Height != frame.Height)
            {
                Grid?.Dispose();
                Grid = new WriteableBitmap(new PixelSize(frame.Width, frame.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            }
            using var buffer = Grid.Lock();
            var row = new int[frame.Width];
            for (int y = 0; y < frame.Height; y++)
            {
                for (int x = 0; x < frame.Width; x++)
                {
                    var c = frame.Pixels[y * frame.Width + x];
                    row[x] = unchecked((int)(0xFF000000u | (uint)c.R << 16 | (uint)c.G << 8 | c.B));
                }
                Marshal.Copy(row, 0, buffer.Address + y * buffer.RowBytes, frame.Width);
            }
        }

        public void Dispose()
        {
            Grid?.Dispose();
            Video?.Dispose();
        }
    }

    /// <summary>One screen's wallpaper window.</summary>
    internal sealed class WallpaperWindow : Window
    {
        private readonly WallpaperDisplay _display;
        private readonly Surface _surface;
        private IntPtr _handle;

        public WallpaperWindow(WallpaperDisplay display, string key, PixelRect area)
        {
            _display = display;
            Key = key;
            Area = area;
            WindowDecorations = Avalonia.Controls.WindowDecorations.None;
            ShowInTaskbar = false;
            ShowActivated = false;
            CanResize = false;
            Background = Brushes.Black;
            Title = "MyRGB wallpaper";
            // Off every screen until it is inside the desktop, so it never flashes up as a normal window.
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(-32000, -32000);
            Width = 64;
            Height = 64;
            Content = _surface = new Surface(this);
        }

        public string Key { get; }
        public PixelRect Area { get; }
        public IntPtr? DesktopParent { get; private set; }

        /// <summary>The web page drawn in this window, while one shows.</summary>
        public WebWallpaper? Web { get; private set; }

        /// <summary>Show this page (or none) in the window; the browser is made the first time and kept while pages change.</summary>
        public void ShowPage(string? page)
        {
            if (page is null || _handle == IntPtr.Zero)
            {
                Web?.Dispose();
                Web = null;
                return;
            }
            if (Web is null)
            {
                Web = new WebWallpaper(_handle, Area.Width, Area.Height, _display._log);
                Web.Failed += _display.WebFailed;
                Web.SetVisible(!Hidden);
            }
            Web.Show(page);
        }
        public bool Hidden { get; set; }
        public bool StillAttached => DesktopParent is { } p && DesktopLayer.StillAttached(_handle, p);

        public void Open()
        {
            Show();
            if (TryGetPlatformHandle()?.Handle is not { } handle) return;
            _handle = handle;
            DesktopParent = DesktopLayer.Attach(handle, Area.X, Area.Y, Area.Width, Area.Height);
        }

        public void Redraw()
        {
            if (!Hidden) _surface.InvalidateVisual();
        }

        public void CloseNow()
        {
            Web?.Dispose();
            Web = null;
            if (_handle != IntPtr.Zero) DesktopLayer.Detach(_handle);
            Close();
        }

        /// <summary>Draws this screen's part of the frame (or the whole picture, filling the screen).</summary>
        private sealed class Surface(WallpaperWindow owner) : Control
        {
            public override void Render(DrawingContext context)
            {
                var bounds = new Rect(Bounds.Size);
                context.FillRectangle(Brushes.Black, bounds);
                var (picture, group) = owner._display.ImageFor(owner.Key);
                if (picture is not { } image || group is null) return;
                var size = image.Size;
                Rect source;
                if (WallpaperChoice.Fills(group.Shown.Kind))
                {
                    // Fill the screen, cropping the picture or video evenly on its longer side.
                    double scale = Math.Max(bounds.Width / size.Width, bounds.Height / size.Height);
                    double w = bounds.Width / scale, h = bounds.Height / scale;
                    source = new Rect((size.Width - w) / 2, (size.Height - h) / 2, w, h);
                }
                else
                {
                    // This screen's share of the grid that spans every screen showing the same effect.
                    var all = group.Canvas;
                    double sx = size.Width / all.Width, sy = size.Height / all.Height;
                    source = new Rect((owner.Area.X - all.X) * sx, (owner.Area.Y - all.Y) * sy, owner.Area.Width * sx, owner.Area.Height * sy);
                }
                // The small effect grid needs the smoothest scaling to look soft; a video is near screen size already,
                // and smooth (bilinear) scaling of every frame costs far less than the high-quality filter.
                var quality = group.Shown.Kind == WallpaperSource.Video ? BitmapInterpolationMode.MediumQuality : BitmapInterpolationMode.HighQuality;
                using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = quality }))
                    context.DrawImage(image, source, bounds);
            }
        }
    }
}
