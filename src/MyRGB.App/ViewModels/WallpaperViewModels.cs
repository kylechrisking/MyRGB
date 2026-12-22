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
using System.Net.Http;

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

/// <summary>One of the free wallpapers, downloaded the first time it is picked.</summary>
public sealed partial class FreeWallpaperViewModel(FreeWallpaper wallpaper, WallpapersViewModel owner) : ObservableObject
{
    public FreeWallpaper Wallpaper => wallpaper;
    public string Name => wallpaper.Name;
    public string About => wallpaper.About;

    /// <summary>The small preview picture that ships with MyRGB, when there is one.</summary>
    public Avalonia.Media.Imaging.Bitmap? Thumbnail { get; } = LoadThumbnail(wallpaper.Id);

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isDownloaded;
    [ObservableProperty] private bool _isDownloading;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string? _problem;

    /// <summary>"About 24 MB to download", "Downloading, 40%", or "On your PC".</summary>
    public string State => IsDownloading ? $"Downloading, {(int)(Progress * 100)}%"
        : IsDownloaded ? "On your PC"
        : $"{wallpaper.SizeText} to download";

    partial void OnIsDownloadedChanged(bool value) => OnPropertyChanged(nameof(State));
    partial void OnIsDownloadingChanged(bool value) => OnPropertyChanged(nameof(State));
    partial void OnProgressChanged(double value) => OnPropertyChanged(nameof(State));

    [RelayCommand] private Task Choose() => owner.ChooseFreeAsync(this);

    private static Avalonia.Media.Imaging.Bitmap? LoadThumbnail(string id)
    {
        var uri = new Uri($"avares://MyRGB/Assets/FreeWallpapers/{id}.jpg");
        try { return Avalonia.Platform.AssetLoader.Exists(uri) ? new Avalonia.Media.Imaging.Bitmap(Avalonia.Platform.AssetLoader.Open(uri)) : null; }
        catch (Exception) { return null; }
    }
}

/// <summary>One screen, or every screen, as a button above the wallpaper choices.</summary>
public sealed partial class WallpaperScreenViewModel(string? key, string name, WallpapersViewModel owner) : ObservableObject
{
    /// <summary>Windows' device name for the screen; null for "every screen".</summary>
    public string? Key => key;
    public string Name => name;

    [ObservableProperty] private bool _isSelected;

    /// <summary>The screen shows a wallpaper of its own, not the one the others share.</summary>
    [ObservableProperty] private bool _hasOwn;

    [RelayCommand] private void Choose() => owner.ChooseScreen(Key);
}

/// <summary>
/// The Wallpapers page: MyRGB's moving wallpaper behind the desktop icons, what it plays (the same on
/// every screen, or a screen its own), and lights that take their colors from it. The choices on the page
/// edit the screen picked at the top: every screen without its own, or one screen with its own.
/// </summary>
public sealed partial class WallpapersViewModel : ObservableObject
{
    private readonly AppHost _host;
    private Func<IReadOnlyList<WallpaperScreen>> _screens = () => [];

    /// <summary>The screen the choices edit; null for every screen without its own.</summary>
    private string? _target;

    /// <summary>True while the page's fields are filled from the settings, so nothing is written back.</summary>
    private bool _loading;

    /// <summary>The choice the page's fields were last filled from or wrote.</summary>
    private WallpaperChoice? _loaded;

    public WallpapersViewModel(AppHost host)
    {
        _host = host;
        Away = new AwayViewModel(host);
        NowPlaying = new NowPlayingViewModel(host);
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
        _loaded = Current;
        host.Wallpaper.StatusChanged += () => Dispatcher.UIThread.Post(() =>
        {
            OnPropertyChanged(nameof(DecodingNote));
            OnPropertyChanged(nameof(Status));
            MarkShowing();
        });
        Free = FreeWallpapers.All.Select(w => new FreeWallpaperViewModel(w, this)).ToList();
        RefreshFree();
        _showFree = _source == WallpaperSource.Video && FreeFor(_video) is not null;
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
        if (Current != _loaded) LoadTarget();
        MarkShowing();
        RefreshFree();
        OnPropertyChanged(nameof(Status));
    }

