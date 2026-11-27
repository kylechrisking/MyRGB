using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MyRGB.Core;

namespace MyRGB.Api;

/// <summary>
/// A small HTTP API on localhost so other local tools (the Stream Deck plugin, scripts, hotkeys)
/// can drive the lights. Built on HttpListener so the app needs only the base .NET runtime.
/// Bound to "localhost" only: nothing is reachable from the network.
/// </summary>
/// <remarks>
/// GET  /api/state                      power, brightness, active preset
/// GET  /api/presets                    every preset with a color swatch
/// GET  /api/devices                    connected devices
/// POST /api/devices/rescan             look for devices again (OpenRGB too); the list updates over a few seconds
/// POST /api/presets/{id}/activate
/// POST /api/presets/next | /previous
/// POST /api/power        {"on": true}  empty body toggles; {"on": false, "minutes": 30} turns off for a while
/// POST /api/brightness   {"value": 0.8} or {"delta": -0.1}
/// GET  /api/monitors                 monitor brightness over DDC/CI, 0..100
/// POST /api/monitors     {"value": 60} or {"delta": -10}
/// GET  /api/events                     server-sent events, one "state" event per change
/// POST /api/app/show                   bring the desktop window to the front
/// GET  /api/wallpaper                  MyRGB's desktop wallpaper: on, source (lights, preset, picture, video), preset id
/// POST /api/wallpaper    {"on": true, "source": "preset", "presetId": "lava-lamp"} or {"source": "video", "video": "C:\path.mp4"}; any subset, empty body toggles
/// Every POST must carry an "X-MyRGB" header (any value).
/// </remarks>
public sealed class LocalApiServer : IAsyncDisposable
{
    public const int DefaultPort = 6743;

    /// <summary>Required on every POST (any value).</summary>
    public const string ClientHeader = "X-MyRGB";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly ILightingController _lights;
    private readonly Action? _showWindow;
    private readonly ILogger _log;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private Task _loop = Task.CompletedTask;

    /// <param name="showWindow">Called by POST /api/app/show; a second app instance uses it to surface the first.</param>
    public LocalApiServer(ILightingController lights, int port = DefaultPort, ILogger? log = null, Action? showWindow = null)
    {
        _lights = lights;
        _showWindow = showWindow;
        _log = log ?? NullLogger.Instance;
        Port = port;
        // "localhost" prefixes need no URL ACL, so this works without admin.
        _listener.Prefixes.Add($"http://localhost:{port}/");
    }

    /// <summary>Monitor brightness for /api/monitors; null answers that no monitor control is set up.</summary>
    public IMonitorBrightness? Monitors { get; set; }

    /// <summary>Looks for devices again, as the Devices page's Scan again does. Null: the route answers 404.</summary>
    public Func<Task>? Rescan { get; set; }

    /// <summary>Reads MyRGB's wallpaper settings for /api/wallpaper. Null: the route answers 404.</summary>
    public Func<WallpaperState>? Wallpaper { get; set; }

    /// <summary>Changes them; returns the new state.</summary>
    public Func<WallpaperRequest?, WallpaperState>? SetWallpaper { get; set; }

    public int Port { get; }
    public string BaseUrl => $"http://localhost:{Port}/api";

    public Task StartAsync(CancellationToken ct = default)
    {
        _listener.Start();
        _loop = Task.Run(AcceptLoopAsync, CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch (Exception) when (_cts.IsCancellationRequested || !_listener.IsListening) { return; }
            catch (HttpListenerException ex) { _log.LogWarning(ex, "API accept failed"); continue; }

            _ = Task.Run(() => HandleAsync(ctx));
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        try
        {
            string path = req.Url!.AbsolutePath.TrimEnd('/');
            string method = req.HttpMethod;

            if (method == "GET" && path == "/api/events")
            {
                await StreamEventsAsync(res);
                return;
            }

            // A custom header can't be sent cross-site without a CORS preflight (which we never approve),
            // so web pages open in a browser can't drive the lights. Local tools just add the header.
            if (method != "GET" && req.Headers[ClientHeader] is null)
            {
                await WriteJson(res, 403, new { error = $"Send the '{ClientHeader}' header with POST requests." });
                return;
            }

            object? result = (method, path) switch
            {
                ("GET", "/api/state") => _lights.State,
                ("GET", "/api/presets") => _lights.GetPresets(),
                ("GET", "/api/devices") => _lights.GetDevices(),
                ("POST", "/api/presets/next") => Do(() => _lights.StepPreset(1)),
                ("POST", "/api/presets/previous") => Do(() => _lights.StepPreset(-1)),
                ("POST", "/api/power") => Power(await ReadBody<PowerRequest>(req)),
                ("POST", "/api/brightness") => Brightness(await ReadBody<BrightnessRequest>(req)),
                ("GET", "/api/monitors") => MonitorState(),
                ("POST", "/api/monitors") => SetMonitors(await ReadBody<MonitorRequest>(req)),
                ("POST", "/api/app/show") => Do(() => _showWindow?.Invoke()),
                ("POST", "/api/pause") => Pause(await ReadBody<PauseRequest>(req)),
                ("POST", "/api/presets/shuffle") => Do(_lights.Shuffle),
                ("POST", "/api/flash") => Do(() => _lights.Flash(null)),
                ("POST", "/api/devices/rescan") when Rescan is { } rescan => Do(() => _ = rescan()),
                ("GET", "/api/wallpaper") when Wallpaper is { } wallpaper => wallpaper(),
                ("POST", "/api/wallpaper") when SetWallpaper is { } setWallpaper => setWallpaper(await ReadBody<WallpaperRequest>(req)),
                ("POST", _) when path.StartsWith("/api/devices/") && path.EndsWith("/flash") =>
                    FlashDevice(Uri.UnescapeDataString(path["/api/devices/".Length..^"/flash".Length])),
                ("POST", _) when path.StartsWith("/api/presets/") && path.EndsWith("/activate") =>
                    Activate(Uri.UnescapeDataString(path["/api/presets/".Length..^"/activate".Length])),
                _ => NotFound.Instance,
            };

            if (result is NotFound nf)
                await WriteJson(res, 404, new { error = nf.Message ?? $"No route {method} {path}" });
            else
                await WriteJson(res, 200, result);
        }
        catch (JsonException ex)
        {
            await WriteJson(res, 400, new { error = ex.Message });
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "API request {Method} {Path} failed", req.HttpMethod, req.Url?.AbsolutePath);
            try { await WriteJson(res, 500, new { error = ex.Message }); } catch { /* client gone */ }
        }
    }

