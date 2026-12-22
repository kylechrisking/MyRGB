using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using MyRGB.App.Services;
using MyRGB.App.ViewModels;
using MyRGB.Core;

namespace MyRGB.App;

public partial class App : Application
{
    private AppHost? _host;
    private MainWindow? _window;
    private NativeMenuItem? _powerItem;
    private NativeMenuItem? _pauseItem;
    private NativeMenuItem? _presetsItem;
    private NativeMenuItem? _themesItem;
    private NativeMenuItem? _brightnessItem;
    private int _brightnessShown = -1;
    private NativeMenuItem? _monitorsItem;
    private string? _monitorsShown;

    /// <summary>The levels the tray offers, in percent.</summary>
    private static readonly int[] BrightnessSteps = [100, 75, 50, 25, 10];
    private static readonly (string Label, int Minutes)[] OffForSteps = [("15 minutes", 15), ("30 minutes", 30), ("1 hour", 60), ("2 hours", 120)];
    private MainViewModel? _vm;

    /// <summary>The desktop wallpaper's windows, once the app is up; null in tools that render pages headless.</summary>
    public static Services.Wallpaper.WallpaperDisplay? Wallpaper { get; private set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            _host = new AppHost();
            StartupRegistration.ClaimForInstalledCopy();
            ThemeManager.Apply(this, _host.Settings.Theme);
            var vm = _vm = new MainViewModel(_host);
            _window = new MainWindow { DataContext = vm };
            _host.ShowRequested += () => Dispatcher.UIThread.Post(ShowWindow);
            _host.Lights.StateChanged += (_, _) => Dispatcher.UIThread.Post(UpdateTray);
            _host.Monitors.Changed += () => Dispatcher.UIThread.Post(RebuildMonitorsMenu);
            _host.Presets.Changed += (_, _) => Dispatcher.UIThread.Post(RebuildPresetsMenu);

            CreateTray(desktop);

            bool minimized = Program.StartMinimized || _host.Settings.StartMinimized;
            if (!minimized) _window.Show();

            // The wallpaper's windows live on the desktop, not in the main window, so the main window's
            // screens (which it knows even while hidden in the tray) say where they go.
            var wallpaper = Wallpaper = new Services.Wallpaper.WallpaperDisplay(_host.Wallpaper, () => _window.Screens.All,
                _host.Logs.CreateLogger<Services.Wallpaper.WallpaperDisplay>());
            _window.Screens.Changed += (_, _) => Dispatcher.UIThread.Post(wallpaper.Update);
            vm.Wallpapers.Attach(wallpaper);
            var lockScreen = new Services.Wallpaper.LockScreenSync(_host.Settings, _host.Wallpaper, wallpaper,
                _host.DataDirectory, _host.Logs.CreateLogger<Services.Wallpaper.LockScreenSync>());
            var screensaver = new Services.Wallpaper.Screensaver(_host.Settings, _host.Wallpaper, wallpaper,
                _host.Logs.CreateLogger<Services.Wallpaper.Screensaver>());
            vm.Wallpapers.Away.Attach(lockScreen);
            var nowPlaying = new Services.Widgets.NowPlayingWidget(_host.Settings, () => _window.Screens.All, _host.ScheduleSave,
                _host.Logs.CreateLogger<Services.Widgets.NowPlayingWidget>());
            _window.Screens.Changed += (_, _) => Dispatcher.UIThread.Post(nowPlaying.Place);
            vm.Wallpapers.NowPlaying.Attach(nowPlaying);

            desktop.ShutdownRequested += (_, _) => _window.AllowClose = true;
            desktop.Exit += (_, _) =>
            {
                nowPlaying.Dispose();
                screensaver.Dispose();
                lockScreen.Dispose();
                wallpaper.Dispose(); // hand the desktop back to Windows' own wallpaper
                _host.Shutdown();
            };
            WatchForHandover(desktop);

            // A failure here used to vanish into a discarded task; at least put it in the log.
            _host.StartAsync().ContinueWith(t => _host.Logs.CreateLogger<App>().LogError(t.Exception, "Starting up failed"),
                TaskContinuationOptions.OnlyOnFaulted);
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Close when MyRGB starts as administrator, so that one gets the devices.</summary>
    private void WatchForHandover(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (Program.Handover is not { } handover) return;
        new Thread(() =>
        {
            handover.WaitOne();
            Dispatcher.UIThread.Post(() =>
            {
                _window!.AllowClose = true;
                desktop.Shutdown();
            });
        }) { IsBackground = true, Name = "Handover" }.Start();
    }

    private void CreateTray(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var open = new NativeMenuItem("Open MyRGB");
        open.Click += (_, _) => ShowWindow();

        _powerItem = new NativeMenuItem("Turn lights off");
        _powerItem.Click += (_, _) => _host!.Lights.SetEnabled(!_host.Lights.State.Enabled);

        var offFor = new NativeMenuItem("Turn lights off for") { Menu = new NativeMenu() };
        foreach (var (label, minutes) in OffForSteps)
        {
            var step = new NativeMenuItem(label);
            step.Click += (_, _) => _host!.Lights.TurnOffUntil(DateTime.Now.AddMinutes(minutes));
            offFor.Menu.Items.Add(step);
        }

        _presetsItem = new NativeMenuItem("Presets") { Menu = new NativeMenu() };
        _brightnessItem = new NativeMenuItem("Brightness") { Menu = new NativeMenu() };
        _monitorsItem = new NativeMenuItem("Screens") { Menu = new NativeMenu(), IsVisible = false };
        _themesItem = new NativeMenuItem("Appearance") { Menu = new NativeMenu() };
        ThemeManager.Changed += RebuildThemesMenu;

        var next = new NativeMenuItem("Next preset");
        next.Click += (_, _) => _host!.Lights.StepPreset(1);

        var shuffle = new NativeMenuItem("Random preset");
        shuffle.Click += (_, _) => _host!.Lights.Shuffle();

        _pauseItem = new NativeMenuItem("Pause animation");
        _pauseItem.Click += (_, _) => _host!.Lights.SetPaused(!_host.Lights.State.Paused);

        var exit = new NativeMenuItem("Exit");
        exit.Click += (_, _) =>
        {
            _window!.AllowClose = true;
            desktop.Shutdown();
        };

        var menu = new NativeMenu();
        foreach (var item in new NativeMenuItemBase[] { open, _powerItem, offFor, _brightnessItem, _monitorsItem, _presetsItem, next, shuffle, _pauseItem, new NativeMenuItemSeparator(), _themesItem, new NativeMenuItemSeparator(), exit })
            menu.Items.Add(item);

        var tray = new TrayIcon
        {
            Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://MyRGB/Assets/icon.ico"))),
            ToolTipText = "MyRGB",
            Menu = menu,
        };
        tray.Clicked += (_, _) => ShowWindow();
        TrayIcon.SetIcons(this, new TrayIcons { tray });
        RebuildPresetsMenu();
        RebuildThemesMenu();
        RebuildBrightnessMenu();
        RebuildMonitorsMenu();
    }

    /// <summary>Every look, with the one in use marked; picking one saves it, the same as Settings > Appearance.</summary>
    private void RebuildThemesMenu()
    {
        if (_themesItem is null || _vm is null) return;
        var sub = new NativeMenu();
        void Add(string id, string name)
        {
            var item = new NativeMenuItem(id == ThemeManager.RequestedId ? $"● {name}" : name);
            item.Click += (_, _) => _vm.PickTheme(id);
            sub.Items.Add(item);
        }
        Add(ThemeManager.AutoId, "Match Windows");
        sub.Items.Add(new NativeMenuItemSeparator());
        foreach (var t in ThemeManager.All) Add(t.Id, t.Name);
        _themesItem.Menu = sub;
    }

    private void UpdateTray()
    {
        if (_powerItem is not null && _host is not null)
            _powerItem.Header = _host.Lights.State switch
            {
                { Enabled: true } => "Turn lights off",
                { HeldBy: not null } => "Turn lights on anyway",
                _ => "Turn lights on",
            };
        if (_pauseItem is not null && _host is not null)
            _pauseItem.Header = _host.Lights.State.Paused ? "Resume animation" : "Pause animation";
        RebuildPresetsMenu();
        RebuildBrightnessMenu();
    }

    /// <summary>A few fixed levels, the current one marked when it is one of them. Rebuilt only when the level changes.</summary>
    private void RebuildBrightnessMenu()
    {
        if (_brightnessItem is null || _host is null) return;
        int percent = (int)Math.Round(_host.Lights.State.Brightness * 100);
        if (percent == _brightnessShown) return;
        _brightnessShown = percent;
        _brightnessItem.Header = $"Brightness ({percent}%)";
        var sub = new NativeMenu();
        foreach (int step in BrightnessSteps)
        {
            var item = new NativeMenuItem(step == percent ? $"● {step}%" : $"{step}%");
            item.Click += (_, _) => _host.Lights.SetBrightness(step / 100.0);
            sub.Items.Add(item);
        }
        _brightnessItem.Menu = sub;
    }

    /// <summary>Monitor brightness, only while it's switched on in Settings > Monitors.</summary>
    private void RebuildMonitorsMenu()
    {
        if (_monitorsItem is null || _host is null) return;
        var m = _host.Monitors;
        string key = m.Available ? m.Level.ToString() : "off";
        if (key == _monitorsShown) return;
        _monitorsShown = key;
        _monitorsItem.IsVisible = m.Available;
        _monitorsItem.Header = $"Screens ({m.Level}%)";
        var sub = new NativeMenu();
        foreach (int step in MonitorLevels.Steps)
        {
            var item = new NativeMenuItem(step == m.Level ? $"● {step}%" : $"{step}%");
            item.Click += (_, _) => _host.Monitors.SetLevel(step);
            sub.Items.Add(item);
        }
        _monitorsItem.Menu = sub;
    }

    /// <summary>Lets you jump straight to a look from the tray, not just step through them one at a time.</summary>
    private void RebuildPresetsMenu()
    {
        if (_presetsItem is null || _host is null) return;
        var sub = new NativeMenu();
        foreach (var preset in _host.Lights.GetPresets().Take(12))
        {
            bool active = preset.Id == _host.Lights.State.ActivePresetId;
            var item = new NativeMenuItem(active ? $"● {preset.Name}" : preset.Name);
            item.Click += (_, _) => _host.Lights.ActivatePreset(preset.Id);
            sub.Items.Add(item);
        }
        _presetsItem.Menu = sub;
    }

    private void ShowWindow()
    {
        if (_window is null) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }
}
