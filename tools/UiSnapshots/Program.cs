using Avalonia;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using MyRGB.App;
using MyRGB.App.Services;
using MyRGB.App.ViewModels;
using MyRGB.Core;
using MyRGB.Core.Audio;
using MyRGB.Core.Devices;
using MyRGB.Cloud;
using MyRGB.Core.Presets;
using MyRGB.Core.Sensors;
using MyRGB.Core.Vendors;

// Usage: UiSnapshots <output folder> [theme id] [quick]
// "quick" shoots only Home, Devices and Settings, for comparing themes side by side.
// Renders the first-run tour and each page of the main window, with fake devices, batteries and
// vendor apps, into <output>/*.png. Never touches real hardware or the real settings (temp data
// folder, no API, no OpenRGB, no registry).
string outDir = Path.GetFullPath(args.Length > 0 ? args[0] : "snapshots");
string themeId = args.Length > 1 ? args[1] : ThemeManager.DefaultId;
bool quick = args.Length > 2 && args[2] == "quick";
Directory.CreateDirectory(outDir);
foreach (var old in Directory.GetFiles(outDir, "*.png")) File.Delete(old);
string data = Path.Combine(Path.GetTempPath(), "MyRGB-snapshots");
if (Directory.Exists(data)) Directory.Delete(data, recursive: true);

// Settings backups: one per day, a week kept, and an unreadable settings.json falls back to the newest.
{
    string dir = Path.Combine(Path.GetTempPath(), "MyRGB-settings-check");
    if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    var store = new SettingsStore(dir);
    var day = new DateTime(2026, 11, 1, 9, 0, 0);
    for (int i = 0; i < 10; i++)
    {
        var s = store.Load();
        s.UserPresets = [new Preset { Id = $"user-{i}", Name = $"Day {i}", EffectId = "static" }];
        store.Save(s, day.AddDays(i));
        store.Save(s, day.AddDays(i).AddHours(3)); // a second save the same day keeps the first backup
    }
    var kept = Directory.GetFiles(store.BackupDirectory).Select(Path.GetFileName).Order().ToArray();
    File.WriteAllText(Path.Combine(dir, "settings.json"), "{ not json");
    var restored = store.Load();
    bool ok = kept.Length == SettingsStore.BackupDays && kept[^1] == "settings-2026-11-10.json"
        && restored.UserPresets.SingleOrDefault()?.Name == "Day 8" && File.Exists(Path.Combine(dir, "settings.json.broken"));
    Console.WriteLine($"settings backups: {string.Join(", ", kept)}; restored '{restored.UserPresets.SingleOrDefault()?.Name}': {(ok ? "ok" : "FAILED")}");
    Console.WriteLine($"settings note: {store.LoadNote}");
    Directory.Delete(dir, recursive: true);
}

AppBuilder.Configure<App>()
    .UseSkia()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
    .WithInterFont()
    .SetupWithoutStarting();
ThemeManager.Apply(Application.Current!, themeId);

InstalledProgram[] installed =
[
    new("Corsair iCUE5 Software", "Corsair", "5.52.93", "MsiExec.exe /I{A9B0B2D7-8C59-4413-A2FB-99EDBE65A608}"),
    new("Corsair Device Control Service", "Corsair", "1.9.18", "MsiExec.exe /X{38D4DBC1-C1E3-4664-8363-43BE072DD228}"),
    new("Corsair iCUE 5 VHID Drivers v3.0.88.9", "Corsair Memory", "3.0.88.9", "MsiExec.exe /X{FA0C115C-2532-4C79-8A2E-41A23E471B89}"),
    new("Logitech G HUB", "Logitech", "2026.4.919028", "\"C:\\Program Files\\LGHUB\\lghub_updater.exe\" --uninstall"),
    new("Elgato Stream Deck", "Corsair Memory, Inc.", "7.6.0", "MsiExec.exe /I{187BBE1D-5634-411D-A397-EEC5E7A87487}"),
];

bool fakeLocked = false;
var fakeMonitors = new FakeMonitors();
MyRGB.Providers.OpenRgb.TaskLaunch? fakeTask = null;
var fakeNow = new DateTime(2026, 11, 22, 21, 0, 0);
// The user's own effects folder, with the examples in it, so the Studio shows them.
string effectsDir = Path.Combine(data, "effects");
new MyRGB.Scripting.EffectFolder(new MyRGB.Core.Effects.EffectRegistry(), effectsDir).Create();
var host = new AppHost(new AppHostOptions
{
    DataDirectory = data,
    EffectsDirectory = effectsDir,
    EnableApi = false,
    EnableGlobalHotkey = true, // registers nothing until the switch is on
    OpenRgbTask = () => fakeTask,
    Providers = (_, _) => [new FakeProvider()],
    BatteryProviders = () => [new FakeBatteries()],
    DetectVendorApps = () => VendorAppCatalog.Detect(installed, ["iCUE"]),
    Cloud = () => new FakeCloud(),
    Updates = () => null,
    DynamicLightingOn = () => true,
    ListenToAudio = false,
    Sensors = () => new FakeSensors(),
    SessionLocked = () => fakeLocked,
    Clock = () => fakeNow,
    WatchPower = false,
    MonitorControl = () => fakeMonitors,
});
// Stay on this thread: it's Avalonia's UI thread, and awaiting would resume elsewhere.
host.StartAsync().GetAwaiter().GetResult();
host.Batteries.RefreshAsync().GetAwaiter().GetResult();
Thread.Sleep(500);

var vm = new MainViewModel(host);
var window = new MainWindow { DataContext = vm, Width = 1280, Height = 860 };
window.Show();

void Shoot(string name)
{
    for (int f = 0; f < 25; f++)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Thread.Sleep(40);
    }
    var frame = window.CaptureRenderedFrame();
    using (var file = File.Create(Path.Combine(outDir, $"{name}.png"))) frame?.Save(file, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    Console.WriteLine($"{name}: {(frame is null ? "no frame" : "ok")}");
}

if (args.Length > 2 && args[2] == "firstrun")
{
    // A new user's first minute: still looking, found nothing, OpenRGB missing, OpenRGB silent.
    vm.Welcome?.SkipCommand.Execute(null);
    void State(string name, bool none, ProviderStatus? status, bool missing)
    {
        FakeProvider.NoDevices = none; FakeProvider.StatusOverride = status; FakeProvider.Missing = missing;
        host.Devices.RefreshAsync().GetAwaiter().GetResult();
        Dispatcher.UIThread.RunJobs();
        Console.WriteLine($"{name}: {vm.Search} | {vm.HomeSummary} | {vm.ProviderStatus} | alerts: {string.Join(" / ", vm.Alerts.Select(a => a.Text[..Math.Min(40, a.Text.Length)]))}");
        vm.SelectedTab = MainViewModel.HomeTab; Shoot($"firstrun-{name}-home");
        vm.SelectedTab = MainViewModel.DevicesTab; Shoot($"firstrun-{name}-devices");
    }
    State("looking", true, ProviderStatus.Connecting, false);
    State("nothing", true, null, false);
    State("missing", true, ProviderStatus.Error, true);
    State("silent", true, ProviderStatus.Error, false);
    State("some-but-missing", false, ProviderStatus.Error, true);
    State("found", false, null, false);
    window.AllowClose = true; window.Close(); host.Shutdown();
    return;
}

