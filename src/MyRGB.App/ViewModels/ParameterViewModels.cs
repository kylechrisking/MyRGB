using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using MyRGB.Core;
using MyRGB.Core.Effects;

namespace MyRGB.App.ViewModels;

/// <summary>One editor row in the Studio, built from an effect's <see cref="ParameterSpec"/>.</summary>
public abstract class ParameterViewModel(ParameterSpec spec, Action<string, string> changed) : ObservableObject
{
    public string Key => spec.Key;
    public string Label => spec.Label;

    protected void Push(string value) => changed(spec.Key, value);

    /// <param name="keyboard">The keys the key painter draws; only used by <see cref="KeyColorsParameter"/>.</param>
    public static ParameterViewModel Create(ParameterSpec spec, string value, Action<string, string> changed,
        Func<KeyboardShape>? keyboard = null) => spec switch
    {
        KeyColorsParameter k => new KeyColorsParameterViewModel(k, value, changed, keyboard?.Invoke() ?? KeyboardShape.Standard()),
        ColorParameter c => new ColorParameterViewModel(c, value, changed),
        NumberParameter n => new NumberParameterViewModel(n, value, changed),
        ChoiceParameter ch => new ChoiceParameterViewModel(ch, value, changed),
        BoolParameter b => new BoolParameterViewModel(b, value, changed),
        _ => throw new NotSupportedException(spec.GetType().Name),
    };
}

public sealed partial class ColorParameterViewModel : ParameterViewModel
{
    public ColorParameterViewModel(ColorParameter spec, string value, Action<string, string> changed) : base(spec, changed)
    {
        var c = Rgb.TryParse(value, out var parsed) ? parsed : spec.Default;
        _color = Avalonia.Media.Color.FromRgb(c.R, c.G, c.B);
    }

    [ObservableProperty]
    private Color _color;

    partial void OnColorChanged(Color value) => Push(new Rgb(value.R, value.G, value.B).ToHex());
}

public sealed partial class NumberParameterViewModel : ParameterViewModel
{
    public NumberParameterViewModel(NumberParameter spec, string value, Action<string, string> changed) : base(spec, changed)
    {
        Min = spec.Min;
        Max = spec.Max;
        Step = spec.Step;
        _value = double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : spec.Default;
    }

    public double Min { get; }
    public double Max { get; }
    public double Step { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Display))]
    private double _value;

    public string Display => Step < 1 ? Value.ToString("0.##", CultureInfo.CurrentCulture) : Math.Round(Value).ToString(CultureInfo.CurrentCulture);

    partial void OnValueChanged(double value) => Push(value.ToString(CultureInfo.InvariantCulture));
}

public sealed partial class ChoiceParameterViewModel : ParameterViewModel
{
    public ChoiceParameterViewModel(ChoiceParameter spec, string value, Action<string, string> changed) : base(spec, changed)
    {
        Options = spec.Options;
        _selected = spec.Options.Contains(value) ? value : spec.Default;
    }

    public IReadOnlyList<string> Options { get; }

    [ObservableProperty]
    private string _selected;

    partial void OnSelectedChanged(string value) => Push(value);
}

public sealed partial class BoolParameterViewModel : ParameterViewModel
{
    public BoolParameterViewModel(BoolParameter spec, string value, Action<string, string> changed) : base(spec, changed) =>
        _value = value.Equals("true", StringComparison.OrdinalIgnoreCase);

    [ObservableProperty]
    private bool _value;

    partial void OnValueChanged(bool value) => Push(value ? "true" : "false");
}

/// <summary>
/// One key as the key painter draws it: its <see cref="MyRGB.Core.Input.KeyNames"/> name and its box, in
/// the keyboard's own units (key widths, top-left origin).
/// </summary>
public sealed record PaintKey(string Name, string Label, double X, double Y, double Width, double Height);

/// <summary>The keys to draw in the key painter, and the board's size, from a real keyboard or a plain one.</summary>
public sealed record KeyboardShape(IReadOnlyList<PaintKey> Keys, double Width, double Height, string? DeviceName)
{
    /// <summary>A plain full-size board, for when no keyboard with per-key lighting is connected.</summary>
    public static KeyboardShape Standard() => new(
        MyRGB.Core.Input.KeyNames.Standard
            .Select(k => new PaintKey(k.Name, MyRGB.Core.Input.KeyNames.Label(k.Name),
                k.X - k.Width / 2 + 0.05, k.Y - k.Height / 2 + 0.05, k.Width - 0.1, k.Height - 0.1))
            .ToList(),
        MyRGB.Core.Input.KeyNames.StandardWidth, MyRGB.Core.Input.KeyNames.StandardHeight, null);

