namespace MyRGB.Core.Devices;

/// <summary>Where the hunt for devices stands, in the terms a first-time user needs.</summary>
public enum DeviceSearchState
{
    /// <summary>Still starting up or scanning. Nothing to worry about yet.</summary>
    Looking,

    /// <summary>At least one device to light.</summary>
    Found,

    /// <summary>Every provider answered, and none had a device.</summary>
    NothingFound,

    /// <summary>OpenRGB, which most devices go through, isn't on this PC.</summary>
    HelperMissing,

    /// <summary>OpenRGB is there but didn't answer.</summary>
    HelperNotAnswering,
}

public static class DeviceSearch
{
    /// <summary>
    /// Judge the search from what the providers report. A missing or silent OpenRGB is reported even when
    /// other providers found devices, so callers can still warn that most brands won't show up.
    /// </summary>
    public static DeviceSearchState Judge(bool scannedOnce, int deviceCount, IEnumerable<IDeviceProvider> providers)
    {
        var list = providers.ToList();
        var helpers = list.Where(p => p is IProgramBackedProvider).ToList();
        var helperProblem =
            helpers.Any(p => p is IProgramBackedProvider { ProgramMissing: true } && p.Status == ProviderStatus.Error) ? DeviceSearchState.HelperMissing
            : helpers.Any(p => p.Status == ProviderStatus.Error) ? DeviceSearchState.HelperNotAnswering
            : (DeviceSearchState?)null;

        if (deviceCount > 0) return helperProblem ?? DeviceSearchState.Found;
        if (!scannedOnce || list.Any(p => p.Status == ProviderStatus.Connecting)) return DeviceSearchState.Looking;
        return helperProblem ?? DeviceSearchState.NothingFound;
    }

    /// <summary>One plain line for the Devices page: what each source found, skipping ones that have nothing to say.</summary>
    public static string Summary(IEnumerable<IDeviceProvider> providers) =>
        string.Join("  ·  ", providers
            .Where(p => !string.IsNullOrWhiteSpace(p.StatusMessage))
            .Select(p => $"{p.DisplayName}: {p.StatusMessage}"));
}