    /// <summary>Follow the desktop windows once the app has made them.</summary>
    public void Attach(WallpaperDisplay display)
    {
        _screens = () => display.Screens;
        display.StatusChanged += () => Dispatcher.UIThread.Post(() =>
        {
            RefreshScreens();
            OnPropertyChanged(nameof(Status));
        });
        RefreshScreens();
    }

    /// <summary>For tools that draw the page with no desktop to put a wallpaper on: these screens instead.</summary>
    public void UseScreens(IReadOnlyList<WallpaperScreen> screens)
    {
        _screens = () => screens;
        _host.Wallpaper.SetScreens(screens);
        RefreshScreens();
    }

    // ----- Screens -----

    /// <summary>"Every screen", then each screen, while there's more than one.</summary>
    public List<WallpaperScreenViewModel> Screens { get; private set; } = [];

    public bool ManyScreens => Screens.Count > 2;

    private string? OwnKey => _target is { } key && _host.Wallpaper.OwnOf(key) is not null ? key : null;

    /// <summary>The picked screen shows the same as the others, so there's nothing of its own to edit.</summary>
    public bool TargetFollows => _target is not null && OwnKey is null;

    /// <summary>The choices are on show: every screen, or a screen with its own wallpaper.</summary>
    public bool Editing => !TargetFollows;

    public bool TargetIsScreen => OwnKey is not null;

    public string TargetName => Screens.FirstOrDefault(s => s.Key == _target)?.Name ?? "This screen";

    /// <summary>A line under the screen buttons on what the picked one does.</summary>
    public string ScreenNote
    {
        get
        {
            if (_target is not null)
                return TargetFollows
                    ? $"{TargetName} shows the same as the other screens."
                    : $"{TargetName} has its own wallpaper. What you pick below shows only there.";
            var own = Screens.Where(s => s.HasOwn).Select(s => s.Name).ToList();
            return own.Count == 0
                ? "Every screen shows the same wallpaper. Pick a screen to give it its own."
                : $"What you pick below shows on every screen except {Join(own)}, which {(own.Count == 1 ? "has its" : "have their")} own.";
        }
    }

    internal void ChooseScreen(string? key)
    {
        _target = key;
        LoadTarget();
    }

    /// <summary>Give the picked screen its own wallpaper, starting from what it shows now.</summary>
    [RelayCommand]
    private void GiveScreenItsOwn()
    {
        if (_target is not { } key || OwnKey is not null) return;
        _host.Settings.WallpaperScreens = [.. _host.Settings.WallpaperScreens, ScreenWallpaper.From(key, _host.Wallpaper.MainChoice)];
        Apply();
        LoadTarget();
    }

    /// <summary>The picked screen goes back to showing what the others show.</summary>
    [RelayCommand]
    private void UseSameAsOthers()
    {
        if (_target is not { } key) return;
        _host.Settings.WallpaperScreens = [.. _host.Settings.WallpaperScreens.Where(s => s.Screen != key)];
        Apply();
        LoadTarget();
    }

    private void RefreshScreens()
    {
        var screens = _screens();
        if (_target is not null && screens.All(s => s.Key != _target)) _target = null; // unplugged
        Screens = screens.Count < 2 ? [] :
        [
            new WallpaperScreenViewModel(null, "Every screen", this),
            .. screens.Select(s => new WallpaperScreenViewModel(s.Key, s.Name, this)),
        ];
        OnPropertyChanged(nameof(Screens));
        OnPropertyChanged(nameof(ManyScreens));
        LoadTarget();
    }

    /// <summary>What the page's choices show and edit: the picked screen's own, or the one the screens share.</summary>
    private WallpaperChoice Current => OwnKey is { } key ? _host.Wallpaper.ChoiceFor(key) : _host.Wallpaper.MainChoice;

