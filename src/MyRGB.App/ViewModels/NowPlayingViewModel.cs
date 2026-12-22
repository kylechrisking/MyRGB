using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MyRGB.App.Services;
using MyRGB.App.Services.Widgets;

namespace MyRGB.App.ViewModels;

/// <summary>The Wallpapers page's "Now playing" panel: the widget that shows the current song on the desktop.</summary>
public sealed partial class NowPlayingViewModel : ObservableObject
{
    private readonly AppHost _host;
    private NowPlayingWidget? _widget;

    public NowPlayingViewModel(AppHost host)
    {
        _host = host;
        _on = host.Settings.NowPlayingOn;
    }

    /// <summary>Follow the widget once the app has made it.</summary>
    public void Attach(NowPlayingWidget widget)
    {
        _widget = widget;
        widget.Changed += Refresh;
        Refresh();
    }

    [ObservableProperty] private bool _on;

    partial void OnOnChanged(bool value)
    {
        _host.Settings.NowPlayingOn = value;
        _host.ScheduleSave();
        _widget?.Update();
        Refresh();
    }

    /// <summary>The user dragged it somewhere, so there's a corner to put it back in.</summary>
    public bool Moved => On && _host.Settings.NowPlayingPlace is not null;

    public string Note =>
        !On ? "Off. Nothing shows on your desktop."
        : _widget?.Problem
        ?? (_widget?.Song is { } song
            ? $"{(song.Playing ? "Playing" : "Paused")}: {song.Title}{(song.Artist.Length > 0 ? $" by {song.Artist}" : "")}"
            : "Nothing is playing. It shows up when you start some music.");

    [RelayCommand] private void ResetPlace() => _widget?.ResetPlace();

    private void Refresh()
    {
        OnPropertyChanged(nameof(Note));
        OnPropertyChanged(nameof(Moved));
    }
}
