namespace MyRGB.Core;

/// <summary>
/// What the idle dim gives back. While the lights are dimmed, someone may still set a brightness (a Stream Deck
/// key, the API, or the slider just before the next idle check): that choice wins over the one from before the dim.
/// </summary>
public static class IdleDim
{
    private const double Tolerance = 0.0005;

    /// <summary>The brightness to set when the dim ends: the one from before, unless it was changed meanwhile.</summary>
    public static double Restore(double now, double dimmedTo, double before) =>
        Math.Abs(now - dimmedTo) < Tolerance ? before : now;

    /// <summary>The brightness to save while dimmed (null: save the current one, as it was chosen by hand).</summary>
    public static double? Held(bool dimmed, double now, double dimmedTo, double before) =>
        dimmed && Math.Abs(now - dimmedTo) < Tolerance ? before : null;
}
