using Microsoft.Extensions.Logging;
using MyRGB.Api;
using MyRGB.Audio;
using MyRGB.Battery;
using MyRGB.Cloud;
using MyRGB.Core;
using MyRGB.Core.Devices;
using MyRGB.Core.Effects;
using MyRGB.Core.Engine;
using MyRGB.Core.Layout;
using MyRGB.Core.Localization;
using MyRGB.Core.Presets;
using MyRGB.Core.Sensors;
using MyRGB.Core.Vendors;
using MyRGB.Providers.Corsair;
using MyRGB.Providers.Network;
using MyRGB.Providers.OpenRgb;
using MyRGB.Scripting;
using MyRGB.Sensors;

namespace MyRGB.App.Services;

public sealed class AppHostOptions
{
    /// <summary>Where settings and logs live. Defaults to %APPDATA%\MyRGB.</summary>
    public string DataDirectory { get; init; } = SettingsStore.DefaultDataDirectory;

    /// <summary>Where effects people write live. Defaults to Documents\MyRGB Effects.</summary>
    public string? EffectsDirectory { get; init; }

    /// <summary>Replaces the real device providers (used by UI snapshots and tests).</summary>
    public Func<AppSettings, ILoggerFactory, IEnumerable<IDeviceProvider>>? Providers { get; init; }

    /// <summary>Replaces the real battery readers.</summary>
    public Func<IEnumerable<IBatteryProvider>>? BatteryProviders { get; init; }

    /// <summary>Replaces reading Installed apps and running processes.</summary>
    public Func<IReadOnlyList<DetectedVendorApp>>? DetectVendorApps { get; init; }

    /// <summary>Listen to what the PC plays, for the music effects. Off in snapshots and tests.</summary>
    public bool ListenToAudio { get; init; } = true;

    /// <summary>Replaces the hardware sensors (CPU, GPU, fans).</summary>
    public Func<ISensorSource>? Sensors { get; init; }

    /// <summary>Replaces reading what the elevated OpenRGB task starts.</summary>
    public Func<MyRGB.Providers.OpenRgb.TaskLaunch?>? OpenRgbTask { get; init; }

    /// <summary>Replaces reading whether Windows Dynamic Lighting is on.</summary>
    public Func<bool?>? DynamicLightingOn { get; init; }

    /// <summary>Replaces the account service.</summary>
    public Func<ICloud>? Cloud { get; init; }

    /// <summary>Replaces the GitHub release feed; returning null turns update checks off (snapshots, tests).</summary>
    public Func<UpdateFeed?>? Updates { get; init; }

    /// <summary>Replaces reading the foreground process's name; null uses the real one (tests, snapshots).</summary>
    public Func<string?>? ForegroundApp { get; init; }

    public bool EnableApi { get; init; } = true;

    /// <summary>Replaces asking Windows whether the session is locked (tests, snapshots).</summary>
    public Func<bool>? SessionLocked { get; init; }

    /// <summary>Replaces the clock night hours go by (tests, snapshots).</summary>
    public Func<DateTime>? Clock { get; init; }

    /// <summary>Hears about sleep and wake from Windows. Off in snapshots and tests.</summary>
    public bool WatchPower { get; init; } = true;

    /// <summary>Replaces the real monitors (snapshots, tests).</summary>
    public Func<IMonitorControl>? MonitorControl { get; init; }

    /// <summary>Registers the Ctrl+Alt+L toggle with Windows. Off in snapshots and tests.</summary>
    public bool EnableGlobalHotkey { get; init; } = true;
}

/// <summary>Wires the engine, providers, presets, persistence and the local API together for the app's lifetime.</summary>
public sealed class AppHost : IAsyncDisposable
{
    /// <summary>Id the Studio uses for its unsaved, live-edited preset.</summary>
    public const string DraftPresetId = "draft";

    private readonly AppHostOptions _options;
    private readonly SettingsStore _store;

    /// <summary>Where settings, logs and MyRGB's other files live.</summary>
    public string DataDirectory => _store.DataDirectory;
    private readonly ILogger _log;
    private CancellationTokenSource? _saveDebounce;
    private CancellationTokenSource? _syncDebounce;