if (args.Length > 2 && args[2] == "switch")
{
    // Change looks while the window is up, the way Match Windows does at sunrise and sunset.
    vm.Welcome?.SkipCommand.Execute(null);
    vm.SelectedTab = MainViewModel.DevicesTab; Shoot($"switch-0-{themeId}");
    int n = 1;
    foreach (var next in new[] { "dark", "notebook", "light", "classic", "phosphor", "blueprint", "original", "notebook", "classic", "dark" })
    {
        try { ThemeManager.Apply(Application.Current!, next); Shoot($"switch-{n++}-{next}"); }
        catch (Exception ex)
        {
            Console.WriteLine($"switch to {next} FAILED: {ex.GetType().Name}: {ex.Message}");
            Console.WriteLine(string.Join("\n", ex.StackTrace!.Split('\n').Take(8)));
            foreach (var ts in window.GetVisualDescendants().OfType<MyRGB.App.Controls.Switch>())
                Console.WriteLine($"  toggle on={ts.OnContent} theme={ts.Theme?.GetHashCode()} kids={string.Join(",", ts.GetVisualDescendants().OfType<Avalonia.StyledElement>().Select(c => c.Name).Where(x => x is not null).Take(12))} template={ts.Template?.GetHashCode()} visible={ts.IsEffectivelyVisible}");
        }
    }
    window.AllowClose = true; window.Close(); host.Shutdown();
    return;
}

