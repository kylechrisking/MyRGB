using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MyRGB.Providers.Network;

/// <summary>A light that answered, ready to add.</summary>
public sealed record FoundLight(NetworkLightKind Kind, string Address, string Name, int LedCount, string? Token = null)
{
    /// <summary>A Nanoleaf or Hue bridge has to be paired (a button pressed on it) before MyRGB may use it.</summary>
    public bool NeedsPairing => Kind is NetworkLightKind.Nanoleaf or NetworkLightKind.Hue && Token is null;

    public NetworkLight ToSetting() => new(Kind, Address, Name, Token);
}

/// <summary>
/// Finds and checks lights on the home network (WLED, Govee, Nanoleaf and Philips Hue). Only runs when the user asks ("Find lights" or "Add"),
/// never in the background.
/// </summary>
public static class LightFinder
{
    internal static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private static readonly IPEndPoint MdnsGroup = new(IPAddress.Parse("224.0.0.251"), 5353);

    /// <summary>Ask the light at <paramref name="address"/> what it is. Null if nothing answers like WLED.</summary>
    public static async Task<FoundLight?> CheckAsync(string address, CancellationToken ct = default)
    {
        address = address.Trim();
        if (address.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) address = address[7..];
        address = address.TrimEnd('/');
        if (address.Length == 0) return null;
        // Ask both ways at once: a WLED light answers over the web, a Govee light over Govee's own protocol.
        var wled = ReadWledInfoAsync(address, ct);
        var govee = IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork
            ? CheckGoveeAsync(ip, ct) : Task.FromResult<FoundLight?>(null);
        var nanoleaf = NanoleafApi.IsNanoleafAsync(address, ct);
        var hue = HueApi.ReadBridgeAsync(address, ct);
        if (await hue is { } bridge) return new FoundLight(NetworkLightKind.Hue, address, bridge.Name, 0);
        if (await wled is { } info) return new FoundLight(NetworkLightKind.Wled, address, info.Name, info.LedCount);
        if (await nanoleaf) return new FoundLight(NetworkLightKind.Nanoleaf, address, "Nanoleaf", 0);
        return await govee;
    }

    /// <summary>
    /// Pair with a Nanoleaf whose power button was just held for 5 to 7 seconds. Returns the light with its
    /// key and real name, or null if it wasn't in pairing mode.
    /// </summary>
    public static async Task<FoundLight?> PairAsync(FoundLight light, CancellationToken ct = default)
    {
        if (light.Kind == NetworkLightKind.Hue)
        {
            if (await HueApi.PairAsync(light.Address, ct) is not { } key) return null;
            var lights = await HueApi.ReadLightsAsync(light.Address, key, ct);
            return light with { Token = key, LedCount = lights?.Count ?? 0 };
        }
        if (light.Kind != NetworkLightKind.Nanoleaf) return light;
        if (await NanoleafApi.PairAsync(light.Address, ct) is not { } token) return null;
        var info = await NanoleafApi.ReadInfoAsync(light.Address, token, ct);
        return light with { Token = token, Name = info?.Name ?? light.Name, LedCount = info?.Panels.Count ?? 0 };
    }

    private static async Task<FoundLight?> CheckGoveeAsync(IPAddress ip, CancellationToken ct)
    {
        try
        {
            if (!await GoveeLan.AnswersAsync(ip, ct)) return null;
            // The status answer doesn't say which model it is; a scan does.
            var scan = await GoveeLan.ScanAsync(TimeSpan.FromSeconds(1.5), ct);
            var model = scan.FirstOrDefault(s => s.Address.Equals(ip))?.Model ?? "";
            return new FoundLight(NetworkLightKind.Govee, ip.ToString(), model.Length > 0 ? $"Govee {model}" : "Govee light", 1);
        }
        catch (SocketException)
        {
            return null;
        }
    }

