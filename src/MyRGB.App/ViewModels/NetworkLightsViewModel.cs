using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MyRGB.App.Services;
using MyRGB.Providers.Network;

namespace MyRGB.App.ViewModels;

/// <summary>
/// "Lights on your network" on the Devices page: WLED, Govee, Nanoleaf and Hue lights the user adds by address or finds with a
/// short look around the network. Nothing on the network is touched until a light is added here.
/// </summary>
public sealed partial class NetworkLightsViewModel : ObservableObject
{
    private readonly AppHost _host;

    public NetworkLightsViewModel(AppHost host)
    {
        _host = host;
        foreach (var l in host.Settings.NetworkLights) Lights.Add(new NetworkLightRow(l, this));
        host.Devices.DevicesChanged += (_, _) => Dispatcher.UIThread.Post(RefreshStatus);
    }

    public ObservableCollection<NetworkLightRow> Lights { get; } = [];
    public ObservableCollection<FoundLightRow> Found { get; } = [];

    public bool HasLights => Lights.Count > 0;
    public bool HasFound => Found.Count > 0;

    [ObservableProperty] private string _newAddress = "";
    [ObservableProperty] private string _note = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool _isBusy;
    public bool IsIdle => !IsBusy;

    [RelayCommand]
    private async Task Add()
    {
        var address = NewAddress.Trim();
        if (address.Length == 0) { Note = "Type the light's address first. The WLED, Nanoleaf and Hue apps show it; for Govee, look in your router's list of devices."; return; }
        IsBusy = true;
        Note = $"Asking {address}…";
        try
        {
            var light = await LightFinder.CheckAsync(address);
            if (light is null)
            {
                Note = $"Nothing at {address} answered like a WLED, Govee, Nanoleaf or Hue light. Check the address, that this PC is on the same network, and for Govee that LAN Control is on in the Govee Home app.";
                return;
            }
            NewAddress = "";
            if (light.NeedsPairing) { OfferPairing(light); return; }
            AddLight(light);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task Find()
    {
        IsBusy = true;
        Found.Clear();
        OnPropertyChanged(nameof(HasFound));
        Note = "Looking for lights on your network…";
        try
        {
            var found = await LightFinder.FindAsync(TimeSpan.FromSeconds(3));
            foreach (var f in found.Where(f => !Lights.Any(l => SameLight(l.Light.Address, f.Address))))
                Found.Add(new FoundLightRow(f, this));
            OnPropertyChanged(nameof(HasFound));
            Note = Found.FirstOrDefault(f => f.Light.NeedsPairing) is { } pair ? PairingHint(pair.Light.Kind)
                : found.Count == 0
                ? "No lights answered. Govee lights only answer once LAN Control is on in the Govee Home app. If you know a light's address, type it in and press Add."
                : Found.Count == 0 ? "Found only lights you've already added." : "";
        }
        catch (Exception ex)
        {
            Note = $"Couldn't look around the network: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static string PairingHint(NetworkLightKind kind) => kind == NetworkLightKind.Hue
        ? "To pair a Hue bridge, press the round button on top of the bridge, then press Pair within 30 seconds."
        : "To pair a Nanoleaf, hold its power button for 5 to 7 seconds until the lights flash, then press Pair within 30 seconds.";

    private void OfferPairing(FoundLight light)
    {
        if (!Found.Any(f => SameLight(f.Light.Address, light.Address))) Found.Add(new FoundLightRow(light, this));
        OnPropertyChanged(nameof(HasFound));
        Note = PairingHint(light.Kind);
    }

    internal async Task Pair(FoundLightRow row)
    {
        IsBusy = true;
        Note = $"Pairing with {row.Name}…";
        try
        {
            if (await LightFinder.PairAsync(row.Light) is { } paired) AddLight(paired);
            else Note = $"{row.Name} didn't let MyRGB in. " + (row.Light.Kind == NetworkLightKind.Hue
                ? "Press the round button on top of the bridge, then press Pair again within 30 seconds."
                : "Hold its power button for 5 to 7 seconds until the lights flash, then press Pair again within 30 seconds.");
        }
        catch (Exception ex)
        {
            Note = $"Couldn't pair with {row.Name}: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    internal void AddLight(FoundLight light)
    {
        if (Lights.Any(l => SameLight(l.Light.Address, light.Address)))
        {
            Note = $"{light.Name} is already added.";
            return;
        }
        Lights.Add(new NetworkLightRow(light.ToSetting(), this));
        foreach (var f in Found.Where(f => SameLight(f.Light.Address, light.Address)).ToList()) Found.Remove(f);
        OnPropertyChanged(nameof(HasLights));
        OnPropertyChanged(nameof(HasFound));
        Note = $"Added {light.Name} ({Size(light)}). To put it where it sits in your room, turn on Arrange devices in the Studio.";
        Save();
    }

    internal void Remove(NetworkLightRow row)
    {
        Lights.Remove(row);
        OnPropertyChanged(nameof(HasLights));
        Note = $"Removed {row.Name}. It goes back to its own lighting in a few seconds.";
        Save();
    }

    private void Save() => _host.SetNetworkLights(Lights.Select(l => l.Light));

    private void RefreshStatus()
    {
        var provider = _host.Devices.Providers.OfType<NetworkLightsProvider>().FirstOrDefault();
        foreach (var l in Lights) l.Online = provider?.IsOnline(l.Light.Address) ?? false;
    }

    /// <summary>"60 LEDs" for a strip; Govee's local control only sets the whole light.</summary>
    internal static string Size(FoundLight light) =>
        light.Kind switch
        {
            NetworkLightKind.Govee => "one color for the whole light",
            NetworkLightKind.Hue => light.NeedsPairing ? "needs pairing" : light.LedCount == 1 ? "1 light" : $"{light.LedCount} lights",
            NetworkLightKind.Nanoleaf => light.NeedsPairing ? "needs pairing" : light.LedCount == 1 ? "1 panel" : $"{light.LedCount} panels",
            _ => light.LedCount == 1 ? "1 LED" : $"{light.LedCount} LEDs",
        };

    private static bool SameLight(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}

public sealed partial class NetworkLightRow(NetworkLight light, NetworkLightsViewModel owner) : ObservableObject
{
    public NetworkLight Light { get; } = light;
    public string Name => Light.Name ?? Light.Address;
    public string Address => Light.Address;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    private bool _online;

    public string StatusText => Online ? "Connected" : "Not answering";

    [RelayCommand]
    private void Remove() => owner.Remove(this);
}

public sealed partial class FoundLightRow(FoundLight light, NetworkLightsViewModel owner) : ObservableObject
{
    public FoundLight Light { get; } = light;
    public string Name => Light.Name;
    public string Detail => $"{Light.Address} · {NetworkLightsViewModel.Size(Light)}";
    public string ActionLabel => Light.NeedsPairing ? "Pair" : "Add";

    [RelayCommand]
    private async Task Add()
    {
        if (Light.NeedsPairing) await owner.Pair(this);
        else owner.AddLight(Light);
    }
}
