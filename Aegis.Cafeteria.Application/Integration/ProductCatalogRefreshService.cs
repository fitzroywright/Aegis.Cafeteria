namespace Aegis.Cafeteria.Application.Integration;

using Microsoft.Extensions.Logging;

public sealed class ProductCatalogRefreshService(IProductCatalogSource source, IProductCatalogCache cache, ILogger<ProductCatalogRefreshService> logger)
{
    public async Task<int> RefreshAsync(CancellationToken cancellationToken = default)
    {
        CafeteriaCatalogSnapshot catalog = await source.GetCatalogAsync(cancellationToken);
        await cache.ReplaceCatalogAsync(catalog, cancellationToken);
        logger.LogInformation(
            "FFP LunchItems refresh complete: {ProductCount} sale items; credit policy {CreditCode} Price {CreditPrice}; subsidy policy {SubsidyCode} Price {SubsidyCost}",
            catalog.Products.Count, catalog.CreditLimitLunchItemCode, catalog.CreditLimitPrice, catalog.SubsidyLunchItemCode, catalog.SubsidyCost);
        return catalog.Products.Count;
    }
}

public static class LunchItemRatePolicyDeriver
{
    public static CafeteriaCatalogSnapshot Derive(
        IReadOnlyCollection<ExternalProductSnapshot> activeLunchItems,
        DateTimeOffset refreshedAt,
        string creditLimitLunchItemCode = "FFP02",
        string subsidyLunchItemCode = "FFP00")
    {
        ArgumentNullException.ThrowIfNull(activeLunchItems);
        if (string.IsNullOrWhiteSpace(creditLimitLunchItemCode)) throw new ArgumentException("CreditLimitLunchItemCode is required.", nameof(creditLimitLunchItemCode));
        if (string.IsNullOrWhiteSpace(subsidyLunchItemCode)) throw new ArgumentException("SubsidyLunchItemCode is required.", nameof(subsidyLunchItemCode));
        string creditCode = creditLimitLunchItemCode.Trim();
        string subsidyCode = subsidyLunchItemCode.Trim();
        var rates = GetRates(activeLunchItems.Select(item => (item.Code, item.Price)), creditCode, subsidyCode);

        // FFP-prefixed LunchItems are reserved system/policy rows.  They must never
        // appear in the cashier sale catalog, including differently-cased variants.
        ExternalProductSnapshot[] saleable = activeLunchItems
            .Where(item => !LunchItemCode.IsReserved(item.Code))
            .Where(item => item.ProductId > 0 && !string.IsNullOrWhiteSpace(item.Name) && item.Price >= 0m)
            .ToArray();
        if (saleable.Length == 0) throw new InvalidOperationException("FFP LunchItems contains no active saleable cafeteria items.");

        return new CafeteriaCatalogSnapshot(saleable, creditCode, rates.Credit, subsidyCode, rates.Subsidy, refreshedAt);
    }

    public static (decimal Credit, decimal Subsidy) GetRates(
        IEnumerable<(string Code, decimal Price)> items, string creditCode = "FFP02", string subsidyCode = "FFP00")
    {
        var prices = items.ToLookup(item => item.Code?.Trim(), item => item.Price, StringComparer.OrdinalIgnoreCase);
        decimal Price(string code)
        {
            if (prices[code].Count() != 1)
                throw new InvalidOperationException($"Expected exactly one active LunchItems row for {code}.");
            return prices[code].Single();
        }
        decimal credit = Price(creditCode);
        decimal subsidy = Price(subsidyCode);
        if (credit <= 0m || subsidy < 0m || subsidy > credit)
            throw new InvalidOperationException($"Check {creditCode} and {subsidyCode} prices. Credit must be positive and subsidy must be between zero and credit.");
        return (credit, subsidy);
    }
}
