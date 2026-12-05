using System.Net;
using System.Net.Sockets;
using MyRGB.Core;
using MyRGB.Core.Devices;

namespace MyRGB.Providers.Network;

/// <summary>A set of Nanoleaf panels; each panel is one LED, placed where it hangs on the wall.</summary>
internal sealed class NanoleafDevice : IRgbDevice, IDisposable
{
    private readonly UdpClient _udp;
    private readonly IPEndPoint _target;
    private readonly string _address, _token;
    private readonly string? _restoreEffect;
    private readonly byte[] _frame;

    public NanoleafDevice(IPAddress ip, string address, string token, NanoleafInfo info, string? restoreEffect)
    {
        _udp = new UdpClient(ip.AddressFamily);
        _target = new IPEndPoint(ip, NanoleafApi.StreamPort);
        _address = address;
        _token = token;
        _restoreEffect = restoreEffect;
        Info = info;
        _frame = new byte[NanoleafApi.FrameSize(info.Panels.Count)];
        Name = info.Name;
        Id = $"nanoleaf:{(info.Serial.Length > 0 ? info.Serial : address).ToLowerInvariant()}";
        HardwareKey = Id;
        Leds = info.Panels.Select(p => new LedInfo($"Panel {p.Id}", p.X, p.Y)).ToArray();
        Zones = [new ZoneInfo("Panels", 0, info.Panels.Count)];
    }

    public NanoleafInfo Info { get; }
    public string Id { get; }
    public string Name { get; }
    public string Vendor => "Nanoleaf";
    public DeviceType Type => DeviceType.Light;
    public string ProviderId => NetworkLightsProvider.ProviderId;
    public string? HardwareKey { get; }
    public IReadOnlyList<LedInfo> Leds { get; }
    public IReadOnlyList<ZoneInfo> Zones { get; }

    public async ValueTask ApplyAsync(ReadOnlyMemory<Rgb> colors, CancellationToken ct = default)
    {
        int len = NanoleafApi.WriteFrame(_frame, Info.Panels, colors.Span);
        await _udp.SendAsync(_frame.AsMemory(0, len), _target, ct);
    }

    /// <summary>Put back the effect that was showing before MyRGB took over (if it had a name).</summary>
    public void Dispose()
    {
        _udp.Dispose();
        if (_restoreEffect is null) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            NanoleafApi.SelectEffectAsync(_address, _token, _restoreEffect, cts.Token).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
    }
}
