using Avalonia.Media.Imaging;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using MyRGB.Core.Wallpaper;

namespace MyRGB.App.Services.Wallpaper;

/// <summary>
/// A web page drawn inside one wallpaper window, by WebView2 (the Edge engine that comes with
/// Windows 10 and 11). The page is kept on a short leash: no sound, no popups or new windows, no
/// downloads, no permission asks (camera, location, notifications), no right-click menu or dev
/// tools, and it can't wander off to another site once it has loaded. A page on this PC is served
/// from its own folder under a private address, so it can load the files next to it and nothing else.
/// </summary>
internal sealed class WebWallpaper : IDisposable
{
    /// <summary>The private address a page on this PC is served from.</summary>
    private const string LocalHost = "wallpaper.myrgb.invalid";

    private static Task<CoreWebView2Environment>? _environment;

    private readonly IntPtr _parent;
    private readonly ILogger _log;
    private CoreWebView2Controller? _controller;
    private Task? _starting;
    private string? _item;
    private string? _settledHost;
    private string? _mappedFolder;
    private bool _visible = true;
    private bool _disposed;
    private System.Drawing.Rectangle _bounds;

    public WebWallpaper(IntPtr parent, int width, int height, ILogger log)
    {
        _parent = parent;
        _bounds = new System.Drawing.Rectangle(0, 0, width, height);
        _log = log;
    }

    /// <summary>Raised (on the UI thread) when the page can't be shown, with a sentence saying why.</summary>
    public event Action<string>? Failed;

    /// <summary>Show this page: an http(s) address, or an .html file on this PC. Same page again does nothing.</summary>
    public async void Show(string item)
    {
        if (item == _item || _disposed) return;
        _item = item;
        try
        {
            await (_starting ??= StartAsync());
            if (_disposed || _controller is not { } c || item != _item) return;
            Navigate(c.CoreWebView2, item);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            Failed?.Invoke("Web page wallpapers need Microsoft Edge WebView2, which comes with Windows 11 and most Windows 10 PCs. It isn't on this one; you can get it free from Microsoft.");
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ArgumentException or UnauthorizedAccessException or IOException)
        {
            _log.LogWarning("Couldn't show the web wallpaper {Item}: {Reason}", item, ex.Message);
            Failed?.Invoke($"Couldn't show {WallpaperPlaylist.NameOf(item)}.");
        }
    }

    /// <summary>Show or hide the page. Hidden (a game covers the screen), Edge slows its timers and stops drawing.</summary>
    public void SetVisible(bool visible)
    {
        _visible = visible;
        if (_controller is { } c) c.IsVisible = visible;
    }

    /// <summary>A small copy of what the page shows right now, for the lights; null if it can't be had.</summary>
    public async Task<WallpaperFrame?> CaptureAsync(int width)
    {
        if (_controller?.CoreWebView2 is not { } web || !_visible) return null;
        using var png = new MemoryStream();
        await web.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, png);
        if (png.Length == 0) return null;
        png.Position = 0;
        using var bitmap = new Bitmap(png);
        return WallpaperRenderer.Shrink(bitmap, width);
    }

    private async Task StartAsync()
    {
        _environment ??= CoreWebView2Environment.CreateAsync(null, Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyRGB", "WebWallpaper"));
        var environment = await _environment;
        var controller = await environment.CreateCoreWebView2ControllerAsync(_parent);
        if (_disposed) { controller.Close(); return; }
        _controller = controller;
        controller.DefaultBackgroundColor = System.Drawing.Color.Black;
        controller.Bounds = _bounds;
        controller.IsVisible = _visible;

        var web = controller.CoreWebView2;
        var s = web.Settings;
        s.AreDevToolsEnabled = false;
        s.AreDefaultContextMenusEnabled = false;
        s.AreDefaultScriptDialogsEnabled = false; // alert() and friends are dropped (see ScriptDialogOpening)
        s.AreBrowserAcceleratorKeysEnabled = false;
        s.IsStatusBarEnabled = false;
        s.IsZoomControlEnabled = false;
        s.IsPinchZoomEnabled = false;
        s.IsSwipeNavigationEnabled = false;
        s.IsGeneralAutofillEnabled = false;
        s.IsPasswordAutosaveEnabled = false;
        s.IsBuiltInErrorPageEnabled = true;
        web.IsMuted = true; // like video wallpapers: never any sound

        web.NewWindowRequested += (_, e) => e.Handled = true; // popups and target=_blank go nowhere
        web.DownloadStarting += (_, e) => e.Cancel = true;
        web.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        web.ScriptDialogOpening += (_, _) => { }; // answered as if closed straight away
        web.BasicAuthenticationRequested += (_, e) => e.Cancel = true;
        web.NavigationStarting += OnNavigationStarting;
        web.NavigationCompleted += (_, e) =>
        {
            if (!e.IsSuccess) _log.LogInformation("Web wallpaper didn't load: {Status}", e.WebErrorStatus);
            if (_settledHost is null && Uri.TryCreate(web.Source, UriKind.Absolute, out var at)) _settledHost = at.Host;
        };
        web.ProcessFailed += (_, e) =>
        {
            _log.LogWarning("Web wallpaper's page process stopped ({Kind}); loading it again", e.ProcessFailedKind);
            if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                web.Reload();
        };
    }

    private void Navigate(CoreWebView2 web, string item)
    {
        _settledHost = null;
        if (WallpaperPlaylist.IsWebAddress(item))
        {
            web.Navigate(item);
            return;
        }
        if (!File.Exists(item)) { Failed?.Invoke($"{Path.GetFileName(item)} isn't there any more."); return; }
        string folder = Path.GetDirectoryName(Path.GetFullPath(item))!;
        if (folder != _mappedFolder)
        {
            if (_mappedFolder is not null) web.ClearVirtualHostNameToFolderMapping(LocalHost);
            web.SetVirtualHostNameToFolderMapping(LocalHost, folder, CoreWebView2HostResourceAccessKind.DenyCors);
            _mappedFolder = folder;
        }
        web.Navigate($"https://{LocalHost}/{Uri.EscapeDataString(Path.GetFileName(item))}");
    }

    /// <summary>Until the page has loaded anything goes (sites redirect); after that it stays on its own site.</summary>
    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var to) || to.Scheme is not ("https" or "http"))
        {
            e.Cancel = true; // no file:, mailto:, ms-settings: or app links
            return;
        }
        if (_settledHost is not null && !string.Equals(to.Host, _settledHost, StringComparison.OrdinalIgnoreCase))
        {
            _log.LogDebug("Web wallpaper tried to go to {Host}; kept it on {Settled}", to.Host, _settledHost);
            e.Cancel = true;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _controller?.Close();
        _controller = null;
    }
}
