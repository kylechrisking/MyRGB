using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using MyRGB.Core.Media;

namespace MyRGB.App.Services.Widgets;

/// <summary>
/// Asks Windows once a second what's playing, on its own thread, and passes play, pause and skip on to the
/// player. Runs only while the widget is on.
/// </summary>
internal sealed class NowPlayingFeed : IDisposable
{
    private readonly ILogger _log;
    private readonly Thread _thread;
    private readonly BlockingCollection<Action<WindowsMedia>> _presses = [];
    private volatile bool _running = true;

    /// <summary>What's playing and its cover's bytes, on the feed's thread; both null when nothing is.</summary>
    public event Action<NowPlaying?, byte[]?>? Read;

    /// <summary>Why nothing can be read, or null once it can, on the feed's thread.</summary>
    public event Action<string?>? ProblemChanged;

    public NowPlayingFeed(ILogger log)
    {
        _log = log;
        _thread = new Thread(Run) { IsBackground = true, Name = "Now playing" };
    }

    public void Start() => _thread.Start();

    public void PlayPause() => Press(m => m.PlayPause());
    public void Next() => Press(m => m.Next());
    public void Previous() => Press(m => m.Previous());

    private void Press(Action<WindowsMedia> press)
    {
        try { _presses.Add(press); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { /* turned off meanwhile */ }
    }

    private void Run()
    {
        WindowsMedia? media = null;
        NowPlaying? song = null;
        byte[]? cover = null;
        int coverReads = 0;
        string? problem = null;
        while (_running)
        {
            try
            {
                media ??= new WindowsMedia();
                var now = media.Read();
                if (now is null || !now.SameSong(song)) (cover, coverReads) = (null, 0);
                // Players often change the title first and the cover a moment later, so a new song's cover is
                // read again over its first few seconds. Guess: 4 reads is long enough; untested.
                if (now is not null && coverReads < 4)
                {
                    coverReads++;
                    cover = media.ReadCover(now) ?? cover;
                }
                song = now;
                if (_running) Read?.Invoke(song, cover);
                if (problem is not null) ProblemChanged?.Invoke(problem = null);
            }
            catch (Exception ex) when (ex is COMException or DllNotFoundException or EntryPointNotFoundException or InvalidCastException)
            {
                // A player closing mid-read lands here too, so the connection is just made again next time.
                media?.Dispose();
                bool never = media is null;
                media = null;
                if (never && problem is null)
                {
                    _log.LogWarning("Windows' media controls can't be read: {Reason}", ex.Message);
                    ProblemChanged?.Invoke(problem = "Windows isn't saying what's playing. This needs Windows 10 version 1809 or later.");
                }
                else _log.LogDebug("Reading what's playing failed: {Reason}", ex.Message);
                (song, cover, coverReads) = (null, null, 0);
                if (_running) Read?.Invoke(null, null);
            }

            // Wait a second, or until a button is pressed.
            try
            {
                if (_presses.TryTake(out var press, problem is null ? 1000 : 30_000) && media is not null)
                {
                    press(media);
                    Thread.Sleep(150); // let the player change before looking again
                }
            }
            catch (COMException ex) { _log.LogDebug("The player didn't take the button: {Reason}", ex.Message); }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { break; }
        }
        media?.Dispose();
        _presses.Dispose();
    }

    public void Dispose()
    {
        _running = false;
        try { _presses.CompleteAdding(); }
        catch (ObjectDisposedException) { }
    }
}