    /// <summary>Change what the picked screen (or every screen without its own) shows. Without
    /// <paramref name="refresh"/> the wallpaper picks the change up on its own, and the screens don't blink.</summary>
    private void Write(Func<WallpaperChoice, WallpaperChoice> change, bool refresh = true)
    {
        if (_loading) return;
        var next = change(Current);
        if (OwnKey is { } key)
            _host.Settings.WallpaperScreens = [.. _host.Settings.WallpaperScreens.Select(s => s.Screen == key ? ScreenWallpaper.From(key, next) : s)];
        else
        {
            var s = _host.Settings;
            (s.WallpaperSource, s.WallpaperPresetId, s.WallpaperPicture, s.WallpaperVideo, s.WallpaperWeb) = (next.Source, next.PresetId, next.Picture, next.Video, next.Web);
            if (!ReferenceEquals(next.Playlist, s.WallpaperPlaylist)) s.WallpaperPlaylist = [.. next.Playlist];
            (s.WallpaperPlaylistMinutes, s.WallpaperPlaylistShuffle) = (next.PlaylistMinutes, next.PlaylistShuffle);
        }
        _loaded = Current;
        if (refresh) Apply();
        else _host.ScheduleSave();
    }

    /// <summary>Fill the page's choices from the picked screen's settings.</summary>
    private void LoadTarget()
    {
        var c = Current;
        _loading = true;
        try
        {
            Source = c.Source;
            Picture = c.Picture;
            Video = c.Video;
            Web = c.Web;
            WebAddress = c.Web is { } w && WallpaperPlaylist.IsWebAddress(w) ? w : null;
            PlaylistShuffle = c.PlaylistShuffle;
            PlaylistEvery = MinuteLabel(c.PlaylistMinutes);
            if (!Playlist.Select(p => p.Item).SequenceEqual(c.Playlist))
            {
                Playlist.Clear();
                foreach (var item in c.Playlist) Playlist.Add(new PlaylistItemViewModel(item, this));
            }
            ShowFree = c.Source == WallpaperSource.Video && FreeFor(c.Video) is not null;
        }
        finally { _loading = false; }
        _loaded = c;
        foreach (var s in Scenes) s.IsSelected = s.Id == c.PresetId;
        foreach (var s in Screens)
        {
            s.IsSelected = s.Key == _target;
            s.HasOwn = s.Key is { } key && _host.Wallpaper.OwnOf(key) is not null;
        }
        NotifyTabs();
        RefreshFree();
        MarkShowing();
        foreach (var name in new[] { nameof(PictureName), nameof(VideoName), nameof(WebName), nameof(PlaylistEmpty), nameof(TargetFollows), nameof(Editing),
                     nameof(TargetIsScreen), nameof(TargetName), nameof(ScreenNote), nameof(Status), nameof(DecodingNote) })
            OnPropertyChanged(name);
    }

    public List<WallpaperSceneViewModel> Scenes { get; private set; } = [];

    /// <summary>The wallpaper on the lock screen and as the screensaver.</summary>
    public AwayViewModel Away { get; }

    /// <summary>The now playing widget on the desktop.</summary>
    public NowPlayingViewModel NowPlaying { get; }