    public AppHost(AppHostOptions? options = null)
    {
        _options = options ?? new AppHostOptions();
        _store = new SettingsStore(_options.DataDirectory);
        Settings = _store.Load();
        LogFile = new FileLoggerProvider(Path.Combine(_options.DataDirectory, "logs", "myrgb.log"));
        Logs = LoggerFactory.Create(b => b.AddProvider(LogFile).SetMinimumLevel(LogLevel.Information));
        _log = Logs.CreateLogger<AppHost>();
        // Which copy, with what rights, writing where: on 11-22 all three had to be dug out by hand.
        _log.LogInformation("MyRGB {Version} starting from {Exe} ({Rights}); data in {Data}",
            typeof(AppHost).Assembly.GetName().Version?.ToString(3), Environment.ProcessPath,
            Environment.IsPrivilegedProcess ? "administrator" : "standard user", _options.DataDirectory);
        if (_store.LoadNote is { } note) _log.LogWarning("{Note}", note);

        // Before any page is built: the words are looked up as each page loads.
        Strings.Use(Settings.Language, Path.Combine(_options.DataDirectory, "lang"));
        _log.LogInformation("Showing MyRGB in {Language}", Strings.Current);

        Devices = new DeviceManager(Logs.CreateLogger<DeviceManager>());
        var providers = _options.Providers?.Invoke(Settings, Logs) ??
        [
            new CorsairProvider(Logs.CreateLogger<CorsairProvider>(), Path.Combine(_options.DataDirectory, "screens", "corsair-keyboard")),
            new OpenRgbProvider(Settings.OpenRgb, Logs.CreateLogger<OpenRgbProvider>(), () => Settings.ZoneSizes),
            new NetworkLightsProvider(() => Settings.NetworkLights, Logs.CreateLogger<NetworkLightsProvider>()),
            // More native providers (Razer, Logitech, ...) register here as they're written.
        ];
        foreach (var p in providers) Devices.AddProvider(p);

        Effects = EffectRegistry.CreateDefault();
        EffectFiles = new EffectFolder(Effects, _options.EffectsDirectory);
        LoadEffectFiles();
        EffectFiles.EffectStopped += (id, why) => _log.LogWarning("Effect {Id} stopped: {Why}", id, why);
        Presets = new PresetLibrary(Settings.UserPresets);
        Layout = new CanvasLayout(Settings.Layout);
        Engine = new LightingEngine(Devices, Effects, Layout, Logs.CreateLogger<LightingEngine>())
        {
            Fps = Settings.Fps,
            Brightness = Settings.Brightness,
            Enabled = Settings.Enabled,
        };
        Engine.ExcludedDevices = Settings.ExcludedDevices.ToHashSet();
        Lights = new LightingService(Engine, Presets, Effects, Devices);
        Monitors = new MonitorSync(this, _options.MonitorControl?.Invoke() ?? new NativeMonitors(), _options.Clock, Logs.CreateLogger<MonitorSync>());
        Batteries = new BatteryMonitor(
            _options.BatteryProviders?.Invoke() ?? [new RazerBatteryProvider(), new LogitechBatteryProvider()],
            Logs.CreateLogger<BatteryMonitor>());
        Batteries.Woke += OnDeviceWoke;

        Cloud = _options.Cloud?.Invoke()
                ?? (CloudConfig.Load() is { } cloud ? new SupabaseCloud(cloud, _options.DataDirectory) : new OfflineCloud());
        Updates = _options.Updates?.Invoke() ?? new UpdateFeed();
        Sync = new PresetSync(Cloud, Presets, _options.DataDirectory);

        SensorSource = _options.Sensors?.Invoke() ?? OpenSensors();
        Sensors = new SensorHub(SensorSource, Logs.CreateLogger<SensorHub>());
        Sensors.SetFanSettings(Settings.Fans);
        SensorFeed.Use(Sensors.Get);
        if (_options.ListenToAudio) Audio = new AudioListener(Logs.CreateLogger<AudioListener>());
        if (OperatingSystem.IsWindows()) Screen = new MyRGB.Core.Screen.ScreenWatcher(
            () => Engine.Enabled && !Engine.HeldOff && Engine.Playing(MyRGB.Core.Screen.ScreenFeed.EffectId), Logs.CreateLogger<MyRGB.Core.Screen.ScreenWatcher>());
        Wallpaper = new MyRGB.App.Services.Wallpaper.WallpaperRenderer(() => Engine.ActivePreset, Presets, Effects, Settings,
            Logs.CreateLogger<MyRGB.App.Services.Wallpaper.WallpaperRenderer>());
        Wallpaper.Refresh();

        Devices.DevicesChanged += (_, _) => { WatchDeviceCommands(); ApplyScreenFirst(); };
        Lights.StateChanged += (_, _) => ScheduleSave();
        Presets.Changed += (_, _) => { ScheduleSave(); ScheduleSync(); };
        Layout.Changed += (_, _) => ScheduleSave();
        Cloud.UserChanged += (_, _) => { if (Cloud.User is not null) ScheduleSync(TimeSpan.Zero); };
    }