    internal static async Task<WledInfo?> ReadWledInfoAsync(string address, CancellationToken ct)
    {
        try
        {
            var host = address.Contains(':') && IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6
                ? $"[{address}]" : address;
            var json = await Http.GetStringAsync($"http://{host}/json/info", ct);
            return WledInfo.Parse(json);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or UriFormatException
                                   && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// Look for WLED lights for a few seconds. WLED announces itself over mDNS as "_wled._tcp.local";
    /// ask every network adapter, then check each address that answers.
    /// </summary>
    public static async Task<IReadOnlyList<FoundLight>> FindAsync(TimeSpan listenFor, CancellationToken ct = default)
    {
        var govee = FindGoveeAsync(listenFor, ct);
        var mdns = FindMdnsAsync(listenFor, ct);
        return [.. (await mdns).Concat(await govee).OrderBy(l => l.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    private static async Task<IReadOnlyList<FoundLight>> FindGoveeAsync(TimeSpan listenFor, CancellationToken ct)
    {
        try
        {
            var found = await GoveeLan.ScanAsync(listenFor, ct);
            return found.Select(g => new FoundLight(NetworkLightKind.Govee, g.Address.ToString(),
                g.Model.Length > 0 ? $"Govee {g.Model}" : "Govee light", 1)).ToList();
        }
        catch (SocketException)
        {
            return []; // 4002 couldn't be opened: WLED lights can still be found
        }
    }

    /// <summary>WLED, Nanoleaf and Hue bridges announce themselves over mDNS: ask for each, then check every address that answers.</summary>
    private static async Task<IReadOnlyList<FoundLight>> FindMdnsAsync(TimeSpan listenFor, CancellationToken ct)
    {
        byte[][] queries = [MdnsQuery("_wled._tcp.local"), MdnsQuery("_nanoleafapi._tcp.local"), MdnsQuery("_hue._tcp.local")];
        var answered = new Dictionary<IPAddress, NetworkLightKind>();
        var sockets = new List<UdpClient>();
        try
        {
            foreach (var local in GoveeLan.LocalIPv4Addresses())
            {
                try
                {
                    var udp = new UdpClient(new IPEndPoint(local, 0));
                    udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.GetAddressBytes());
                    udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
                    sockets.Add(udp);
                }
                catch (SocketException) { }
            }

            using var listen = CancellationTokenSource.CreateLinkedTokenSource(ct);
            listen.CancelAfter(listenFor);
            var receivers = sockets.Select(udp => ReceiveAsync(udp, answered, listen.Token)).ToList();
            // Ask twice: mDNS is UDP and a single question is easily lost on Wi-Fi.
            for (int attempt = 0; attempt < 2 && !listen.IsCancellationRequested; attempt++)
            {
                foreach (var udp in sockets)
                {
                    foreach (var query in queries)
                    {
                        try { await udp.SendAsync(query, MdnsGroup, ct); }
                        catch (SocketException) { }
                    }
                }
                try { await Task.Delay(TimeSpan.FromMilliseconds(800), listen.Token); }
                catch (OperationCanceledException) { }
            }
            await Task.WhenAll(receivers);
        }
        finally
        {
            foreach (var s in sockets) s.Dispose();
        }
        ct.ThrowIfCancellationRequested();

        List<KeyValuePair<IPAddress, NetworkLightKind>> addresses;
        lock (answered) addresses = [.. answered];
        var checks = await Task.WhenAll(addresses.Select(async a => a.Value switch
        {
            NetworkLightKind.Wled => await ReadWledInfoAsync(a.Key.ToString(), ct) is { } info
                ? new FoundLight(NetworkLightKind.Wled, a.Key.ToString(), info.Name, info.LedCount) : null,
            NetworkLightKind.Hue => await HueApi.ReadBridgeAsync(a.Key.ToString(), ct) is { } bridge
                ? new FoundLight(NetworkLightKind.Hue, a.Key.ToString(), bridge.Name, 0) : null,
            _ => await NanoleafApi.IsNanoleafAsync(a.Key.ToString(), ct)
                ? new FoundLight(NetworkLightKind.Nanoleaf, a.Key.ToString(), "Nanoleaf", 0) : null,
        }));
        return checks.OfType<FoundLight>().ToList();
    }

    private static async Task ReceiveAsync(UdpClient udp, Dictionary<IPAddress, NetworkLightKind> answered, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(ct);
                if (Announces(result.Buffer) is { } kind)
                    lock (answered) answered[result.RemoteEndPoint.Address] = kind;
            }
            catch (OperationCanceledException) { return; }
            catch (SocketException) { return; }
            catch (ObjectDisposedException) { return; }
        }
    }

    /// <summary>A DNS query packet for one PTR record, asking for a direct (unicast) reply.</summary>
    internal static byte[] MdnsQuery(string service)
    {
        var bytes = new List<byte> { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 }; // id 0, flags 0, one question
        foreach (var label in service.Split('.'))
        {
            var b = Encoding.ASCII.GetBytes(label);
            bytes.Add((byte)b.Length);
            bytes.AddRange(b);
        }
        bytes.AddRange([0, 0, 12, 0x80, 1]); // end of name, type PTR, class IN with the unicast-reply bit
        return [.. bytes];
    }

    /// <summary>Which light an mDNS response (QR bit set) is about, by the service label it carries. Null for anything else.</summary>
    internal static NetworkLightKind? Announces(ReadOnlySpan<byte> packet)
    {
        if (packet.Length <= 12 || (packet[2] & 0x80) == 0) return null;
        if (packet.IndexOf("\u0005_wled"u8) >= 0) return NetworkLightKind.Wled;
        if (packet.IndexOf("\u000c_nanoleafapi"u8) >= 0) return NetworkLightKind.Nanoleaf;
        if (packet.IndexOf("\u0004_hue"u8) >= 0) return NetworkLightKind.Hue;
        return null;
    }
}