    /// <summary>
    /// A real keyboard's keys, from where its driver says each LED sits. Drivers give positions but not
    /// sizes, so every key is drawn the same size, from how close the LEDs are. Null when fewer than a
    /// dozen of its LEDs are keys we know.
    /// </summary>
    /// <param name="aspect">How much wider than tall the keyboard is.</param>
    public static KeyboardShape? FromDevice(MyRGB.Core.Devices.IRgbDevice device, double aspect)
    {
        var keyed = device.Leds
            .Select(l => (Led: l, Key: MyRGB.Core.Input.KeyNames.FromLedName(l.Name)))
            .Where(x => x.Key is not null)
            .GroupBy(x => x.Key!)
            .Select(g => (Key: g.Key, X: g.Average(x => (double)x.Led.X), Y: g.Average(x => (double)x.Led.Y)))
            .ToList();
        if (keyed.Count < 12) return null;

        // Board units: one row is about 1 high, so it reads like a keyboard whatever the driver's scale.
        int rows = Math.Clamp(keyed.Select(k => Math.Round(k.Y * 12)).Distinct().Count(), 4, 8);
        double height = rows, width = Math.Max(height, aspect * height);
        var pts = keyed.Select(k => (k.Key, X: k.X * (width - 1) + 0.5, Y: k.Y * (height - 1) + 0.5)).ToList();
        // The usual gap between neighbours sets the key size.
        var gaps = pts.Select(a => pts.Where(b => b.Key != a.Key)
                .Min(b => Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y))))
            .Order().ToList();
        double size = Math.Clamp(gaps[gaps.Count / 2] * 0.9, 0.4, 1);
        var keys = pts.Select(p => new PaintKey(p.Key, MyRGB.Core.Input.KeyNames.Label(p.Key),
            p.X - size / 2, p.Y - size / 2, size, size)).ToList();
        return new KeyboardShape(keys, width, height, device.Name);
    }
}

/// <summary>
/// The key painter: pick a color, then click or drag across keys to paint them. Right-click clears a key.
/// </summary>
public sealed partial class KeyColorsParameterViewModel : ParameterViewModel
{
    private readonly Dictionary<string, Rgb> _painted;

    public KeyColorsParameterViewModel(KeyColorsParameter spec, string value, Action<string, string> changed, KeyboardShape shape)
        : base(spec, changed)
    {
        _painted = KeyColors.Parse(value);
        Shape = shape;
    }

    public KeyboardShape Shape { get; }

    /// <summary>One line under the painter saying which keyboard it shows.</summary>
    public string ShapeNote => Shape.DeviceName is { } name
        ? $"Showing your {name}. Click or drag to paint keys, right-click to clear one."
        : "No keyboard with per-key lighting found, so this is a standard layout. Click or drag to paint keys, right-click to clear one.";

    /// <summary>The painted keys. Read-only to the view; change them with <see cref="Paint"/>.</summary>
    public IReadOnlyDictionary<string, Rgb> Painted => _painted;

    /// <summary>Raised when <see cref="Painted"/> changes, so the painter redraws.</summary>
    public event Action? PaintedChanged;

    [ObservableProperty]
    private Color _brush = Color.FromRgb(255, 60, 0);

    /// <summary>Paint one key with the brush, or clear it. Returns false if nothing changed.</summary>
    public bool Paint(string key, bool clear)
    {
        var c = new Rgb(Brush.R, Brush.G, Brush.B);
        if (clear ? !_painted.Remove(key) : _painted.TryGetValue(key, out var was) && was == c) return false;
        if (!clear) _painted[key] = c;
        Changed();
        return true;
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void ClearAll()
    {
        if (_painted.Count == 0) return;
        _painted.Clear();
        Changed();
    }

    /// <summary>Paint every key on the board with the brush, as a base to paint over.</summary>
    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void FillAll()
    {
        var c = new Rgb(Brush.R, Brush.G, Brush.B);
        foreach (var k in Shape.Keys) _painted[k.Name] = c;
        Changed();
    }

    private void Changed()
    {
        Push(KeyColors.Format(_painted));
        PaintedChanged?.Invoke();
    }
}
