using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using MyRGB.Core;

namespace MyRGB.Providers.Network;

/// <summary>One lit panel: its id and where it sits, already scaled into the unit square (y down).</summary>
internal readonly record struct NanoleafPanel(int Id, float X, float Y);

/// <summary>The parts of GET /api/v1/{token}/ that MyRGB uses.</summary>
internal sealed record NanoleafInfo(string Name, string Model, string Serial, IReadOnlyList<NanoleafPanel> Panels);

/// <summary>
/// Nanoleaf's local Open API on port 16021. Pairing: the user holds the power button for 5 to 7 seconds,
/// then POST /api/v1/new hands out a token. Colors stream over UDP 60222 once the panels are switched
/// to "external control".
/// </summary>
internal static class NanoleafApi
{
    public const int Port = 16021, StreamPort = 60222;

    /// <summary>
    /// Shape types that have no light of their own (controllers, connectors, Rhythm module).
    /// Guessed from Nanoleaf's published list; a missing panel here only means one LED too many on the canvas.
    /// </summary>
    private static readonly HashSet<int> Unlit = [1, 12, 16, 19, 20];

    private static string Base(string address) => $"http://{address}:{Port}/api/v1";

    /// <summary>A Nanoleaf answers the bare API with 401 (or 403) until it has a token.</summary>
    public static async Task<bool> IsNanoleafAsync(string address, CancellationToken ct)
    {
        try
        {
            using var r = await LightFinder.Http.GetAsync($"{Base(address)}/", ct);
            return r.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>The token, or null when the panels aren't in pairing mode (403).</summary>
    public static async Task<string?> PairAsync(string address, CancellationToken ct)
    {
        using var r = await LightFinder.Http.PostAsync($"{Base(address)}/new", null, ct);
        if (!r.IsSuccessStatusCode) return null;
        var body = await r.Content.ReadFromJsonAsync<JsonObject>(ct);
        return body?["auth_token"]?.GetValue<string>();
    }

    public static async Task<NanoleafInfo?> ReadInfoAsync(string address, string token, CancellationToken ct)
    {
        try
        {
            return ParseInfo(await LightFinder.Http.GetStringAsync($"{Base(address)}/{token}/", ct));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    internal static NanoleafInfo? ParseInfo(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root) return null;
            var positions = root["panelLayout"]?["layout"]?["positionData"]?.AsArray();
            if (positions is null) return null;
            var raw = positions.OfType<JsonObject>()
                .Select(p => (Id: p["panelId"]!.GetValue<int>(), X: p["x"]!.GetValue<double>(), Y: p["y"]!.GetValue<double>(),
                              Shape: p["shapeType"]?.GetValue<int>() ?? 0))
                .Where(p => !Unlit.Contains(p.Shape)).ToList();
            if (raw.Count == 0) return null;

            // Nanoleaf's y grows upwards; MyRGB's grows downwards. Keep the aspect ratio so a wide wall stays wide.
            double minX = raw.Min(p => p.X), maxX = raw.Max(p => p.X), minY = raw.Min(p => p.Y), maxY = raw.Max(p => p.Y);
            double span = Math.Max(1, Math.Max(maxX - minX, maxY - minY));
            double padX = (span - (maxX - minX)) / 2, padY = (span - (maxY - minY)) / 2;
            var panels = raw.Select(p => new NanoleafPanel(p.Id,
                (float)((p.X - minX + padX) / span), (float)(1 - (p.Y - minY + padY) / span))).ToList();

            return new NanoleafInfo(
                root["name"]?.GetValue<string>() is { Length: > 0 } n ? n : "Nanoleaf",
                root["model"]?.GetValue<string>() ?? "",
                root["serialNo"]?.GetValue<string>() ?? "",
                panels);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or NullReferenceException)
        {
            return null;
        }
    }

    /// <summary>The effect showing now, so it can be put back when MyRGB lets go.</summary>
    public static async Task<string?> SelectedEffectAsync(string address, string token, CancellationToken ct)
    {
        try
        {
            var name = JsonSerializer.Deserialize<string>(await LightFinder.Http.GetStringAsync($"{Base(address)}/{token}/effects/select", ct));
            return name is null || name.StartsWith('*') ? null : name; // "*Dynamic*", "*Solid*": nothing to go back to by name
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    public static async Task StartStreamingAsync(string address, string token, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["write"] = new JsonObject { ["command"] = "display", ["animType"] = "extControl", ["extControlVersion"] = "v2" },
        };
        using var r = await LightFinder.Http.PutAsync($"{Base(address)}/{token}/effects", Json(body), ct);
        r.EnsureSuccessStatusCode();
    }

    public static async Task SelectEffectAsync(string address, string token, string effect, CancellationToken ct)
    {
        using var r = await LightFinder.Http.PutAsync($"{Base(address)}/{token}/effects", Json(new JsonObject { ["select"] = effect }), ct);
    }

    /// <summary>
    /// One frame in the v2 stream: [panel count u16] then per panel [id u16, r, g, b, w, transition u16],
    /// big-endian, transition in tenths of a second (1 = as quick as it goes).
    /// </summary>
    public static int WriteFrame(Span<byte> buffer, IReadOnlyList<NanoleafPanel> panels, ReadOnlySpan<Rgb> colors)
    {
        BinaryPrimitives.WriteUInt16BigEndian(buffer, (ushort)panels.Count);
        int at = 2;
        for (int i = 0; i < panels.Count; i++)
        {
            var c = i < colors.Length ? colors[i] : Rgb.Black;
            BinaryPrimitives.WriteUInt16BigEndian(buffer[at..], (ushort)panels[i].Id);
            buffer[at + 2] = c.R;
            buffer[at + 3] = c.G;
            buffer[at + 4] = c.B;
            buffer[at + 5] = 0;
            BinaryPrimitives.WriteUInt16BigEndian(buffer[(at + 6)..], 1);
            at += 8;
        }
        return at;
    }

    /// <summary>A body with a plain Content-Length; the panels' small web server may not take a chunked one.</summary>
    private static StringContent Json(JsonNode body) => new(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");

    public static int FrameSize(int panels) => 2 + panels * 8;
}
