using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using MyRGB.App.Services;
using MyRGB.App.Services.Wallpaper;

namespace MyRGB.App.ViewModels;

/// <summary>
/// The Wallpapers page's "When you're away" panel: the wallpaper on the lock screen (a still) and as the
/// screensaver (moving). Both are off until the user turns them on, and turning them off puts back what
/// Windows had before.
/// </summary>
public sealed partial class AwayViewModel : ObservableObject
{
    private static readonly int[] MinuteSteps = [1, 2, 3, 5, 10, 15, 20, 30, 45, 60];

    private readonly AppHost _host;
    private readonly ILogger _log;
    private LockScreenSync? _lockScreen;
    private bool _loading = true;

    public AwayViewModel(AppHost host)
    {
        _host = host;
        _log = host.Logs.CreateLogger<AwayViewModel>();
        var s = host.Settings;
        // Someone picked another screensaver in Windows since: that choice wins, and the switch shows it.
        if (s.ScreensaverOn && OperatingSystem.IsWindows() && !WindowsScreensaver.IsOurs())
        {
            s.ScreensaverOn = false;
            s.ScreensaverBefore = null;
            host.ScheduleSave();
        }
        _lockScreenOn = s.LockScreenOn;
        _screensaverOn = s.ScreensaverOn;
        _screensaverLock = s.ScreensaverLock;
        _screensaverStillOnBattery = s.ScreensaverStillOnBattery;
        _screensaverAfter = Label(MinuteSteps.MinBy(m => Math.Abs(m - s.ScreensaverMinutes)));
        _loading = false;
    }

    /// <summary>Follow the lock screen once the app has made it.</summary>
    public void Attach(LockScreenSync lockScreen)
    {
        _lockScreen = lockScreen;
        lockScreen.StatusChanged += () => Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(LockScreenNote)));
    }

    // ----- Lock screen -----

    [ObservableProperty] private bool _lockScreenOn;

    async partial void OnLockScreenOnChanged(bool value)
    {
        if (_loading || _lockScreen is null) return;
        await _lockScreen.SetOnAsync(value);
        _host.ScheduleSave();
        OnPropertyChanged(nameof(LockScreenNote));
    }

    public string LockScreenNote =>
        _lockScreen?.Problem
        ?? (LockScreenOn && _lockScreen?.UpdatedAt is { } at ? $"Updated {at:t}. It changes a few seconds after your wallpaper does."
        : LockScreenOn ? "Waiting for the wallpaper to show something."
        : "Off. Your lock screen stays as Windows has it.");

    // ----- Screensaver -----

    /// <summary>False when MyRGB.scr is missing, which a reinstall puts back.</summary>
    public bool ScreensaverAvailable => !OperatingSystem.IsWindows() || WindowsScreensaver.Available;

    [ObservableProperty] private bool _screensaverOn;
    [ObservableProperty] private bool _screensaverLock;
    [ObservableProperty] private bool _screensaverStillOnBattery;
    [ObservableProperty] private string _screensaverAfter;
    [ObservableProperty] private string? _screensaverProblem;

    public IReadOnlyList<string> ScreensaverChoices { get; } = MinuteSteps.Select(Label).ToList();

    partial void OnScreensaverOnChanged(bool value)
    {
        if (_loading) return;
        var s = _host.Settings;
        ScreensaverProblem = null;
        try
        {
            if (value)
            {
                if (!WindowsScreensaver.Available)
                {
                    ScreensaverProblem = "MyRGB's screensaver file is missing. Reinstalling MyRGB puts it back.";
                    _loading = true; ScreensaverOn = false; _loading = false;
                    return;
                }
                if (!WindowsScreensaver.IsOurs()) s.ScreensaverBefore = WindowsScreensaver.Read();
                WindowsScreensaver.Use(s.ScreensaverMinutes, s.ScreensaverLock);
            }
            else
            {
                WindowsScreensaver.Restore(s.ScreensaverBefore);
                s.ScreensaverBefore = null;
            }
            s.ScreensaverOn = value;
            _log.LogInformation(value ? "Screensaver set to MyRGB's wallpaper" : "Screensaver put back as it was");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            _log.LogWarning("Couldn't change the screensaver: {Reason}", ex.Message);
            ScreensaverProblem = "Windows didn't let MyRGB change the screensaver. On a work PC, your company may control it.";
        }
        _host.ScheduleSave();
    }

    partial void OnScreensaverAfterChanged(string value)
    {
        if (_loading) return;
        int i = ScreensaverChoices.ToList().IndexOf(value);
        if (i < 0) return;
        _host.Settings.ScreensaverMinutes = MinuteSteps[i];
        Reapply();
    }

    partial void OnScreensaverLockChanged(bool value)
    {
        if (_loading) return;
        _host.Settings.ScreensaverLock = value;
        Reapply();
    }

    partial void OnScreensaverStillOnBatteryChanged(bool value)
    {
        if (_loading) return;
        _host.Settings.ScreensaverStillOnBattery = value;
        _host.ScheduleSave();
    }

    /// <summary>Tell Windows the new wait or lock choice, while MyRGB's screensaver is the one in use.</summary>
    private void Reapply()
    {
        _host.ScheduleSave();
        if (!_host.Settings.ScreensaverOn) return;
        try { WindowsScreensaver.Use(_host.Settings.ScreensaverMinutes, _host.Settings.ScreensaverLock); }
        catch (System.ComponentModel.Win32Exception ex) { _log.LogWarning("Couldn't change the screensaver: {Reason}", ex.Message); }
    }

    private static string Label(int minutes) => minutes == 1 ? "After 1 minute" : $"After {minutes} minutes";
}
