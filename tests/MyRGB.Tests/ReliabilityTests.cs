using System.Globalization;
using MyRGB.Cloud;
using MyRGB.Core;
using MyRGB.Core.Devices;
using MyRGB.Core.Effects;
using MyRGB.Core.Engine;
using MyRGB.Core.Layout;
using MyRGB.Core.Presets;
using MyRGB.Core.Sensors;
using Microsoft.Extensions.Logging.Abstractions;

namespace MyRGB.Tests;

/// <summary>Things that went wrong only now and then: a region with another time separator, a busy device, a full disk.</summary>
public class ReliabilityTests
{
    private static TimeOnly T(int h, int m = 0) => new(h, m);

    [Fact]
    public void Times_read_and_write_with_a_colon_whatever_the_region()
    {
        // Finnish Windows, for one, separates hours and minutes with a dot.
        var dotted = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        dotted.DateTimeFormat.TimeSeparator = ".";
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = dotted;
        try
        {
            Assert.Equal(T(22, 30), NightHours.Parse("22:30", T(1)));
            Assert.Equal("07:00", NightHours.Format(T(7)));
            Assert.Equal(T(6, 30), new ScheduledPreset("06:30", "x").Time);
            Assert.All(NightHours.Choices, c => Assert.Equal(T(int.Parse(c[..2]), int.Parse(c[3..])), NightHours.Parse(c, T(1, 1))));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void A_preset_switch_waits_for_a_device_still_busy_with_the_last_frame()
    {
        var effects = EffectRegistry.CreateDefault();
        var layout = new CanvasLayout();
        var device = new SlowDevice();
        var red = new Preset { Id = "red", Name = "red", EffectId = "static", Settings = new() { ["color"] = "#FF0000" } };
        var blue = red with { Id = "blue", Name = "blue", Settings = new() { ["color"] = "#0000FF" } };
        var log = NullLogger.Instance;

        var first = LightingEngine.RenderPlan.Build([device], red, effects, layout, null);
        first.Render(new FrameContext(0, 0.03), 0, enabled: true, brightness: 1, null, log);
        Assert.Equal(1, device.Calls);

        // A new preset starts its effects afresh, but the device is still writing the red frame.
        var second = LightingEngine.RenderPlan.Build([device], blue, effects, layout, first, keepEffects: false);
        Assert.NotSame(first.Groups[0].Effect, second.Groups[0].Effect);
        second.Render(new FrameContext(0.03, 0.03), 0.03, enabled: true, brightness: 1, null, log);
        Assert.Equal(1, device.Calls);
        Assert.Equal(0, device.Overlaps);

        device.Finish();
        second.Render(new FrameContext(0.06, 0.03), 0.06, enabled: true, brightness: 1, null, log);
        Assert.Equal(2, device.Calls);
        Assert.Equal(new Rgb(0, 0, 255), device.Last);
    }

    [Fact]
    public void A_device_whose_led_count_changed_gets_a_fresh_output()
    {
        var effects = EffectRegistry.CreateDefault();
        var device = new SlowDevice { Instant = true };
        var preset = new Preset { Id = "red", Name = "red", EffectId = "static", Settings = new() { ["color"] = "#FF0000" } };
        var first = LightingEngine.RenderPlan.Build([device], preset, effects, new CanvasLayout(), null);
        device.LedCount = 3;
        var second = LightingEngine.RenderPlan.Build([device], preset, effects, new CanvasLayout(), first);
        Assert.NotSame(first.Outputs[0], second.Outputs[0]);
        second.Render(new FrameContext(0, 0.03), 0, enabled: true, brightness: 1, null, NullLogger.Instance);
        Assert.Equal(1, device.Calls);
    }

    [Theory]
    [InlineData(0.1, 0.1, 0.8, 0.8)]   // nobody touched it while dimmed: back to what it was
    [InlineData(0.5, 0.1, 0.8, 0.5)]   // set to 50% while dimmed: that stays
    [InlineData(1.0, 0.1, 0.8, 1.0)]
    public void Ending_the_idle_dim_keeps_a_brightness_chosen_meanwhile(double now, double dimmedTo, double before, double expected) =>
        Assert.Equal(expected, IdleDim.Restore(now, dimmedTo, before));

    [Fact]
    public void While_dimmed_the_saved_brightness_is_the_chosen_one()
    {
        Assert.Equal(0.8, IdleDim.Held(dimmed: true, now: 0.1, dimmedTo: 0.1, before: 0.8));
        Assert.Null(IdleDim.Held(dimmed: true, now: 0.6, dimmedTo: 0.1, before: 0.8)); // changed by hand: save that
        Assert.Null(IdleDim.Held(dimmed: false, now: 0.1, dimmedTo: 0.1, before: 0.8));
    }

    [Fact]
    public void A_fan_listed_twice_does_not_stop_the_sensors_starting()
    {
        using var hub = new SensorHub(new FakeSensors());
        hub.SetFanSettings(
        [
            new FanSetting { FanId = "helper/cpu fan", Mode = FanMode.Fixed, FixedPercent = 40 },
            new FanSetting { FanId = "HELPER/CPU FAN", Mode = FanMode.Fixed, FixedPercent = 70 },
        ]);
        hub.Poll();
        Assert.Equal(70, hub.FanTargets.Values.Single(), 1);
    }

    [Fact]
    public async Task A_sync_that_cannot_write_its_notes_says_so_instead_of_throwing()
    {
        // A file where the sync notes' folder should be: creating the folder fails like a full or locked disk.
        var blocked = Path.Combine(Path.GetTempPath(), $"myrgb-test-{Guid.NewGuid():N}");
        File.WriteAllText(blocked, "");
        try
        {
            var library = new PresetLibrary([new Preset { Id = "user-a", Name = "a", EffectId = "static" }]);
            var cloud = new SignedInCloud();
            var sync = new PresetSync(cloud, library, blocked);
            string? heard = "not raised";
            sync.Synced += (_, e) => heard = e;

            var error = await sync.SyncAsync(TestContext.Current.CancellationToken);

            Assert.NotNull(error);
            Assert.Equal(error, heard);
            Assert.IsAssignableFrom<IOException>(sync.LastFailure);
            Assert.Single(library.UserPresets); // nothing lost here
        }
        finally
        {
            File.Delete(blocked);
        }
    }

    /// <summary>A device whose writes stay in flight until told to finish, and which notices a second write meanwhile.</summary>
    private sealed class SlowDevice : IRgbDevice
    {
        private TaskCompletionSource? _pending;

        public bool Instant { get; init; }
        public int LedCount { get; set; } = 2;
        public int Calls { get; private set; }
        public int Overlaps { get; private set; }
        public Rgb Last { get; private set; }

        public string Id => "slow";
        public string Name => "Slow";
        public string Vendor => "Test";
        public DeviceType Type => DeviceType.Keyboard;
        public string ProviderId => "fake";
        public string? HardwareKey => null;
        public IReadOnlyList<LedInfo> Leds => Enumerable.Range(0, LedCount).Select(i => new LedInfo($"L{i}", i / (float)Math.Max(1, LedCount - 1), 0.5f)).ToArray();
        public IReadOnlyList<ZoneInfo> Zones => [];

        public ValueTask ApplyAsync(ReadOnlyMemory<Rgb> colors, CancellationToken ct = default)
        {
            Calls++;
            Last = colors.Span[0];
            if (Instant) return ValueTask.CompletedTask;
            if (_pending is { Task.IsCompleted: false }) Overlaps++;
            _pending = new TaskCompletionSource();
            return new ValueTask(_pending.Task);
        }

        public void Finish() => _pending?.TrySetResult();
    }

    private sealed class SignedInCloud : ICloud
    {
        public bool IsConfigured => true;
        public CloudUser? User { get; } = new(Guid.NewGuid(), "Test", null, null);
        public event EventHandler? UserChanged { add { } remove { } }

        public Task<IReadOnlyList<RemotePreset>> GetSyncedPresetsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<RemotePreset>>([]);
        public Task PutSyncedPresetsAsync(IReadOnlyCollection<RemotePreset> presets, CancellationToken ct) => Task.CompletedTask;

        public Task SignInAsync(string provider, CancellationToken ct) => throw new NotSupportedException();
        public Task SignOutAsync() => throw new NotSupportedException();
        public Task DeleteAccountAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<SharedPreset>> BrowseAsync(string? search, CommunitySort sort, CancellationToken ct) => throw new NotSupportedException();
        public Task ShareAsync(Preset preset, IReadOnlyList<string> swatch, string description, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteSharedAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task CountInstallAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task ReportAsync(Guid id, string reason, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<Guid, MyVote>> GetMyVotesAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task VoteAsync(Guid id, int vote, bool nominate, CancellationToken ct) => throw new NotSupportedException();
        public Task<SupporterStatus?> GetSupportAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SetBadgeVisibleAsync(bool visible, CancellationToken ct) => throw new NotSupportedException();
    }
}
