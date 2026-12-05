using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MyRGB.Core.Devices;
using MyRGB.Core.Effects;
using MyRGB.Core.Input;
using MyRGB.Core.Layout;
using MyRGB.Core.Presets;

namespace MyRGB.Core.Engine;

/// <summary>One rendered frame, for live previews. Colors[i] belongs to Devices[i].</summary>
public sealed record FrameSnapshot(IReadOnlyList<IRgbDevice> Devices, IReadOnlyList<Rgb[]> Colors);

/// <summary>
/// The render loop. Each frame it runs the active preset's effects over the canvas positions of
/// every LED, applies brightness and power, and pushes the result to each device.
/// </summary>
public sealed class LightingEngine : IDisposable
{
    /// <summary>Resend unchanged frames this often; some devices drop back to hardware mode if left idle.</summary>
    private const double KeepAliveSeconds = 1.0;
    private const double PreviewInterval = 1 / 30.0;

    private readonly DeviceManager _devices;
    private readonly EffectRegistry _effects;
    private readonly CanvasLayout _layout;
    private readonly ILogger _log;
    private readonly object _rebuildGate = new();

    private volatile RenderPlan _plan = RenderPlan.Empty;
    private volatile Preset? _preset;
    private volatile IReadOnlySet<string> _excluded = new HashSet<string>();
    private volatile bool _enabled = true;
    private volatile int _fps = 30;
    private double _brightness = 1;
    private Thread? _thread;
    private volatile bool _running;

    public LightingEngine(DeviceManager devices, EffectRegistry effects, CanvasLayout layout, ILogger<LightingEngine>? log = null)
    {
        _devices = devices;
        _effects = effects;
        _layout = layout;
        _log = log ?? NullLogger<LightingEngine>.Instance;
        _devices.DevicesChanged += (_, _) => Rebuild(keepEffects: true);
        _layout.Changed += (_, _) => Rebuild(keepEffects: true);
    }

    /// <summary>Raised about 30 times a second on the engine thread while anyone is listening.</summary>
    public event Action<FrameSnapshot>? FrameRendered;

    public Preset? ActivePreset => _preset;

    public int Fps
    {
        get => _fps;
        set => _fps = Math.Clamp(value, 5, 120);
    }

    /// <summary>Master brightness, 0..1.</summary>
    public double Brightness
    {
        get => Volatile.Read(ref _brightness);
        set => Volatile.Write(ref _brightness, Math.Clamp(value, 0, 1));
    }

    /// <summary>Master power. Off pushes black to every device but keeps the preset running.</summary>
    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    /// <summary>
    /// Off for now (Windows locked, asleep, night hours) without touching <see cref="Enabled"/>, so the
    /// user's own on/off choice is what gets saved, and what comes back when the hold ends.
    /// </summary>
    public bool HeldOff
    {
        get => _heldOff;
        set => _heldOff = value;
    }

    private volatile bool _heldOff;
    private bool Lit => _enabled && !_heldOff;
    private readonly Fade _fade = new();

