using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using MyRGB.App.Services;
using MyRGB.App.ViewModels;

namespace MyRGB.App.Controls;

/// <summary>
/// A keyboard you paint. Each key shows its painted color, or stays dark with its label when unpainted.
/// Left button paints with the brush, right button clears, and dragging carries on across keys.
/// Takes its keys and colors from a <see cref="KeyColorsParameterViewModel"/> as DataContext.
/// </summary>
public sealed class KeyPainter : Control
{
    private static readonly Typeface LabelFace = new(new FontFamily("avares://MyRGB/Assets/Fonts#Manrope"), FontStyle.Normal, FontWeight.SemiBold);
    private static readonly IBrush KeyBrush = new ImmutableSolidColorBrush(Color.FromRgb(22, 34, 41));
    private static readonly IPen KeyPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(46, 64, 75)), 1);
    private static readonly IPen HoverPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromRgb(226, 234, 229)), 1.5);

    private KeyColorsParameterViewModel? _vm;
    private bool _dragging, _clearing;
    private string? _hover;

    public KeyPainter()
    {
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Hand);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.PaintedChanged -= InvalidateVisual;
        _vm = DataContext as KeyColorsParameterViewModel;
        if (_vm is not null) _vm.PaintedChanged += InvalidateVisual;
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size available)
    {
        // As wide as there's room for, and as tall as the board's shape asks.
        double w = double.IsInfinity(available.Width) ? 520 : available.Width;
        double aspect = _vm is { } vm ? vm.Shape.Width / vm.Shape.Height : 3.5;
        return new Size(w, Math.Clamp(w / aspect, 60, 260));
    }

    /// <summary>The board inside the control, scaled to fit and centered; returns the scale (pixels per key unit).</summary>
    private (Point Origin, double Scale) Fit(KeyboardShape shape)
    {
        var b = Bounds.Size;
        double scale = Math.Min(b.Width / shape.Width, b.Height / shape.Height);
        return (new Point((b.Width - shape.Width * scale) / 2, (b.Height - shape.Height * scale) / 2), scale);
    }

    private static Rect KeyRect(PaintKey k, Point origin, double scale) =>
        new(origin.X + k.X * scale, origin.Y + k.Y * scale, k.Width * scale, k.Height * scale);

    private string? KeyAt(Point p)
    {
        if (_vm is null) return null;
        var (origin, scale) = Fit(_vm.Shape);
        foreach (var k in _vm.Shape.Keys)
            if (KeyRect(k, origin, scale).Contains(p)) return k.Name;
        return null;
    }

    public override void Render(DrawingContext ctx)
    {
        var stage = new ImmutableSolidColorBrush(ThemeManager.Palette.Stage);
        ctx.DrawRectangle(stage, null, new Rect(Bounds.Size), ThemeManager.Current.StageRadius, ThemeManager.Current.StageRadius);
        if (_vm is null) return;

        var (origin, scale) = Fit(_vm.Shape);
        double radius = Math.Max(1.5, scale * 0.12);
        double font = Math.Clamp(scale * 0.32, 7, 12);
        foreach (var k in _vm.Shape.Keys)
        {
            var r = KeyRect(k, origin, scale);
            bool painted = _vm.Painted.TryGetValue(k.Name, out var c);
            IBrush fill = painted ? new ImmutableSolidColorBrush(Color.FromRgb(c.R, c.G, c.B)) : KeyBrush;
            ctx.DrawRectangle(fill, k.Name == _hover ? HoverPen : KeyPen, r, radius, radius);

            // Dark text on bright keys, light text on dark ones.
            double light = painted ? (0.3 * c.R + 0.59 * c.G + 0.11 * c.B) / 255 : 0;
            var ink = new ImmutableSolidColorBrush(light > 0.55 ? Color.FromArgb(200, 0, 0, 0) : Color.FromArgb(200, 226, 234, 229));
            var ft = new FormattedText(k.Label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, LabelFace, font, ink)
            {
                MaxTextWidth = Math.Max(1, r.Width - 2),
                MaxLineCount = 1,
                TextAlignment = TextAlignment.Center,
            };
            if (r.Width > 10) ctx.DrawText(ft, new Point(r.X + 1, r.Center.Y - ft.Height / 2));
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        _clearing = point.Properties.IsRightButtonPressed;
        _dragging = _clearing || point.Properties.IsLeftButtonPressed;
        if (!_dragging) return;
        e.Pointer.Capture(this);
        PaintAt(point.Position);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var p = e.GetPosition(this);
        var hover = KeyAt(p);
        if (hover != _hover)
        {
            _hover = hover;
            InvalidateVisual();
        }
        if (_dragging) PaintAt(p);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _dragging = false;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hover = null;
        InvalidateVisual();
    }

    private void PaintAt(Point p)
    {
        if (_vm is not null && KeyAt(p) is { } key) _vm.Paint(key, _clearing);
    }
}
