namespace MyRGB.Core.Input;

/// <summary>
/// One name per physical key, so a key press and a keyboard's LED can be matched up. Names are
/// short and lower case ("a", "left shift", "num 7"). They name the key's place on the board, not
/// the letter printed on it, so a French or German layout lights the same keys as a US one.
/// </summary>
public static class KeyNames
{
    /// <summary>
    /// The key an LED belongs to, from the name its driver gives it, or null when it isn't a key
    /// (a logo, a light bar). Reads OpenRGB names ("Key: Number Pad 7") and MyRGB's own Corsair
    /// names ("Num 7") alike.
    /// </summary>
    public static string? FromLedName(string? ledName)
    {
        if (string.IsNullOrWhiteSpace(ledName)) return null;
        var n = ledName.Trim().ToLowerInvariant();
        if (n.StartsWith("key:", StringComparison.Ordinal)) n = n[4..].Trim();
        else if (n.StartsWith("key ", StringComparison.Ordinal) && n.Length > 4) n = n[4..].Trim();
        n = n.Replace("number pad ", "num ").Replace("numpad ", "num ").Replace("keypad ", "num ");
        if (Aliases.TryGetValue(n, out var alias)) n = alias;
        return Known.Contains(n) ? n : null;
    }

    /// <summary>
    /// The key behind a keyboard scan code (set 1, as Windows Raw Input reports it), or null.
    /// <paramref name="extended"/> is the E0 prefix, which tells apart keys like the two Enters.
    /// </summary>
    public static string? FromScanCode(int makeCode, bool extended)
    {
        if (extended)
            return makeCode switch
            {
                0x1C => "num enter", 0x1D => "right ctrl", 0x35 => "num /", 0x37 => "print screen",
                0x38 => "right alt", 0x45 => "num lock", 0x46 => "pause",
                0x47 => "home", 0x48 => "up", 0x49 => "page up", 0x4B => "left", 0x4D => "right",
                0x4F => "end", 0x50 => "down", 0x51 => "page down", 0x52 => "insert", 0x53 => "delete",
                0x5B => "left win", 0x5C => "right win", 0x5D => "menu",
                _ => null, // includes the made-up shift presses (E0 2A, E0 36) some keys send
            };
        return makeCode switch
        {
            >= 0x02 and <= 0x0B => Digits[makeCode - 0x02],
            >= 0x10 and <= 0x19 => TopRow[makeCode - 0x10],
            >= 0x1E and <= 0x26 => HomeRow[makeCode - 0x1E],
            >= 0x2C and <= 0x32 => BottomRow[makeCode - 0x2C],
            >= 0x3B and <= 0x44 => "f" + (makeCode - 0x3A),
            0x01 => "esc", 0x0C => "-", 0x0D => "=", 0x0E => "backspace", 0x0F => "tab",
            0x1A => "[", 0x1B => "]", 0x1C => "enter", 0x1D => "left ctrl",
            0x27 => ";", 0x28 => "'", 0x29 => "`", 0x2A => "left shift", 0x2B => "\\",
            0x33 => ",", 0x34 => ".", 0x35 => "/", 0x36 => "right shift", 0x37 => "num *",
            0x38 => "left alt", 0x39 => "space", 0x3A => "caps lock", 0x45 => "num lock", 0x46 => "scroll lock",
            0x47 => "num 7", 0x48 => "num 8", 0x49 => "num 9", 0x4A => "num -",
            0x4B => "num 4", 0x4C => "num 5", 0x4D => "num 6", 0x4E => "num +",
            0x4F => "num 1", 0x50 => "num 2", 0x51 => "num 3", 0x52 => "num 0", 0x53 => "num .",
            0x56 => "iso \\", 0x57 => "f11", 0x58 => "f12",
            _ => null,
        };
    }

    /// <summary>A key on a plain full-size board: its center and size, in key widths from the top-left.</summary>
    public readonly record struct StandardKey(string Name, float X, float Y, float Width = 1, float Height = 1);

    /// <summary>
    /// A plain full-size US board. Used where there's no real keyboard to draw: effect thumbnails,
    /// and the key painter before a per-key keyboard is found.
    /// </summary>
    public static IReadOnlyList<StandardKey> Standard { get; } = BuildStandard();

