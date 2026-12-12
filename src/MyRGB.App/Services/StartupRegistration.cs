using Microsoft.Win32;

namespace MyRGB.App.Services;

/// <summary>
/// "Start with Windows" via the per-user Run key (no admin needed). Switched only by the toggle,
/// re-pointed by the installed copy. The Store copy uses the Store's startup task instead, which
/// also shows up, and can be switched off, under Settings > Apps > Startup.
/// </summary>
public static class StartupRegistration
{
    /// <summary>The startup task's id in the Store package's manifest (tools\store\Package.appxmanifest).</summary>
    public const string StoreTaskId = "MyRGBStartup";

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "MyRGB";

    public static bool IsEnabled
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            if (StoreEdition.IsStoreInstall) return StoreTaskState() is Windows.ApplicationModel.StartupTaskState.Enabled or Windows.ApplicationModel.StartupTaskState.EnabledByPolicy;
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string;
        }
    }

    /// <summary>
    /// When "Start with Windows" is on but points at another copy of MyRGB (a dev build, an old install
    /// folder), the installed copy takes the entry back, so Windows starts the version that updates.
    /// On 2026-11-22 the entry still pointed at the repo's Debug build, not the installed copy.
    /// </summary>
    public static void ClaimForInstalledCopy()
    {
        if (!OperatingSystem.IsWindows() || StoreEdition.IsStoreInstall || Environment.ProcessPath is not { } self) return;
        string installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "MyRGB");
        if (!self.StartsWith(installed + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        if (key?.GetValue(ValueName) is not string registered) return;
        if (!registered.Contains(self, StringComparison.OrdinalIgnoreCase)) key.SetValue(ValueName, $"\"{self}\" --minimized");
    }

    public static void Set(bool enabled)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (StoreEdition.IsStoreInstall)
        {
            SetStoreTask(enabled);
            return;
        }
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
            key.SetValue(ValueName, $"\"{Environment.ProcessPath}\" --minimized");
        else
            key.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    private static Windows.ApplicationModel.StartupTaskState? StoreTaskState()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return null;
        try
        {
            return Windows.ApplicationModel.StartupTask.GetAsync(StoreTaskId).AsTask().GetAwaiter().GetResult().State;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// If the person switched MyRGB off under Settings > Apps > Startup, Windows keeps it off until
    /// they switch it back on there; the toggle can't override that, by design.
    /// </summary>
    private static void SetStoreTask(bool enabled)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return;
        try
        {
            var task = Windows.ApplicationModel.StartupTask.GetAsync(StoreTaskId).AsTask().GetAwaiter().GetResult();
            if (enabled) _ = task.RequestEnableAsync();
            else task.Disable();
        }
        catch (Exception) { /* no startup task in this package */ }
    }
}
