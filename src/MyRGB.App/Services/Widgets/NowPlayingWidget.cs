using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using MyRGB.App.Services.Wallpaper;
using MyRGB.Core.Media;

namespace MyRGB.App.Services.Widgets;

/// <summary>
/// The now playing widget on the desktop. Windows gives clicks on the desktop to its icons, never to the
/// wallpaper behind them, so the widget is a small window of its own kept just above the icons and below
/// every other window. It shows while something is playing or paused, and is off until the user turns it on.
/// </summary>
public sealed class NowPlayingWidget : IDisposable
{
    private readonly AppSettings _settings;
    private readonly Func<IReadOnlyList<Screen>> _screens;
    private readonly Action _save;
    private readonly ILogger _log;
    private readonly DispatcherTimer _tick;
    private NowPlayingFeed? _feed;
    private WidgetWindow? _window;

    public NowPlayingWidget(AppSettings settings, Func<IReadOnlyList<Screen>> screens, Action save, ILogger log)
    {
        _settings = settings;
        _screens = screens;
        _save = save;
        _log = log;
        // Twice a second: quick enough to come back after "Show desktop" lifts the icons above it.
        _tick = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => Tick());
        _tick.Stop();
        Update();
    }

    /// <summary>What's playing, while the widget is on.</summary>
    public NowPlaying? Song { get; private set; }

    /// <summary>Why nothing can be shown, if so.</summary>
    public string? Problem { get; private set; }

    /// <summary>Raised on the UI thread when <see cref="Song"/>, <see cref="Problem"/> or the widget's place changes.</summary>
    public event Action? Changed;

    /// <summary>Start or stop to match the settings.</summary>
    public void Update()
    {
        if (_settings.NowPlayingOn == _feed is not null) return;
        if (!_settings.NowPlayingOn) { Stop(); Changed?.Invoke(); return; }
        if (!OperatingSystem.IsWindows()) return;
        var feed = _feed = new NowPlayingFeed(_log);
        feed.Read += (song, cover) => Dispatcher.UIThread.Post(() => { if (_feed == feed) Show(song, cover); });
        feed.ProblemChanged += why => Dispatcher.UIThread.Post(() => { if (_feed == feed) { Problem = why; Changed?.Invoke(); } });
        feed.Start();
    }

    private void Stop()
    {
        _feed?.Dispose();
        _feed = null;
        _tick.Stop();
        _window?.Close();
        _window = null;
        Song = null;
        Problem = null;
    }

    private void Show(NowPlaying? song, byte[]? cover)
    {
        bool changed = song is null ? Song is not null : !song.SameSong(Song) || song.Playing != Song?.Playing;
        Song = song;
        if (song is null)
        {
            _tick.Stop();
            _window?.Hide();
        }
        else
        {
            var window = _window ??= Make();
            window.Card.Show(song, cover);
            if (!window.IsVisible)
            {
                Place();
                window.Show();
                Place(); // again now that Windows has given it its screen's scaling
                window.KeepOnDesktop();
                _tick.Start();
            }
        }
        if (changed) Changed?.Invoke();
    }

    private WidgetWindow Make()
    {
        var window = new WidgetWindow();
        window.Card.PreviousPressed += () => _feed?.Previous();
        window.Card.PlayPausePressed += () => _feed?.PlayPause();
        window.Card.NextPressed += () => _feed?.Next();
        window.Moved += Remember;
        return window;
    }

    private void Tick()
    {
        if (_window is not { IsVisible: true } window) return;
        window.Card.Tick(DateTime.UtcNow);
        window.KeepOnDesktop();
    }

    /// <summary>Put it where the user left it, or in the top right corner of the main screen.</summary>
    public void Place()
    {
        if (_window is not { Dragging: false } window) return;
        var screens = _screens().Select(s => new WidgetPlace.Area(s.Bounds, s.WorkingArea, s.Scaling, s.IsPrimary)).ToList();
        if (WidgetPlace.Find(screens, _settings.NowPlayingPlace, new Size(NowPlayingCard.CardWidth, NowPlayingCard.CardHeight)) is { } at)
            window.Position = at;
    }

    private void Remember()
    {
        if (_window is null) return;
        _settings.NowPlayingPlace = new WidgetPlace(_window.Position.X, _window.Position.Y);
        Place(); // back inside the screen if it was dropped partly off it
        _save();
        Changed?.Invoke();
    }

    /// <summary>Back to the corner it starts in.</summary>
    public void ResetPlace()
    {
        _settings.NowPlayingPlace = null;
        Place();
        _save();
        Changed?.Invoke();
    }

    public void Dispose() => Stop();

    private sealed class WidgetWindow : Window
    {
        private PixelPoint? _grabbed;
        private bool _moved;

        public WidgetWindow()
        {
            WindowDecorations = Avalonia.Controls.WindowDecorations.None;
            ShowInTaskbar = false;
            ShowActivated = false;
            CanResize = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Background = Brushes.Black;
            Title = "MyRGB now playing";
            Width = NowPlayingCard.CardWidth;
            Height = NowPlayingCard.CardHeight;
            Content = Card = new NowPlayingCard();
        }

        public NowPlayingCard Card { get; }
        public bool Dragging => _grabbed is not null;
        public event Action? Moved;

        public void KeepOnDesktop()
        {
            if (!Dragging && TryGetPlatformHandle()?.Handle is { } handle) DesktopLayer.KeepAboveIcons(handle);
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (e.Handled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            _grabbed = this.PointToScreen(e.GetPosition(this)) - Position;
            _moved = false;
            e.Pointer.Capture(this);
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (_grabbed is not { } grabbed) return;
            var to = this.PointToScreen(e.GetPosition(this)) - grabbed;
            // A few pixels of slack, so a plain click doesn't nudge it.
            if (!_moved && Math.Abs(to.X - Position.X) + Math.Abs(to.Y - Position.Y) < 6) return;
            _moved = true;
            Position = to;
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            base.OnPointerCaptureLost(e);
            if (_grabbed is null) return;
            _grabbed = null;
            if (_moved) Moved?.Invoke();
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            e.Pointer.Capture(null); // ends the drag through OnPointerCaptureLost
        }
    }
}

