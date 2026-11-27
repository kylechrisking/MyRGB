using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MyRGB.App.Services;
using MyRGB.App.Services.Wallpaper;
using MyRGB.Core.Effects;
using MyRGB.Core.Wallpaper;
using MyRGB.Core.Presets;

namespace MyRGB.App.ViewModels;

/// <summary>One preset offered as a wallpaper scene.</summary>
public sealed partial class WallpaperSceneViewModel(Preset preset, EffectDefinition? effect, WallpapersViewModel owner) : ObservableObject
{
    public string Id => preset.Id;
    public string Name => preset.Name;
    public EffectDefinition? Effect => effect;
    public IReadOnlyDictionary<string, string> Settings => preset.Settings;

    [ObservableProperty] private bool _isSelected;

    [RelayCommand] private void Choose() => owner.ChooseScene(Id);
}

/// <summary>One picture, video or web page in the wallpaper playlist.</summary>
public sealed partial class PlaylistItemViewModel(string item, WallpapersViewModel owner) : ObservableObject
{
    public string Item => item;
    public string Name => WallpaperPlaylist.NameOf(item);

    public string Kind => WallpaperPlaylist.KindOf(item) switch
    {
        WallpaperItemKind.Picture => "Picture",
        WallpaperItemKind.Video => "Video",
        WallpaperItemKind.Web => "Web page",
        _ => "?",
    };

    /// <summary>True while this item is the one on screen.</summary>
    [ObservableProperty] private bool _isShowing;

    [RelayCommand] private void Remove() => owner.RemoveFromPlaylist(this);
    [RelayCommand] private void MoveUp() => owner.MoveInPlaylist(this, -1);
}

/// <summary>
/// The Wallpapers page: MyRGB's moving wallpaper behind the desktop icons, what it plays, and lights
/// that take their colors from it.
/// </summary>
public sealed partial class WallpapersViewModel : ObservableObject
{
    private readonly AppHost _host;