if (quick)
{
    vm.Welcome?.SkipCommand.Execute(null);
    foreach (var release in MyRGB.Core.WhatsNew.Since(new Version(0, 6, 2), MainViewModel.CurrentVersion, false))
        foreach (var line in release.Lines) vm.WhatsNewLines.Add(line);
    vm.SelectedTab = MainViewModel.HomeTab; Shoot($"{themeId}-whatsnew");
    vm.DismissWhatsNewCommand.Execute(null);
    for (int i = 0; i < 180; i++) host.Sensors.Poll();
    vm.SelectedTab = MainViewModel.HomeTab; Shoot($"{themeId}-home");
    vm.SelectedTab = MainViewModel.DevicesTab; Shoot($"{themeId}-devices");
    vm.SelectedTab = MainViewModel.SettingsTab; Shoot($"{themeId}-settings");
    vm.SelectedTab = MainViewModel.MonitoringTab; vm.ShowCooling = true; Shoot($"{themeId}-cooling"); vm.ShowCooling = false;
    // The themed switches redraw ToggleSwitch from scratch; make sure a click still flips one.
    var grid = window.GetVisualDescendants().OfType<MyRGB.App.Controls.Switch>().First(t => Equals(t.OnContent, "Grid"));
    var at = grid.TranslatePoint(new Point(8, grid.Bounds.Height / 2), window)!.Value;
    bool before = vm.Cooling.GridView;
    window.MouseDown(at, Avalonia.Input.MouseButton.Left); window.MouseUp(at, Avalonia.Input.MouseButton.Left);
    Dispatcher.UIThread.RunJobs();
    Console.WriteLine($"switch click: {before} -> {vm.Cooling.GridView}");
    Shoot($"{themeId}-cooling-clicked");
    // A settings file MyRGB can't write must show on Home, not fail silently.
    var settingsFile = Path.Combine(data, "settings.json");
    host.SaveNow();
    File.SetAttributes(settingsFile, FileAttributes.ReadOnly);
    host.SaveNow();
    Dispatcher.UIThread.RunJobs();
    Console.WriteLine($"save error: {host.SaveError ?? "none"} | alert shown: {vm.Alerts.Any(a => a.Text.Contains("can't save"))}");
    vm.SelectedTab = MainViewModel.HomeTab; Shoot($"{themeId}-save-error");
    File.SetAttributes(settingsFile, FileAttributes.Normal);
    host.SaveNow();
    Dispatcher.UIThread.RunJobs();
    Console.WriteLine($"after fixing: {host.SaveError ?? "none"}");
    // Lights out: night hours and the lock screen hold the lights off; turning them on wins until next time.
    void Step(string what)
    {
        host.CheckLightsOff();
        Dispatcher.UIThread.RunJobs();
        var st = host.Lights.State;
        Console.WriteLine($"{what}: lit={st.Enabled} held={st.HeldBy ?? "-"} alert={vm.Alerts.Any(a => a.Text.StartsWith("Your lights are off for now"))}");
    }
    vm.NightFrom = "23:00"; vm.NightTo = "07:00"; vm.NightOn = true; Step("21:00 night on");
    fakeNow = fakeNow.AddHours(2.5); Step("23:30");
    vm.SelectedTab = MainViewModel.HomeTab; Shoot($"{themeId}-night");
    vm.Alerts.First(a => a.Text.StartsWith("Your lights are off for now")).Action!.Execute(null); Step("turn on anyway");
    fakeNow = fakeNow.AddHours(1); Step("00:30 still on");
    fakeNow = fakeNow.AddHours(7); Step("07:30 morning");
    fakeNow = fakeNow.AddHours(15.5); Step("23:00 next night");
    fakeNow = fakeNow.AddHours(8); Step("07:00 next morning");
    vm.OffWhenLocked = true; fakeLocked = true; Step("locked");
    fakeLocked = false; Step("unlocked");
    vm.SelectedTab = MainViewModel.SettingsTab;
    Avalonia.Controls.ControlExtensions.BringIntoView(window.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().First(t => t.Text == "Lights out").Parent!.Parent as Avalonia.Controls.Control ?? throw new InvalidOperationException());
    Shoot($"{themeId}-lights-out");
    vm.NightOn = false; vm.OffWhenLocked = false;
    // Schedule: picks up where the day is, switches when a time comes round, leaves manual picks alone in between.
    void Wait() { Thread.Sleep(2600); Dispatcher.UIThread.RunJobs(); }
    fakeNow = new DateTime(2026, 11, 23, 17, 0, 0);
    vm.ScheduleOn = true;
    vm.AddScheduleEntryCommand.Execute(null); vm.AddScheduleEntryCommand.Execute(null);
    vm.ScheduleRows[0].At = "08:00"; vm.ScheduleRows[0].PresetId = "ocean";
    vm.ScheduleRows[1].At = "18:00"; vm.ScheduleRows[1].PresetId = "aurora";
    Dispatcher.UIThread.RunJobs();
    Console.WriteLine($"schedule 17:00: {host.Lights.State.ActivePresetId}");
    host.Lights.ActivatePreset("fire"); fakeNow = fakeNow.AddMinutes(59); Wait();
    Console.WriteLine($"picked fire, 17:59: {host.Lights.State.ActivePresetId}");
    fakeNow = fakeNow.AddMinutes(2); Wait();
    Console.WriteLine($"18:01: {host.Lights.State.ActivePresetId}");
    fakeNow = fakeNow.AddHours(14); Wait();
    Console.WriteLine($"08:01 next day: {host.Lights.State.ActivePresetId} | saved {string.Join(", ", host.Settings.Schedule.Select(e => $"{e.At} {e.PresetId}"))}");
    vm.SelectedTab = MainViewModel.SettingsTab; Dispatcher.UIThread.RunJobs();
    Avalonia.Controls.ControlExtensions.BringIntoView(window.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().First(t => t.Text == "Schedule").Parent!.Parent as Avalonia.Controls.Control ?? throw new InvalidOperationException());
    Shoot($"{themeId}-schedule");
    vm.ScheduleOn = false;
    // Monitors: the real monitors are listed read-only (nothing is set); the rules move the fake ones; the slider sets them.
    var real = new NativeMonitors().ListAsync(CancellationToken.None).GetAwaiter().GetResult();
    Console.WriteLine($"real monitors (read only): {string.Join(", ", real.Select(m => $"{m.Name}={m.Brightness}"))}");
    void Mon(string what)
    {
        Thread.Sleep(300); host.Monitors.Update(); Thread.Sleep(300); Dispatcher.UIThread.RunJobs();
        Console.WriteLine($"{what}: screens={fakeMonitors.Level} sets={fakeMonitors.Sets} slider={vm.MonitorLevel} status={vm.MonitorStatus}");
    }
    fakeNow = new DateTime(2026, 11, 24, 12, 0, 0);
    host.Lights.SetEnabled(true); host.Lights.ActivatePreset("fire");
    Mon("before");
    vm.MonitorsOn = true; Mon("switched on");
    vm.MonitorLevel = 80; Mon("slider 80");
    vm.MonitorsFollowLights = true; host.Lights.SetEnabled(false); Mon("lights off");
    host.Lights.SetEnabled(true); Mon("lights on");
    vm.MonitorPresetLevelsOn = true; vm.AddMonitorPresetLevelCommand.Execute(null);
    vm.MonitorPresetRows[0].PresetId = "ocean"; vm.MonitorPresetRows[0].Level = 25;
    host.Lights.ActivatePreset("ocean"); Mon("ocean preset 25");
    host.Lights.ActivatePreset("fire"); Mon("back to fire");
    vm.MonitorsNightOn = true; vm.MonitorsNightLevel = 10; fakeNow = new DateTime(2026, 11, 24, 23, 30, 0); Mon("23:30 night");
    fakeNow = new DateTime(2026, 11, 25, 7, 30, 0); Mon("07:30 morning");
    vm.MonitorRangeRows[0].Brightest = 80; vm.MonitorRangeRows[1].Darkest = 10; Mon("dell to 80, asus from 10");
    vm.MonitorLevel = 50; Mon("slider 50, matched");
    vm.SelectedTab = MainViewModel.SettingsTab; Dispatcher.UIThread.RunJobs();
    Avalonia.Controls.ControlExtensions.BringIntoView(window.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().First(t => t.Text == "Monitors").Parent!.Parent as Avalonia.Controls.Control ?? throw new InvalidOperationException());
    Shoot($"{themeId}-monitors");
    Console.WriteLine($"saved monitors: on={host.Settings.MonitorsOn} level={host.Settings.MonitorLevel} follow={host.Settings.MonitorsFollowLights}/{host.Settings.MonitorsOffLevel} night={host.Settings.MonitorsNightOn}/{host.Settings.MonitorsNightLevel} presets={string.Join(",", host.Settings.MonitorPresetLevels.Select(p => $"{p.PresetId}={p.Level}"))} ranges={string.Join(",", host.Settings.MonitorRanges.Select(r => $"{r.Name}={r.Darkest}-{r.Brightest}"))}");
    // Hotkeys: hold Ctrl+Alt+B here first, the way another app would, then switch MyRGB's on.
    bool heldB = OtherApp.RegisterHotKey(IntPtr.Zero, 0xB0B, 0x0001 | 0x0002 | 0x4000, 0x42);
    vm.GlobalHotkeyOn = true; Thread.Sleep(500); Dispatcher.UIThread.RunJobs();
    Console.WriteLine($"hotkeys (other app holds Ctrl+Alt+B: {heldB}): {string.Join(", ", vm.Hotkeys.Select(h => h.Keys + (h.Taken ? " TAKEN" : "")))}");
    Console.WriteLine($"hotkeys note: {vm.HotkeysNote}");
    Avalonia.Controls.ControlExtensions.BringIntoView(window.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().First(t => t.Text == "Global hotkeys").Parent!.Parent as Avalonia.Controls.Control ?? throw new InvalidOperationException());
    Shoot($"{themeId}-hotkeys");
    vm.GlobalHotkeyOn = false; Thread.Sleep(300); Dispatcher.UIThread.RunJobs();
    OtherApp.UnregisterHotKey(IntPtr.Zero, 0xB0B);
    Console.WriteLine($"hotkeys off: {string.Join(", ", vm.Hotkeys.Where(h => h.Taken).Select(h => h.Keys))} taken");
    // The elevated OpenRGB task pointing at a user-writable exe: Home offers the fix.
    Console.WriteLine($"real OpenRGB task: {MyRGB.Providers.OpenRgb.ElevatedTask.Read()?.ToString() ?? "(none)"}");
    fakeTask = new(@"C:\Users\you\AppData\Local\Programs\OpenRGB\OpenRGB.exe", ViaVbScript: false);
    vm.SelectedTab = MainViewModel.HomeTab;
    var refreshAlerts = typeof(MainViewModel).GetMethod("RefreshAlerts", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
    refreshAlerts.Invoke(vm, null);
    Dispatcher.UIThread.RunJobs();
    Console.WriteLine($"home alerts: {string.Join(" / ", vm.Alerts.Select(a => a.ActionLabel ?? "-"))}");
    Shoot($"{themeId}-unsafe-task");
    // A safe task that still goes through the VBScript launcher: a quieter "Update it".
    fakeTask = new(@"C:\Program Files\MyRGB\OpenRGB\OpenRGB.exe", ViaVbScript: true);
    refreshAlerts.Invoke(vm, null);
    Dispatcher.UIThread.RunJobs();
    Console.WriteLine($"home alerts (vbs task): {string.Join(" / ", vm.Alerts.Select(a => a.ActionLabel ?? "-"))}");
    Shoot($"{themeId}-vbs-task");
    fakeTask = null;
    Console.WriteLine($"real session locked: {typeof(AppHost).Assembly.GetType("MyRGB.App.Services.LightsOffWatcher")!.GetMethod("SessionLocked")!.Invoke(null, null)}");
    Console.WriteLine($"saved: night={host.Settings.NightOn} {host.Settings.NightFrom}-{host.Settings.NightTo} locked={host.Settings.OffWhenLocked} enabled={host.Engine.Enabled}");
    window.AllowClose = true; window.Close(); host.Shutdown();
    return;
}

Shoot("00-tour");                                    // first launch shows the tour
vm.Welcome!.NextCommand.Execute(null);
vm.Welcome!.NextCommand.Execute(null);
Shoot("01-tour-step2");
vm.Welcome!.SkipCommand.Execute(null);

for (int i = 0; i < 180; i++) host.Sensors.Poll(); // a few minutes of history for the charts
vm.SelectedTab = MainViewModel.HomeTab; Shoot("02-home");
window.Height = 1900; Shoot("02c-home-full"); window.Height = 860;
vm.SupportNudge.IsOpen = true; Shoot("02b-support-note"); vm.SupportNudge.IsOpen = false;
vm.Update.Available = new UpdateInfo(new Version(0, 3, 0),
    new Uri("https://github.com/kylechrisking/MyRGB/releases/download/v0.3.0-beta/MyRGB-Setup-0.3.0.exe"), 74681712,
    "e4849f02d118e04e9fd9f4c2d159e4ed26f38c98d4f34510fafbdb62fd5a4870",
    new Uri("https://github.com/kylechrisking/MyRGB/releases/tag/v0.3.0-beta"));
Shoot("02d-update");
vm.Update.Available = null;
vm.SelectedTab = MainViewModel.PresetsTab; Shoot("03-presets");
vm.SelectedTab = MainViewModel.CommunityTab; Thread.Sleep(300); Shoot("03b-community");
{
    var c = vm.Community.Items;
    Console.WriteLine($"community: {string.Join(", ", c.Select(i => $"{i.Name}={i.ScoreText}{(i.VotedUp ? "^" : i.VotedDown ? "v" : "")} [{i.NominateText}]"))}");
    c[2].DownVoteCommand.Execute(null); c[3].UpVoteCommand.Execute(null); c[3].ToggleNominateCommand.Execute(null); Thread.Sleep(200); Dispatcher.UIThread.RunJobs();
    Console.WriteLine($"after voting: {string.Join(", ", c.Select(i => $"{i.Name}={i.ScoreText}{(i.VotedUp ? "^" : i.VotedDown ? "v" : "")} [{i.NominateText}]"))}");
    Shoot("03c-community-voted");
}
vm.EditPreset("ocean"); Shoot("04-studio");
vm.Studio.SelectedTarget = vm.Studio.Targets[1]; Shoot("04b-studio-device");
vm.Studio.SelectedTarget = vm.Studio.Targets[0];
// A made-up spectrum (strong bass tapering to the treble) so the Visualizer has something to draw.
var song = Enumerable.Range(0, AudioFrame.BandCount).Select(b => (float)Math.Clamp(0.95 - b * 0.022 + 0.12 * Math.Sin(b * 1.3), 0, 1)).ToArray();
AudioFeed.Publish(new AudioFrame(0.8f, song, 3, song));
vm.EditPreset("visualizer"); Shoot("04c-visualizer");
AudioFeed.Publish(AudioFrame.Silent);
// Effects from the user's own folder: one that works, then a file with a mistake and one that breaks while running.
vm.EditPreset("ocean");
vm.Studio.SelectedEffect = vm.Studio.Effects.First(e => e.Definition.Id == "script:northern-lights"); Shoot("04d-your-effect");
File.WriteAllText(Path.Combine(effectsDir, "Half Done.js"), "effect({ name: \"Half Done\",\n  light(p) { return 0 }\n  settings: {} });");
File.WriteAllText(Path.Combine(effectsDir, "Oops.js"), "effect({ name: \"Oops\", light(p, time) {\n  return colour(p.x); } });");
vm.Studio.ReloadEffectsCommand.Execute(null); Dispatcher.UIThread.RunJobs();
vm.Studio.SelectedEffect = vm.Studio.Effects.First(e => e.Definition.Id == "script:oops"); Thread.Sleep(300); Dispatcher.UIThread.RunJobs();
Console.WriteLine($"your effects: {vm.Studio.EffectFolderStatus} | {vm.Studio.EffectProblem}");
Shoot("04e-effect-problem");
vm.SelectedTab = MainViewModel.StudioTab; vm.ArrangingLayout = true; Shoot("05-layout"); vm.ArrangingLayout = false;
vm.SelectedTab = MainViewModel.WallpapersTab; Shoot("05b-wallpapers"); vm.Wallpapers.NowPlaying.On = true;
{
    // The bottom of the Wallpapers page: lock screen and screensaver.
    var scroller = window.GetVisualDescendants().OfType<Avalonia.Controls.ScrollViewer>().Where(v => v.IsEffectivelyVisible).MaxBy(v => v.Extent.Height);
    scroller?.ScrollToEnd();
    Shoot("05k-wallpapers-away"); vm.Wallpapers.NowPlaying.On = false;
    scroller?.ScrollToHome();
}
{
    // The now playing widget: with a cover, with the mouse over it, and with neither cover nor length.
    using var art = new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize(300, 300));
    using (var draw = art.CreateDrawingContext())
    {
        draw.FillRectangle(new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#1D2B45")), new Rect(0, 0, 300, 300));
        draw.DrawEllipse(new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#F2A541")), null, new Point(110, 120), 50, 50);
        draw.DrawEllipse(new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#E4572E")), null, new Point(205, 190), 34, 34);
    }
    using var png = new MemoryStream();
    art.Save(png);
    var playing = new MyRGB.Core.Media.NowPlaying("Player", "Paper Lanterns", "The Night Buses")
        { Playing = true, Position = TimeSpan.FromSeconds(66), PositionAt = DateTime.UtcNow, Length = TimeSpan.FromSeconds(217), CanPlayPause = true, CanNext = true, CanPrevious = true };
    var cards = new[] { new MyRGB.App.Services.Widgets.NowPlayingCard(), new(), new() };
    cards[0].Show(playing, png.ToArray());
    cards[1].Show(playing, png.ToArray()); cards[1].Hovering = true;
    cards[2].Show(new("Browser", "A very long video title that doesn't fit on the strip", "") { CanPlayPause = true }, null);
    var row = new Avalonia.Controls.StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 24, Margin = new Thickness(24) };
    row.Children.AddRange(cards);
    var desk = new Avalonia.Controls.Window { Content = row, SizeToContent = Avalonia.Controls.SizeToContent.WidthAndHeight, Background = Avalonia.Media.Brushes.SteelBlue };
    desk.Show(); Dispatcher.UIThread.RunJobs();
    desk.CaptureRenderedFrame()?.Save(Path.Combine(outDir, "05n-now-playing.png"));
    desk.Close();

    // Where it goes: its usual corner, where it was dragged, back inside when dropped half off, and home when that screen is gone.
    MyRGB.App.Services.Widgets.WidgetPlace.Area[] areas =
        [new(new(0, 0, 1920, 1080), new(0, 0, 1920, 1032), 1, true), new(new(1920, 0, 3840, 2160), new(1920, 0, 3840, 2088), 1.5, false)];
    PixelPoint? At(int? x, int y = 0) => MyRGB.App.Services.Widgets.WidgetPlace.Find(areas, x is { } left ? new(left, y) : null, new Size(248, 320));
    bool placed = At(null) == new PixelPoint(1608, 64) && At(300, 200) == new PixelPoint(300, 200) && At(-100, 900) == new PixelPoint(0, 712)
        && At(5500, 100) == new PixelPoint(5388, 100) && At(9000, 100) == new PixelPoint(1608, 64);
    Console.WriteLine($"widget places: {(placed ? "ok" : "FAILED")} {At(null)} {At(-100, 900)} {At(5500, 100)} {At(9000, 100)}");
}
vm.Wallpapers.SetSourceCommand.Execute("Free"); Dispatcher.UIThread.RunJobs(); Shoot("05i-wallpapers-free"); vm.Wallpapers.SetSourceCommand.Execute("Lights");
vm.Wallpapers.On = true; vm.Wallpapers.SetSourceCommand.Execute("Preset"); Thread.Sleep(200); Dispatcher.UIThread.RunJobs(); Shoot("05c-wallpapers-preset");
Console.WriteLine($"wallpaper: {vm.Wallpapers.Status} | frame {host.Wallpaper.Latest?.Width}x{host.Wallpaper.Latest?.Height} | scenes {vm.Wallpapers.Scenes.Count}");
if (Environment.GetEnvironmentVariable("MYRGB_TEST_VIDEO") is { Length: > 0 } testVideo)
{
    vm.Wallpapers.Video = testVideo; vm.Wallpapers.SetSourceCommand.Execute("Video");
    Thread.Sleep(1500); Dispatcher.UIThread.RunJobs(); Shoot("05d-wallpapers-video");
    var feed = MyRGB.Core.Wallpaper.WallpaperFeed.Peek();
    Console.WriteLine($"video: {host.Wallpaper.VideoSize} frames {host.Wallpaper.VideoFrameNumber} feed {feed?.Width}x{feed?.Height} problem {host.Wallpaper.Problem ?? "none"} | {vm.Wallpapers.Status}");
    Console.WriteLine($"decoding: gpu={host.Wallpaper.VideoOnGpu} | {vm.Wallpapers.DecodingNote}");
    vm.Wallpapers.VideoUseGpu = false; Thread.Sleep(1200); Dispatcher.UIThread.RunJobs();
    Console.WriteLine($"decoding with the switch off: gpu={host.Wallpaper.VideoOnGpu} frames {host.Wallpaper.VideoFrameNumber} | {vm.Wallpapers.DecodingNote}");
    vm.Wallpapers.VideoUseGpu = true;
    vm.SelectedTab = MainViewModel.SettingsTab; Dispatcher.UIThread.RunJobs();
    Avalonia.Controls.ControlExtensions.BringIntoView(window.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().First(t => t.Text == "Video wallpapers").Parent!.Parent as Avalonia.Controls.Control ?? throw new InvalidOperationException());
    Thread.Sleep(200); Dispatcher.UIThread.RunJobs(); Shoot("09c-settings-video");
    vm.SelectedTab = MainViewModel.WallpapersTab;
    vm.Wallpapers.Video = Path.Combine(Path.GetTempPath(), "missing.mp4"); Thread.Sleep(500); Dispatcher.UIThread.RunJobs();
    Console.WriteLine($"missing video: {host.Wallpaper.Problem}");
    vm.Wallpapers.Video = null;
}
// Web page and playlist. Headless: no page is really drawn here, only the page's controls and what the renderer picks.
vm.SelectedTab = MainViewModel.WallpapersTab;
vm.Wallpapers.WebAddress = "not an address"; vm.Wallpapers.ShowAddressCommand.Execute(null); Dispatcher.UIThread.RunJobs();
Console.WriteLine($"bad address: {vm.Wallpapers.WebAddressProblem}");
vm.Wallpapers.WebAddress = "example.com/clock"; vm.Wallpapers.ShowAddressCommand.Execute(null);
Thread.Sleep(700); Dispatcher.UIThread.RunJobs(); Shoot("05e-wallpapers-web");
Console.WriteLine($"web: {host.Wallpaper.Shown} | {vm.Wallpapers.Status}");
vm.Wallpapers.SetSourceCommand.Execute("Playlist"); Thread.Sleep(700); Dispatcher.UIThread.RunJobs();
Console.WriteLine($"empty playlist: {host.Wallpaper.Problem} | {vm.Wallpapers.Status}");
foreach (var address in new[] { "example.com/clock", "example.org/rain" }) { vm.Wallpapers.PlaylistAddress = address; vm.Wallpapers.AddAddressToPlaylistCommand.Execute(null); }
Thread.Sleep(700); Dispatcher.UIThread.RunJobs(); Shoot("05f-wallpapers-playlist");
Console.WriteLine($"playlist: {host.Wallpaper.Shown} | {vm.Wallpapers.Status}");
vm.Wallpapers.NextInPlaylistCommand.Execute(null); Thread.Sleep(700); Dispatcher.UIThread.RunJobs();
Console.WriteLine($"after next: {host.Wallpaper.Shown} | {vm.Wallpapers.Status}");
foreach (var item in vm.Wallpapers.Playlist.ToList()) item.RemoveCommand.Execute(null);
// Two screens: the shared wallpaper is a preset, and the right screen gets a playlist of its own.
vm.Wallpapers.Scenes.First(sc => sc.Id == "lava-lamp").ChooseCommand.Execute(null);
vm.Wallpapers.UseScreens([new(@"\\.\DISPLAY1", "Screen 1 (DELL S3222DGM)", new PixelRect(0, 0, 2560, 1440), true), new(@"\\.\DISPLAY2", "Screen 2 (ASUS VG24VQ1B)", new PixelRect(2560, 0, 1920, 1080), false)]);
Thread.Sleep(300); Dispatcher.UIThread.RunJobs(); Shoot("05j-wallpapers-screens");
vm.Wallpapers.Screens[2].ChooseCommand.Execute(null); Dispatcher.UIThread.RunJobs(); Shoot("05k-wallpapers-screen-follows");
vm.Wallpapers.GiveScreenItsOwnCommand.Execute(null);
vm.Wallpapers.SetSourceCommand.Execute("Playlist");
foreach (var address in new[] { "example.com/clock", "example.org/rain" }) { vm.Wallpapers.PlaylistAddress = address; vm.Wallpapers.AddAddressToPlaylistCommand.Execute(null); }
Thread.Sleep(800); Dispatcher.UIThread.RunJobs(); Shoot("05l-wallpapers-screen-own");
Console.WriteLine($"per screen: {vm.Wallpapers.Status} | groups {host.Wallpaper.Groups.Count} | screen 2 shows {host.Wallpaper.ShownFor(@"\\.\DISPLAY2")} | shared shows {host.Wallpaper.Shown} | shared playlist {host.Settings.WallpaperPlaylist.Count} items | feed {MyRGB.Core.Wallpaper.WallpaperFeed.Peek()?.Width}x{MyRGB.Core.Wallpaper.WallpaperFeed.Peek()?.Height}");
vm.Wallpapers.Screens[0].ChooseCommand.Execute(null); Dispatcher.UIThread.RunJobs(); Shoot("05m-wallpapers-every-screen");
Console.WriteLine($"every screen: source {vm.Wallpapers.Source} | {vm.Wallpapers.ScreenNote}");
vm.Wallpapers.Screens[2].ChooseCommand.Execute(null);
Console.WriteLine($"back on screen 2: source {vm.Wallpapers.Source}, {vm.Wallpapers.Playlist.Count} in its playlist");
vm.Wallpapers.UseSameAsOthersCommand.Execute(null); Thread.Sleep(300); Dispatcher.UIThread.RunJobs();
Console.WriteLine($"same again: groups {host.Wallpaper.Groups.Count} | {vm.Wallpapers.Status}");
vm.Wallpapers.UseScreens([]);
vm.Wallpapers.On = false; vm.Wallpapers.SetSourceCommand.Execute("Lights");
vm.SelectedTab = MainViewModel.DevicesTab; Shoot("06-devices");
vm.DevicesGrid = true; Shoot("06a-devices-grid"); vm.DevicesGrid = false;
{
    // A picture for the keyboard's screen: wider than the screen, so the crop shows.
    var card = new Avalonia.Media.Imaging.RenderTargetBitmap(new Avalonia.PixelSize(400, 200), new Avalonia.Vector(96, 96));
    using (var ctx = card.CreateDrawingContext())
    {
        ctx.FillRectangle(Avalonia.Media.Brushes.Crimson, new Avalonia.Rect(0, 0, 133, 200));
        ctx.FillRectangle(Avalonia.Media.Brushes.SeaGreen, new Avalonia.Rect(133, 0, 134, 200));
        ctx.FillRectangle(Avalonia.Media.Brushes.RoyalBlue, new Avalonia.Rect(267, 0, 133, 200));
        ctx.FillRectangle(Avalonia.Media.Brushes.White, new Avalonia.Rect(180, 80, 40, 40));
    }
    var cardPath = Path.Combine(data, "screen-card.png");
    card.Save(cardPath, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    var screen = vm.Devices.First(d => d.HasScreen).Screen!;
    var upload = screen.UseImageAsync(cardPath);
    while (!upload.IsCompleted) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(10); }
    upload.GetAwaiter().GetResult();
    Console.WriteLine($"screen: {screen.Status} has={screen.HasImage} bytes={FakeScreenKeyboard.Last?.Length}");
    screen.ScreenFirst = true;
    Shoot("06g-devices-screen");
}
host.SetFan(new FanSetting { FanId = "fake/gpu/fan1", Mode = FanMode.Curve, SensorKey = SensorKeys.GpuTemp });
vm.SelectedTab = MainViewModel.MonitoringTab; Shoot("06b-monitoring");
vm.ShowCooling = true;
// Show the curve editor on fan 1 and the zero-percent floor on fan 2.
vm.Cooling.Fans[0].Mode = FanRowViewModel.CurveMode;
vm.Cooling.Fans[0].SilentCommand.Execute(null);
vm.Cooling.Fans[1].Mode = FanRowViewModel.FixedMode;
vm.Cooling.Fans[1].FixedPercent = 0;
window.Height = 1500; Shoot("06c-cooling"); window.Height = 860;
vm.Cooling.GridView = true; Shoot("06d-cooling-grid"); vm.Cooling.GridView = false;
vm.Cooling.Fans[0].Mode = FanRowViewModel.AutoMode;
vm.Cooling.Fans[1].Mode = FanRowViewModel.AutoMode;
Shoot("06e-cooling-auto");
vm.Cooling.Fans[0].Mode = FanRowViewModel.CurveMode;
vm.Cooling.Builder.Open();
Shoot("06f-curve-builder");
vm.Cooling.Builder.CancelCommand.Execute(null);
vm.ShowCooling = false;
vm.SelectedTab = MainViewModel.SettingsTab; Shoot("07-vendors");
vm.Vendors.Apps[0].AskUninstallCommand.Execute(null); Shoot("08-vendors-confirm");
vm.SelectedTab = MainViewModel.SettingsTab; Shoot("09-settings");
window.Height = 2400; Shoot("09b-settings-full"); window.Height = 860;

window.AllowClose = true;
window.Close();
host.Shutdown();

/// <summary>Stand-ins shaped like a typical desk: keyboard, mouse, headset, RAM, fan hub, board.</summary>
sealed class FakeProvider : IDeviceProvider, IProgramBackedProvider
{
    // "firstrun" snapshots: what a new user sees before anything is found, or when OpenRGB is missing or silent.
    public static bool NoDevices;
    public static ProviderStatus? StatusOverride;
    public static bool Missing;

    public string Id => "fake";
    public string DisplayName => "Demo devices";
    public int Priority => 0;
    public ProviderStatus Status => StatusOverride ?? ProviderStatus.Connected;
    public string? StatusMessage => Status switch
    {
        ProviderStatus.Connecting => "starting up and checking your hardware",
        ProviderStatus.Error => Missing ? "not installed" : "not answering, trying again",
        _ => NoDevices ? "found nothing" : "found 11 devices",
    };
    public bool ProgramMissing => Missing;
    public event EventHandler? DevicesChanged { add { } remove { } }

    public Task<IReadOnlyList<IRgbDevice>> DiscoverAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<IRgbDevice>>(NoDevices ? [] :
    [
        new FakeScreenKeyboard(Grid(20, 6)),
        new FakeDevice("Razer Basilisk V3 Pro (Wireless)", "Razer", DeviceType.Mouse,
            [new("Scroll", 0.5f, 0.15f), new("Logo", 0.5f, 0.7f), .. Enumerable.Range(0, 11).Select(i => new LedInfo($"Strip {i}", i < 6 ? 0f : 1f, 0.2f + (i % 6) * 0.15f))],
            [new("Scroll Wheel", 0, 1), new("Logo", 1, 1), new("LED Strip", 2, 11)], hardwareKey: "usb:1532:00ab"),
        new FakeDevice("G733 Gaming Headset", "Logitech", DeviceType.Headset, [new("Left", 0.2f, 0.5f), new("Right", 0.8f, 0.5f)], [new("Earcups", 0, 2)], hardwareKey: "usb:046d:0ab5"),
        new FakeDevice("Razer Base Station V2 Chroma", "Razer", DeviceType.HeadsetStand,
            Enumerable.Range(0, 8).Select(i => new LedInfo($"LED {i}", 0.5f + 0.45f * MathF.Cos(i * MathF.Tau / 8), 0.5f + 0.45f * MathF.Sin(i * MathF.Tau / 8))).ToArray(),
            [new("LED Strip", 0, 8)]),
        .. Enumerable.Range(0, 4).Select(i => new FakeDevice("Corsair Vengeance RGB Pro DDR4", "Corsair", DeviceType.Memory,
            // As OpenRGB reports them: one linear zone (a row), one stick per DIMM slot.
            Enumerable.Range(0, 10).Select(k => new LedInfo($"LED {k}", k / 9f, 0.5f)).ToArray(), [new("Stick", 0, 10)], id: $"ram{i}",
            slot: MemorySlots.FromLocation($"I2C: PawnIO SMBus i801 0, address 0x{0x58 + i:X2}"))),
        new FakeDevice("Corsair Lighting Node Core", "Corsair", DeviceType.LedStrip,
            Enumerable.Range(0, 48).Select(i => new LedInfo($"LED {i}", i / 47f, 0.5f)).ToArray(), [new("Fan Channel 1", 0, 48)])
        {
            ResizableZones = [new("Fan Channel 1", 48, 0, 204)],
        },
        // Six single-LED zones, which OpenRGB's layout stacks into a column.
        new FakeDevice("B560 DS3H AC-Y1", "Gigabyte", DeviceType.Motherboard,
            Enumerable.Range(0, 6).Select(i => new LedInfo($"LED {i}", 0.5f, i / 5f)).ToArray(),
            Enumerable.Range(0, 6).Select(i => new ZoneInfo($"Zone {i + 1}", i, 1)).ToArray()),
    ]);

    private static LedInfo[] Grid(int w, int h) =>
        Enumerable.Range(0, w * h).Select(i => new LedInfo($"Key {i}", (i % w) / (float)(w - 1), (i / w) / (float)(h - 1))).ToArray();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

sealed class FakeDevice(
    string name, string vendor, DeviceType type, IReadOnlyList<LedInfo> leds, IReadOnlyList<ZoneInfo> zones,
    string provider = "openrgb", string? hardwareKey = null, string? id = null, string? slot = null) : IResizableDevice
{
    public string? Slot => slot;
    public IReadOnlyList<ResizableZone> ResizableZones { get; init; } = [];
    public string Id => $"fake:{id ?? name}";
    public string Name => name;
    public string Vendor => vendor;
    public DeviceType Type => type;
    public string ProviderId => provider;
    public string? HardwareKey => hardwareKey;
    public IReadOnlyList<LedInfo> Leds => leds;
    public IReadOnlyList<ZoneInfo> Zones => zones;
    public ValueTask ApplyAsync(ReadOnlyMemory<Rgb> colors, CancellationToken ct = default) => ValueTask.CompletedTask;
}

sealed class FakeBatteries : IBatteryProvider
{
    public IReadOnlyList<IBatterySource> Discover() =>
    [
        new FakeBattery("usb:1532:00ab", "Razer Basilisk V3 Pro", new BatteryStatus(13, false)),
        new FakeBattery("usb:046d:0ab5", "Logitech G733", new BatteryStatus(44, false, Estimated: true)),
    ];

    private sealed class FakeBattery(string key, string name, BatteryStatus status) : IBatterySource
    {
        public string HardwareKey => key;
        public string Name => name;
        public Task<BatteryStatus?> ReadAsync(CancellationToken ct) => Task.FromResult<BatteryStatus?>(status);
    }
}

/// <summary>A signed-in account with a small community gallery, all in memory.</summary>
sealed class FakeCloud : ICloud
{
    private static Preset P(string name, string effect, params (string, string)[] s) =>
        new() { Id = name, Name = name, EffectId = effect, Settings = s.ToDictionary(x => x.Item1, x => x.Item2) };

    private readonly List<SharedPreset> _shared =
    [
        new(Guid.NewGuid(), "Synthwave Sunset", "Pink to purple, slow drift. Great with a dark desk.", "gradient",
            P("Synthwave Sunset", "gradient", ("from", "#FF2E97"), ("to", "#6A00FF")), ["#FF2E97", "#D11FB8", "#A010D8", "#7A04F0", "#6A00FF"], 1284, DateTimeOffset.Now.AddDays(-20), Guid.NewGuid(), "neonfox", Score: 212, Nominations: 37),
        new(Guid.NewGuid(), "Deep Sea", "", "plasma", P("Deep Sea", "plasma", ("palette", "Ocean")), ["#001A50", "#0060D0", "#00C8E0", "#0090C0", "#003070"], 865, DateTimeOffset.Now.AddDays(-9), Guid.NewGuid(), "marlin", true, Score: 96, Nominations: 8),
        new(Guid.NewGuid(), "Toxic", "Green waves on black.", "color-wave", P("Toxic", "color-wave", ("color", "#7CFF00")), ["#000500", "#3A8000", "#7CFF00", "#3A8000", "#000500"], 402, DateTimeOffset.Now.AddDays(-3), Guid.NewGuid(), "kilowatt", Score: -4),
        new(Guid.NewGuid(), "Ember", "Warm fire for late nights.", "fire", P("Ember", "fire"), ["#300000", "#A01000", "#FF5000", "#FF9020", "#FFC040"], 233, DateTimeOffset.Now.AddDays(-1), Guid.NewGuid(), "dusk", Score: 18, Nominations: 2),
    ];

    public bool IsConfigured => true;
    public CloudUser? User { get; } = new(Guid.NewGuid(), "Alex Rivera", "alex@example.com", "google");
    public event EventHandler? UserChanged { add { } remove { } }
    public Task SignInAsync(string provider, CancellationToken ct) => Task.CompletedTask;
    public Task SignOutAsync() => Task.CompletedTask;
    public Task DeleteAccountAsync(CancellationToken ct) => Task.CompletedTask;
    public Task<IReadOnlyList<RemotePreset>> GetSyncedPresetsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<RemotePreset>>([]);
    public Task PutSyncedPresetsAsync(IReadOnlyCollection<RemotePreset> presets, CancellationToken ct) => Task.CompletedTask;
    public Task<IReadOnlyList<SharedPreset>> BrowseAsync(string? search, CommunitySort sort, CancellationToken ct) => Task.FromResult<IReadOnlyList<SharedPreset>>(_shared);
    public Task ShareAsync(Preset preset, IReadOnlyList<string> swatch, string description, CancellationToken ct) => Task.CompletedTask;
    public Task DeleteSharedAsync(Guid id, CancellationToken ct) => Task.CompletedTask;
    public Task CountInstallAsync(Guid id, CancellationToken ct) => Task.CompletedTask;
    public Task ReportAsync(Guid id, string reason, CancellationToken ct) => Task.CompletedTask;
    public readonly Dictionary<Guid, MyVote> Votes = [];
    public Task<IReadOnlyDictionary<Guid, MyVote>> GetMyVotesAsync(CancellationToken ct)
    {
        // Start with one up-vote and suggestion already cast, so the snapshot shows lit arrows.
        if (Votes.Count == 0) Votes[_shared[0].Id] = new MyVote(1, true);
        return Task.FromResult<IReadOnlyDictionary<Guid, MyVote>>(new Dictionary<Guid, MyVote>(Votes));
    }
    public Task VoteAsync(Guid id, int vote, bool nominate, CancellationToken ct) { Votes[id] = new MyVote(vote, nominate); return Task.CompletedTask; }
    public Task<SupporterStatus?> GetSupportAsync(CancellationToken ct) => Task.FromResult<SupporterStatus?>(new(true, DateTimeOffset.Now.AddDays(300), true));
    public Task SetBadgeVisibleAsync(bool visible, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>A PC like the one MyRGB is developed on: an 8-core CPU, an RTX card with two fans.</summary>
sealed class FakeSensors : ISensorSource
{
    private int _t;
    private readonly FakeFan[] _fans = [new("fake/gpu/fan1", "GPU fan 1"), new("fake/gpu/fan2", "GPU fan 2")];

    public IReadOnlyList<IFanChannel> Fans => _fans;

    public IReadOnlyList<SensorReading> Read()
    {
        double t = _t++;
        double wave = Math.Sin(t / 17) * 0.5 + 0.5, spike = Math.Max(0, Math.Sin(t / 7)) * 0.4;
        double gpuTemp = 44 + 20 * wave, cpuLoad = 12 + 40 * wave * wave + 20 * spike;
        foreach (var f in _fans) f.Tick(gpuTemp);
        var r = new List<SensorReading>
        {
            new("fake/cpu/load", SensorCategory.Cpu, "11th Gen Intel Core i7-11700K", "CPU Total", SensorKind.Load, cpuLoad, SensorKeys.CpuLoad),
            new("fake/cpu/clock", SensorCategory.Cpu, "11th Gen Intel Core i7-11700K", "Clock", SensorKind.Clock, 4600 + 300 * wave, SensorKeys.CpuClock),
            new("fake/gpu/temp", SensorCategory.Gpu, "NVIDIA GeForce RTX 4070", "GPU Core", SensorKind.Temperature, gpuTemp, SensorKeys.GpuTemp),
            new("fake/gpu/hot", SensorCategory.Gpu, "NVIDIA GeForce RTX 4070", "GPU Hot Spot", SensorKind.Temperature, gpuTemp + 7, SensorKeys.GpuHotspot),
            new("fake/gpu/mem", SensorCategory.Gpu, "NVIDIA GeForce RTX 4070", "GPU Memory Junction", SensorKind.Temperature, gpuTemp + 4, SensorKeys.GpuMemoryTemp),
            new("fake/gpu/load", SensorCategory.Gpu, "NVIDIA GeForce RTX 4070", "GPU Core", SensorKind.Load, 70 * wave, SensorKeys.GpuLoad),
            new("fake/gpu/power", SensorCategory.Gpu, "NVIDIA GeForce RTX 4070", "GPU Package", SensorKind.Power, 30 + 150 * wave, SensorKeys.GpuPower),
            new("fake/gpu/vram", SensorCategory.Gpu, "NVIDIA GeForce RTX 4070", "GPU Memory Used", SensorKind.Data, 3.2, SensorKeys.GpuMemoryUsed),
            new("fake/gpu/vramt", SensorCategory.Gpu, "NVIDIA GeForce RTX 4070", "GPU Memory Total", SensorKind.Data, 12, SensorKeys.GpuMemoryTotal),
            new("fake/mem/load", SensorCategory.Memory, "Total Memory", "Memory", SensorKind.Load, 38 + 4 * wave, SensorKeys.MemoryLoad),
            new("fake/mem/used", SensorCategory.Memory, "Total Memory", "Memory Used", SensorKind.Data, 12.1 + wave, SensorKeys.MemoryUsed),
            new("fake/mem/total", SensorCategory.Memory, "Total Memory", "Memory Total", SensorKind.Data, 31.9, SensorKeys.MemoryTotal),
            new("fake/net/down", SensorCategory.Network, "Network", "Download", SensorKind.Throughput, 2.4e6 * spike + 4e4, SensorKeys.NetDown),
            new("fake/net/up", SensorCategory.Network, "Network", "Upload", SensorKind.Throughput, 1.8e5 * wave, SensorKeys.NetUp),
            new("fake/drive/c", SensorCategory.Storage, "C: Windows", "Used", SensorKind.Load, 62),
            new("fake/drive/c/u", SensorCategory.Storage, "C: Windows", "Used space", SensorKind.Data, 620),
            new("fake/drive/c/t", SensorCategory.Storage, "C: Windows", "Size", SensorKind.Data, 1000),
            new("fake/drive/e", SensorCategory.Storage, "E: Projects", "Used", SensorKind.Load, 41),
            new("fake/drive/e/u", SensorCategory.Storage, "E: Projects", "Used space", SensorKind.Data, 820),
            new("fake/drive/e/t", SensorCategory.Storage, "E: Projects", "Size", SensorKind.Data, 2000),
        };
        for (int i = 0; i < 16; i++)
            r.Add(new($"fake/cpu/thread{i}", SensorCategory.Cpu, "11th Gen Intel Core i7-11700K", $"CPU Core #{i / 2 + 1} Thread #{i % 2 + 1}",
                SensorKind.Load, Math.Clamp(cpuLoad + 30 * Math.Sin(i * 1.7 + t / 5), 0, 100)));
        return r;
    }

    public void Dispose() { }

    private sealed class FakeFan(string id, string name) : IFanChannel
    {
        private double? _set;
        public string Id => id;
        public string Name => name;
        public string GuardKey => SensorKeys.GpuTemp;
        public double? Rpm { get; private set; }
        public double? Percent { get; private set; }
        public void Tick(double temp)
        {
            Percent = _set ?? (temp < 50 ? 0 : 30 + (temp - 50) * 2);
            Rpm = Percent * 30;
        }
        public void Set(double percent) => _set = percent;
        public void Reset() => _set = null;
    }
}

/// <summary>The Vanguard Pro 96 with its 248×170 screen; keeps the last picture in memory.</summary>
sealed class FakeScreenKeyboard(IReadOnlyList<LedInfo> leds) : IScreenDevice
{
    public static byte[]? Last;
    public string Id => "fake:Corsair Vanguard Pro 96";
    public string Name => "Corsair Vanguard Pro 96";
    public string Vendor => "Corsair";
    public DeviceType Type => DeviceType.Keyboard;
    public string ProviderId => "corsair";
    public string? HardwareKey => null;
    public IReadOnlyList<LedInfo> Leds => leds;
    public IReadOnlyList<ZoneInfo> Zones { get; } = [new("Keys", 0, leds.Count)];
    public int ScreenWidth => 248;
    public int ScreenHeight => 170;
    public bool HasScreenImage => Last is not null;
    public bool ScreenFirst { get; private set; }
    public Task SetScreenImageAsync(ReadOnlyMemory<byte> rgb, CancellationToken ct = default)
    {
        if (rgb.Length != ScreenWidth * ScreenHeight * 3) throw new ArgumentException("Wrong size.");
        Last = rgb.ToArray();
        return Task.CompletedTask;
    }
    public Task ClearScreenImageAsync(CancellationToken ct = default) { Last = null; return Task.CompletedTask; }
    public Task SetScreenFirstAsync(bool on, CancellationToken ct = default) { ScreenFirst = on; return Task.CompletedTask; }
    public ValueTask ApplyAsync(ReadOnlyMemory<Rgb> colors, CancellationToken ct = default) => ValueTask.CompletedTask;
}

/// <summary>Two monitors that remember what they were set to, in place of the real ones.</summary>
sealed class FakeMonitors : IMonitorControl
{
    public int Dell = 70, Asus = 70;
    public int Sets;
    public string Level => Dell == Asus ? $"{Dell}" : $"{Dell}/{Asus}";
    public bool Installed => true;
    public Task<IReadOnlyList<MonitorInfo>> ListAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<MonitorInfo>>([new("DELL S3222DGM", Dell), new("ASUS VG24VQ1B", Asus)]);
    public Task SetAllAsync(Func<string, int> levelFor, CancellationToken ct)
    {
        Dell = levelFor("DELL S3222DGM"); Asus = levelFor("ASUS VG24VQ1B"); Sets++;
        return Task.CompletedTask;
    }
}

static class OtherApp
{
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
