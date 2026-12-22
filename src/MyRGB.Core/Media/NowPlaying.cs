namespace MyRGB.Core.Media;

/// <summary>
/// The song (or video) a player on this PC reports to Windows, at one moment. Players share as much or as
/// little as they like, so anything but the title can be empty.
/// </summary>
public sealed record NowPlaying(string App, string Title, string Artist)
{
    public bool Playing { get; init; }

    /// <summary>How far in it was at <see cref="PositionAt"/>; players only say so now and then.</summary>
    public TimeSpan Position { get; init; }
    public DateTime PositionAt { get; init; }

    /// <summary>Zero when the player doesn't say.</summary>
    public TimeSpan Length { get; init; }

    public bool CanPlayPause { get; init; }
    public bool CanNext { get; init; }
    public bool CanPrevious { get; init; }

    /// <summary>The same song, whatever its progress.</summary>
    public bool SameSong(NowPlaying? other) => other is not null && App == other.App && Title == other.Title && Artist == other.Artist;

    /// <summary>How much has played, 0 to 1, carried on from the last report while playing; null when the length isn't known.</summary>
    public double? Progress(DateTime utcNow)
    {
        if (Length <= TimeSpan.Zero) return null;
        var at = Position;
        if (Playing && PositionAt != default && utcNow > PositionAt) at += utcNow - PositionAt;
        return Math.Clamp(at / Length, 0, 1);
    }
}

/// <summary>Two colors from an album cover: a dark one to put white text on, and a bright one for the progress line.</summary>
public readonly record struct CoverColors(Rgb Strip, Rgb Line)
{
    /// <summary>For no cover, or one with no color in it to speak of.</summary>
    public static readonly CoverColors Plain = new(new Rgb(0x16, 0x21, 0x27), new Rgb(0xE2, 0xEA, 0xE5));

    public static CoverColors From(ReadOnlySpan<Rgb> pixels)
    {
        if (pixels.IsEmpty) return Plain;
        double r = 0, g = 0, b = 0, best = -1;
        Rgb vivid = default;
        foreach (var p in pixels)
        {
            r += p.R; g += p.G; b += p.B;
            int max = Math.Max(p.R, Math.Max(p.G, p.B)), min = Math.Min(p.R, Math.Min(p.G, p.B));
            double score = (max - min) * (max / 255.0);
            if (score > best) { best = score; vivid = p; }
        }
        r /= pixels.Length; g /= pixels.Length; b /= pixels.Length;

        // Dark enough that white text always reads: the brightest channel ends up at 52 of 255 at most.
        double top = Math.Max(r, Math.Max(g, b));
        double k = top > 52 ? 52 / top : 1;
        var strip = new Rgb((byte)(r * k), (byte)(g * k), (byte)(b * k));

        if (best < 40) return new(strip, Plain.Line); // a grey cover gets a plain line
        // Bright enough to stand out on the strip.
        double lift = 235.0 / Math.Max(vivid.R, Math.Max(vivid.G, vivid.B));
        return new(strip, new Rgb(Up(vivid.R, lift), Up(vivid.G, lift), Up(vivid.B, lift)));
    }

    private static byte Up(byte channel, double by) => (byte)Math.Min(255, 40 + channel * by * (215 / 255.0));
}
