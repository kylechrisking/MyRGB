using MyRGB.Core;
using MyRGB.Core.Devices;
using MyRGB.Core.Effects;
using MyRGB.Core.Engine;
using MyRGB.Core.Input;
using MyRGB.Core.Layout;
using MyRGB.Core.Presets;

namespace MyRGB.Tests;

/// <summary>
/// Typing effects and painted keys. All in one class because <see cref="KeyboardFeed"/> is shared,
/// and tests in one class run one at a time.
/// </summary>
public class TypingTests
{
    [Theory]
    [InlineData("Key: A", "a")]
    [InlineData("Key: Left Shift", "left shift")]
    [InlineData("Key: Number Pad 7", "num 7")]
    [InlineData("Key: Number Pad Enter", "num enter")]
    [InlineData("Key: Escape", "esc")]
    [InlineData("Key: Left Control", "left ctrl")]
    [InlineData("Key: Left Windows", "left win")]
    [InlineData("Key: Up Arrow", "up")]
    [InlineData("Key: \\ (ANSI)", "\\")]
    [InlineData("Key: #", "\\")]
    [InlineData("Key: \\ (ISO)", "iso \\")]
    [InlineData("Key: =", "=")]
    [InlineData("Key: Number Lock", "num lock")]
    [InlineData("Num /", "num /")]
    [InlineData("Esc", "esc")]
    [InlineData("Print Screen", "print screen")]
    [InlineData("Logo", null)]
    [InlineData("Light Bar 3", null)]
    [InlineData("", null)]
    public void Led_names_match_keys(string led, string? key) => Assert.Equal(key, KeyNames.FromLedName(led));

    [Theory]
    [InlineData(0x1E, false, "a")]
    [InlineData(0x1C, false, "enter")]
    [InlineData(0x1C, true, "num enter")]
    [InlineData(0x1D, true, "right ctrl")]
    [InlineData(0x48, false, "num 8")]
    [InlineData(0x48, true, "up")]
    [InlineData(0x2A, true, null)] // the made-up shift some keys send
    [InlineData(0x3B, false, "f1")]
    [InlineData(0x44, false, "f10")]
    [InlineData(0x57, false, "f11")]
    public void Scan_codes_match_keys(int code, bool extended, string? key) => Assert.Equal(key, KeyNames.FromScanCode(code, extended));

    [Fact]
    public void Every_corsair_key_name_is_known()
    {
        var unknown = MyRGB.Providers.Corsair.VanguardPro96Layout.Keys.Select(k => k.Name)
            .Where(n => !n.StartsWith("Extra", StringComparison.Ordinal)) // not keys: unknown lights above the F row
            .Where(n => KeyNames.FromLedName(n) is null).ToList();
        Assert.Empty(unknown);
    }

    [Fact]
    public void Every_standard_key_has_a_scan_code_or_is_fn()
    {
        var reachable = new HashSet<string> { "fn", "pause" };
        for (int c = 0; c < 0x80; c++)
        {
            if (KeyNames.FromScanCode(c, false) is { } a) reachable.Add(a);
            if (KeyNames.FromScanCode(c, true) is { } b) reachable.Add(b);
        }
        Assert.All(KeyNames.Standard, k => Assert.Contains(k.Name, reachable));
    }

