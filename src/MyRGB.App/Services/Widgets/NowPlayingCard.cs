using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using MyRGB.Core.Media;

namespace MyRGB.App.Services.Widgets;

/// <summary>
/// The now playing widget's look: the album cover, whole and with nothing drawn over it, and a strip under it
/// in a dark color from the cover with a progress line, the song and the artist. While the mouse is over it,
/// previous, play or pause and next take the place of the words.
/// </summary>
public sealed class NowPlayingCard : Border
{
    public const double CardWidth = 248, StripHeight = 72, CardHeight = CardWidth + StripHeight;

    private static readonly FontFamily Manrope = FontFamily.Parse("avares://MyRGB/Assets/Fonts#Manrope");
    private static readonly Geometry PreviousIcon = Geometry.Parse("M20,4 V20 L8,12 Z M4,4 H7 V20 H4 Z");
    private static readonly Geometry PlayIcon = Geometry.Parse("M6,3 V21 L20,12 Z");
    private static readonly Geometry PauseIcon = Geometry.Parse("M5,3 H10 V21 H5 Z M14,3 H19 V21 H14 Z");
    private static readonly Geometry NextIcon = Geometry.Parse("M4,4 V20 L16,12 Z M17,4 H20 V20 H17 Z");
    private static readonly Geometry NoteIcon = Geometry.Parse("M9,3 H20 V7 H11 V17 A3.5,3 0 1 1 9,14.3 Z");

    private readonly Image _cover = new() { Stretch = Stretch.Uniform };
    private readonly Avalonia.Controls.Shapes.Path _note = new()
    {
        Data = NoteIcon, Stretch = Stretch.Uniform, Width = 64, Height = 64, Opacity = 0.35, Fill = Brushes.White,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly Border _line = new() { Height = 3, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Border _track = new() { Height = 3, VerticalAlignment = VerticalAlignment.Top, Background = new SolidColorBrush(Colors.White, 0.16) };
    private readonly TextBlock _title = Words(18, FontWeight.Bold, Brushes.White);
    private readonly TextBlock _artist = Words(14.5, FontWeight.Normal, new SolidColorBrush(Colors.White, 0.68));
    private readonly StackPanel _words, _buttons;
    private readonly Border _previous, _play, _next;
    private readonly Avalonia.Controls.Shapes.Path _playIcon;
    private NowPlaying? _song;
    private byte[]? _coverBytes;

    public event Action? PreviousPressed;
    public event Action? PlayPausePressed;
    public event Action? NextPressed;

    public NowPlayingCard()
    {
        Width = CardWidth;
        Height = CardHeight;

        _track.Child = _line;
        _words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 3, 16, 0), Children = { _title, _artist } };
        (_previous, _) = Button(PreviousIcon, () => PreviousPressed?.Invoke());
        (_play, _playIcon) = Button(PauseIcon, () => PlayPausePressed?.Invoke());
        (_next, _) = Button(NextIcon, () => NextPressed?.Invoke());
        _buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 10, IsVisible = false, Margin = new Thickness(0, 3, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Children = { _previous, _play, _next },
        };
        var strip = new Grid { Height = StripHeight, Children = { _track, _words, _buttons } };
        DockPanel.SetDock(strip, Dock.Bottom);
        Child = new DockPanel { Children = { strip, new Panel { Children = { _note, _cover } } } };
        PointerEntered += (_, _) => Hovering = true;
        PointerExited += (_, _) => Hovering = false;
        Paint(CoverColors.Plain);
    }

    /// <summary>The buttons show instead of the words.</summary>
    public bool Hovering
    {
        get => _buttons.IsVisible;
        set
        {
            _buttons.IsVisible = value;
            _words.IsVisible = !value;
        }
    }

    /// <summary>Show this song. A cover it can't read counts as none.</summary>
    public void Show(NowPlaying song, byte[]? cover)
    {
        _song = song;
        _title.Text = song.Title;
        _artist.Text = song.Artist;
        _artist.IsVisible = song.Artist.Length > 0;
        _playIcon.Data = song.Playing ? PauseIcon : PlayIcon;
        Enable(_previous, song.CanPrevious);
        Enable(_play, song.CanPlayPause);
        Enable(_next, song.CanNext);
        if (!Same(cover, _coverBytes))
        {
            _coverBytes = cover;
            var old = _cover.Source as Bitmap;
            var bitmap = Load(cover);
            _cover.Source = bitmap;
            _note.IsVisible = bitmap is null;
            Paint(bitmap is null ? CoverColors.Plain : CoverColors.From(Wallpaper.WallpaperRenderer.Shrink(bitmap, 16).Pixels));
            old?.Dispose();
        }
        Tick(DateTime.UtcNow);
    }

    /// <summary>Move the progress line to where the song is now.</summary>
    public void Tick(DateTime utcNow)
    {
        var progress = _song?.Progress(utcNow);
        _track.IsVisible = progress is not null;
        _line.Width = Math.Round((progress ?? 0) * CardWidth);
    }

    private static bool Same(byte[]? a, byte[]? b) => ReferenceEquals(a, b) || (a is not null && b is not null && a.AsSpan().SequenceEqual(b));

    private static Bitmap? Load(byte[]? bytes)
    {
        if (bytes is null) return null;
        try { return new Bitmap(new MemoryStream(bytes)); }
        catch (Exception) { return null; } // the decoder throws all sorts for a picture it doesn't know
    }

    private void Paint(CoverColors colors)
    {
        Background = new SolidColorBrush(Color.FromRgb(colors.Strip.R, colors.Strip.G, colors.Strip.B));
        _line.Background = new SolidColorBrush(Color.FromRgb(colors.Line.R, colors.Line.G, colors.Line.B));
    }

    private static TextBlock Words(double size, FontWeight weight, IBrush brush) =>
        new() { FontFamily = Manrope, FontSize = size, FontWeight = weight, Foreground = brush, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 };

    private static void Enable(Border button, bool on)
    {
        button.IsEnabled = on;
        button.Opacity = on ? 1 : 0.3;
    }

    private static (Border, Avalonia.Controls.Shapes.Path) Button(Geometry icon, Action press)
    {
        var path = new Avalonia.Controls.Shapes.Path { Data = icon, Fill = Brushes.White, Width = 24, Height = 24 };
        var button = new Border { Width = 48, Height = 48, Background = Brushes.Transparent, Padding = new Thickness(12), Child = path, Cursor = new Cursor(StandardCursorType.Hand) };
        button.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(button).Properties.IsLeftButtonPressed) return;
            e.Handled = true; // not the start of a drag
            press();
        };
        return (button, path);
    }
}