    /// <summary>The standard board's size in key widths, for scaling it into a box.</summary>
    public const float StandardWidth = 22.5f, StandardHeight = 6.5f;

    /// <summary>A short label to print on a key in the painter ("Shift", "Num 7").</summary>
    public static string Label(string key) => key switch
    {
        "left shift" or "right shift" => "Shift",
        "left ctrl" or "right ctrl" => "Ctrl",
        "left alt" or "right alt" => "Alt",
        "left win" or "right win" => "Win",
        "caps lock" => "Caps",
        "backspace" => "Back",
        "print screen" => "PrtSc",
        "scroll lock" => "ScrLk",
        "num lock" => "Num",
        "page up" => "PgUp",
        "page down" => "PgDn",
        "insert" => "Ins",
        "delete" => "Del",
        "iso \\" => "\\",
        "num enter" => "Ent",
        "up" => "↑", "down" => "↓", "left" => "←", "right" => "→",
        _ when key.StartsWith("num ", StringComparison.Ordinal) => key[4..],
        _ when key.Length == 1 => key.ToUpperInvariant(),
        _ => char.ToUpperInvariant(key[0]) + key[1..],
    };

    private static readonly string[] Digits = ["1", "2", "3", "4", "5", "6", "7", "8", "9", "0"];
    private static readonly string[] TopRow = ["q", "w", "e", "r", "t", "y", "u", "i", "o", "p"];
    private static readonly string[] HomeRow = ["a", "s", "d", "f", "g", "h", "j", "k", "l"];
    private static readonly string[] BottomRow = ["z", "x", "c", "v", "b", "n", "m"];

    private static readonly HashSet<string> Known = BuildKnown();

    // Other names drivers use for the same keys. A guess from OpenRGB's keyboard layouts and common
    // vendor naming; names we haven't seen yet just don't light, they never light the wrong key.
    private static readonly Dictionary<string, string> Aliases = new()
    {
        ["escape"] = "esc",
        ["control"] = "left ctrl", ["left control"] = "left ctrl", ["right control"] = "right ctrl",
        ["lctrl"] = "left ctrl", ["rctrl"] = "right ctrl",
        ["shift"] = "left shift", ["lshift"] = "left shift", ["rshift"] = "right shift",
        ["alt"] = "left alt", ["lalt"] = "left alt", ["ralt"] = "right alt", ["alt gr"] = "right alt", ["altgr"] = "right alt",
        ["windows"] = "left win", ["left windows"] = "left win", ["right windows"] = "right win",
        ["win"] = "left win", ["lwin"] = "left win", ["rwin"] = "right win",
        ["left gui"] = "left win", ["right gui"] = "right win", ["left super"] = "left win", ["right super"] = "right win",
        ["up arrow"] = "up", ["down arrow"] = "down", ["left arrow"] = "left", ["right arrow"] = "right",
        ["arrow up"] = "up", ["arrow down"] = "down", ["arrow left"] = "left", ["arrow right"] = "right",
        ["number lock"] = "num lock", ["numlock"] = "num lock",
        ["scrolllock"] = "scroll lock", ["scroll"] = "scroll lock",
        ["pause/break"] = "pause", ["pause break"] = "pause", ["break"] = "pause",
        ["printscreen"] = "print screen", ["print scr"] = "print screen", ["prtsc"] = "print screen", ["prt sc"] = "print screen",
        ["page_up"] = "page up", ["pgup"] = "page up", ["page_down"] = "page down", ["pgdn"] = "page down",
        ["ins"] = "insert", ["del"] = "delete",
        ["\\ (ansi)"] = "\\", ["backslash"] = "\\", ["#"] = "\\", // ISO's # sits where ANSI's \ does
        ["\\ (iso)"] = "iso \\", ["iso backslash"] = "iso \\",
        ["return"] = "enter", ["iso enter"] = "enter", ["ansi enter"] = "enter",
        ["spacebar"] = "space", ["space bar"] = "space",
        ["capslock"] = "caps lock", ["caps"] = "caps lock",
        ["back space"] = "backspace", ["bksp"] = "backspace",
        ["context menu"] = "menu", ["application"] = "menu", ["apps"] = "menu",
        ["num del"] = "num .", ["num period"] = "num .", ["num decimal"] = "num .",
        ["num plus"] = "num +", ["num minus"] = "num -", ["num multiply"] = "num *", ["num divide"] = "num /",
        ["num slash"] = "num /", ["num asterisk"] = "num *", ["num return"] = "num enter",
        ["grave"] = "`", ["tilde"] = "`", ["~"] = "`",
        ["minus"] = "-", ["equals"] = "=", ["semicolon"] = ";", ["quote"] = "'", ["apostrophe"] = "'",
        ["comma"] = ",", ["period"] = ".", ["slash"] = "/", ["left bracket"] = "[", ["right bracket"] = "]",
        ["right fn"] = "fn", ["left fn"] = "fn", ["function"] = "fn",
    };

