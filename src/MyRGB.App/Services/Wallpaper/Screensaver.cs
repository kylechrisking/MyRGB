using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;

namespace MyRGB.App.Services.Wallpaper;

/// <summary>
/// MyRGB's wallpaper as the Windows screensaver. Windows starts MyRGB.scr (a copy of MyRGB.exe) after the
/// user has been away; that copy only asks the running MyRGB, over a private pipe, to cover every screen
/// with the wallpaper, and waits. When the mouse or keyboard is touched, MyRGB takes the wallpaper down
/// and lets go of the pipe, the copy ends, and Windows carries on: back to the desktop, or to the lock
/// screen if the user asked for it. If MyRGB isn't running, the copy ends at once and nothing shows.
/// </summary>
public sealed class Screensaver : IDisposable
{
    private readonly AppSettings _settings;
    private readonly WallpaperRenderer _renderer;
    private readonly WallpaperDisplay _display;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<ScreensaverWindow> _windows = [];
    private DispatcherTimer? _input;
    private uint _inputAt;
    private TaskCompletionSource? _ended;

    public Screensaver(AppSettings settings, WallpaperRenderer renderer, WallpaperDisplay display, ILogger log)
    {
        _settings = settings;
        _renderer = renderer;
        _display = display;
        _log = log;
        if (OperatingSystem.IsWindows()) _ = ListenAsync(_stop.Token);
    }

    /// <summary>The pipe's name: one per user and Windows session, so another account can't ask.</summary>
    internal static string PipeName => $"MyRGB.Screensaver.{Environment.UserName}.{Process.GetCurrentProcess().SessionId}";

    /// <summary>True while the screensaver covers the screens.</summary>
    public bool Showing => _windows.Count > 0;

    private async Task ListenAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(stop);
                var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await Dispatcher.UIThread.InvokeAsync(() => Show(ended));
                // Ends when the user comes back (Hide), or when Windows ends the .scr itself (the read sees the pipe close).
                var gone = WaitForClientAsync(pipe, stop);
                await Task.WhenAny(ended.Task, gone);
                await Dispatcher.UIThread.InvokeAsync(Hide);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                _log.LogWarning("The screensaver pipe failed: {Reason}", ex.Message);
                try { await Task.Delay(TimeSpan.FromSeconds(5), stop); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private static async Task WaitForClientAsync(NamedPipeServerStream pipe, CancellationToken stop)
    {
        var buffer = new byte[1];
        try { while (await pipe.ReadAsync(buffer, stop) > 0) { } }
        catch (IOException) { }
    }

    private void Show(TaskCompletionSource ended)
    {
        Hide();
        _ended = ended;
        var screens = _display.Screens;
        if (screens.Count == 0) { ended.TrySetResult(); return; }
        bool still = _settings.ScreensaverStillOnBattery && PowerSource.OnBattery();
        _log.LogInformation("Screensaver showing on {Count} screen(s){Still}", screens.Count, still ? ", still (on battery)" : "");

        // Moving: frames keep coming though the desktop is covered. Still: the renderer rests as if a game covered it.
        _display.Watched = !still;
        _renderer.KeepMoving = !still;
        foreach (var screen in screens)
        {
            var window = new ScreensaverWindow(this, screen.Key, screen.Bounds);
            window.Show();
            var shown = _renderer.GroupFor(screen.Key)?.Shown;
            if (_renderer.On && !still && shown?.Kind == WallpaperSource.Web && shown.Item is { } page) window.ShowPage(page);
            _windows.Add(window);
        }
        _windows[0].Activate();
        if (!still) _display.Drawn += Redraw;

        // Any mouse or keyboard input anywhere ends it. Windows' own count of input is used, so it works
        // even when another app kept the keyboard focus. A short grace period lets the windows settle.
        _inputAt = LastInput();
        var shownAt = DateTime.UtcNow;
        _input = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Input, (_, _) =>
        {
            uint now = LastInput();
            if (DateTime.UtcNow - shownAt < TimeSpan.FromMilliseconds(600)) { _inputAt = now; return; }
            if (now != _inputAt) End();
        });
        _input.Start();
    }