    /// <summary>True when some device is playing <paramref name="effectId"/> right now (not just a preview of it).</summary>
    public bool Playing(string effectId) => _plan.Groups.Any(g => string.Equals(g.EffectId, effectId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Skip the fade on the next frame and go straight to black or full, e.g. just before the PC sleeps.</summary>
    public void SkipFade() => _fade.SnapNext = true;

    public void Activate(Preset preset)
    {
        _preset = preset;
        Rebuild(keepEffects: false);
    }

    /// <summary>Start the running effects over from their definitions, e.g. after an effect file was edited.</summary>
    public void RestartEffects() => Rebuild(keepEffects: false);

    /// <summary>Freeze the animation where it is. Devices keep showing the frozen frame.</summary>
    public bool Paused
    {
        get => _paused;
        set => _paused = value;
    }

    private volatile bool _paused;
    private volatile FlashRequest? _flash;

    /// <summary>
    /// Pulse some devices in one color for a while, over whatever is playing, so you can see which
    /// physical device is which. Null <paramref name="deviceIds"/> flashes everything. Works with
    /// the lights off, and replaces any flash already running.
    /// </summary>
    public void Flash(IEnumerable<string>? deviceIds, Rgb color, TimeSpan duration) =>
        _flash = new FlashRequest(
            deviceIds?.ToHashSet(StringComparer.OrdinalIgnoreCase), color,
            Environment.TickCount64, Environment.TickCount64 + (long)duration.TotalMilliseconds);

    public void StopFlash() => _flash = null;

    /// <summary>True while a flash is showing.</summary>
    public bool Flashing => _flash is { } f && Environment.TickCount64 < f.Until;

    /// <summary>Devices MyRGB leaves alone entirely (no frames sent), e.g. so vendor software can keep them.</summary>
    public IReadOnlySet<string> ExcludedDevices
    {
        get => _excluded;
        set
        {
            _excluded = new HashSet<string>(value, StringComparer.OrdinalIgnoreCase);
            Rebuild(keepEffects: true);
        }
    }

    /// <summary>
    /// Change settings on the running effect without restarting it, so animations (ripples, stars)
    /// keep their state while the user drags a slider. <paramref name="deviceId"/> null targets the
    /// preset's main effect; otherwise that device's override effect.
    /// </summary>
    public void UpdateLiveSettings(string? deviceId, EffectSettings settings)
    {
        var group = _plan.Groups.FirstOrDefault(g => g.Key == (deviceId ?? ""));
        if (group is null) return;
        var def = _effects.Find(group.EffectId);
        if (def is not null) group.Effect.Settings = def.Bind(settings);
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        _fade.SnapNext = true; // start at the saved brightness and power, not a fade from full
        Rebuild(keepEffects: true);
        _thread = new Thread(Run) { IsBackground = true, Name = "MyRGB render", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public void Stop()
    {
        _running = false;
        _thread?.Join(TimeSpan.FromSeconds(2));
        _thread = null;
    }

    public void Dispose() => Stop();

    private void Rebuild(bool keepEffects)
    {
        lock (_rebuildGate)
        {
            try
            {
                var excluded = _excluded;
                var devices = _devices.Devices.Where(d => !excluded.Contains(d.Id) && d.Leds.Count > 0).ToList();
                var old = _plan;
                // The old plan's outputs carry over either way: one may still be writing to its device.
                _plan = RenderPlan.Build(devices, _preset, _effects, _layout, old, keepEffects);
                // A new preset fades in over the old one; a device or layout change just carries on.
                if (!keepEffects && _running && old.Devices.Length > 0) _crossfade = new Crossfade(old);
                else if (!keepEffects) _crossfade = null;
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Building the render plan failed");
            }
        }
    }

    private void Run()
    {
        using var timer = HighResolutionTimer.Begin();
        var clock = Stopwatch.StartNew();
        double last = 0, nextPreview = 0, effectTime = 0;
        int failures = 0;

        while (_running)
        {
            double now = clock.Elapsed.TotalSeconds;
            double dt = Math.Clamp(now - last, 0, 0.25);
            _fade.Step(Lit, Brightness, dt); // real time, so fades finish even while paused
            last = now;
            // Effects see their own clock, which stands still while paused.
            if (_paused) dt = 0;
            effectTime += dt;
            var plan = _plan;

            try
            {
                var frame = new FrameContext(effectTime, dt);
                if (CrossfadeFor(plan, now) is { } from)
                {
                    from.Plan.Paint(frame);
                    plan.Paint(frame);
                    plan.BlendFrom(from.Plan, from.Progress);
                    plan.Finish(now, _fade.Lit, _fade.Level, CurrentFlash(), _log, blended: true);
                }
                else plan.Render(frame, now, _fade.Lit, _fade.Level, CurrentFlash(), _log);
                failures = 0;
            }
            catch (Exception ex)
            {
                if (failures++ % 300 == 0) _log.LogError(ex, "Frame failed");
            }

            if (FrameRendered is { } preview && now >= nextPreview)
            {
                nextPreview = now + PreviewInterval;
                try { preview(new FrameSnapshot(plan.Devices, plan.Colors.Select(c => (Rgb[])c.Clone()).ToArray())); }
                catch (Exception ex) { _log.LogWarning(ex, "Preview listener failed"); }
            }

            double sleep = 1.0 / _fps - (clock.Elapsed.TotalSeconds - now);
            if (sleep > 0) Thread.Sleep(TimeSpan.FromSeconds(sleep));
        }
    }

    internal void RenderFrame(RenderPlan plan, double time, double dt) =>
        plan.Render(new FrameContext(time, dt), time, Lit, Brightness, CurrentFlash(), _log);

    /// <summary>How long switching presets takes to blend from the old look to the new.</summary>
    public const double CrossfadeSeconds = 0.8;

    private sealed class Crossfade(RenderPlan from)
    {
        public RenderPlan Plan { get; } = from;
        public double Start { get; set; } = double.NaN;
        public double Progress { get; set; }
    }

    private volatile Crossfade? _crossfade;

    /// <summary>The crossfade to draw this frame, or null once it is over or no longer fits the plan (devices changed).</summary>
    private Crossfade? CrossfadeFor(RenderPlan plan, double now)
    {
        if (_crossfade is not { } c) return null;
        if (double.IsNaN(c.Start)) c.Start = now;
        c.Progress = (now - c.Start) / CrossfadeSeconds;
        if (c.Progress >= 1 || !c.Plan.Devices.SequenceEqual(plan.Devices))
        {
            _crossfade = null;
            return null;
        }
        return c;
    }

    /// <summary>The flash to show this frame, with its pulse level (0.25..1), or null.</summary>
    private (FlashRequest Request, double Level)? CurrentFlash()
    {
        if (_flash is not { } f) return null;
        long now = Environment.TickCount64;
        if (now >= f.Until)
        {
            _flash = null;
            return null;
        }
        // Two pulses a second, starting bright so the first frame is obvious.
        double phase = (now - f.Start) / 1000.0 * 2;
        return (f, 0.25 + 0.75 * (0.5 + 0.5 * Math.Cos(phase * Math.Tau)));
    }

    internal sealed record FlashRequest(IReadOnlySet<string>? DeviceIds, Rgb Color, long Start, long Until)
    {
        public bool Includes(string deviceId) => DeviceIds is null || DeviceIds.Contains(deviceId);
    }

    /// <summary>
    /// Everything the loop needs for one preset on one set of devices, precomputed so a frame does
    /// no allocation. Rebuilt (and swapped atomically) when the preset, devices, or layout change.
    /// </summary>
    internal sealed class RenderPlan
    {
        public static readonly RenderPlan Empty = new([], [], [], [], []);

        private RenderPlan(IRgbDevice[] devices, Rgb[][] colors, bool[] off, DeviceOutput[] outputs, Group[] groups)
        {
            Devices = devices;
            Colors = colors;
            Off = off;
            Outputs = outputs;
            Groups = groups;
        }

        public IRgbDevice[] Devices { get; }
        public Rgb[][] Colors { get; }
        public bool[] Off { get; }
        public DeviceOutput[] Outputs { get; }
        public Group[] Groups { get; }

        /// <param name="previous">The plan this one replaces. Its per-device outputs are kept, so a device still busy
        /// with the last frame isn't sent a second one alongside it (a preset switch used to do that).</param>
        /// <param name="keepEffects">Carry on with <paramref name="previous"/>'s running effects; false starts them afresh.</param>
        public static RenderPlan Build(
            IReadOnlyList<IRgbDevice> devices, Preset? preset, EffectRegistry effects, CanvasLayout layout, RenderPlan? previous,
            bool keepEffects = true)
        {
            if (preset is null || devices.Count == 0) return Empty;

            var overrides = preset.Overrides.ToDictionary(o => o.DeviceId, StringComparer.OrdinalIgnoreCase);
            var colors = new Rgb[devices.Count][];
            var off = new bool[devices.Count];
            var outputs = new DeviceOutput[devices.Count];
            var members = new Dictionary<string, (string EffectId, Dictionary<string, string> Settings, List<(int Device, LedPoint[] Points)> Devices)>();

            for (int i = 0; i < devices.Count; i++)
            {
                var d = devices[i];
                colors[i] = new Rgb[d.Leds.Count];
                int prev = previous is null ? -1 : Array.IndexOf(previous.Devices, d);
                outputs[i] = prev >= 0 && previous!.Outputs[prev].LedCount == d.Leds.Count ? previous.Outputs[prev] : new DeviceOutput(d.Leds.Count);

                string key = "";
                string effectId = preset.EffectId;
                var settings = preset.Settings;
                if (overrides.TryGetValue(d.Id, out var ov))
                {
                    if (ov.Off) { off[i] = true; continue; }
                    if (ov.EffectId is { } oid && effects.Find(oid) is not null)
                    {
                        key = d.Id;
                        effectId = oid;
                        settings = ov.Settings;
                    }
                }

                var p = layout.GetOrCreate(d);
                bool turned = p.Turns(d.Leds);
                var points = d.Leds
                    .Select(l =>
                    {
                        var (x, y) = p.Map(l, turned);
                        // Within the device, the line runs the way the box does, like on the canvas.
                        return new LedPoint((float)x, (float)y)
                        {
                            LocalX = turned ? l.Y : l.X, LocalY = turned ? l.X : l.Y,
                            Key = d.Type is DeviceType.Keyboard or DeviceType.Keypad ? KeyNames.FromLedName(l.Name) : null,
                        };
                    })
                    .ToArray();

                if (!members.TryGetValue(key, out var m))
                    members[key] = m = (effectId, settings, []);
                m.Devices.Add((i, points));
            }

            var groups = new List<Group>();
            foreach (var (key, m) in members)
            {
                var def = effects.Find(m.EffectId);
                if (def is null) continue;
                var reuse = keepEffects ? previous?.Groups.FirstOrDefault(g => g.Key == key && g.EffectId == m.EffectId) : null;
                var effect = reuse?.Effect ?? def.Create(new EffectSettings(m.Settings));
                groups.Add(new Group(key, m.EffectId, effect, m.Devices));
            }

            return new RenderPlan([.. devices], colors, off, outputs, [.. groups]);
        }

        public void Render(in FrameContext frame, bool enabled, double brightness, ILogger log) =>
            Render(frame, frame.Time, enabled, brightness, null, log);

        /// <param name="now">Wall-clock seconds, for keep-alive resends; frame.Time stops while paused.</param>
        public void Render(in FrameContext frame, double now, bool enabled, double brightness,
            (FlashRequest Request, double Level)? flash, ILogger log)
        {
            if (enabled) Paint(frame);
            Finish(now, enabled, brightness, flash, log);
        }

        /// <summary>Run the effects into <see cref="Colors"/>; nothing is sent.</summary>
        public void Paint(in FrameContext frame)
        {
            foreach (var g in Groups)
            {
                g.Effect.Render(frame, g.Points, g.Buffer);
                for (int k = 0; k < g.Targets.Length; k++)
                    Colors[g.Targets[k].Device][g.Targets[k].Led] = g.Buffer[k];
            }
        }

        /// <summary>
        /// Mix <paramref name="from"/>'s painted colors into this plan's, <paramref name="t"/> of the way to this one
        /// (0 = all old, 1 = all new). Devices switched off by either preset count as black, so they fade too.
        /// Both plans must list the same devices in the same order.
        /// </summary>
        public void BlendFrom(RenderPlan from, double t)
        {
            t = Math.Clamp(t, 0, 1);
            // Ease in and out, so the change starts and settles gently.
            t = t * t * (3 - 2 * t);
            for (int i = 0; i < Devices.Length; i++)
            {
                var c = Colors[i];
                var old = from.Colors[i];
                for (int k = 0; k < c.Length; k++)
                    c[k] = Rgb.Lerp(from.Off[i] ? Rgb.Black : old[k], Off[i] ? Rgb.Black : c[k], t);
            }
        }

        /// <summary>Apply power, per-device off, brightness and any flash, then send.</summary>
        /// <param name="blended">The colors came from <see cref="BlendFrom"/>, which has already dealt with devices switched off.</param>
        public void Finish(double now, bool enabled, double brightness,
            (FlashRequest Request, double Level)? flash, ILogger log, bool blended = false)
        {
            for (int i = 0; i < Devices.Length; i++)
            {
                var c = Colors[i];
                if (flash is { } f && f.Request.Includes(Devices[i].Id))
                    Array.Fill(c, f.Request.Color.Scale(f.Level));
                else if (!enabled || (Off[i] && !blended) || brightness <= 0) Array.Fill(c, Rgb.Black);
                else if (brightness < 0.999)
                    for (int k = 0; k < c.Length; k++) c[k] = c[k].Scale(brightness);

                Outputs[i].Push(Devices[i], c, now, log);
            }
        }
    }

    internal sealed class Group
    {
        public Group(string key, string effectId, Effect effect, List<(int Device, LedPoint[] Points)> devices)
        {
            Key = key;
            EffectId = effectId;
            Effect = effect;
            Points = devices.SelectMany(d => d.Points).ToArray();
            Targets = devices.SelectMany(d => Enumerable.Range(0, d.Points.Length).Select(led => (d.Device, led))).ToArray();
            Buffer = new Rgb[Points.Length];
        }

        /// <summary>"" for the preset's main effect, or the device id of an override.</summary>
        public string Key { get; }
        public string EffectId { get; }
        public Effect Effect { get; }
        public LedPoint[] Points { get; }
        public (int Device, int Led)[] Targets { get; }
        public Rgb[] Buffer { get; }
    }

    /// <summary>Per-device send state: skip unchanged frames and never queue behind a slow device.</summary>
    internal sealed class DeviceOutput(int ledCount)
    {
        private readonly Rgb[] _sent = new Rgb[ledCount];

        public int LedCount => _sent.Length;
        private double _sentAt = double.NegativeInfinity;
        private Task? _inflight;
        private bool _loggedFailure;

        public void Push(IRgbDevice device, Rgb[] colors, double now, ILogger log)
        {
            if (_inflight is { IsCompleted: false }) return; // device is still busy: drop this frame
            if (_inflight is { IsFaulted: true } && !_loggedFailure)
            {
                _loggedFailure = true;
                Disconnects.Warn(log, _inflight.Exception, "Writing to {Device} failed", device.Name);
            }
            // Working again: the next failure (tomorrow's USB drop, say) is news and gets logged.
            else if (_inflight is { IsCompletedSuccessfully: true }) _loggedFailure = false;

            if (colors.AsSpan().SequenceEqual(_sent) && now - _sentAt < KeepAliveSeconds) return;
            colors.CopyTo(_sent, 0);
            _sentAt = now;

            try
            {
                var pending = device.ApplyAsync(_sent);
                if (pending.IsCompletedSuccessfully) _loggedFailure = false;
                _inflight = pending.IsCompletedSuccessfully ? null : pending.AsTask();
            }
            catch (Exception ex)
            {
                if (!_loggedFailure) Disconnects.Warn(log, ex, "Writing to {Device} failed", device.Name);
                _loggedFailure = true;
            }
        }
    }
}
