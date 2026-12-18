using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using MyRGB.Core.Wallpaper;

namespace MyRGB.Tests;

public class FreeWallpaperTests
{
    private static readonly byte[] Body = [1, 2, 3, 4, 5, 6, 7, 8];
    private static string Digest(byte[] b) => Convert.ToHexStringLower(SHA256.HashData(b));

    private static string NewFolder() => Path.Combine(Path.GetTempPath(), "myrgb-free-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Every_wallpaper_has_a_unique_id_a_name_and_a_credit()
    {
        Assert.Equal(FreeWallpapers.All.Count, FreeWallpapers.All.Select(w => w.Id).Distinct().Count());
        Assert.All(FreeWallpapers.All, w =>
        {
            Assert.False(string.IsNullOrWhiteSpace(w.Name));
            Assert.False(string.IsNullOrWhiteSpace(w.Credit));
            Assert.StartsWith(FreeWallpapers.ReleaseUrl, w.Url.ToString());
        });
    }

    [Fact]
    public async Task A_download_that_matches_is_kept_under_its_own_name()
    {
        var w = new FreeWallpaper("test", "Test", "", "Me", Body.Length, Digest(Body));
        string folder = NewFolder();
        try
        {
            using var http = new HttpClient(new FixedResponse(Body));
            string path = await FreeWallpapers.DownloadAsync(http, w, folder);
            Assert.Equal(Body, await File.ReadAllBytesAsync(path));
            Assert.True(FreeWallpapers.IsDownloaded(folder, w));
            Assert.Single(Directory.GetFiles(folder));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task A_damaged_download_leaves_nothing_behind()
    {
        var w = new FreeWallpaper("test", "Test", "", "Me", Body.Length, Digest([9, 9, 9]));
        string folder = NewFolder();
        try
        {
            using var http = new HttpClient(new FixedResponse(Body));
            await Assert.ThrowsAsync<InvalidDataException>(() => FreeWallpapers.DownloadAsync(http, w, folder));
            Assert.False(FreeWallpapers.IsDownloaded(folder, w));
            Assert.Empty(Directory.GetFiles(folder));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void A_file_of_the_wrong_size_does_not_count_as_downloaded()
    {
        var w = new FreeWallpaper("test", "Test", "", "Me", 100, "");
        string folder = NewFolder();
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllBytes(FreeWallpapers.PathIn(folder, w), Body);
            Assert.False(FreeWallpapers.IsDownloaded(folder, w));
        }
        finally { Directory.Delete(folder, true); }
    }

    private sealed class FixedResponse(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
    }
}
