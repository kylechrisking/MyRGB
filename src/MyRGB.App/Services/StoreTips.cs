using Microsoft.Extensions.Logging;
using Windows.Services.Store;

namespace MyRGB.App.Services;

/// <summary>A tip someone can give through the Microsoft Store, with its price in their currency.</summary>
public sealed record StoreTip(string StoreId, string Title, string Price);

/// <summary>
/// Tips through the Microsoft Store, for the Store copy only. A tip is a thank-you: it unlocks
/// nothing, because nothing in MyRGB is locked. The Store shows its own purchase window, so MyRGB
/// never sees payment details.
/// </summary>
public sealed class StoreTips(ILogger log)
{
    private StoreContext? _context;
    private bool _hasWindow;

    /// <summary>True in the Store copy once tips are set up in Partner Center (see <see cref="Funding.StoreTipIds"/>).</summary>
    public static bool Available => StoreEdition.IsStoreInstall && Funding.StoreTipIds.Count > 0;

    private StoreContext? Context(IntPtr window)
    {
        if (!Available || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return null;
        if (_context is null || (!_hasWindow && window != IntPtr.Zero))
        {
            _context = StoreContext.GetDefault();
            // A desktop app has to tell the Store which window its purchase dialog belongs to.
            if (window != IntPtr.Zero) WinRT.Interop.InitializeWithWindow.Initialize(_context, window);
            _hasWindow = window != IntPtr.Zero;
        }
        return _context;
    }

    /// <summary>The tips with their Store prices, cheapest first; empty when the Store can't be reached.</summary>
    public async Task<IReadOnlyList<StoreTip>> LoadAsync(IntPtr window)
    {
        if (Context(window) is not { } store) return [];
        try
        {
            var result = await store.GetStoreProductsAsync(["Durable", "Consumable", "UnmanagedConsumable"], Funding.StoreTipIds);
            if (result.ExtendedError is { } error) log.LogInformation(error, "The Store didn't list the tips");
            return result.Products.Values
                .OrderBy(p => p.Price.FormattedBasePrice.Length).ThenBy(p => p.Price.FormattedBasePrice)
                .Select(p => new StoreTip(p.StoreId, p.Title, p.Price.FormattedPrice))
                .ToList();
        }
        catch (Exception ex)
        {
            log.LogInformation(ex, "Couldn't reach the Store for tips");
            return [];
        }
    }

    /// <summary>Opens the Store's purchase window. True when the tip went through.</summary>
    public async Task<bool> GiveAsync(string storeId, IntPtr window)
    {
        if (Context(window) is not { } store) return false;
        try
        {
            var result = await store.RequestPurchaseAsync(storeId);
            if (result.Status is StorePurchaseStatus.Succeeded or StorePurchaseStatus.AlreadyPurchased)
                return true;
            if (result.ExtendedError is { } error) log.LogInformation(error, "Store tip {Id} ended with {Status}", storeId, result.Status);
            return false;
        }
        catch (Exception ex)
        {
            log.LogInformation(ex, "Store tip {Id} failed", storeId);
            return false;
        }
    }

    /// <summary>Whether this Store account already gave a one-time tip (a durable add-on), so MyRGB stops asking.</summary>
    public async Task<bool> HasTippedAsync(IntPtr window)
    {
        if (Context(window) is not { } store) return false;
        try
        {
            var license = await store.GetAppLicenseAsync();
            return license.AddOnLicenses.Values.Any(l => l.IsActive && Funding.StoreTipIds.Contains(l.SkuStoreId.Split('/')[0]));
        }
        catch (Exception)
        {
            return false;
        }
    }
}