    private LightingState Do(Action action)
    {
        action();
        return _lights.State;
    }

    private object Activate(string id) =>
        _lights.ActivatePreset(id) ? _lights.State : new NotFound($"No preset '{id}'.");

    private object FlashDevice(string id) =>
        _lights.Flash(id) ? _lights.State : new NotFound($"No device '{id}'.");

    private LightingState Pause(PauseRequest? body)
    {
        _lights.SetPaused(body?.Paused ?? !_lights.State.Paused);
        return _lights.State;
    }

    private LightingState Power(PowerRequest? body)
    {
        if (body is { On: false, Minutes: > 0 and <= 24 * 60 } timed)
            _lights.TurnOffUntil(DateTime.Now.AddMinutes(timed.Minutes.Value));
        else
            _lights.SetEnabled(body?.On ?? !_lights.State.Enabled);
        return _lights.State;
    }

    private MonitorsState MonitorState() =>
        Monitors is { Available: true } m ? new(true, m.Level, m.Monitors) : new(false, 0, []);

    private MonitorsState SetMonitors(MonitorRequest? body)
    {
        if (Monitors is { Available: true } m)
            m.SetLevel(MonitorLevels.Clamp(body?.Value ?? m.Level + (body?.Delta ?? 0)));
        return MonitorState();
    }

    private LightingState Brightness(BrightnessRequest? body)
    {
        double target = body?.Value ?? _lights.State.Brightness + (body?.Delta ?? 0);
        _lights.SetBrightness(Math.Clamp(target, 0, 1));
        return _lights.State;
    }

    private async Task StreamEventsAsync(HttpListenerResponse res)
    {
        res.ContentType = "text/event-stream";
        res.Headers["Cache-Control"] = "no-cache";
        res.SendChunked = true;
        var changed = new SemaphoreSlim(0);
        void OnChange(object? s, EventArgs e) => changed.Release();
        _lights.StateChanged += OnChange;
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var bytes = Encoding.UTF8.GetBytes($"event: state\ndata: {JsonSerializer.Serialize(_lights.State, Json)}\n\n");
                await res.OutputStream.WriteAsync(bytes, _cts.Token);
                await res.OutputStream.FlushAsync(_cts.Token);
                // Wake on change, or every 15 s as a keep-alive.
                await changed.WaitAsync(TimeSpan.FromSeconds(15), _cts.Token);
                while (changed.CurrentCount > 0) changed.Wait(0);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpListenerException or IOException) { /* client left */ }
        finally
        {
            _lights.StateChanged -= OnChange;
            try { res.Close(); } catch { }
        }
    }

    private static async Task<T?> ReadBody<T>(HttpListenerRequest req) where T : class
    {
        if (!req.HasEntityBody) return null;
        // Every request body is a tiny JSON object; refuse anything big rather than buffer it.
        const int MaxBody = 16 * 1024;
        if (req.ContentLength64 > MaxBody) throw new JsonException("Request body too large.");
        using var reader = new StreamReader(req.InputStream, req.ContentEncoding);
        var buffer = new char[MaxBody + 1];
        int read = 0, n;
        while (read < buffer.Length && (n = await reader.ReadAsync(buffer.AsMemory(read))) > 0) read += n;
        if (read > MaxBody) throw new JsonException("Request body too large.");
        var text = new string(buffer, 0, read);
        return string.IsNullOrWhiteSpace(text) ? null : JsonSerializer.Deserialize<T>(text, Json);
    }

    private static async Task WriteJson(HttpListenerResponse res, int status, object? body)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body, Json);
        res.StatusCode = status;
        res.ContentType = "application/json; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }

    public sealed record PowerRequest(bool? On, double? Minutes = null);
    public sealed record BrightnessRequest(double? Value, double? Delta);
    public sealed record MonitorRequest(int? Value, int? Delta);
    public sealed record MonitorsState(bool Available, int Level, IReadOnlyList<string> Monitors);
    public sealed record PauseRequest(bool? Paused);
    /// <param name="Web">An https address (or .html file) to show; pair it with source "web".</param>
    /// <param name="Next">True moves the playlist on to its next item.</param>
    public sealed record WallpaperRequest(bool? On, string? Source, string? PresetId, string? Video = null, string? Web = null, bool? Next = null);
    /// <param name="Showing">What is on screen right now: for a playlist, its current item.</param>
    public sealed record WallpaperState(bool On, string Source, string? PresetId, string? Picture, string? Video = null, string? Web = null, string? Showing = null);

    private sealed record NotFound(string? Message)
    {
        public static readonly NotFound Instance = new((string?)null);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); _listener.Close(); } catch (ObjectDisposedException) { }
        try { await _loop; } catch { }
        _cts.Dispose();
    }
}