    [Fact]
    public void Feed_hands_each_press_over_once()
    {
        long since = 0;
        var buffer = new KeyPress[64];
        while (KeyboardFeed.Read(ref since, buffer) == buffer.Length) { }
        KeyboardFeed.Publish("a");
        KeyboardFeed.Publish("b");
        Assert.Equal(["a", "b"], buffer.AsSpan(0, KeyboardFeed.Read(ref since, buffer)).ToArray().Select(p => p.Key));
        Assert.Equal(0, KeyboardFeed.Read(ref since, buffer));
        Assert.True(KeyboardFeed.Wanted(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void Feed_keeps_only_the_latest_presses()
    {
        long since = 0;
        var buffer = new KeyPress[64];
        while (KeyboardFeed.Read(ref since, buffer) == buffer.Length) { }
        for (int i = 0; i < 100; i++) KeyboardFeed.Publish(i % 2 == 0 ? "a" : "b");
        int n = KeyboardFeed.Read(ref since, buffer);
        Assert.Equal(64, n);
        Assert.Equal(0, KeyboardFeed.Read(ref since, buffer));
    }

    [Fact]
    public void Key_glow_lights_the_pressed_key_and_fades()
    {
        var (leds, a) = Board();
        var output = new Rgb[leds.Length];
        var effect = Create("key-glow", new() { ["color"] = "#FFFFFF", ["background"] = "#000000" });

        effect.Render(new FrameContext(0, 0.03), leds, output);
        Assert.All(output, c => Assert.Equal(Rgb.Black, c));

        KeyboardFeed.Publish("a");
        effect.Render(new FrameContext(0.03, 0.03), leds, output);
        Assert.Equal(Rgb.White, output[a]);
        Assert.Equal(Rgb.Black, output[a + 1]);

        for (int f = 0; f < 60; f++) effect.Render(new FrameContext(0.06 + f * 0.03, 0.03), leds, output);
        Assert.Equal(Rgb.Black, output[a]);
    }

    [Fact]
    public void Typing_started_before_the_effect_is_ignored()
    {
        var (leds, a) = Board();
        var output = new Rgb[leds.Length];
        KeyboardFeed.Publish("a");
        var effect = Create("key-glow", new() { ["background"] = "#000000" });
        effect.Render(new FrameContext(0, 0.03), leds, output);
        Assert.Equal(Rgb.Black, output[a]);
    }

    [Fact]
    public void Ripples_spread_from_the_pressed_key()
    {
        var (leds, a) = Board();
        var output = new Rgb[leds.Length];
        var effect = Create("key-ripples", new() { ["color"] = "#00FF00", ["background"] = "#000000", ["speed"] = "5", ["reach"] = "10" });
        effect.Render(new FrameContext(0, 0.03), leds, output);
        KeyboardFeed.Publish("a");
        effect.Render(new FrameContext(0.03, 0.03), leds, output);
        Assert.True(output[a].G > 200, "the pressed key flashes");

        // A while later the ring has moved on: the key is dark and something further away is lit.
        bool far = false;
        for (int f = 2; f < 20; f++)
        {
            effect.Render(new FrameContext(f * 0.03, 0.03), leds, output);
            for (int i = 0; i < leds.Length; i++)
                if (output[i].G > 50 && Math.Abs(leds[i].X - leds[a].X) > 0.1) far = true;
        }
        Assert.True(far);
        Assert.True(output[a].G < 50);
    }

    [Fact]
    public void Heatmap_warms_used_keys_and_cools_them()
    {
        var (leds, a) = Board();
        var output = new Rgb[leds.Length];
        var effect = Create("typing-heatmap", new() { ["warm"] = "10", ["cool"] = "5" });
        effect.Render(new FrameContext(0, 0.03), leds, output);
        var cold = output[a];
        for (int i = 0; i < 10; i++) KeyboardFeed.Publish("a");
        effect.Render(new FrameContext(0.03, 0.03), leds, output);
        Assert.NotEqual(cold, output[a]);
        Assert.Equal(cold, output[a + 1]);

        for (int f = 0; f < 400; f++) effect.Render(new FrameContext(0.06 + f * 0.03, 0.03), leds, output);
        Assert.Equal(cold, output[a]);
    }

    [Fact]
    public void Painted_keys_show_their_colors()
    {
        var (leds, a) = Board();
        var output = new Rgb[leds.Length];
        var keys = KeyColors.Format([new("a", new Rgb(255, 0, 0)), new("=", new Rgb(0, 0, 255))]);
        var effect = Create("painted-keys", new() { ["keys"] = keys, ["base"] = "#101010" });
        effect.Render(new FrameContext(0, 0.03), leds, output);
        Assert.Equal(new Rgb(255, 0, 0), output[a]);
        Assert.Equal(new Rgb(16, 16, 16), output[a + 1]);
        Assert.Equal(new Rgb(16, 16, 16), output[^1]); // the logo isn't a key
    }

    [Fact]
    public void Key_colors_round_trip_awkward_key_names()
    {
        var colors = new Dictionary<string, Rgb> { ["="] = new(1, 2, 3), [";"] = new(4, 5, 6), ["left shift"] = new(7, 8, 9), ["|"] = new(0, 0, 0) };
        var back = KeyColors.Parse(KeyColors.Format(colors));
        Assert.Equal(new Rgb(1, 2, 3), back["="]);
        Assert.Equal(new Rgb(4, 5, 6), back[";"]);
        Assert.Equal(new Rgb(7, 8, 9), back["left shift"]);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("#ZZZZZZ a|#FF0000|| |#00FF00")]
    [InlineData("#FF0000 this key name is far too long to be a real key")]
    public void Key_colors_ignore_junk(string text) => Assert.Empty(KeyColors.Parse(text));

    [Fact]
    public void Engine_tells_effects_which_led_is_which_key()
    {
        var kb = new Keyboard();
        var preset = new Preset
        {
            Id = "t", Name = "t", EffectId = "painted-keys",
            Settings = new() { ["keys"] = "#FF0000 a", ["base"] = "#000000" },
        };
        var plan = LightingEngine.RenderPlan.Build([kb], preset, EffectRegistry.CreateDefault(), new CanvasLayout(), null);
        plan.Render(new FrameContext(0, 0.03), enabled: true, brightness: 1, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        Assert.Equal([Rgb.Black, new Rgb(255, 0, 0), Rgb.Black], kb.Last);
    }

    [Theory]
    [InlineData("key-glow")]
    [InlineData("key-ripples")]
    [InlineData("typing-heatmap")]
    [InlineData("painted-keys")]
    public void Thumbnails_show_something_without_a_keyboard(string id)
    {
        var effect = Create(id, []);
        const int cols = 33, rows = 10;
        var points = new LedPoint[cols * rows];
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                points[r * cols + c] = LedPoint.Whole((c + 0.5f) / cols, (r + 0.5f) / rows);
        var colors = new Rgb[points.Length];
        long best = 0;
        for (double t = 0; t <= 4; t += 1 / 15.0)
        {
            using (KeyboardFeed.Pretend(t)) effect.Render(new FrameContext(t, 1 / 15.0), points, colors);
            best = Math.Max(best, colors.Sum(c => (long)c.R + c.G + c.B));
        }
        // Brighter than a plain dim background alone.
        Assert.True(best > 6000, $"{id}: brightest frame summed to {best}");
    }

    private static Effect Create(string id, Dictionary<string, string> settings) =>
        EffectRegistry.CreateDefault().Find(id)!.Create(new EffectSettings(settings));

    /// <summary>A row of ten keys and a logo; returns the points and where "a" is.</summary>
    private static (LedPoint[] Leds, int A) Board()
    {
        string[] keys = ["`", "a", "s", "d", "f", "g", "h", "j", "k", "l"];
        var leds = keys.Select((k, i) => new LedPoint(0.1f + i * 0.08f, 0.5f) { Key = k })
            .Append(new LedPoint(0.95f, 0.9f))
            .ToArray();
        return (leds, 1);
    }

    private sealed class Keyboard : IRgbDevice
    {
        public string Id => "kb";
        public string Name => "Keyboard";
        public string Vendor => "Test";
        public DeviceType Type => DeviceType.Keyboard;
        public string ProviderId => "fake";
        public string? HardwareKey => null;
        public IReadOnlyList<LedInfo> Leds { get; } = [new("Key: Escape", 0, 0), new("Key: A", 0.5f, 0.5f), new("Logo", 1, 1)];
        public IReadOnlyList<ZoneInfo> Zones => [];
        public Rgb[]? Last { get; private set; }

        public ValueTask ApplyAsync(ReadOnlyMemory<Rgb> colors, CancellationToken ct = default)
        {
            Last = colors.ToArray();
            return ValueTask.CompletedTask;
        }
    }
}
