using System.Net.Http;
using System.Security.Cryptography;

namespace MyRGB.Core.Wallpaper;

/// <summary>
/// One of the free moving wallpapers MyRGB offers. None of them ship inside the installer: each is
/// downloaded the first time someone picks it, from MyRGB's own GitHub release, and kept after that.
/// <paramref name="Sha256"/> is the exact file's digest (lowercase hex), so a broken or swapped
/// download is never played.
/// </summary>
public sealed record FreeWallpaper(string Id, string Name, string About, string Credit, long Bytes, string Sha256)
{
    /// <summary>Where the file lives on GitHub.</summary>
    public Uri Url => new($"{FreeWallpapers.ReleaseUrl}{FileName}");

    public string FileName => $"{Id}.mp4";

    /// <summary>"About 24 MB".</summary>
    public string SizeText => $"About {Math.Max(1, (int)Math.Round(Bytes / 1_000_000d))} MB";
}

/// <summary>
/// The free wallpapers, and getting them onto the PC. Every one is made by people and is free to
/// share: NASA's are public domain, ESO's are CC BY 4.0, the pixel art is CC0. Their makers are
/// credited on the website and in THIRD-PARTY-NOTICES.txt.
/// </summary>
public static class FreeWallpapers
{
    /// <summary>The release that holds the files. Its tag never changes once published; new or
    /// remade wallpapers go in a new release with a new tag.</summary>
    public const string ReleaseUrl = "https://github.com/kylechrisking/MyRGB/releases/download/wallpapers-1/";

    // Bytes and Sha256 are filled in from the encoded files when the release is made.
    public static readonly IReadOnlyList<FreeWallpaper> All =
    [
        new("milky-way-desert", "Milky Way over the desert",
            "The night sky turning over Chile's Atacama desert. A photographer's time-lapse.",
            "ESO/B. Tafreshi", 0, ""),
        new("telescope-stars", "Telescope under the stars",
            "A giant telescope at work while the stars wheel overhead.",
            "ESO/C. Malin", 0, ""),
        new("sun-surface", "The Sun up close",
            "The Sun's surface, glowing and shifting, filmed by a NASA spacecraft.",
            "NASA/SDO/M. Kornmesser/L. Calcada (ESO)", 0, ""),
        new("perpetual-ocean", "Perpetual Ocean",
            "The world's ocean currents swirling, like a moving painting. Made from real ocean data.",
            "NASA/Goddard Space Flight Center Scientific Visualization Studio", 0, ""),
        new("earth-from-station", "Earth from the space station",
            "Earth drifting by below, filmed with a 4K camera on the International Space Station.",
            "NASA", 0, ""),
        new("pixel-night", "Pixel night",
            "A quiet pixel-art night scene. Goes well with the Retro theme.",
            "jaymeehuynh (OpenGameArt, CC0)", 0, ""),
    ];

    public static FreeWallpaper? Find(string? id) => All.FirstOrDefault(w => w.Id == id);

    /// <summary>The folder the downloaded wallpapers are kept in.</summary>
    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyRGB", "Wallpapers");

    /// <summary>The wallpaper's file in <paramref name="folder"/>, whether or not it has been downloaded.</summary>
    public static string PathIn(string folder, FreeWallpaper w) => Path.Combine(folder, w.FileName);

    /// <summary>True when the wallpaper is already on the PC, complete.</summary>
    public static bool IsDownloaded(string folder, FreeWallpaper w)
    {
        var file = new FileInfo(PathIn(folder, w));
        return file.Exists && (w.Bytes <= 0 || file.Length == w.Bytes);
    }

    /// <summary>
    /// Download the wallpaper into <paramref name="folder"/>, reporting 0..1 as it goes, and return
    /// its path. The file only takes its final name once it is complete and matches
    /// <see cref="FreeWallpaper.Sha256"/>, so a cancelled or broken download leaves nothing behind
    /// that could be played.
    /// </summary>
    public static async Task<string> DownloadAsync(HttpClient http, FreeWallpaper w, string folder,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(folder);
        string final = PathIn(folder, w);
        if (IsDownloaded(folder, w)) return final;
        string partial = final + ".part";
        try
        {
            using (var response = await http.GetAsync(w.Url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                await using var download = await response.Content.ReadAsStreamAsync(ct);
                await using var file = File.Create(partial);
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long total = response.Content.Headers.ContentLength ?? w.Bytes, copied = 0;
                var buffer = new byte[64 * 1024];
                int read;
                while ((read = await download.ReadAsync(buffer, ct)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), ct);
                    sha.AppendData(buffer, 0, read);
                    copied += read;
                    if (total > 0) progress?.Report(Math.Min(1d, (double)copied / total));
                }
                string digest = Convert.ToHexStringLower(sha.GetHashAndReset());
                if (w.Sha256.Length > 0 && digest != w.Sha256)
                    throw new InvalidDataException("The download didn't match the file MyRGB expected.");
            }
            File.Move(partial, final, overwrite: true);
            progress?.Report(1);
            return final;
        }
        catch
        {
            try { File.Delete(partial); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}
