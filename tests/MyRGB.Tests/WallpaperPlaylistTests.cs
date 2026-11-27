using MyRGB.Core.Wallpaper;

namespace MyRGB.Tests;

public class WallpaperPlaylistTests
{
    [Theory]
    [InlineData(@"C:\Walls\sunset.JPG", WallpaperItemKind.Picture)]
    [InlineData(@"C:\Walls\waves.mp4", WallpaperItemKind.Video)]
    [InlineData(@"C:\Walls\clock\index.html", WallpaperItemKind.Web)]
    [InlineData("https://example.com/wall", WallpaperItemKind.Web)]
    [InlineData("http://example.com", WallpaperItemKind.Web)]
    [InlineData(@"C:\Walls\notes.txt", WallpaperItemKind.Unknown)]
    [InlineData("file:///C:/Windows/win.ini", WallpaperItemKind.Unknown)]
    [InlineData("javascript:alert(1)", WallpaperItemKind.Unknown)]
    [InlineData("", WallpaperItemKind.Unknown)]
    public void Tells_pictures_videos_and_pages_apart(string item, WallpaperItemKind kind) =>
        Assert.Equal(kind, WallpaperPlaylist.KindOf(item));

    [Theory]
    [InlineData("example.com/wall", "https://example.com/wall")]
    [InlineData("  https://example.com  ", "https://example.com/")]
    [InlineData("http://example.com/a", "http://example.com/a")]
    [InlineData("not an address", null)]
    [InlineData("localhost", null)]
    [InlineData("ftp://example.com", null)]
    [InlineData("ms-settings:display", null)]
    [InlineData(null, null)]
    public void Cleans_up_typed_addresses(string? typed, string? expected) =>
        Assert.Equal(expected, WallpaperPlaylist.CleanAddress(typed));

    [Fact]
    public void In_order_it_wraps_round()
    {
        var random = new Random(1);
        Assert.Equal(0, WallpaperPlaylist.Next(-1, 3, false, random));
        Assert.Equal(1, WallpaperPlaylist.Next(0, 3, false, random));
        Assert.Equal(0, WallpaperPlaylist.Next(2, 3, false, random));
        Assert.Equal(-1, WallpaperPlaylist.Next(0, 0, false, random));
        Assert.Equal(0, WallpaperPlaylist.Next(0, 1, true, random));
    }

    [Fact]
    public void Shuffled_it_never_repeats_the_same_item_twice_running()
    {
        var random = new Random(7);
        var seen = new HashSet<int>();
        int current = 0;
        for (int i = 0; i < 200; i++)
        {
            int next = WallpaperPlaylist.Next(current, 4, true, random);
            Assert.NotEqual(current, next);
            Assert.InRange(next, 0, 3);
            seen.Add(next);
            current = next;
        }
        Assert.Equal(4, seen.Count);
    }

    [Fact]
    public void An_item_is_due_after_its_minutes()
    {
        Assert.False(WallpaperPlaylist.Due(TimeSpan.FromMinutes(4.9), 5));
        Assert.True(WallpaperPlaylist.Due(TimeSpan.FromMinutes(5), 5));
        Assert.True(WallpaperPlaylist.Due(TimeSpan.FromMinutes(1), 0)); // never faster than once a minute
    }

    [Fact]
    public void Names_are_short()
    {
        Assert.Equal("sunset.jpg", WallpaperPlaylist.NameOf(@"C:\Walls\sunset.jpg"));
        Assert.Equal("example.com/wall", WallpaperPlaylist.NameOf("https://example.com/wall/"));
        Assert.Equal("example.com", WallpaperPlaylist.NameOf("https://example.com/"));
    }
}
