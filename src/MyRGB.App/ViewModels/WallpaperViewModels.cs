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
        host.Wallpaper.StatusChanged += () => Dispatcher.UIThread.Post(() =>
        {
            OnPropertyChanged(nameof(DecodingNote));
            OnPropertyChanged(nameof(Status));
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
        if (_source != _host.Settings.WallpaperSource)
        {
            _source = _host.Settings.WallpaperSource;
            OnPropertyChanged(nameof(Source));
            NotifyTabs();
        }
        foreach (var s in Scenes) s.IsSelected = s.Id == _host.Settings.WallpaperPresetId;
        if (_video != _host.Settings.WallpaperVideo) { _video = _host.Settings.WallpaperVideo; OnPropertyChanged(nameof(Video)); OnPropertyChanged(nameof(VideoName)); }
        RefreshFree();
        OnPropertyChanged(nameof(Status));
    }

    /// <summary>Follow the desktop windows once the app has made them.</summary>
    public void Attach(WallpaperDisplay display) =>
        display.StatusChanged += () => Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(Status)));

    public List<WallpaperSceneViewModel> Scenes { get; private set; } = [];

    [ObservableProperty] private bool _on;
    [ObservableProperty] private WallpaperSource _source;
    [ObservableProperty] private string? _picture;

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

    /// <summary>Older settings can still be on a single preset; the button only shows for them.</summary>
    public bool OfferPreset => Source == WallpaperSource.Preset;

    private void NotifyTabs()
    {
        OnPropertyChanged(nameof(FromFree));
        OnPropertyChanged(nameof(FromLights));
        OnPropertyChanged(nameof(FromPreset));
        OnPropertyChanged(nameof(FromPicture));
        OnPropertyChanged(nameof(FromVideo));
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
        NotifyTabs();
        RefreshFree();
        Apply();
    }

    partial void OnVideoChanged(string? value)
    {
        _host.Settings.WallpaperVideo = value;
        OnPropertyChanged(nameof(VideoName));
        RefreshFree();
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
