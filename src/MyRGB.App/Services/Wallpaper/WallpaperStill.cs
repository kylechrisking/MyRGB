using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using MyRGB.Core.Wallpaper;

namespace MyRGB.App.Services.Wallpaper;

/// <summary>Draws what the wallpaper shows somewhere other than the desktop: the screensaver's screens, and a still for the lock screen.</summary>
internal static class WallpaperStill
{
    /// <summary>
    /// Draw <paramref name="image"/> into <paramref name="bounds"/>. Pictures, videos and pages fill it, cropped
    /// evenly on the longer side; effects show this screen's (<paramref name="area"/>) share of the grid that spans <paramref name="all"/>.
    /// </summary>
    public static void Paint(DrawingContext context, Rect bounds, IImage? image, bool fills, PixelRect area, PixelRect all,
        BitmapInterpolationMode quality = BitmapInterpolationMode.HighQuality)
    {
        context.FillRectangle(Brushes.Black, bounds);
        if (image is null || all.Width <= 0 || all.Height <= 0) return;
        var size = image.Size;
        if (size.Width <= 0 || size.Height <= 0) return;
        Rect source;
        if (fills)
        {
            double scale = Math.Max(bounds.Width / size.Width, bounds.Height / size.Height);
            double w = bounds.Width / scale, h = bounds.Height / scale;
            source = new Rect((size.Width - w) / 2, (size.Height - h) / 2, w, h);
        }
        else
        {
            double sx = size.Width / all.Width, sy = size.Height / all.Height;
            source = new Rect((area.X - all.X) * sx, (area.Y - all.Y) * sy, area.Width * sx, area.Height * sy);
        }
        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = quality }))
            context.DrawImage(image, source, bounds);
    }

    /// <summary>
    /// Save a still of what the main screen's wallpaper shows, at that screen's size, as a PNG. Runs on the UI thread.
    /// False when there's nothing on screen to copy (wallpaper off, a page not loaded yet).
    /// </summary>
    public static async Task<bool> SaveAsync(WallpaperDisplay display, string path)
    {
        if (!display.Showing || (display.Screens.FirstOrDefault(s => s.Primary) ?? display.Screens.FirstOrDefault()) is not { } screen) return false;
        var size = screen.Bounds.Size;
        IImage? image;
        bool fills = true;
        PixelRect area = new(size), all = area;
        WriteableBitmap? page = null;
        if (display.PageFor(screen.Key) is { } web)
        {
            if (await web.CaptureAsync(size.Width) is not { } frame) return false;
            image = page = ToBitmap(frame);
        }
        else
        {
            var (picture, group) = display.ImageFor(screen.Key);
            if (group is null) return false;
            image = picture;
            fills = WallpaperChoice.Fills(group.Shown.Kind);
            if (!fills) { area = screen.Bounds; all = group.Canvas; } // the main screen's share of the effect
        }
        if (image is null) return false;
        try
        {
            using var target = new RenderTargetBitmap(size, new Vector(96, 96));
            using (var context = target.CreateDrawingContext())
            {
                Paint(context, new Rect(0, 0, size.Width, size.Height), image, fills, area, all);
            }
            using (var file = File.Create(path)) target.Save(file, PngBitmapEncoderOptions.Default);
            return true;
        }
        finally { page?.Dispose(); }
    }

    private static WriteableBitmap ToBitmap(WallpaperFrame frame)
    {
        var bitmap = new WriteableBitmap(new PixelSize(frame.Width, frame.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using var buffer = bitmap.Lock();
        var row = new int[frame.Width];
        for (int y = 0; y < frame.Height; y++)
        {
            for (int x = 0; x < frame.Width; x++)
            {
                var c = frame.Pixels[y * frame.Width + x];
                row[x] = unchecked((int)(0xFF000000u | (uint)c.R << 16 | (uint)c.G << 8 | c.B));
            }
            Marshal.Copy(row, 0, buffer.Address + y * buffer.RowBytes, frame.Width);
        }
        return bitmap;
    }
}
