using MyRGB.Core.Input;

namespace MyRGB.Core.Effects.BuiltIn;

/// <summary>
/// Effects that react to the keyboard. Each keeps its own place in <see cref="KeyboardFeed"/> and, for
/// every new press, finds the LEDs under that key. A thumbnail's made-up presses have a spot on the
/// canvas instead, and light whatever is near it.
/// </summary>
internal abstract class TypingEffect : StatefulEffect
{
    /// <summary>The canvas is 16:9, so a step down is shorter than the same step across.</summary>
    protected const float Squash = 9f / 16f;

    private const float NearPress = 0.05f;

    private long _since = -1;
    private readonly KeyPress[] _presses = new KeyPress[64];

    /// <summary>The presses since the last frame. The first frame only starts the cursor, so old typing doesn't replay.</summary>
    protected ReadOnlySpan<KeyPress> NewPresses()
    {
        long since = Math.Max(0, _since);
        int n = KeyboardFeed.Read(ref since, _presses);
        if (_since < 0)
        {
            // Skip anything typed before this effect started.
            while (n == _presses.Length) n = KeyboardFeed.Read(ref since, _presses);
            n = 0;
        }
        _since = since;
        return _presses.AsSpan(0, n);
    }

    /// <summary>True for the LEDs a press lights: the ones under its key, or for a made-up press, the ones near it.</summary>
    protected static bool Hits(in LedPoint led, in KeyPress press)
    {
        if (!press.HasPosition) return led.Key is { } k && k == press.Key;
        float dx = led.X - press.X, dy = (led.Y - press.Y) * Squash;
        return dx * dx + dy * dy < NearPress * NearPress;
    }

    /// <summary>Where a press is on the canvas: the middle of its LEDs. False when no LED is under that key.</summary>
    protected static bool Locate(ReadOnlySpan<LedPoint> leds, in KeyPress press, out float x, out float y)
    {
        if (press.HasPosition) { x = press.X; y = press.Y; return true; }
        float sx = 0, sy = 0;
        int n = 0;
        foreach (var led in leds)
        {
            if (!Hits(led, press)) continue;
            sx += led.X; sy += led.Y; n++;
        }
        x = n > 0 ? sx / n : 0;
        y = n > 0 ? sy / n : 0;
        return n > 0;
    }
}

internal sealed class KeyGlowEffect : TypingEffect
{
    public static readonly EffectDefinition Definition = new(
        "key-glow", "Key Glow", "Each key lights up as you press it, then fades away.", "Typing",
        [
            new ColorParameter("color", "Key color", new Rgb(255, 255, 255)),
            new ColorParameter("background", "Background", new Rgb(0, 16, 40)),
            new BoolParameter("random", "Random colors", false),
            new NumberParameter("fade", "Fade speed", 1, 10, 4),
        ],
        () => new KeyGlowEffect());

    private double[] _level = [];
    private Rgb[] _color = [];

    public override void Render(in FrameContext frame, ReadOnlySpan<LedPoint> leds, Span<Rgb> output)
    {
        var s = Settings;
        Ensure(ref _level, leds.Length);
        Ensure(ref _color, leds.Length);
        Rgb bg = s.GetColor("background"), key = s.GetColor("color");
        bool random = s.GetBool("random");

        foreach (var press in NewPresses())
        {
            var c = random ? Rgb.FromHsv(Rng.NextDouble() * 360, 0.9, 1) : key;
            for (int i = 0; i < leds.Length; i++)
                if (Hits(leds[i], press)) { _level[i] = 1; _color[i] = c; }
        }

        double decay = s.GetNumber("fade") * 0.3 * frame.DeltaTime;
        for (int i = 0; i < leds.Length; i++)
        {
            output[i] = _level[i] > 0 ? Rgb.Lerp(bg, _color[i], _level[i] * _level[i]) : bg;
            _level[i] = Math.Max(0, _level[i] - decay);
        }
    }
}

