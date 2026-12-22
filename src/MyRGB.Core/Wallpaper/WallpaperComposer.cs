namespace MyRGB.Core.Wallpaper;

/// <summary>A rectangle on the desktop, in pixels.</summary>
public readonly record struct ScreenArea(int X, int Y, int Width, int Height)
{
    public bool Contains(double x, double y) => x >= X && y >= Y && x < X + Width && y < Y + Height;
}

/// <summary>
/// What one screen shows, for <see cref="WallpaperComposer"/>: the small frame of its wallpaper, and how
/// that frame lies on it. A picture or video fills the screen (cropped evenly on its longer side); an
/// effect spans <see cref="Canvas"/>, all the screens that share it, and this screen shows its own part.
/// </summary>
public sealed record ScreenPart(ScreenArea Screen, ScreenArea Canvas, WallpaperFrame? Frame, bool Fills);

/// <summary>
/// Puts each screen's wallpaper together into one small frame of the whole desktop, so Match Wallpaper
/// can light a device from the screen it sits by, even when the screens show different things.
/// </summary>
public static class WallpaperComposer
{
    public static WallpaperFrame? Compose(ScreenArea all, IReadOnlyList<ScreenPart> parts, int width = 64)
    {
        if (all.Width <= 0 || all.Height <= 0 || parts.Count == 0 || parts.All(p => p.Frame is null)) return null;
        int height = Math.Max(1, (int)Math.Round(width * all.Height / (double)all.Width));
        var pixels = new Rgb[width * height];
        for (int cy = 0; cy < height; cy++)
            for (int cx = 0; cx < width; cx++)
            {
                double x = all.X + (cx + 0.5) * all.Width / width, y = all.Y + (cy + 0.5) * all.Height / height;
                var part = parts.FirstOrDefault(p => p.Screen.Contains(x, y));
                pixels[cy * width + cx] = part is { Frame: { } frame } ? Pick(part, frame, x, y) : Rgb.Black;
            }
        return new WallpaperFrame(width, height, pixels);
    }

    private static Rgb Pick(ScreenPart part, WallpaperFrame frame, double x, double y)
    {
        double fx, fy;
        if (part.Fills)
        {
            var s = part.Screen;
            double scale = Math.Max(s.Width / (double)frame.Width, s.Height / (double)frame.Height);
            double w = s.Width / scale, h = s.Height / scale;
            fx = (frame.Width - w) / 2 + (x - s.X) / s.Width * w;
            fy = (frame.Height - h) / 2 + (y - s.Y) / s.Height * h;
        }
        else
        {
            var c = part.Canvas;
            fx = (x - c.X) / c.Width * frame.Width;
            fy = (y - c.Y) / c.Height * frame.Height;
        }
        int ix = Math.Clamp((int)fx, 0, frame.Width - 1), iy = Math.Clamp((int)fy, 0, frame.Height - 1);
        return frame.Pixels[iy * frame.Width + ix];
    }
}
