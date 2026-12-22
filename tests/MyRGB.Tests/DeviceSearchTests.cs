using System.Net;
using System.Net.Sockets;
using MyRGB.Core.Devices;
using MyRGB.Providers.OpenRgb;

namespace MyRGB.Tests;

/// <summary>What a first-time user is told when the device list is empty, and why.</summary>
public class DeviceSearchTests
{
    private sealed class Source(ProviderStatus status, string? message = null) : IDeviceProvider
    {
        public string Id => "fake";
        public string DisplayName { get; init; } = "Fake";
        public int Priority => 0;
        public ProviderStatus Status => status;
        public string? StatusMessage => message;
        public event EventHandler? DevicesChanged { add { } remove { } }
        public Task<IReadOnlyList<IRgbDevice>> DiscoverAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<IRgbDevice>>([]);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Helper(ProviderStatus status, bool missing) : IDeviceProvider, IProgramBackedProvider
    {
        public string Id => "helper";
        public string DisplayName => "OpenRGB";
        public int Priority => 0;
        public ProviderStatus Status => status;
        public string? StatusMessage => null;
        public bool ProgramMissing => missing;
        public event EventHandler? DevicesChanged { add { } remove { } }
        public Task<IReadOnlyList<IRgbDevice>> DiscoverAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<IRgbDevice>>([]);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void Before_the_first_scan_it_is_still_looking() =>
        Assert.Equal(DeviceSearchState.Looking, DeviceSearch.Judge(false, 0, [new Source(ProviderStatus.Stopped)]));

    [Fact]
    public void While_a_source_is_starting_up_it_is_still_looking() =>
        Assert.Equal(DeviceSearchState.Looking,
            DeviceSearch.Judge(true, 0, [new Source(ProviderStatus.Connected), new Helper(ProviderStatus.Connecting, false)]));

    [Fact]
    public void Everyone_answered_with_nothing() =>
        Assert.Equal(DeviceSearchState.NothingFound,
            DeviceSearch.Judge(true, 0, [new Source(ProviderStatus.Connected), new Helper(ProviderStatus.Connected, false)]));

    [Fact]
    public void A_missing_openrgb_is_named() =>
        Assert.Equal(DeviceSearchState.HelperMissing,
            DeviceSearch.Judge(true, 0, [new Source(ProviderStatus.Connected), new Helper(ProviderStatus.Error, true)]));

    [Fact]
    public void A_silent_openrgb_is_named() =>
        Assert.Equal(DeviceSearchState.HelperNotAnswering,
            DeviceSearch.Judge(true, 0, [new Helper(ProviderStatus.Error, false)]));

    [Fact]
    public void A_problem_with_another_source_is_not_blamed_on_openrgb() =>
        Assert.Equal(DeviceSearchState.NothingFound,
            DeviceSearch.Judge(true, 0, [new Source(ProviderStatus.Error), new Helper(ProviderStatus.Connected, false)]));

    [Fact]
    public void Devices_found_is_found_unless_openrgb_is_in_trouble()
    {
        Assert.Equal(DeviceSearchState.Found, DeviceSearch.Judge(true, 2, [new Helper(ProviderStatus.Connected, false)]));
        Assert.Equal(DeviceSearchState.HelperMissing, DeviceSearch.Judge(true, 1, [new Helper(ProviderStatus.Error, true)]));
    }

    [Fact]
    public void Summary_skips_sources_with_nothing_to_say() =>
        Assert.Equal("OpenRGB: found 3 devices  ·  Corsair: found 1 device",
            DeviceSearch.Summary(
            [
                new Source(ProviderStatus.Connected, "found 3 devices") { DisplayName = "OpenRGB" },
                new Source(ProviderStatus.Stopped) { DisplayName = "Network lights" },
                new Source(ProviderStatus.Connected, "found 1 device") { DisplayName = "Corsair" },
            ]));

    [Fact]
    public async Task The_device_list_knows_when_it_has_looked()
    {
        var devices = new DeviceManager();
        devices.AddProvider(new Source(ProviderStatus.Connected));
        Assert.False(devices.ScannedOnce);
        await devices.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.True(devices.ScannedOnce);
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    [Fact]
    public async Task OpenRGB_with_nothing_to_start_says_it_is_not_installed()
    {
        var provider = new OpenRgbProvider(new OpenRgbOptions
        {
            Port = FreePort(), AutoStart = true, LaunchTask = null,
            ExecutablePath = Path.Combine(Path.GetTempPath(), "no-such-folder", "OpenRGB.exe"),
        });
        await Assert.ThrowsAnyAsync<SocketException>(() => provider.DiscoverAsync(TestContext.Current.CancellationToken));
        Assert.True(provider.ProgramMissing);
        Assert.Equal(ProviderStatus.Error, provider.Status);
        Assert.Equal("not installed", provider.StatusMessage);
        await provider.DisposeAsync();
    }

    [Fact]
    public async Task OpenRGB_the_user_runs_themselves_is_never_called_missing()
    {
        var provider = new OpenRgbProvider(new OpenRgbOptions { Port = FreePort(), AutoStart = false, LaunchTask = null });
        await Assert.ThrowsAnyAsync<SocketException>(() => provider.DiscoverAsync(TestContext.Current.CancellationToken));
        Assert.False(provider.ProgramMissing);
        Assert.Equal("not answering, trying again", provider.StatusMessage);
        await provider.DisposeAsync();
    }

    [Fact]
    public void Counts_read_naturally()
    {
        Assert.Equal("found nothing", OpenRgbProvider.Found(0));
        Assert.Equal("found 1 device", OpenRgbProvider.Found(1));
        Assert.Equal("found 4 devices", OpenRgbProvider.Found(4));
    }
}
