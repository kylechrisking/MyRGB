namespace MyRGB.Core.Input;

/// <summary>
/// One key going down. <see cref="Key"/> is a <see cref="KeyNames"/> name. Real presses carry no
/// position; made-up ones for thumbnails do (<see cref="HasPosition"/>, canvas 0..1), since a
/// thumbnail has no keyboard to find the key on.
/// </summary>
public readonly record struct KeyPress(string Key, long Sequence, float X = 0, float Y = 0, bool HasPosition = false);

/// <summary>
/// Key presses for typing effects, without a reference to the app. Like <see cref="Audio.AudioFeed"/>,
/// listening is on demand: effects call <see cref="Read"/> each frame, and the app only listens to the
/// keyboard while one has asked recently. Only which key went down is kept, for a moment, in memory;
/// nothing is typed out, saved or sent anywhere.
/// </summary>
public static class KeyboardFeed
{
    private const int Capacity = 64;
    private static readonly KeyPress[] Ring = new KeyPress[Capacity];
    private static readonly object Gate = new();
    private static long _sequence;
    private static long _lastAsked;

    /// <summary>Made-up typing for this thread only (effect thumbnails): the time it's up to.</summary>
    [ThreadStatic] private static double? _pretendTime;

    /// <summary>
    /// Copy presses newer than <paramref name="since"/> into <paramref name="into"/>, oldest first, and
    /// move <paramref name="since"/> on. Presses older than the last 64 are skipped. Also notes that an
    /// effect wants the keyboard.
    /// </summary>
    public static int Read(ref long since, Span<KeyPress> into)
    {
        if (_pretendTime is { } t) return ReadPretend(t, ref since, into);
        Volatile.Write(ref _lastAsked, Environment.TickCount64);
        lock (Gate)
        {
            if (since > _sequence) since = 0; // a stale cursor from before a restart of the feed
            long from = Math.Max(since, _sequence - Capacity);
            int n = 0;
            for (long s = from + 1; s <= _sequence && n < into.Length; s++)
                into[n++] = Ring[s % Capacity];
            since = n > 0 ? into[n - 1].Sequence : Math.Max(since, from);
            return n;
        }
    }

    /// <summary>True when an effect has asked for key presses within the last <paramref name="window"/>.</summary>
    public static bool Wanted(TimeSpan window) =>
        Environment.TickCount64 - Volatile.Read(ref _lastAsked) < window.TotalMilliseconds;

    /// <summary>Called by the app's keyboard listener for each key that goes down.</summary>
    public static void Publish(string key)
    {
        lock (Gate)
        {
            _sequence++;
            Ring[_sequence % Capacity] = new KeyPress(key, _sequence);
        }
    }

    /// <summary>True on a thread inside <see cref="Pretend"/>: an effect thumbnail, with no real keyboard under it.</summary>
    public static bool Pretending => _pretendTime.HasValue;

    /// <summary>
    /// Until disposed, <see cref="Read"/> on this thread returns made-up typing up to
    /// <paramref name="time"/> seconds, instead of the real keyboard, and doesn't ask the app to listen.
    /// </summary>
    public static IDisposable Pretend(double time)
    {
        var before = _pretendTime;
        _pretendTime = time;
        return new Restore(before);
    }

    private sealed class Restore(double? before) : IDisposable
    {
        public void Dispose() => _pretendTime = before;
    }

    /// <summary>Someone typing steadily, a key every 0.22 seconds, across a plain keyboard filling the canvas.</summary>
    private const double PretendGap = 0.22;

    private static readonly KeyNames.StandardKey Space = KeyNames.Standard.First(k => k.Name == "space");

    private static int ReadPretend(double time, ref long since, Span<KeyPress> into)
    {
        long upTo = (long)Math.Floor(time / PretendGap) + 1;
        if (since > upTo) since = 0;
        since = Math.Max(since, upTo - Capacity);
        int n = 0;
        var keys = KeyNames.Standard;
        for (long s = since + 1; s <= upTo && n < into.Length; s++)
        {
            // Mostly letters, like real typing: home, top and bottom rows plus space.
            uint h = unchecked((uint)(s * 2654435761));
            var k = keys[(int)(h % (uint)keys.Count)];
            if (k.Y < 2.5f && h % 3 != 0) k = Space;
            into[n++] = new KeyPress(k.Name, s, k.X / KeyNames.StandardWidth, k.Y / KeyNames.StandardHeight, true);
            since = s;
        }
        return n;
    }
}
