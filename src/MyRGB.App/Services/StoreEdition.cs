using System.Runtime.InteropServices;

namespace MyRGB.App.Services;

/// <summary>
/// Whether this copy came from the Microsoft Store. The Store copy is the same app: it just lets the
/// Store handle updates, uses the Store's own "start with Windows" switch, and can take a tip
/// through the Store. Nothing is added or taken away for anyone.
/// </summary>
public static class StoreEdition
{
    private const int NoPackage = 15700; // APPMODEL_ERROR_NO_PACKAGE

    /// <summary>True when Windows runs MyRGB from a Store (MSIX) package.</summary>
    public static bool IsStoreInstall { get; } = Detect();

    private static bool Detect()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(8)) return false;
        try
        {
            uint length = 0;
            return GetCurrentPackageFullName(ref length, IntPtr.Zero) != NoPackage;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>True when Windows started the Store copy at sign-in, so it should open hidden in the tray.</summary>
    public static bool StartedWithWindows()
    {
        if (!IsStoreInstall || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return false;
        try
        {
            return Windows.ApplicationModel.AppInstance.GetActivatedEventArgs()?.Kind == Windows.ApplicationModel.Activation.ActivationKind.StartupTask;
        }
        catch (Exception)
        {
            return false;
        }
    }

    [DllImport("kernel32.dll")]
    private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, IntPtr packageFullName);
}
