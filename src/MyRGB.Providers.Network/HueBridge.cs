using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using MyRGB.Core;
using MyRGB.Core.Devices;

namespace MyRGB.Providers.Network;

/// <summary>
/// One paired Hue bridge and its lights. Each light is its own device, so it can sit where it is in the
/// room on the canvas. The bridge only takes about ten changes a second in all, so the lights share one
/// sender: it updates whichever light has waited longest for a new color.
/// </summary>
internal sealed class HueBridge : IDisposable
{
    private readonly string _address, _key;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _sender;
    private readonly SemaphoreSlim _wake = new(0);

    public HueBridge(string address, string key, HueBridgeInfo info, IReadOnlyList<HueLight> lights, ILogger log)
    {
        _address = address;
        _key = key;
        _log = log;
        Lights = lights.Select(l => new HueLightDevice(this, info, l)).ToArray();
        _sender = Task.Run(SendLoop);
    }

    public IReadOnlyList<HueLightDevice> Lights { get; }

    internal void Wake()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    private async Task SendLoop()
    {
        bool failing = false;
        while (!_stop.IsCancellationRequested)
        {
            var next = Lights.Where(l => l.Pending).MinBy(l => l.SentAt);
            if (next is null)
            {
                try { await _wake.WaitAsync(TimeSpan.FromSeconds(1), _stop.Token); }
                catch (OperationCanceledException) { return; }
                continue;
            }
            var (color, state) = next.TakeState();
            try
            {
                await HueApi.SetStateAsync(_address, _key, next.LightId, state, _stop.Token);
                next.Sent(color);
                failing = false;
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                if (!failing) _log.LogWarning("Hue bridge at {Address} stopped answering: {Reason}", _address, ex.Message);
                failing = true;
            }
            try { await Task.Delay(failing ? TimeSpan.FromSeconds(2) : HueApi.MinGap, _stop.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Stop sending and put every light back the way it was when MyRGB took it over.</summary>
    public void Dispose()
    {
        _stop.Cancel();
        try { _sender.Wait(TimeSpan.FromSeconds(1)); } catch (AggregateException) { }
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        foreach (var light in Lights)
        {
            try
            {
                HueApi.SetStateAsync(_address, _key, light.LightId, HueApi.RestoreFrom(light.Before), cts.Token).GetAwaiter().GetResult();
                Thread.Sleep(HueApi.MinGap);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException) { break; }
        }
    }
}

/// <summary>One Hue light: a single LED to MyRGB, taking the color of wherever it sits on the canvas.</summary>
internal sealed class HueLightDevice : IRgbDevice
{
    private readonly HueBridge _bridge;
    private readonly bool _hasColor;
    private readonly object _gate = new();
    private Rgb _wanted, _sent;
    private bool _pending;
    private bool? _on;

    public HueLightDevice(HueBridge bridge, HueBridgeInfo info, HueLight light)
    {
        _bridge = bridge;
        _hasColor = light.HasColor;
        LightId = light.Id;
        Before = light.Before;
        _on = light.Before["on"]?.GetValue<bool>();
        string key = light.UniqueId.Length > 0 ? light.UniqueId : $"{info.BridgeId}-{light.Id}";
        Id = $"hue:{key.Replace(":", "").Replace("-", "").ToLowerInvariant()}";
        HardwareKey = Id;
        Name = light.Name;
    }

    public string LightId { get; }
    public JsonObject Before { get; }
    public DateTime SentAt { get; private set; } = DateTime.MinValue;
    public bool Pending { get { lock (_gate) return _pending; } }

    public string Id { get; }
    public string Name { get; }
    public string Vendor => "Philips Hue";
    public DeviceType Type => DeviceType.Light;
    public string ProviderId => NetworkLightsProvider.ProviderId;
    public string? HardwareKey { get; }
    public IReadOnlyList<LedInfo> Leds { get; } = [new LedInfo("Light", 0.5f, 0.5f)];
    public IReadOnlyList<ZoneInfo> Zones { get; } = [new ZoneInfo("Light", 0, 1)];

    /// <summary>Note the color; the bridge's sender delivers it when this light's turn comes.</summary>
    public ValueTask ApplyAsync(ReadOnlyMemory<Rgb> colors, CancellationToken ct = default)
    {
        if (colors.IsEmpty) return ValueTask.CompletedTask;
        var c = colors.Span[0];
        if (!_hasColor) { byte v = Math.Max(c.R, Math.Max(c.G, c.B)); c = new Rgb(v, v, v); } // only brightness reaches it
        bool pending;
        lock (_gate)
        {
            _wanted = c;
            // Resend now and then even when unchanged, in case the Hue app or a switch changed the light.
            pending = _pending = _pending || c != _sent || _on is null || DateTime.UtcNow - SentAt > TimeSpan.FromSeconds(30);
        }
        if (pending) _bridge.Wake();
        return ValueTask.CompletedTask;
    }

    internal (Rgb Color, JsonObject State) TakeState()
    {
        lock (_gate)
        {
            _pending = false;
            return (_wanted, HueApi.StateFor(_wanted, _hasColor, _on));
        }
    }

    internal void Sent(Rgb color)
    {
        lock (_gate)
        {
            _sent = color;
            _on = color != Rgb.Black;
            SentAt = DateTime.UtcNow;
            if (_wanted != color) _pending = true;
        }
    }
}