    [ObservableProperty] private bool _on;
    [ObservableProperty] private WallpaperSource _source;
    [ObservableProperty] private string? _picture;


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
        OnPropertyChanged(nameof(WebName));
        Write(c => c with { Web = value });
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
        Write(c => c with { PlaylistShuffle = value }, refresh: false);
    }

    public IReadOnlyList<string> PlaylistChoices { get; } = WallpaperPlaylist.MinuteChoices.Select(MinuteLabel).ToList();

    [ObservableProperty] private string _playlistEvery;

    partial void OnPlaylistEveryChanged(string value)
    {
        int i = PlaylistChoices.ToList().IndexOf(value);
        if (i < 0) return;
        Write(c => c with { PlaylistMinutes = WallpaperPlaylist.MinuteChoices[i] }, refresh: false);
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
    private void NextInPlaylist() => _host.Wallpaper.NextItem(OwnKey);

    /// <summary>
    /// A new list each time: the wallpaper thread may be reading the old one. It picks the new list
    /// up on its next tick by itself, so the screens aren't rebuilt (and don't blink) for an edit.
    /// </summary>
    private void SavePlaylist()
    {
        Write(c => c with { Playlist = Playlist.Select(p => p.Item).ToList() }, refresh: false);
        OnPropertyChanged(nameof(PlaylistEmpty));
    }

    private void MarkShowing()
    {
        var shown = _host.Wallpaper.ShownFor(OwnKey).Item;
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

    /// <summary>The free wallpapers, in the order they are offered.</summary>
    public List<FreeWallpaperViewModel> Free { get; }

    /// <summary>The page shows the free wallpapers to pick from. Browsing them changes nothing on
    /// the desktop until one is picked.</summary>
    [ObservableProperty] private bool _showFree;

    partial void OnShowFreeChanged(bool value) => NotifyTabs();

    public bool FromFree => ShowFree;
    public bool FromLights => !ShowFree && Source == WallpaperSource.Lights;
    public bool FromPreset => !ShowFree && Source == WallpaperSource.Preset;
    public bool FromPicture => !ShowFree && Source == WallpaperSource.Picture;
    public bool FromVideo => !ShowFree && Source == WallpaperSource.Video;
    public bool FromWeb => !ShowFree && Source == WallpaperSource.Web;
    public bool FromPlaylist => !ShowFree && Source == WallpaperSource.Playlist;

    /// <summary>Older settings can still be on a single preset; the button only shows for them.</summary>
    public bool OfferPreset => Source == WallpaperSource.Preset;

    private void NotifyTabs()
    {
        OnPropertyChanged(nameof(FromFree));
        OnPropertyChanged(nameof(FromLights));
        OnPropertyChanged(nameof(FromPreset));
        OnPropertyChanged(nameof(FromPicture));
        OnPropertyChanged(nameof(FromVideo));
        OnPropertyChanged(nameof(FromWeb));
        OnPropertyChanged(nameof(FromPlaylist));
        OnPropertyChanged(nameof(OfferPreset));
    }

    public string PictureName => Picture is { } p ? Path.GetFileName(p) : "No picture chosen";

    [ObservableProperty] private string? _video;

    public string VideoName => FreeFor(Video) is { } free ? free.Name
        : Video is { } v ? Path.GetFileName(v) : "No video chosen";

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
            if (!On || !w.PlayingVideo)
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
            bool showing = App.Wallpaper is { Showing: true };
            var w = _host.Wallpaper;
            // Screens with their own wallpaper, then the rest sharing one.
            var parts = _screens().GroupBy(s => w.OwnOf(s.Key) is null ? null : s.Key).ToList();
            string what = parts.Count <= 1
                ? Describe(parts.FirstOrDefault()?.Key)
                : Join(parts.Select(g => $"{Describe(g.Key)} on {Join(g.Select(s => s.Name.Split(" (")[0]).ToList())}").ToList());
            if (showing && w.PausedForBattery)
                return $"Showing {what}, paused because your PC is running on battery. It plays again when you plug in, or turn off \"Pause on battery\" in Settings > Video wallpapers.";
            return showing ? $"Showing {what} behind your desktop icons." : $"Set to show {what}.";
        }
    }

    /// <summary>What a screen with its own wallpaper (or the ones sharing one, null) shows, in a few words.</summary>
    private string Describe(string? owner)
    {
        var c = owner is null ? _host.Wallpaper.MainChoice : _host.Wallpaper.ChoiceFor(owner);
        return c.Source switch
        {
            WallpaperSource.Lights => $"whatever your lights play ({_host.Engine.ActivePreset?.Name ?? "nothing yet"})",
            WallpaperSource.Picture => c.Picture is { } pic ? Path.GetFileName(pic) : "no picture yet",
            WallpaperSource.Video => FreeFor(c.Video) is { } free ? free.Name : c.Video is { } v ? Path.GetFileName(v) : "no video yet",
            WallpaperSource.Web => c.Web is { } web ? WallpaperPlaylist.NameOf(web) : "no page yet",
            WallpaperSource.Playlist => _host.Wallpaper.ShownFor(owner).Item is { } item ? $"{WallpaperPlaylist.NameOf(item)} from {(owner is null ? "your" : "its")} playlist" : "a playlist",
            _ => (c.PresetId is { } id ? _host.Presets.Find(id)?.Name : null) ?? "a preset",
        };
    }

    private static string Join(IReadOnlyList<string> items) => items.Count switch
    {
        0 => "",
        1 => items[0],
        _ => string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1],
    };


    partial void OnOnChanged(bool value)
    {
        _host.Settings.WallpaperOn = value;
        Apply();
    }

    partial void OnSourceChanged(WallpaperSource value)
    {
        NotifyTabs();
        RefreshFree();
        Write(c => c with { Source = value });
    }

    partial void OnVideoChanged(string? value)
    {
        OnPropertyChanged(nameof(VideoName));
        RefreshFree();
        Write(c => c with { Video = value });
    }

    partial void OnPictureChanged(string? value)
    {
        OnPropertyChanged(nameof(PictureName));
        Write(c => c with { Picture = value });
    }

    internal void ChooseScene(string id)
    {
        foreach (var s in Scenes) s.IsSelected = s.Id == id;
        Write(c => c with { PresetId = id });
        if (Source != WallpaperSource.Preset) Source = WallpaperSource.Preset;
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
            .Select(p => new WallpaperSceneViewModel(p, _host.Effects.Find(p.EffectId), this) { IsSelected = p.Id == Current.PresetId })
            .ToList();
        OnPropertyChanged(nameof(Scenes));
    }

    [RelayCommand]
    private void SetSource(string? source)
    {
        if (source == "Free") { ShowFree = true; return; }
        ShowFree = false;
        if (Enum.TryParse<WallpaperSource>(source, out var s)) Source = s;
    }

    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("MyRGB");
        return http;
    }

    /// <summary>The free wallpaper a video path belongs to, when it is one of them.</summary>
    private static FreeWallpaper? FreeFor(string? video) =>
        video is null ? null
        : FreeWallpapers.All.FirstOrDefault(w => string.Equals(Path.GetFullPath(FreeWallpapers.PathIn(FreeWallpapers.DefaultFolder, w)), Path.GetFullPath(video), StringComparison.OrdinalIgnoreCase));

    private void RefreshFree()
    {
        var playing = Source == WallpaperSource.Video ? FreeFor(Video) : null;
        foreach (var f in Free)
        {
            if (!f.IsDownloading) f.IsDownloaded = FreeWallpapers.IsDownloaded(FreeWallpapers.DefaultFolder, f.Wallpaper);
            f.IsSelected = playing?.Id == f.Wallpaper.Id;
        }
    }

    /// <summary>Show a free wallpaper, downloading it first if it isn't on the PC yet.</summary>
    internal async Task ChooseFreeAsync(FreeWallpaperViewModel item)
    {
        if (item.IsDownloading) return;
        item.Problem = null;
        string folder = FreeWallpapers.DefaultFolder;
        string path;
        if (FreeWallpapers.IsDownloaded(folder, item.Wallpaper)) path = FreeWallpapers.PathIn(folder, item.Wallpaper);
        else
        {
            item.IsDownloading = true;
            item.Progress = 0;
            try
            {
                path = await FreeWallpapers.DownloadAsync(Http, item.Wallpaper, folder,
                    new Progress<double>(p => item.Progress = p));
                item.IsDownloaded = true;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException or InvalidDataException)
            {
                item.Problem = ex is InvalidDataException
                    ? "The download came through damaged, so it wasn't used. Try again."
                    : "Couldn't download it. Check your internet connection and try again.";
                return;
            }
            finally { item.IsDownloading = false; }
        }
        ShowFree = true;
        Video = path;
        Source = WallpaperSource.Video;
        RefreshFree();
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
        ShowFree = false;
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
