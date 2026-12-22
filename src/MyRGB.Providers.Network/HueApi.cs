using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MyRGB.Core;

namespace MyRGB.Providers.Network;

/// <summary>One Hue light as the bridge lists it, with the state it was in before MyRGB took over.</summary>
internal sealed record HueLight(string Id, string UniqueId, string Name, bool HasColor, JsonObject Before);

/// <summary>The bridge's public description (GET /api/config, no key needed).</summary>
internal sealed record HueBridgeInfo(string Name, string BridgeId, string Model);

/// <summary>
/// The Hue bridge's local API (version 1, plain HTTP on the home network). Pairing: the user presses the
/// round link button on the bridge, then POST /api hands out a key ("username") within 30 seconds.
/// </summary>
internal static class HueApi
{
    /// <summary>The bridge takes about ten light changes a second in total; faster and it starts dropping them.</summary>
    public static readonly TimeSpan MinGap = TimeSpan.FromMilliseconds(100);

    private static string Base(string address) => $"http://{address}/api";

    public static async Task<HueBridgeInfo?> ReadBridgeAsync(string address, CancellationToken ct)
    {
        try
        {
            return ParseBridge(await LightFinder.Http.GetStringAsync($"{Base(address)}/config", ct));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or UriFormatException
                                   && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    internal static HueBridgeInfo? ParseBridge(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject o || o["bridgeid"]?.GetValue<string>() is not { Length: > 0 } id) return null;
            return new HueBridgeInfo(o["name"]?.GetValue<string>() is { Length: > 0 } n ? n : "Hue Bridge", id, o["modelid"]?.GetValue<string>() ?? "");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The key, or null while the link button hasn't been pressed (error 101).</summary>
    public static async Task<string?> PairAsync(string address, CancellationToken ct)
    {
        var device = "MyRGB#" + new string(Environment.MachineName.Where(char.IsLetterOrDigit).Take(19).ToArray());
        using var r = await LightFinder.Http.PostAsync(Base(address), Json(new JsonObject { ["devicetype"] = device }), ct);
        return ParsePairing(await r.Content.ReadAsStringAsync(ct));
    }

    internal static string? ParsePairing(string json)
    {
        try
        {
            return (JsonNode.Parse(json) as JsonArray)?.OfType<JsonObject>()
                .Select(o => o["success"]?["username"]?.GetValue<string>()).FirstOrDefault(u => u is { Length: > 0 });
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The lights that can change brightness or color. Null if the key isn't accepted any more.</summary>
    public static async Task<IReadOnlyList<HueLight>?> ReadLightsAsync(string address, string key, CancellationToken ct)
    {
        try
        {
            return ParseLights(await LightFinder.Http.GetStringAsync($"{Base(address)}/{key}/lights", ct));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    internal static IReadOnlyList<HueLight>? ParseLights(string json)
    {
        try
        {
            // A rejected key answers with an array of errors instead of an object of lights.
            if (JsonNode.Parse(json) is not JsonObject all) return null;
            var lights = new List<HueLight>();
            foreach (var (id, node) in all)
            {
                if (node is not JsonObject l || l["state"] is not JsonObject state || state["bri"] is null) continue; // plugs: on/off only
                string type = l["type"]?.GetValue<string>() ?? "";
                lights.Add(new HueLight(id, l["uniqueid"]?.GetValue<string>() ?? "", l["name"]?.GetValue<string>() ?? $"Hue light {id}",
                    type.Contains("color light", StringComparison.OrdinalIgnoreCase), (JsonObject)state.DeepClone()));
            }
            return lights.OrderBy(l => int.TryParse(l.Id, out int n) ? n : int.MaxValue).ToList();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    public static async Task SetStateAsync(string address, string key, string light, JsonObject state, CancellationToken ct)
    {
        using var r = await LightFinder.Http.PutAsync($"{Base(address)}/{key}/lights/{light}/state", Json(state), ct);
    }

    /// <summary>
    /// What to send for a color: off for black, otherwise brightness from the brightest channel and,
    /// for color lights, the CIE xy point Hue works in. <paramref name="wasOn"/> leaves "on" out when unchanged.
    /// </summary>
    internal static JsonObject StateFor(Rgb c, bool hasColor, bool? wasOn)
    {
        if (c == Rgb.Black) return new JsonObject { ["on"] = false, ["transitiontime"] = 1 };
        var state = new JsonObject();
        if (wasOn != true) state["on"] = true;
        state["bri"] = Math.Max(1, (int)Math.Round(Math.Max(c.R, Math.Max(c.G, c.B)) / 255.0 * 254));
        if (hasColor)
        {
            var (x, y) = ToXy(c);
            state["xy"] = new JsonArray(Math.Round(x, 4), Math.Round(y, 4));
        }
        state["transitiontime"] = 1; // a tenth of a second, so steps blend instead of jumping
        return state;
    }

    /// <summary>sRGB to CIE 1931 xy (the conversion Philips publishes for Hue; the bridge fits it into each bulb's range).</summary>
    internal static (double X, double Y) ToXy(Rgb c)
    {
        static double Linear(byte v)
        {
            double f = v / 255.0;
            return f > 0.04045 ? Math.Pow((f + 0.055) / 1.055, 2.4) : f / 12.92;
        }
        double r = Linear(c.R), g = Linear(c.G), b = Linear(c.B);
        double X = r * 0.664511 + g * 0.154324 + b * 0.162028;
        double Y = r * 0.283881 + g * 0.668433 + b * 0.047685;
        double Z = r * 0.000088 + g * 0.072310 + b * 0.986039;
        double sum = X + Y + Z;
        return sum == 0 ? (0.3227, 0.329) : (X / sum, Y / sum);
    }

    /// <summary>The parts of a saved state that put a light back as it was.</summary>
    internal static JsonObject RestoreFrom(JsonObject before)
    {
        var state = new JsonObject { ["on"] = before["on"]?.GetValue<bool>() ?? true };
        if (before["bri"] is { } bri) state["bri"] = bri.GetValue<int>();
        switch (before["colormode"]?.GetValue<string>())
        {
            case "xy" when before["xy"] is JsonArray xy: state["xy"] = xy.DeepClone(); break;
            case "ct" when before["ct"] is { } ct: state["ct"] = ct.GetValue<int>(); break;
            case "hs" when before["hue"] is { } hue && before["sat"] is { } sat:
                state["hue"] = hue.GetValue<int>();
                state["sat"] = sat.GetValue<int>();
                break;
        }
        state["transitiontime"] = 4;
        return state;
    }

    /// <summary>A body with a plain Content-Length.</summary>
    private static StringContent Json(JsonNode body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");
}