    private void Redraw()
    {
        foreach (var w in _windows) w.Redraw();
    }

    /// <summary>The user is back: take the screensaver down and let Windows know.</summary>
    internal void End() => _ended?.TrySetResult();

    private void Hide()
    {
        _input?.Stop();
        _input = null;
        _display.Drawn -= Redraw;
        _display.Watched = false;
        _renderer.KeepMoving = false;
        foreach (var w in _windows) w.CloseNow();
        _windows.Clear();
    }

    internal (IImage? Image, ScreenGroup? Group) ImageFor(string key) => _display.ImageFor(key);
    internal ILogger Log => _log;

    private static uint LastInput()
    {
        if (!OperatingSystem.IsWindows()) return 0;
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info) ? info.Time : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    public void Dispose()
    {
        _stop.Cancel();
        if (Dispatcher.UIThread.CheckAccess()) Hide();
    }

    /// <summary>
    /// Run as MyRGB.scr by Windows. "/s" shows the screensaver (through the running MyRGB) and waits for it
    /// to end; "/p" is the small preview in Windows' screensaver page, which MyRGB doesn't draw; anything else
    /// ("/c", or nothing) is "Settings", which opens MyRGB. Returns false for "Settings", so MyRGB starts or shows as usual.
    /// </summary>
    public static bool RunAsScreensaver(string[] args)
    {
        string first = args.Length > 0 ? args[0].Trim().ToLowerInvariant() : "";
        if (first.StartsWith("/p")) return true;
        if (!first.StartsWith("/s")) return false;
        if (!OperatingSystem.IsWindows()) return true;
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            pipe.Connect(3000);
            // Windows lets the screensaver it started bring a window forward; pass that on to MyRGB.
            if (GetNamedPipeServerProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out uint owner)) AllowSetForegroundWindow(owner);
            var buffer = new byte[1];
            while (pipe.Read(buffer, 0, 1) > 0) { }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException) { /* MyRGB isn't running: nothing to show */ }
        return true;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(IntPtr pipe, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);

    /// <summary>One screen covered by the wallpaper, above everything, with no mouse pointer.</summary>
    private sealed class ScreensaverWindow : Window
    {
        private readonly Screensaver _owner;
        private readonly string _key;
        private readonly PixelRect _area;
        private readonly Surface _surface;
        private WebWallpaper? _web;

        public ScreensaverWindow(Screensaver owner, string key, PixelRect area)
        {
            _owner = owner;
            _key = key;
            _area = area;
            WindowDecorations = Avalonia.Controls.WindowDecorations.None;
            ShowInTaskbar = false;
            CanResize = false;
            Topmost = true;
            Background = Brushes.Black;
            Title = "MyRGB screensaver";
            Cursor = new Cursor(StandardCursorType.None);
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = area.Position;
            Width = 64;
            Height = 64;
            Content = _surface = new Surface(this);
            Opened += (_, _) => WindowState = WindowState.FullScreen;
            KeyDown += (_, _) => _owner.End();
            PointerPressed += (_, _) => _owner.End();
        }

        public void ShowPage(string page)
        {
            if (TryGetPlatformHandle()?.Handle is not { } handle) return;
            _web = new WebWallpaper(handle, _area.Width, _area.Height, _owner.Log);
            _web.Show(page);
        }

        public void Redraw() => _surface.InvalidateVisual();

        public void CloseNow()
        {
            _web?.Dispose();
            _web = null;
            Close();
        }

        private sealed class Surface(ScreensaverWindow window) : Control
        {
            public override void Render(DrawingContext context)
            {
                var (image, group) = window._owner.ImageFor(window._key);
                bool fills = group is null || WallpaperChoice.Fills(group.Shown.Kind);
                // Videos scale at medium quality, as on the desktop: high quality every frame costs too much.
                var quality = group?.Shown.Kind == WallpaperSource.Video ? Avalonia.Media.Imaging.BitmapInterpolationMode.MediumQuality : Avalonia.Media.Imaging.BitmapInterpolationMode.HighQuality;
                WallpaperStill.Paint(context, new Rect(Bounds.Size), image, fills, window._area, group?.Canvas ?? window._area, quality);
            }
        }
    }
}