    public ICloud Cloud { get; }
    public UpdateFeed Updates { get; }
    public PresetSync Sync { get; }

    /// <summary>Sync presets a few seconds after the last change, so a burst of edits is one upload.</summary>
    public void ScheduleSync(TimeSpan? delay = null)
    {
        if (Cloud.User is null || !Settings.SyncPresets) return;
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _syncDebounce, cts)?.Cancel();
        _ = Task.Delay(delay ?? TimeSpan.FromSeconds(5), cts.Token).ContinueWith(async t =>
        {
            if (t.IsCanceled) return;
            try
            {
                if (await Sync.SyncAsync() is { } error)
                    _log.LogWarning("Preset sync: {Error}{Reason}", error, Sync.LastFailure is { } f && f is not MyRGB.Cloud.CloudException ? $" ({MyRGB.Cloud.CloudErrors.Reason(f)})" : "");
            }
            catch (Exception ex)
            {
                // Nothing awaits this task, so anything not caught here would vanish without a trace.
                _log.LogError(ex, "Preset sync failed");
            }
        }, TaskScheduler.Default);
    }

    public AppSettings Settings { get; }
    public FileLoggerProvider LogFile { get; }
    public ILoggerFactory Logs { get; }
    public DeviceManager Devices { get; }
    public EffectRegistry Effects { get; }

    /// <summary>Effects from the user's own folder (Documents\MyRGB Effects).</summary>
    public EffectFolder EffectFiles { get; }

    /// <summary>Read the effects folder again, e.g. after the user edited a file, and restart what's running.</summary>
    public void LoadEffectFiles()
    {
        try
        {
            EffectFiles.Load();
            if (EffectFiles.Loaded > 0) _log.LogInformation("Loaded {Count} effect(s) from {Folder}", EffectFiles.Loaded, EffectFiles.Path);
            foreach (var p in EffectFiles.Problems) _log.LogWarning("Effect file {File} wasn't loaded: {Why}", p.File, p.Problem);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Reading the effects folder failed");
        }
    }
    public PresetLibrary Presets { get; }
    public CanvasLayout Layout { get; }
    public LightingEngine Engine { get; }
    public LightingService Lights { get; }

    /// <summary>Monitor brightness over DDC/CI (Settings > Monitors).</summary>
    public MonitorSync Monitors { get; }
    public BatteryMonitor Batteries { get; }
    public SensorHub Sensors { get; }
    public AudioListener? Audio { get; }

    /// <summary>Copies the main screen for Match Screen, only while that effect is playing.</summary>
    public IDisposable? Screen { get; }

    /// <summary>Draws MyRGB's desktop wallpaper, and feeds the Match Wallpaper effect.</summary>
    public MyRGB.App.Services.Wallpaper.WallpaperRenderer Wallpaper { get; }

    private LocalApiServer.WallpaperState WallpaperState() =>
        new(Settings.WallpaperOn, Settings.WallpaperSource.ToString().ToLowerInvariant(), Settings.WallpaperPresetId, Settings.WallpaperPicture, Settings.WallpaperVideo,
            Settings.WallpaperWeb, Wallpaper.Shown.Item);

    /// <summary>The API's way to change the wallpaper; the Wallpapers page follows through <see cref="Services.Wallpaper.WallpaperRenderer.Changed"/>.</summary>
    private LocalApiServer.WallpaperState SetWallpaper(LocalApiServer.WallpaperRequest? body)
    {
        if (body?.PresetId is { } id && Presets.Find(id) is not null) Settings.WallpaperPresetId = id;
        if (body?.Video is { } video && File.Exists(video)) Settings.WallpaperVideo = video;
        if (body?.Web is { } web)
        {
            if (MyRGB.Core.Wallpaper.WallpaperPlaylist.PageTypes.Contains(Path.GetExtension(web).ToLowerInvariant()) && File.Exists(web)) Settings.WallpaperWeb = web;
            else if (MyRGB.Core.Wallpaper.WallpaperPlaylist.CleanAddress(web) is { } address) Settings.WallpaperWeb = address;
        }
        if (body?.Source is { } s && Enum.TryParse<Services.Wallpaper.WallpaperSource>(s, ignoreCase: true, out var source)) Settings.WallpaperSource = source;
        Settings.WallpaperOn = body is null ? !Settings.WallpaperOn : body.On ?? Settings.WallpaperOn;
        Wallpaper.Refresh();
        if (body?.Next == true) Wallpaper.NextItem();
        ScheduleSave();
        return WallpaperState();
    }

    private readonly HashSet<IDeviceCommands> _commandSources = [];

    /// <summary>Listen to buttons on newly found devices (a keyboard's brightness keys, say).</summary>
    private void WatchDeviceCommands()
    {
        lock (_commandSources)
            foreach (var d in Devices.Devices.OfType<IDeviceCommands>())
                if (_commandSources.Add(d)) d.Command += OnDeviceCommand;
    }

    private void OnDeviceCommand(IRgbDevice device, DeviceCommand command)
    {
        double b = Engine.Brightness;
        switch (command)
        {
            case DeviceCommand.BrightnessUp: Lights.SetBrightness(Math.Min(1, b + 0.1)); break;
            case DeviceCommand.BrightnessDown: Lights.SetBrightness(Math.Max(0, b - 0.1)); break;
            case DeviceCommand.BrightnessNudgeUp: Lights.SetBrightness(Math.Min(1, b + 0.05)); break;
            case DeviceCommand.BrightnessNudgeDown: Lights.SetBrightness(Math.Max(0, b - 0.05)); break;
            case DeviceCommand.NextPreset: Lights.StepPreset(1); break;
            // A short flash on the device itself says which way the dial now goes.
            case DeviceCommand.DialControlsBrightness: Lights.Flash([device.Id], new Rgb(255, 170, 30), TimeSpan.FromSeconds(0.8)); break;
            case DeviceCommand.DialControlsVolume: Lights.Flash([device.Id], new Rgb(40, 140, 255), TimeSpan.FromSeconds(0.8)); break;
        }
    }

    // ---- Device screens ----

    /// <summary>The saved copy of what MyRGB last put on a device's screen, for the Devices page.</summary>
    public string ScreenPreviewPath(IScreenDevice device) =>
        Path.Combine(_options.DataDirectory, "screens", string.Concat(device.Id.Select(c => char.IsLetterOrDigit(c) ? c : '-')) + ".png");

    /// <summary>Puts a picture on the device's screen and keeps <paramref name="previewPng"/> to show it by.</summary>
    public async Task SetScreenImageAsync(IScreenDevice device, byte[] rgb, byte[] previewPng)
    {
        await device.SetScreenImageAsync(rgb);
        var preview = ScreenPreviewPath(device);
        Directory.CreateDirectory(Path.GetDirectoryName(preview)!);
        await File.WriteAllBytesAsync(preview, previewPng);
    }

    public async Task ClearScreenImageAsync(IScreenDevice device)
    {
        await device.ClearScreenImageAsync();
        File.Delete(ScreenPreviewPath(device));
    }

    public async Task SetScreenFirstAsync(IScreenDevice device, bool on)
    {
        await device.SetScreenFirstAsync(on);
        var set = Settings.ScreenFirstDevices.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (on) set.Add(device.Id); else set.Remove(device.Id);
        Settings.ScreenFirstDevices = [.. set];
        ScheduleSave();
    }

    /// <summary>Re-applies the saved screen choice to devices found again (a re-plug opens the keyboard afresh).</summary>
    private void ApplyScreenFirst()
    {
        var wanted = Settings.ScreenFirstDevices.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var d in Devices.Devices.OfType<IScreenDevice>().Where(d => !d.ScreenFirst && wanted.Contains(d.Id)))
            _ = Task.Run(async () =>
            {
                try { await d.SetScreenFirstAsync(true); }
                catch (Exception ex) { _log.LogWarning(ex, "Giving {Device} its screen back failed", d.Name); }
            });
    }

    /// <summary>Change how one fan is driven; takes effect within a second and is saved.</summary>
    public void SetFan(FanSetting setting)
    {
        Settings.Fans = [.. Settings.Fans.Where(f => !f.FanId.Equals(setting.FanId, StringComparison.OrdinalIgnoreCase)), setting];
        Sensors.SetFanSettings(Settings.Fans);
        ScheduleSave();
    }

    private ISensorSource OpenSensors()
    {
        try
        {
            // Elevated, MyRGB reads the hardware itself. Otherwise it asks the sensor helper -
            // the small elevated service - and falls back to its own, partial reading while the
            // helper isn't running (CPU load, memory and the GPU work without admin).
            if (Program.IsElevated) return new HardwareSensors();
            return new PipeSensors(Logs.CreateLogger<PipeSensors>());
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Hardware sensors unavailable");
            return new NoSensors();
        }
    }

    /// <summary>The source the sensor hub reads from; faked in tests and snapshots.</summary>
    public ISensorSource SensorSource { get; }

    /// <summary>Whether the elevated sensor helper is answering (never true in an elevated MyRGB, which reads the hardware itself).</summary>
    public bool SensorHelperConnected => SensorSource is PipeSensors { Connected: true };

    /// <summary>The helper's version, when it's connected; an older one than the app deserves a re-enable.</summary>
    public string? SensorHelperVersion => SensorSource is PipeSensors { Connected: true } p ? p.HelperVersion : null;

    /// <summary>The connected helper's revision; behind <see cref="SensorPipe.HelperRevision"/> means it needs reinstalling.</summary>
    public int? SensorHelperRevision => SensorSource is PipeSensors { Connected: true } p ? p.HelperRevision : null;
    public LocalApiServer? Api { get; private set; }

    private DateTime _lastWakeRescan = DateTime.MinValue;

    /// <summary>
    /// A wireless device answered again after sleeping. OpenRGB drops a G733 that was asleep when it scanned
    /// and never notices it waking, so if it's missing from the list, ask OpenRGB to look again. A rescan
    /// blinks the lights for a few seconds, so at most once every two minutes.
    /// </summary>
    private void OnDeviceWoke(BatteryReading reading)
    {
        if (Devices.Devices.Any(d => string.Equals(d.HardwareKey, reading.HardwareKey, StringComparison.OrdinalIgnoreCase))) return;
        if (DateTime.UtcNow - _lastWakeRescan < TimeSpan.FromMinutes(2)) return;
        _lastWakeRescan = DateTime.UtcNow;
        _log.LogInformation("{Device} woke up but isn't in the device list; asking OpenRGB to look again", reading.Name);
        _ = Devices.RescanHardwareAsync();
    }

    /// <summary>Look for devices again: OpenRGB rescans its hardware, then every provider is asked for its list.</summary>
    public async Task RescanDevicesAsync()
    {
        try
        {
            await Devices.RescanHardwareAsync();
            await Devices.RefreshAsync();
            await Batteries.RefreshAsync();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Scanning for devices failed");
        }
    }

    private (MyRGB.Providers.OpenRgb.TaskLaunch? Launch, DateTime At)? _openRgbTask;

    /// <summary>What the elevated OpenRGB task starts (null when there is none). Read through schtasks, so kept for 5 minutes.</summary>
    public MyRGB.Providers.OpenRgb.TaskLaunch? OpenRgbTask()
    {
        if (_options.OpenRgbTask is { } fake) return fake();
        if (_openRgbTask is { } cached && DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(5)) return cached.Launch;
        var launch = MyRGB.Providers.OpenRgb.ElevatedTask.Read();
        _openRgbTask = (launch, DateTime.UtcNow);
        return launch;
    }

    /// <summary>Read the task again next time, e.g. after the setup script changed it.</summary>
    public void ForgetOpenRgbTask() => _openRgbTask = null;

    /// <summary>The user-writable OpenRGB the elevated task would run as administrator, or null when it's safe or absent.</summary>
    public string? UnsafeOpenRgbTask() => MyRGB.Providers.OpenRgb.ElevatedTask.UnsafeExe(OpenRgbTask());

    /// <summary>Whether Windows Dynamic Lighting is switched on (null if this Windows has none).</summary>
    public bool? DynamicLightingOn() => _options.DynamicLightingOn is { } fake ? fake() : DynamicLighting.IsOn();

    /// <summary>Vendor lighting apps installed on this PC (iCUE, G HUB, ...). Reads the registry; call off the UI thread.</summary>
    public IReadOnlyList<DetectedVendorApp> DetectVendorApps()
    {
        if (_options.DetectVendorApps is { } fake) return fake();
        try
        {
            return VendorAppCatalog.Detect(InstalledPrograms.Read(), InstalledPrograms.RunningProcessNames());
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Looking for vendor apps failed");
            return [];
        }
    }
    public string? ApiError { get; private set; }

    /// <summary>Raised (any thread) when something outside the window, e.g. a second launch, asks to show it.</summary>
    public event Action? ShowRequested;

    public async Task StartAsync()
    {
        // Through Lights, not the engine, so the window (built before this runs) hears which preset is on.
        var preset = (Settings.ActivePresetId is { } id ? Presets.Find(id) : null) ?? Presets.BuiltIns[0];
        Lights.ActivatePreset(preset.Id);
        Engine.Start();
        WatchDeviceCommands();
        Batteries.Start();
        Sensors.Start();

        ScheduleSync(TimeSpan.FromSeconds(3)); // pick up edits made on other PCs since last time
        // MyRGB runs for days; check in now and then too, so edits from other PCs arrive without a restart.
        _syncTimer = new System.Threading.Timer(_ => ScheduleSync(TimeSpan.Zero), null, SyncEvery, SyncEvery);

        if (_options.EnableApi) await StartApiAsync();
        else ApiError = "disabled";
        if (Settings.GameLightingOn) StartGameListener();

        _dimmer = new IdleDimmer(this);
        _offWatcher = new LightsOffWatcher(this, _options.SessionLocked, _options.Clock, _options.WatchPower, Logs.CreateLogger<LightsOffWatcher>());
        Monitors.Start();
        _foregroundTimer = new System.Threading.Timer(_ => { CheckSchedule(); CheckForeground(); }, null,
            TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(2));

        if (_options.EnableGlobalHotkey)
        {
            _hotkeys = new GlobalHotkeys();
            _hotkeys.Pressed += OnHotkey;
            _hotkeys.StatusChanged += () => HotkeysChanged?.Invoke();
            ApplyGlobalHotkeySetting();
        }

        // Typing effects: does nothing until one of them is playing.
        _keys = new KeyListener(Logs.CreateLogger<KeyListener>());

        _ = Task.Run(async () =>
        {
            try { await Devices.RefreshAsync(); }
            catch (Exception ex) { _log.LogError(ex, "Initial device scan failed"); }
        });
    }

    private IdleDimmer? _dimmer;
    private LightsOffWatcher? _offWatcher;

    /// <summary>Apply changed lock or night-hours settings now rather than on the next tick.</summary>
    public void CheckLightsOff() => _offWatcher?.Check();
    private GlobalHotkeys? _hotkeys;
    private KeyListener? _keys;
    private System.Threading.Timer? _foregroundTimer;
    private System.Threading.Timer? _syncTimer;
    private static readonly TimeSpan SyncEvery = TimeSpan.FromHours(6);
    private string? _lastForeground;
    private bool _inProfile;
    private string? _preProfilePreset;

    /// <summary>Turns the global shortcuts on or off; does nothing if hotkeys were left out at startup.</summary>
    public void SetGlobalHotkeyEnabled(bool on)
    {
        Settings.GlobalHotkeyOn = on;
        ApplyGlobalHotkeySetting();
        ScheduleSave();
    }

    private void ApplyGlobalHotkeySetting() => _hotkeys?.SetAll(Settings.GlobalHotkeyOn);

    /// <summary>Every global shortcut, with which ones another app already holds.</summary>
    public IReadOnlyList<HotkeyStatus> Hotkeys => _hotkeys?.Status() ?? GlobalHotkeys.Plain();

    /// <summary><see cref="Hotkeys"/> changed. Any thread.</summary>
    public event Action? HotkeysChanged;

    /// <summary>How far one press of a brightness key moves the lights (0..1) or the screens (0..100).</summary>
    public const double HotkeyLightStep = 0.1;
    public const int HotkeyScreenStep = 10;

    private void OnHotkey(int id)
    {
        try
        {
            switch (id)
            {
                case GlobalHotkeys.ToggleLightsId: Lights.SetEnabled(!Lights.State.Enabled); break;
                case GlobalHotkeys.NextPresetId: Lights.StepPreset(1); break;
                case GlobalHotkeys.PreviousPresetId: Lights.StepPreset(-1); break;
                case GlobalHotkeys.BrighterId: Lights.SetBrightness(BrightnessSteps.Next(Lights.State.Brightness, +1)); break;
                case GlobalHotkeys.DimmerId: Lights.SetBrightness(BrightnessSteps.Next(Lights.State.Brightness, -1)); break;
                case GlobalHotkeys.ScreensBrighterId: if (Monitors.Available) Monitors.SetLevel(Monitors.Level + HotkeyScreenStep); break;
                case GlobalHotkeys.ScreensDimmerId: if (Monitors.Available) Monitors.SetLevel(Monitors.Level - HotkeyScreenStep); break;
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Hotkey {Id} failed", id);
        }
    }

    /// <summary>The brightness to remember while the idle dim holds, so settings keep the user's choice.</summary>
    public double? HeldBrightness => _dimmer?.HeldBrightness;

    private void CheckForeground()
    {
        try
        {
            var name = _options.ForegroundApp?.Invoke() ?? WindowsForeground.Name();
            if (name == _lastForeground) return;
            _lastForeground = name;

            if (!Settings.AppProfilesOn || string.IsNullOrWhiteSpace(name)) { LeaveProfile(); return; }
            var profile = Settings.AppProfiles.FirstOrDefault(p => p.Matches(name));
            var active = Lights.State.ActivePresetId;
            if (profile is not null)
            {
                if (!_inProfile) _preProfilePreset = active;
                _inProfile = true;
                if (active is not null && active != profile.PresetId) Lights.ActivatePreset(profile.PresetId);
            }
            else LeaveProfile();
        }
        catch (Exception ex) { _log.LogWarning(ex, "App profile check failed"); }
    }

    private DateTime? _scheduleCheckedAt;

    /// <summary>Re-apply the schedule from scratch, e.g. after it was edited or switched on.</summary>
    public void CheckScheduleNow()
    {
        _scheduleCheckedAt = null;
        CheckSchedule();
    }

    /// <summary>
    /// Switch preset when a scheduled time comes round. The first check (startup, or the schedule just
    /// switched on) applies whichever entry is current. While an app profile holds a preset, the
    /// scheduled one becomes the preset to go back to.
    /// </summary>
    private void CheckSchedule()
    {
        try
        {
            var now = _options.Clock?.Invoke() ?? DateTime.Now;
            var entries = Settings.Schedule.ToArray();
            if (!Settings.ScheduleOn || entries.Length == 0) { _scheduleCheckedAt = null; return; }
            var entry = _scheduleCheckedAt is { } since ? PresetSchedule.Due(entries, since, now) : PresetSchedule.Current(entries, now);
            _scheduleCheckedAt = now;
            if (entry is null || Presets.Find(entry.PresetId) is null) return;
            if (_inProfile) _preProfilePreset = entry.PresetId;
            else if (Lights.State.ActivePresetId != entry.PresetId) Lights.ActivatePreset(entry.PresetId);
        }
        catch (Exception ex) { _log.LogWarning(ex, "Preset schedule check failed"); }
    }

    private void LeaveProfile()
    {
        if (!_inProfile) return;
        _inProfile = false;
        var active = Lights.State.ActivePresetId;
        if (_preProfilePreset is { } restore && active is not null && active != restore)
            Lights.ActivatePreset(restore);
        _preProfilePreset = null;
    }

    private async Task StartApiAsync()
    {
        try
        {
            Api = new LocalApiServer(Lights, Settings.ApiPort, Logs.CreateLogger<LocalApiServer>(), () => ShowRequested?.Invoke()) { Monitors = Monitors, Rescan = RescanDevicesAsync, Wallpaper = WallpaperState, SetWallpaper = SetWallpaper };
            await Api.StartAsync();
            _log.LogInformation("Local API on {Url}", Api.BaseUrl);
        }
        catch (Exception ex)
        {
            ApiError = ex.Message;
            Api = null;
            _log.LogError(ex, "Local API failed to start on port {Port}", Settings.ApiPort);
        }
    }

    /// <summary>Hears Counter-Strike 2 and Dota 2 while Game lighting is on; null otherwise.</summary>
    public GameStateListener? GameListener { get; private set; }

    /// <summary>Why the game listener couldn't start (usually another program on its port), or null.</summary>
    public string? GameListenerError { get; private set; }

    /// <summary>The token the games' config files carry, made once and kept.</summary>
    public string GameToken
    {
        get
        {
            if (string.IsNullOrEmpty(Settings.GameToken))
            {
                Settings.GameToken = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
                ScheduleSave();
            }
            return Settings.GameToken;
        }
    }

    /// <summary>Turn listening to games on or off (Settings > Game lighting).</summary>
    public async Task SetGameLightingAsync(bool on)
    {
        Settings.GameLightingOn = on;
        ScheduleSave();
        if (GameListener is { } old)
        {
            GameListener = null;
            await old.DisposeAsync();
        }
        GameListenerError = null;
        if (on) StartGameListener();
    }

    private void StartGameListener()
    {
        GameStateListener? listener = null;
        try
        {
            listener = new GameStateListener(GameToken, Settings.GamePort, Logs.CreateLogger<GameStateListener>());
            listener.Start();
            GameListener = listener;
            _log.LogInformation("Listening for games on port {Port}", Settings.GamePort);
        }
        catch (Exception ex)
        {
            GameListenerError = ex.Message;
            _log.LogWarning(ex, "Game listener failed to start on port {Port}", Settings.GamePort);
            // Let go of the listener that couldn't start, so trying again (or another program) gets a clean port.
            if (listener is not null) _ = listener.DisposeAsync().AsTask();
        }
    }

    public void SetExcluded(string deviceId, bool excluded)
    {
        var set = Settings.ExcludedDevices.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (excluded) set.Add(deviceId); else set.Remove(deviceId);
        Settings.ExcludedDevices = [.. set];
        Engine.ExcludedDevices = set;
        ScheduleSave();
    }

    /// <summary>Save a zone's LED count and rescan so the provider applies it.</summary>
    public async Task SetZoneSizeAsync(string deviceId, string zone, int ledCount)
    {
        // Replace the list rather than mutate it: discovery reads it from another thread.
        Settings.ZoneSizes =
        [
            .. Settings.ZoneSizes.Where(z => !(string.Equals(z.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase) && z.Zone == zone)),
            new ZoneSize(deviceId, zone, ledCount),
        ];
        ScheduleSave();
        await Devices.RefreshAsync();
    }

    public void SetFps(int fps)
    {
        Engine.Fps = fps;
        Settings.Fps = Engine.Fps;
        ScheduleSave();
    }

    /// <summary>The user added or removed a network light: save, and have the provider look again now.</summary>
    public void SetNetworkLights(IEnumerable<NetworkLight> lights)
    {
        Settings.NetworkLights = [.. lights]; // a new list: the provider reads it on another thread
        ScheduleSave();
        Devices.Providers.OfType<NetworkLightsProvider>().FirstOrDefault()?.LightsChanged();
    }

    public void ScheduleSave()
    {
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _saveDebounce, cts)?.Cancel();
        _ = Task.Delay(TimeSpan.FromSeconds(1), cts.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled) SaveNow();
        }, TaskScheduler.Default);
    }

    public void SaveNow()
    {
        // Saving runs off the UI thread, which may be changing a list in Settings (saved curves,
        // the schedule) at that moment; that reads as "collection was modified". Try again then.
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                SaveOnce();
                return;
            }
            catch (InvalidOperationException) when (attempt < 3)
            {
                Thread.Sleep(50);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Saving settings failed");
                SetSaveError(ex.Message);
                return;
            }
        }
    }

    private void SaveOnce()
    {
        var active = Engine.ActivePreset;
        if (active is not null && active.Id != DraftPresetId) Settings.ActivePresetId = active.Id;
        Settings.Brightness = HeldBrightness ?? Engine.Brightness;
        Settings.Enabled = Engine.Enabled;
        Settings.UserPresets = [.. Presets.UserPresets];
        Settings.Layout = [.. Layout.Placements];
        _store.Save(Settings);
        SetSaveError(null);
    }

    /// <summary>Why settings couldn't be saved, while they can't. Home shows it: changes would be lost on exit.</summary>
    public string? SaveError { get; private set; }

    /// <summary>Raised when <see cref="SaveError"/> or the log file's write error changes. Any thread.</summary>
    public event Action? HealthChanged;

    private string? _lastLogError;

    private void SetSaveError(string? error)
    {
        bool changed = error != SaveError || LogFile.WriteError != _lastLogError;
        SaveError = error;
        _lastLogError = LogFile.WriteError;
        if (changed) HealthChanged?.Invoke();
    }

    /// <summary>
    /// Dispose from a synchronous caller such as the UI thread at exit. Runs on the thread pool:
    /// awaiting on the UI thread while blocking it would deadlock. Gives up after a few seconds
    /// rather than hang the exit.
    /// </summary>
    public void Shutdown() => Task.Run(() => DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(5));

    public async ValueTask DisposeAsync()
    {
        _saveDebounce?.Cancel();
        _foregroundTimer?.Dispose();
        _syncTimer?.Dispose();
        _dimmer?.Dispose();
        _offWatcher?.Dispose();
        Monitors.Dispose();
        _hotkeys?.Dispose();
        _keys?.Dispose();
        SaveNow();
        Engine.Dispose();
        Sensors.Dispose(); // hands any fans MyRGB was driving back to the hardware
        Audio?.Dispose();
        Screen?.Dispose();
        await Batteries.DisposeAsync();
        _syncDebounce?.Cancel();
        (Cloud as IDisposable)?.Dispose();
        if (Api is not null) await Api.DisposeAsync();
        if (GameListener is not null) await GameListener.DisposeAsync();
        await Devices.DisposeAsync();
        Updates.Dispose();
        Wallpaper.Dispose();
        Logs.Dispose();
    }
}
