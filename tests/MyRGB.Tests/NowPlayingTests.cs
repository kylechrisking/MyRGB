using MyRGB.Core;
using MyRGB.Core.Media;

namespace MyRGB.Tests;

public class NowPlayingTests
{
    private static readonly DateTime Then = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    private static readonly NowPlaying Song = new("Spotify.exe", "Paper Lanterns", "The Night Buses")
    {
        Playing = true, Position = TimeSpan.FromSeconds(50), PositionAt = Then, Length = TimeSpan.FromSeconds(200),
    };

    [Fact]
    public void Progress_carries_on_between_the_players_reports() =>
        Assert.Equal(0.3, Song.Progress(Then.AddSeconds(10))!.Value, 6);

    [Fact]
    public void Progress_stands_still_while_paused() =>
        Assert.Equal(0.25, (Song with { Playing = false }).Progress(Then.AddMinutes(5))!.Value, 6);

    [Fact]
    public void Progress_stops_at_the_end() => Assert.Equal(1, Song.Progress(Then.AddHours(1)));

    [Fact]
    public void Progress_uses_the_position_as_is_when_the_player_never_said_when() =>
        Assert.Equal(0.25, (Song with { PositionAt = default }).Progress(Then)!.Value, 6);

    [Fact]
    public void No_length_means_no_progress() => Assert.Null((Song with { Length = TimeSpan.Zero }).Progress(Then));

    [Fact]
    public void The_same_song_paused_is_still_the_same_song()
    {
        Assert.True(Song.SameSong(Song with { Playing = false, Position = TimeSpan.Zero }));
        Assert.False(Song.SameSong(Song with { Title = "Slow Weather" }));
        Assert.False(Song.SameSong(null));
    }

    [Theory]
    [InlineData(255, 255, 255)]
    [InlineData(255, 240, 0)]
    [InlineData(10, 200, 90)]
    [InlineData(0, 0, 0)]
    public void White_text_always_reads_on_the_strip(byte r, byte g, byte b)
    {
        var strip = CoverColors.From([new Rgb(r, g, b), new Rgb(r, g, b)]).Strip;
        Assert.True(Contrast(new Rgb(255, 255, 255), strip) >= 7);
    }

    [Fact]
    public void The_line_takes_the_covers_strongest_color()
    {
        var line = CoverColors.From([new Rgb(20, 20, 30), new Rgb(20, 20, 30), new Rgb(228, 87, 46)]).Line;
        Assert.True(line.R > line.G && line.G > line.B);
    }

    [Fact]
    public void A_grey_cover_gets_the_plain_line() =>
        Assert.Equal(CoverColors.Plain.Line, CoverColors.From([new Rgb(90, 90, 92), new Rgb(200, 200, 198)]).Line);

    [Fact]
    public void No_picture_gets_the_plain_colors() => Assert.Equal(CoverColors.Plain, CoverColors.From([]));

    private static double Contrast(Rgb a, Rgb b) => (Light(a) + 0.05) / (Light(b) + 0.05);

    private static double Light(Rgb c) => 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);

    private static double Linear(byte v)
    {
        double s = v / 255.0;
        return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }
}
