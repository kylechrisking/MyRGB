using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace MyRGB.App.Services.Wallpaper;

/// <summary>The Windows screensaver settings as they were before MyRGB's was turned on, as Windows stores them.</summary>
public sealed class ScreensaverBefore
{
    public string? Program { get; set; }
    public string? Active { get; set; }
    public string? Minutes { get; set; }
    public string? Lock { get; set; }
}

/// <summary>
/// The signed-in user's own Windows screensaver settings (HKCU\Control Panel\Desktop): which screensaver,
/// after how long, and whether the lock screen follows. No admin rights are needed. A company's Group
/// Policy can override all of it; MyRGB doesn't try to get around that.
/// </summary>
internal static class WindowsScreensaver
{
    private const string Key = @"Control Panel\Desktop";
    private const string ProgramValue = "SCRNSAVE.EXE", ActiveValue = "ScreenSaveActive", SecondsValue = "ScreenSaveTimeOut", LockValue = "ScreenSaverIsSecure";

    /// <summary>MyRGB's screensaver: a copy of MyRGB.exe named .scr, next to it, which the build puts there.</summary>
    public static string ProgramPath => Path.ChangeExtension(Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "MyRGB.exe"), ".scr");

    /// <summary>True when MyRGB's .scr is in place and Windows can be pointed at it.</summary>
    public static bool Available => OperatingSystem.IsWindows() && File.Exists(ProgramPath);

    /// <summary>What's set now, to put back later.</summary>
    public static ScreensaverBefore Read()
    {
        if (!OperatingSystem.IsWindows()) return new();
        using var key = Registry.CurrentUser.OpenSubKey(Key);
        return new ScreensaverBefore
        {
            Program = key?.GetValue(ProgramValue) as string,
            Active = key?.GetValue(ActiveValue) as string,
            Minutes = key?.GetValue(SecondsValue) as string,
            Lock = key?.GetValue(LockValue) as string,
        };
    }

    /// <summary>True while Windows is set to run MyRGB's screensaver.</summary>
    public static bool IsOurs()
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var key = Registry.CurrentUser.OpenSubKey(Key);
        return key?.GetValue(ProgramValue) is string p && SamePath(p, ProgramPath);
    }

    /// <summary>Make MyRGB the screensaver, starting after this many minutes, with or without the lock screen after.</summary>
    public static void Use(int minutes, bool lockAfter)
    {
        if (!OperatingSystem.IsWindows()) return;
        using (var key = Registry.CurrentUser.CreateSubKey(Key))
            key.SetValue(ProgramValue, ShortPath(ProgramPath), RegistryValueKind.String);
        // These also write the registry, and tell Windows at once so nobody has to sign out.
        Spi(SpiSetScreenSaveTimeout, (uint)Math.Clamp(minutes, 1, 999) * 60);
        Spi(SpiSetScreenSaveSecure, lockAfter ? 1u : 0u);
        Spi(SpiSetScreenSaveActive, 1);
    }

    /// <summary>Put back the screensaver settings from before. Only if Windows still points at MyRGB's: a choice made since in Windows stays.</summary>
    public static void Restore(ScreensaverBefore? before)
    {
        if (!OperatingSystem.IsWindows() || !IsOurs()) return;
        before ??= new();
        using (var key = Registry.CurrentUser.CreateSubKey(Key))
        {
            if (before.Program is { Length: > 0 } program && !SamePath(program, ProgramPath)) key.SetValue(ProgramValue, program, RegistryValueKind.String);
            else key.DeleteValue(ProgramValue, throwOnMissingValue: false);
        }
        if (int.TryParse(before.Minutes, out int seconds) && seconds > 0) Spi(SpiSetScreenSaveTimeout, (uint)seconds);
        Spi(SpiSetScreenSaveSecure, before.Lock == "1" ? 1u : 0u);
        bool active = before.Active == "1" && before.Program is { Length: > 0 } p && !SamePath(p, ProgramPath);
        Spi(SpiSetScreenSaveActive, active ? 1u : 0u);
    }

    private static bool SamePath(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(LongPath(a.Trim('"'))), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    /// <summary>The 8.3 form of a path with spaces in it, as Windows' own screensaver page writes it; the path itself where there's none.</summary>
    private static string ShortPath(string path)
    {
        var buffer = new StringBuilder(1024);
        int n = GetShortPathNameW(path, buffer, buffer.Capacity);
        return n > 0 && n < buffer.Capacity ? buffer.ToString() : path;
    }

    private static string LongPath(string path)
    {
        var buffer = new StringBuilder(1024);
        int n = GetLongPathNameW(path, buffer, buffer.Capacity);
        return n > 0 && n < buffer.Capacity ? buffer.ToString() : path;
    }

    private const uint SpiSetScreenSaveTimeout = 0x000F, SpiSetScreenSaveActive = 0x0011, SpiSetScreenSaveSecure = 0x0077;
    private const uint SpifUpdateIniFile = 0x01, SpifSendChange = 0x02;

    private static void Spi(uint action, uint value)
    {
        if (!SystemParametersInfoW(action, value, IntPtr.Zero, SpifUpdateIniFile | SpifSendChange))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint action, uint uiParam, IntPtr pvParam, uint winIni);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetShortPathNameW(string longPath, StringBuilder shortPath, int size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetLongPathNameW(string shortPath, StringBuilder longPath, int size);
}