internal sealed class KeyRipplesEffect : TypingEffect
{
    public static readonly EffectDefinition Definition = new(
        "key-ripples", "Typing Ripples", "Every key you press sends a ring of light out across your keyboard and beyond.", "Typing",
        [
            new ColorParameter("color", "Ripple color", new Rgb(0, 200, 255)),
            new ColorParameter("background", "Background", new Rgb(0, 6, 20)),
            new BoolParameter("random", "Random colors", false),
            new NumberParameter("speed", "Speed", 1, 10, 5),
            new NumberParameter("reach", "How far it spreads", 1, 10, 4),
        ],
        () => new KeyRipplesEffect());

    private const int MaxRipples = 48;
    private readonly List<(float X, float Y, double Born, Rgb Color)> _ripples = [];

    public override void Render(in FrameContext frame, ReadOnlySpan<LedPoint> leds, Span<Rgb> output)
    {
        var s = Settings;
        double now = frame.Time, speed = s.GetNumber("speed") * 0.08, reach = s.GetNumber("reach") * 0.08;
        const double ringWidth = 0.035;

        foreach (var press in NewPresses())
        {
            if (!Locate(leds, press, out float x, out float y)) continue;
            var c = s.GetBool("random") ? Rgb.FromHsv(Rng.NextDouble() * 360, 1, 1) : s.GetColor("color");
            if (_ripples.Count >= MaxRipples) _ripples.RemoveAt(0); // fast typing: drop the oldest
            _ripples.Add((x, y, now, c));
        }
        _ripples.RemoveAll(r => (now - r.Born) * speed > reach || r.Born > now);

        output.Fill(s.GetColor("background"));
        foreach (var r in _ripples)
        {
            double radius = (now - r.Born) * speed;
            double life = 1 - radius / reach;
            life *= life;
            for (int i = 0; i < leds.Length; i++)
            {
                double dx = leds[i].X - r.X, dy = (leds[i].Y - r.Y) * Squash;
                double d = Math.Abs(Math.Sqrt(dx * dx + dy * dy) - radius);
                // The ring, plus a short flash on the key itself so a press always shows.
                double v = d < ringWidth ? 1 - d / ringWidth : 0;
                if (radius < ringWidth && dx * dx + dy * dy < ringWidth * ringWidth) v = 1;
                if (v > 0) output[i] = Rgb.Max(output[i], r.Color.Scale(v * life));
            }
        }
    }
}

internal sealed class TypingHeatmapEffect : TypingEffect
{
    public static readonly string[] Palettes = ["Heat", "Fire", "Ice"];

    public static readonly EffectDefinition Definition = new(
        "typing-heatmap", "Typing Heatmap", "Keys you use most glow warmest. They cool down when you stop.", "Typing",
        [
            new ChoiceParameter("palette", "Colors", Palettes, "Heat"),
            new NumberParameter("warm", "Warms up per press", 1, 10, 3),
            new NumberParameter("cool", "Cools down over (seconds)", 5, 300, 60, 5),
            new BoolParameter("others", "Other devices glow with your typing", false),
        ],
        () => new TypingHeatmapEffect());

    private double[] _heat = [];

    public override void Render(in FrameContext frame, ReadOnlySpan<LedPoint> leds, Span<Rgb> output)
    {
        var s = Settings;
        Ensure(ref _heat, leds.Length);
        double add = s.GetNumber("warm") * 0.04;
        foreach (var press in NewPresses())
            for (int i = 0; i < leds.Length; i++)
                if (Hits(leds[i], press)) _heat[i] = Math.Min(1, _heat[i] + add);

        // Halves about every fifth of the cool-down time, so after the whole of it a key is close to cold.
        double keep = Math.Pow(0.5, frame.DeltaTime / (s.GetNumber("cool") / 5));
        string palette = s.GetString("palette");
        bool others = s.GetBool("others");

        // Other devices stay at the cold color, or show how busy the keyboard is overall: the hottest key.
        double hottest = 0;
        if (others) foreach (var h in _heat) hottest = Math.Max(hottest, h);

        // Thumbnails have no keys, so every point counts as one.
        bool thumbnail = KeyboardFeed.Pretending && leds.Length > 0 && leds[0].Key is null;
        for (int i = 0; i < leds.Length; i++)
        {
            _heat[i] *= keep;
            bool key = leds[i].Key is not null || thumbnail;
            output[i] = Shade(palette, key ? _heat[i] : others ? hottest * 0.6 : 0);
        }
    }