    private static HashSet<string> BuildKnown()
    {
        var set = new HashSet<string>(StringComparer.Ordinal) { "fn", "pause" };
        for (int code = 0; code < 0x80; code++)
        {
            if (FromScanCode(code, false) is { } a) set.Add(a);
            if (FromScanCode(code, true) is { } b) set.Add(b);
        }
        return set;
    }

    private static List<StandardKey> BuildStandard()
    {
        var keys = new List<StandardKey>();
        void Row(float y, float x, params (string Name, float Width)[] row)
        {
            foreach (var (name, w) in row)
            {
                if (name.Length > 0) keys.Add(new StandardKey(name, x + w / 2, y, w));
                x += w;
            }
        }
        (string, float) K(string name, float w = 1) => (name, w);
        (string, float) Gap(float w) => ("", w);

        Row(0.5f, 0, K("esc"), Gap(1), K("f1"), K("f2"), K("f3"), K("f4"), Gap(0.5f), K("f5"), K("f6"), K("f7"), K("f8"),
            Gap(0.5f), K("f9"), K("f10"), K("f11"), K("f12"), Gap(0.25f), K("print screen"), K("scroll lock"), K("pause"));
        Row(2, 0, K("`"), K("1"), K("2"), K("3"), K("4"), K("5"), K("6"), K("7"), K("8"), K("9"), K("0"), K("-"), K("="),
            K("backspace", 2), Gap(0.25f), K("insert"), K("home"), K("page up"), Gap(0.25f),
            K("num lock"), K("num /"), K("num *"), K("num -"));
        Row(3, 0, K("tab", 1.5f), K("q"), K("w"), K("e"), K("r"), K("t"), K("y"), K("u"), K("i"), K("o"), K("p"), K("["), K("]"),
            K("\\", 1.5f), Gap(0.25f), K("delete"), K("end"), K("page down"), Gap(0.25f), K("num 7"), K("num 8"), K("num 9"));
        Row(4, 0, K("caps lock", 1.75f), K("a"), K("s"), K("d"), K("f"), K("g"), K("h"), K("j"), K("k"), K("l"), K(";"), K("'"),
            K("enter", 2.25f), Gap(3.5f), K("num 4"), K("num 5"), K("num 6"));
        Row(5, 0, K("left shift", 2.25f), K("z"), K("x"), K("c"), K("v"), K("b"), K("n"), K("m"), K(","), K("."), K("/"),
            K("right shift", 2.75f), Gap(1.25f), K("up"), Gap(1.25f), K("num 1"), K("num 2"), K("num 3"));
        Row(6, 0, K("left ctrl", 1.25f), K("left win", 1.25f), K("left alt", 1.25f), K("space", 6.25f), K("right alt", 1.25f),
            K("fn", 1.25f), K("menu", 1.25f), K("right ctrl", 1.25f), Gap(0.25f), K("left"), K("down"), K("right"),
            Gap(0.25f), K("num 0", 2), K("num ."));
        // The two tall number pad keys sit across two rows.
        keys.Add(new StandardKey("num +", 22, 3.5f, 1, 2));
        keys.Add(new StandardKey("num enter", 22, 5.5f, 1, 2));
        return keys;
    }
}