/// <summary>Where the user dragged a widget to: its top left corner, in the desktop's pixels.</summary>
public sealed record WidgetPlace(int X, int Y)
{
    /// <summary>A screen as this needs it: all of it, the part without the taskbar, and its scaling (1.5 for 150%).</summary>
    public readonly record struct Area(PixelRect Bounds, PixelRect Working, double Scaling, bool Primary);

    /// <summary>
    /// The top left corner for a widget of this size. A saved place is kept inside the screen it's on; with none,
    /// or when that screen is gone, it's the top right of the main screen. Null with no screens.
    /// </summary>
    public static PixelPoint? Find(IReadOnlyList<Area> screens, WidgetPlace? saved, Size size)
    {
        if (screens.Count == 0) return null;
        if (saved is not null)
        {
            foreach (var s in screens)
            {
                int w = (int)Math.Ceiling(size.Width * s.Scaling), h = (int)Math.Ceiling(size.Height * s.Scaling);
                if (!s.Bounds.Contains(new PixelPoint(saved.X + w / 2, saved.Y + h / 2))) continue;
                return new PixelPoint(
                    Math.Clamp(saved.X, s.Working.X, Math.Max(s.Working.X, s.Working.Right - w)),
                    Math.Clamp(saved.Y, s.Working.Y, Math.Max(s.Working.Y, s.Working.Bottom - h)));
            }
        }
        var main = screens.FirstOrDefault(s => s.Primary, screens[0]);
        int gap = (int)(64 * main.Scaling);
        return new PixelPoint(main.Working.Right - gap - (int)Math.Ceiling(size.Width * main.Scaling), main.Working.Y + gap);
    }
}