    private static Rgb Shade(string palette, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return palette switch
        {
            "Fire" => Ramp(t, new Rgb(20, 0, 0), new Rgb(200, 20, 0), new Rgb(255, 140, 0), new Rgb(255, 255, 200)),
            "Ice" => Ramp(t, new Rgb(0, 4, 24), new Rgb(0, 60, 180), new Rgb(0, 200, 255), new Rgb(230, 255, 255)),
            _ => Ramp(t, new Rgb(0, 0, 40), new Rgb(0, 160, 80), new Rgb(255, 210, 0), new Rgb(255, 20, 0)),
        };
    }

    private static Rgb Ramp(double t, Rgb a, Rgb b, Rgb c, Rgb d) =>
        t < 1 / 3.0 ? Rgb.Lerp(a, b, t * 3) : t < 2 / 3.0 ? Rgb.Lerp(b, c, t * 3 - 1) : Rgb.Lerp(c, d, t * 3 - 2);
}

internal sealed class PaintedKeysEffect : TypingEffect
{
    /// <summary>A starting point that shows what painting does: the movement keys picked out.</summary>
    public const string DefaultKeys = "#FF3C00 w|#FF3C00 a|#FF3C00 s|#FF3C00 d|#FFB000 space|#FFB000 left shift|#FFB000 left ctrl|#FF3C00 up|#FF3C00 down|#FF3C00 left|#FF3C00 right";

    public static readonly EffectDefinition Definition = new(
        "painted-keys", "Painted Keys", "Pick a color for each key yourself. Keys you leave unpainted show the base color.", "Typing",
        [
            new KeyColorsParameter("keys", "Keys", DefaultKeys),
            new ColorParameter("base", "Base color", new Rgb(0, 30, 70)),
            new BoolParameter("react", "Light keys up as you type", false),
            new ColorParameter("press", "Typing color", new Rgb(255, 255, 255)),
        ],
        () => new PaintedKeysEffect());

    private string? _parsedFrom;
    private Dictionary<string, Rgb> _colors = [];
    private double[] _level = [];
    private string?[] _standardKey = [];

    public override void Render(in FrameContext frame, ReadOnlySpan<LedPoint> leds, Span<Rgb> output)
    {
        var s = Settings;
        var text = s.GetString("keys");
        if (!ReferenceEquals(text, _parsedFrom))
        {
            _colors = KeyColors.Parse(text);
            _parsedFrom = text;
        }
        Rgb baseColor = s.GetColor("base"), press = s.GetColor("press");
        bool react = s.GetBool("react");

        // A thumbnail has no keyboard: lay a plain one over it so the painting shows.
        bool pretend = KeyboardFeed.Pretending && leds.Length > 0 && leds[0].Key is null;
        if (pretend && _standardKey.Length != leds.Length) _standardKey = StandardKeysUnder(leds);

        Ensure(ref _level, leds.Length);
        if (react)
            foreach (var p in NewPresses())
                for (int i = 0; i < leds.Length; i++)
                    if (Hits(leds[i], p)) _level[i] = 1;

        double decay = 1.2 * frame.DeltaTime;
        for (int i = 0; i < leds.Length; i++)
        {
            var key = pretend ? _standardKey[i] : leds[i].Key;
            var c = key is not null && _colors.TryGetValue(key, out var painted) ? painted : baseColor;
            if (react && _level[i] > 0) c = Rgb.Lerp(c, press, _level[i] * _level[i]);
            output[i] = c;
            _level[i] = Math.Max(0, _level[i] - decay);
        }
    }

    private static string?[] StandardKeysUnder(ReadOnlySpan<LedPoint> leds)
    {
        var keys = new string?[leds.Length];
        for (int i = 0; i < leds.Length; i++)
        {
            float x = leds[i].X * KeyNames.StandardWidth, y = leds[i].Y * KeyNames.StandardHeight;
            foreach (var k in KeyNames.Standard)
                if (Math.Abs(x - k.X) < k.Width / 2 && Math.Abs(y - k.Y) < k.Height / 2) { keys[i] = k.Name; break; }
        }
        return keys;
    }
}