    public WallpapersViewModel(AppHost host)
    {
        _host = host;
        _on = host.Settings.WallpaperOn;
        _source = host.Settings.WallpaperSource;
        _picture = host.Settings.WallpaperPicture;
        _video = host.Settings.WallpaperVideo;
        _videoUseGpu = host.Settings.VideoUseGpu;
        _videoPauseOnBattery = host.Settings.VideoPauseOnBattery;
        _web = host.Settings.WallpaperWeb;
        _webAddress = host.Settings.WallpaperWeb is { } w && WallpaperPlaylist.IsWebAddress(w) ? w : null;
        _playlistShuffle = host.Settings.WallpaperPlaylistShuffle;
        _playlistEvery = MinuteLabel(host.Settings.WallpaperPlaylistMinutes);
        Playlist = new(host.Settings.WallpaperPlaylist.Select(i => new PlaylistItemViewModel(i, this)));
        host.Wallpaper.StatusChanged += () => Dispatcher.UIThread.Post(() =>
        {
            OnPropertyChanged(nameof(DecodingNote));
            OnPropertyChanged(nameof(Status));
            MarkShowing();
        });
        RefreshScenes();
        host.Presets.Changed += (_, _) => Dispatcher.UIThread.Post(RefreshScenes);
        host.Lights.StateChanged += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            OnPropertyChanged(nameof(LightsMatch));
            OnPropertyChanged(nameof(LightsLabel));
            OnPropertyChanged(nameof(Status));
        });
        host.Wallpaper.Changed += () => Dispatcher.UIThread.Post(Sync);
    }

    /// <summary>Pick up a change made elsewhere (the API), without writing it back.</summary>
    private void Sync()
    {
        if (_on != _host.Settings.WallpaperOn) { _on = _host.Settings.WallpaperOn; OnPropertyChanged(nameof(On)); }
        if (_source != _host.Settings.WallpaperSource)
        {
            _source = _host.Settings.WallpaperSource;
            OnPropertyChanged(nameof(Source));
            OnPropertyChanged(nameof(FromLights));
            OnPropertyChanged(nameof(FromPreset));
            OnPropertyChanged(nameof(FromPicture));
            OnPropertyChanged(nameof(FromVideo));
            OnPropertyChanged(nameof(FromWeb));
            OnPropertyChanged(nameof(FromPlaylist));
        }
        if (_web != _host.Settings.WallpaperWeb) { _web = _host.Settings.WallpaperWeb; OnPropertyChanged(nameof(Web)); OnPropertyChanged(nameof(WebName)); }
        foreach (var s in Scenes) s.IsSelected = s.Id == _host.Settings.WallpaperPresetId;
        MarkShowing();
        OnPropertyChanged(nameof(Status));
    }

    /// <summary>Follow the desktop windows once the app has made them.</summary>
    public void Attach(WallpaperDisplay display) =>
        display.StatusChanged += () => Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(Status)));

    public List<WallpaperSceneViewModel> Scenes { get; private set; } = [];

    [ObservableProperty] private bool _on;
    [ObservableProperty] private WallpaperSource _source;
    [ObservableProperty] private string? _picture;

    public bool FromLights { get => Source == WallpaperSource.Lights; set { if (value) Source = WallpaperSource.Lights; } }
    public bool FromPreset { get => Source == WallpaperSource.Preset; set { if (value) Source = WallpaperSource.Preset; } }
    public bool FromPicture { get => Source == WallpaperSource.Picture; set { if (value) Source = WallpaperSource.Picture; } }
    public bool FromVideo { get => Source == WallpaperSource.Video; set { if (value) Source = WallpaperSource.Video; } }
    public bool FromWeb { get => Source == WallpaperSource.Web; set { if (value) Source = WallpaperSource.Web; } }
    public bool FromPlaylist { get => Source == WallpaperSource.Playlist; set { if (value) Source = WallpaperSource.Playlist; } }

    // ----- A web page -----

    /// <summary>The page shown when the source is a web page: an address or an .html file.</summary>
    [ObservableProperty] private string? _web;

    /// <summary>What's typed in the address box.</summary>
    [ObservableProperty] private string? _webAddress;

    /// <summary>Why the typed address wasn't taken, until it's changed.</summary>
    [ObservableProperty] private string? _webAddressProblem;

    public string WebName => Web is { } w ? WallpaperPlaylist.NameOf(w) : "No page chosen";

    partial void OnWebChanged(string? value)
    {
        _host.Settings.WallpaperWeb = value;
        OnPropertyChanged(nameof(WebName));
        Apply();
    }

    partial void OnWebAddressChanged(string? value) => WebAddressProblem = null;

    [RelayCommand]
    private void ShowAddress()
    {
        if (WallpaperPlaylist.CleanAddress(WebAddress) is not { } address)
        {
            WebAddressProblem = "That doesn't look like a web address. It should look like example.com/page.";
            return;
        }
        WebAddress = address;
        Web = address;
        Source = WallpaperSource.Web;
    }

    [RelayCommand]
    private async Task ChoosePage()
    {
        if (await PickFiles("Choose a web page", false, new FilePickerFileType("Web pages") { Patterns = Patterns(WallpaperPlaylist.PageTypes) }) is not [var path]) return;
        Web = path;
        Source = WallpaperSource.Web;
    }

    // ----- A playlist -----

    public System.Collections.ObjectModel.ObservableCollection<PlaylistItemViewModel> Playlist { get; }

    public bool PlaylistEmpty => Playlist.Count == 0;

    /// <summary>What's typed in the playlist's address box.</summary>
    [ObservableProperty] private string? _playlistAddress;

    [ObservableProperty] private string? _playlistAddressProblem;

    partial void OnPlaylistAddressChanged(string? value) => PlaylistAddressProblem = null;

    [ObservableProperty] private bool _playlistShuffle;

    partial void OnPlaylistShuffleChanged(bool value)
    {
        _host.Settings.WallpaperPlaylistShuffle = value;
        _host.ScheduleSave();
    }

    public IReadOnlyList<string> PlaylistChoices { get; } = WallpaperPlaylist.MinuteChoices.Select(MinuteLabel).ToList();

    [ObservableProperty] private string _playlistEvery;

    partial void OnPlaylistEveryChanged(string value)
    {
        int i = PlaylistChoices.ToList().IndexOf(value);
        if (i < 0) return;
        _host.Settings.WallpaperPlaylistMinutes = WallpaperPlaylist.MinuteChoices[i];
        _host.ScheduleSave();
    }

    private static string MinuteLabel(int minutes) => minutes switch
    {
        1 => "Every minute",
        < 60 => $"Every {minutes} minutes",
        60 => "Every hour",
        _ => $"Every {minutes / 60} hours",
    };

    [RelayCommand]
    private async Task AddToPlaylist()
    {
        var all = WallpaperPlaylist.PictureTypes.Concat(WallpaperPlaylist.VideoTypes).Concat(WallpaperPlaylist.PageTypes).ToArray();
        var paths = await PickFiles("Add to the wallpaper playlist", true,
            new FilePickerFileType("Pictures, videos and web pages") { Patterns = Patterns(all) },
            new FilePickerFileType("Pictures") { Patterns = Patterns(WallpaperPlaylist.PictureTypes) },
            new FilePickerFileType("Videos") { Patterns = Patterns(WallpaperPlaylist.VideoTypes) });
        if (paths is null) return;
        foreach (var path in paths)
            if (WallpaperPlaylist.KindOf(path) != WallpaperItemKind.Unknown && Playlist.All(p => p.Item != path))
                Playlist.Add(new PlaylistItemViewModel(path, this));
        SavePlaylist();
    }

    [RelayCommand]
    private void AddAddressToPlaylist()
    {
        if (WallpaperPlaylist.CleanAddress(PlaylistAddress) is not { } address)
        {
            PlaylistAddressProblem = "That doesn't look like a web address. It should look like example.com/page.";
            return;
        }
        if (Playlist.All(p => p.Item != address)) Playlist.Add(new PlaylistItemViewModel(address, this));
        PlaylistAddress = null;
        SavePlaylist();
    }

    internal void RemoveFromPlaylist(PlaylistItemViewModel item)
    {
        Playlist.Remove(item);
        SavePlaylist();
    }

    internal void MoveInPlaylist(PlaylistItemViewModel item, int by)
    {
        int from = Playlist.IndexOf(item), to = from + by;
        if (from < 0 || to < 0 || to >= Playlist.Count) return;
        Playlist.Move(from, to);
        SavePlaylist();
    }

    [RelayCommand]
    private void NextInPlaylist() => _host.Wallpaper.NextItem();

    /// <summary>
    /// A new list each time: the wallpaper thread may be reading the old one. It picks the new list
    /// up on its next tick by itself, so the screens aren't rebuilt (and don't blink) for an edit.
    /// </summary>
    private void SavePlaylist()
    {
        _host.Settings.WallpaperPlaylist = Playlist.Select(p => p.Item).ToList();
        _host.ScheduleSave();
        OnPropertyChanged(nameof(PlaylistEmpty));
    }

    private void MarkShowing()
    {
        var shown = _host.Wallpaper.Shown.Item;
        foreach (var p in Playlist) p.IsShowing = Source == WallpaperSource.Playlist && p.Item == shown;
    }

    private static List<string> Patterns(IEnumerable<string> types) => types.Select(t => "*" + t).ToList();

    private static async Task<IReadOnlyList<string>?> PickFiles(string title, bool many, params FilePickerFileType[] types)
    {
        var window = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (window is null) return null;
        var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = many, FileTypeFilter = types });
        var paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        return paths.Count > 0 ? paths : null;
    }

    public string PictureName => Picture is { } p ? Path.GetFileName(p) : "No picture chosen";

    [ObservableProperty] private string? _video;

    public string VideoName => Video is { } v ? Path.GetFileName(v) : "No video chosen";

    /// <summary>Settings: video wallpapers decoded by the graphics card.</summary>
    [ObservableProperty] private bool _videoUseGpu;

    partial void OnVideoUseGpuChanged(bool value)
    {
        _host.Settings.VideoUseGpu = value;
        _host.ScheduleSave();
        OnPropertyChanged(nameof(DecodingNote)); // the playing video reopens with the new choice on its next frame
    }

    /// <summary>Settings: video wallpapers wait on their current frame while a laptop runs on battery.</summary>
    [ObservableProperty] private bool _videoPauseOnBattery;

    partial void OnVideoPauseOnBatteryChanged(bool value)
    {
        _host.Settings.VideoPauseOnBattery = value;
        _host.ScheduleSave();
        _host.Wallpaper.Refresh(); // the wallpaper thread pauses or carries on right away
    }

    /// <summary>How the video wallpaper is being decoded right now, in a sentence.</summary>
    public string DecodingNote
    {
        get
        {
            var w = _host.Wallpaper;
            if (!On || Source != WallpaperSource.Video || w.VideoSize.Width == 0)
                return VideoUseGpu ? "No video is playing right now. When one is, your graphics card will play it." : "No video is playing right now. When one is, your processor will play it.";
            if (w.PausedForBattery) return "Right now: the video is paused because your PC is running on battery. It plays again when you plug in.";
            if (w.VideoOnGpu) return "Right now: your graphics card is playing the video.";
            return VideoUseGpu && w.VideoGpuProblem is { } why
                ? $"Right now: your processor is playing the video, because the graphics card couldn't ({why.TrimEnd('.')})."
                : "Right now: your processor is playing the video.";
        }
    }

    /// <summary>True while the lights play Match Wallpaper.</summary>
    public bool LightsMatch => _host.Engine.ActivePreset?.EffectId == WallpaperFeed.EffectId;

    public string LightsLabel => LightsMatch
        ? "Your lights are taking their colors from the wallpaper."
        : $"Your lights are playing {_host.Engine.ActivePreset?.Name ?? "nothing"}.";

    /// <summary>One line on what the desktop shows right now.</summary>
    public string Status
    {
        get
        {
            if (!On) return LightsMatch
                ? "MyRGB's wallpaper is off. Your lights are matching Windows' own wallpaper picture."
                : "MyRGB's wallpaper is off. Windows shows its own.";
            if (App.Wallpaper?.Problem is { } p) return p;
            if (_host.Wallpaper.Problem is { } q) return q;
            int screens = App.Wallpaper is { Showing: true } ? Math.Max(1, CountScreens()) : 0;
            string what = Source switch
            {
                WallpaperSource.Lights => $"whatever your lights play ({_host.Engine.ActivePreset?.Name ?? "nothing yet"})",
                WallpaperSource.Picture => PictureName,
                WallpaperSource.Video => VideoName,
                WallpaperSource.Web => WebName,
                WallpaperSource.Playlist => _host.Wallpaper.Shown.Item is { } item ? $"{WallpaperPlaylist.NameOf(item)} from your playlist" : "your playlist",
                _ => Scenes.FirstOrDefault(s => s.IsSelected)?.Name ?? "a preset",
            };
            if (screens > 0 && Source == WallpaperSource.Video && _host.Wallpaper.PausedForBattery)
                return $"Showing {what}, paused because your PC is running on battery. It plays again when you plug in, or turn off \"Pause on battery\" in Settings > Video wallpapers.";
            return screens > 0 ? $"Showing {what} behind your desktop icons." : $"Set to show {what}.";
        }
    }

    private static int CountScreens() => (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow?.Screens.All.Count ?? 1;

    partial void OnOnChanged(bool value)
    {
        _host.Settings.WallpaperOn = value;
        Apply();
    }

    partial void OnSourceChanged(WallpaperSource value)
    {
        _host.Settings.WallpaperSource = value;
        OnPropertyChanged(nameof(FromLights));
        OnPropertyChanged(nameof(FromPreset));
        OnPropertyChanged(nameof(FromPicture));
        OnPropertyChanged(nameof(FromVideo));
        OnPropertyChanged(nameof(FromWeb));
        OnPropertyChanged(nameof(FromPlaylist));
        Apply();
    }

    partial void OnVideoChanged(string? value)
    {
        _host.Settings.WallpaperVideo = value;
        OnPropertyChanged(nameof(VideoName));
        Apply();
    }

    partial void OnPictureChanged(string? value)
    {
        _host.Settings.WallpaperPicture = value;
        OnPropertyChanged(nameof(PictureName));
        Apply();
    }

    internal void ChooseScene(string id)
    {
        _host.Settings.WallpaperPresetId = id;
        foreach (var s in Scenes) s.IsSelected = s.Id == id;
        if (Source != WallpaperSource.Preset) Source = WallpaperSource.Preset;
        else Apply();
    }

    private void Apply()
    {
        _host.Wallpaper.Refresh();
        _host.ScheduleSave();
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(DecodingNote));
    }

    private void RefreshScenes()
    {
        Scenes = _host.Presets.All
            .Where(p => p.EffectId != WallpaperFeed.EffectId && p.EffectId != MyRGB.Core.Screen.ScreenFeed.EffectId && p.Id != "lights-off")
            .Select(p => new WallpaperSceneViewModel(p, _host.Effects.Find(p.EffectId), this) { IsSelected = p.Id == _host.Settings.WallpaperPresetId })
            .ToList();
        OnPropertyChanged(nameof(Scenes));
    }

    [RelayCommand]
    private void SetSource(string? source)
    {
        if (Enum.TryParse<WallpaperSource>(source, out var s)) Source = s;
    }

    [RelayCommand]
    private void MatchLights() => _host.Lights.ActivatePreset("wallpaper");

    [RelayCommand]
    private async Task ChooseVideo()
    {
        var window = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (window is null) return;
        var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose a wallpaper video",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Videos") { Patterns = ["*.mp4", "*.m4v", "*.mov", "*.wmv", "*.avi", "*.webm", "*.mkv"] }],
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
        Video = path;
        Source = WallpaperSource.Video;
    }

    [RelayCommand]
    private async Task ChoosePicture()
    {
        var window = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (window is null) return;
        var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose a wallpaper picture",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Pictures") { Patterns = ["*.jpg", "*.jpeg", "*.png", "*.bmp", "*.webp"] }],
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
        Picture = path;
        Source = WallpaperSource.Picture;
    }
}
