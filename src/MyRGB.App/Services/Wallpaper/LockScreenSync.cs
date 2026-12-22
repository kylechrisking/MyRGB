using Avalonia;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;

namespace MyRGB.App.Services.Wallpaper;

/// <summary>
/// Keeps the lock screen showing a still of MyRGB's wallpaper, when the user turned that on. A new still
/// is taken a few seconds after the wallpaper changes (a new source, picture, video, page or playlist item),
/// so a video or page has had time to show something. Windows can't show anything moving on the lock
/// screen, so a still is what it gets. The picture from before is kept and put back when this is turned off.
/// </summary>
public sealed class LockScreenSync : IDisposable
{
    private readonly AppSettings _settings;
    private readonly WallpaperRenderer _renderer;
    private readonly WallpaperDisplay _display;
    private readonly ILogger _log;
    private readonly DispatcherTimer _soon;
    private readonly string _folder;
    private bool _busy;

    public LockScreenSync(AppSettings settings, WallpaperRenderer renderer, WallpaperDisplay display, string dataDirectory, ILogger log)
    {
        _settings = settings;
        _renderer = renderer;
        _display = display;
        _log = log;
        _folder = Path.Combine(dataDirectory, "lock-screen");
        // Guess: 8 seconds is long enough for a video's first frames or a page to load; untested on slow PCs.
        _soon = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(8) };
        _soon.Tick += async (_, _) => { _soon.Stop(); await UpdateAsync(); };
        _renderer.ShownChanged += Later;
        _renderer.Changed += Later;
        if (_settings.LockScreenOn) Later();
    }

    /// <summary>The picture from before MyRGB's, kept to put back.</summary>
    private string BeforePath => Path.Combine(_folder, "before.png");

    /// <summary>Why the lock screen couldn't be set last time, if it couldn't.</summary>
    public string? Problem { get; private set; }

    /// <summary>When the lock screen was last given a new still.</summary>
    public DateTime? UpdatedAt { get; private set; }

    /// <summary>Raised on the UI thread when <see cref="Problem"/> or <see cref="UpdatedAt"/> changes.</summary>
    public event Action? StatusChanged;

    /// <summary>Turn it on (keeping today's lock screen picture first) or off (putting that picture back).</summary>
    public async Task SetOnAsync(bool on)
    {
        _settings.LockScreenOn = on;
        Problem = null;
        if (on)
        {
            await Task.Run(() =>
            {
                try
                {
                    Directory.CreateDirectory(_folder);
                    if (!File.Exists(BeforePath)) LockScreenPicture.SaveCurrent(BeforePath);
                }
                catch (Exception ex)
                {
                    _log.LogWarning("Couldn't keep a copy of the lock screen picture: {Reason}", ex.Message);
                }
            });
            await UpdateAsync();
            return;
        }
        _soon.Stop();
        await Task.Run(() =>
        {
            try
            {
                if (File.Exists(BeforePath))
                {
                    LockScreenPicture.Set(BeforePath);
                    File.Delete(BeforePath);
                }
                foreach (var old in Directory.Exists(_folder) ? Directory.GetFiles(_folder, "wallpaper-*.png") : []) TryDelete(old);
                _log.LogInformation("Lock screen picture put back");
            }
            catch (Exception ex)
            {
                _log.LogWarning("Couldn't put the lock screen picture back: {Reason}", ex.Message);
                Problem = "Couldn't put your old lock screen picture back. You can pick one in Windows Settings, Personalization, Lock screen.";
            }
        });
        StatusChanged?.Invoke();
    }

    private void Later()
    {
        if (!_settings.LockScreenOn) return;
        Dispatcher.UIThread.Post(() => { _soon.Stop(); _soon.Start(); });
    }

    /// <summary>Take a still of the wallpaper now and put it on the lock screen. Does nothing while the wallpaper is off.</summary>
    public async Task UpdateAsync()
    {
        if (!_settings.LockScreenOn || _busy || !OperatingSystem.IsWindows()) return;
        _busy = true;
        try
        {
            Directory.CreateDirectory(_folder);
            // A new name each time: Windows has been seen to keep showing a picture it set before from the same file.
            string path = Path.Combine(_folder, $"wallpaper-{DateTime.UtcNow:yyyyMMddHHmmss}.png");
            if (!await WallpaperStill.SaveAsync(_display, path))
            {
                if (!_settings.WallpaperOn) { Problem = "Turn the wallpaper on, and the lock screen will show it."; StatusChanged?.Invoke(); }
                return;
            }
            await Task.Run(() => LockScreenPicture.Set(path));
            foreach (var old in Directory.GetFiles(_folder, "wallpaper-*.png"))
                if (old != path) TryDelete(old);
            Problem = null;
            UpdatedAt = DateTime.Now;
            _log.LogInformation("Lock screen picture updated from the wallpaper");
        }
        catch (Exception ex)
        {
            _log.LogWarning("Couldn't set the lock screen picture: {Reason}", ex.Message);
            Problem = "Windows didn't let MyRGB change the lock screen picture. On a work PC, your company may control it.";
        }
        finally
        {
            _busy = false;
            StatusChanged?.Invoke();
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        _soon.Stop();
        _renderer.ShownChanged -= Later;
        _renderer.Changed -= Later;
    }
}
