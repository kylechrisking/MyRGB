namespace MyRGB.Core.Wallpaper;

/// <summary>What one wallpaper item is, worked out from its file name or address.</summary>
public enum WallpaperItemKind
{
    /// <summary>Not something MyRGB can show.</summary>
    Unknown,
    Picture,
    Video,
    /// <summary>A web page: an https address, or an .html file on this PC.</summary>
    Web,
}

/// <summary>
/// A list of pictures, videos and web pages the wallpaper moves through, one every few minutes,
/// in order or shuffled. Holds no timer of its own: the renderer asks <see cref="Due"/> each tick.
/// </summary>
public static class WallpaperPlaylist
{
    public static readonly string[] PictureTypes = [".jpg", ".jpeg", ".png", ".bmp", ".webp"];
    public static readonly string[] VideoTypes = [".mp4", ".m4v", ".mov", ".wmv", ".avi", ".webm", ".mkv"];
    public static readonly string[] PageTypes = [".html", ".htm"];

    /// <summary>The choices offered for how long each item stays, in minutes.</summary>
    public static readonly int[] MinuteChoices = [1, 5, 10, 15, 30, 60, 120];

    public static WallpaperItemKind KindOf(string? item)
    {
        if (string.IsNullOrWhiteSpace(item)) return WallpaperItemKind.Unknown;
        if (IsWebAddress(item)) return WallpaperItemKind.Web;
        string ext = Path.GetExtension(item).ToLowerInvariant();
        if (PictureTypes.Contains(ext)) return WallpaperItemKind.Picture;
        if (VideoTypes.Contains(ext)) return WallpaperItemKind.Video;
        if (PageTypes.Contains(ext)) return WallpaperItemKind.Web;
        return WallpaperItemKind.Unknown;
    }

    /// <summary>True for http and https addresses. Other schemes (file:, javascript:, ms-settings:) are not addresses here.</summary>
    public static bool IsWebAddress(string item) =>
        Uri.TryCreate(item.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    /// <summary>
    /// Tidy what someone typed into a web address: "example.com/wall" becomes "https://example.com/wall".
    /// Null when it isn't one.
    /// </summary>
    public static string? CleanAddress(string? typed)
    {
        if (string.IsNullOrWhiteSpace(typed)) return null;
        string t = typed.Trim();
        if (!t.Contains("://", StringComparison.Ordinal)) t = "https://" + t;
        return Uri.TryCreate(t, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) && uri.Host.Contains('.')
            ? uri.ToString()
            : null;
    }

    /// <summary>A short name for an item, for lists and the status line.</summary>
    public static string NameOf(string item) =>
        IsWebAddress(item) && Uri.TryCreate(item, UriKind.Absolute, out var uri)
            ? uri.Host + (uri.AbsolutePath.Length > 1 ? uri.AbsolutePath.TrimEnd('/') : "")
            : Path.GetFileName(item);

    /// <summary>True once the item has been up for its time.</summary>
    public static bool Due(TimeSpan shownFor, int minutes) => shownFor >= TimeSpan.FromMinutes(Math.Max(1, minutes));

    /// <summary>
    /// The item after <paramref name="current"/>. In order it wraps round; shuffled it picks any
    /// other item, so the same one never shows twice running (unless it's the only one).
    /// </summary>
    public static int Next(int current, int count, bool shuffle, Random random)
    {
        if (count <= 0) return -1;
        if (count == 1) return 0;
        if (!shuffle) return current < 0 ? 0 : (current + 1) % count;
        if (current < 0 || current >= count) return random.Next(count);
        int pick = random.Next(count - 1);
        return pick >= current ? pick + 1 : pick;
    }
}
