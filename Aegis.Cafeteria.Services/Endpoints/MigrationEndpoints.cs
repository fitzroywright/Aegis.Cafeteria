using Aegis.Cafeteria.Application.Integration;
using Aegis.Cafeteria.Domain.Services;
using Aegis.Cafeteria.Services.Persistence;
using System.Security.Cryptography;
using System.Text;

namespace Aegis.Cafeteria.Services;

internal static class MigrationEndpoints
{
    internal static void Map(WebApplication app)
    {
        // Managers may only import the server's configured catalog. Arbitrary migration
        // payloads remain behind the separate cutover switch below.
        app.MapPost("/api/management/products/import", ImportConfiguredProductsAsync)
            .RequireAuthorization("CafeteriaManagement");

        if (!app.Configuration.GetValue("Migration:Enabled", false))
            return;

        app.MapPost("/api/migration/legacy-month", ImportLegacyMonthAsync)
            .RequireAuthorization("CafeteriaManagement");

        app.MapPost("/api/migration/products", ImportProductsAsync)
            .RequireAuthorization("CafeteriaManagement");
    }

    private static async Task<IResult> ImportConfiguredProductsAsync(ProductImportRequest request,
        HttpContext http, ServiceEventStore store, ILogger<ServiceEventStore> logger, CancellationToken ct)
    {
        try
        {
            var source = http.RequestServices.GetRequiredService<ILegacyCafeteriaMigrationSource>();
            var rows = await source.ReadConfiguredProductsAsync(ct);
            var items = rows.Where(p => !LunchItemCode.IsReserved(p.Code))
                .Select(p => new ProductMigrationItem(p.ProductId, p.Code, p.Name, p.Price)).ToArray();
            var products = ImportableProducts(items)
                .Select(p => new LegacyCafeteriaProductSnapshot(p.ProductId, p.Code.Trim(), p.Name.Trim(), p.Price))
                .ToArray();
            string previewId = Convert.ToHexString(SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(products)));
            if (request.PreviewId is null)
                return Results.Ok(new ProductImportResult(previewId, products, 0, []));
            if (request.PreviewId != previewId)
                return Results.Conflict();

            return await ImportProductsCoreAsync(new(items), http, store, ct, previewId);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Could not import the configured product catalog");
            return Results.Problem("Product import could not finish. Check the Services logs and retry.");
        }
    }

    private static ProductMigrationItem[] ImportableProducts(IReadOnlyList<ProductMigrationItem> products)
        => products.Where(item => item.ProductId > 0 && !string.IsNullOrWhiteSpace(item.Name) && item.Price >= 0m)
            .DistinctBy(item => item.Name.Trim(), StringComparer.OrdinalIgnoreCase).ToArray();

    private static Task<IResult> ImportProductsAsync(
        ProductMigrationRequest request,
        HttpContext http,
        ServiceEventStore store,
        CancellationToken ct)
        => ImportProductsCoreAsync(request, http, store, ct, null);

    private static async Task<IResult> ImportProductsCoreAsync(ProductMigrationRequest request,
        HttpContext http, ServiceEventStore store, CancellationToken ct, string? previewId)
    {
        int[] reservedProductIndexes = request.Products
            .Select((item, index) => (item, index))
            .Where(entry => LunchItemCode.IsReserved(entry.item?.Code))
            .Select(entry => entry.index)
            .ToArray();
        if (reservedProductIndexes.Length > 0)
        {
            return Results.ValidationProblem(reservedProductIndexes.ToDictionary(
                index => $"products[{index}].code",
                _ => new[] { "Product codes starting with FFP are reserved." }));
        }

        string actor = CafeteriaActor.Require(http);
        DateTimeOffset importedAt = DateTimeOffset.UtcNow;

        ProductMigrationItem[] importable = ImportableProducts(request.Products);

        int created = 0;
        int existing = 0;

        foreach (ProductMigrationItem item in importable)
        {
            Guid operationId = ProductOperationId(item);

            if (await store.HasOperationAsync(operationId, ct))
            {
                existing++;
                continue;
            }

            ProductCatalogImportServiceEvent payload = new(
                operationId,
                item.ProductId,
                item.Code?.Trim() ?? string.Empty,
                item.Name.Trim(),
                item.Price,
                actor,
                importedAt);

            await store.AppendAsync(
                operationId,
                CafeteriaServiceEventKind.ProductCatalogImport,
                0,
                importedAt,
                payload,
                ct);

            created++;
        }

        if (previewId != null)
            return Results.Ok(new ProductImportResult(previewId, [], created, importable.Select(ProductOperationId).ToArray()));

        return Results.Ok(new
        {
            SourceProducts = request.Products.Count,
            ImportableProducts = importable.Length,
            ImportEventsCreated = created,
            ExistingImportEvents = existing,
            IgnoredProducts = request.Products.Count - importable.Length,
            ImportedAt = importedAt
        });
    }

    private static Guid ProductOperationId(ProductMigrationItem item)
        => DeterministicOperationId(
            $"PRODUCT-IMPORT:{item.ProductId}:{item.Name.Trim().ToUpperInvariant()}");

    private static async Task<IResult> ImportLegacyMonthAsync(
        LegacyMonthMigrationRequest request,
        HttpContext http,
        ServiceEventStore store,
        CancellationToken ct)
    {
        if (request.Year is < 2000 or > 9999 || request.Month is < 1 or > 12)
            return Results.BadRequest("A valid migration year and month are required.");

        string actor = CafeteriaActor.Require(http);
        int created = 0;
        int existing = 0;
        decimal netImportedScanValue = 0m;
        DateTimeOffset importedAt = DateTimeOffset.UtcNow;

        foreach (LegacyTransactionMigrationItem transaction in request.Transactions)
        {
            Guid operationId = DeterministicOperationId(
                $"LEGACY-IMPORT:{transaction.SourceId}");

            if (await store.HasOperationAsync(operationId, ct))
            {
                existing++;
                continue;
            }

            LegacyTransactionImportServiceEvent payload = new(
                operationId,
                transaction.SourceId,
                transaction.CustomerId,
                request.Year,
                request.Month,
                transaction.OccurredAt,
                transaction.IdName,
                transaction.Description,
                transaction.ScanValue,
                transaction.UserName,
                transaction.ScanCode,
                transaction.ScanType,
                actor,
                importedAt);

            await store.AppendAsync(
                operationId,
                CafeteriaServiceEventKind.LegacyTransactionImport,
                transaction.CustomerId,
                transaction.OccurredAt,
                payload,
                ct);

            created++;
            netImportedScanValue += transaction.ScanValue;
        }

        return Results.Ok(new
        {
            request.Year,
            request.Month,
            request.ThroughAt,
            ImportEventsCreated = created,
            ExistingImportEvents = existing,
            SourceTransactions = request.Transactions.Count,
            SourceAccounts = request.Accounts.Count,
            NetImportedScanValue = netImportedScanValue,
            ImportedAt = importedAt
        });
    }

    private static Guid DeterministicOperationId(string value)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return new Guid(hash.AsSpan(0, 16));
    }

    internal sealed record ProductMigrationRequest(
        IReadOnlyList<ProductMigrationItem> Products);

    internal sealed record ProductMigrationItem(
        int ProductId,
        string Code,
        string Name,
        decimal Price);

    internal sealed record LegacyMonthMigrationRequest(
        int Year,
        int Month,
        DateTimeOffset ThroughAt,
        IReadOnlyList<LegacyTransactionMigrationItem> Transactions,
        IReadOnlyList<LegacyAccountMigrationItem> Accounts);

    internal sealed record LegacyTransactionMigrationItem(
        long SourceId,
        int CustomerId,
        DateTimeOffset OccurredAt,
        string IdName,
        string Description,
        decimal ScanValue,
        string UserName,
        string ScanCode,
        int ScanType);

    internal sealed record LegacyAccountMigrationItem(
        int CustomerId,
        decimal CreditLimit,
        decimal AvailableBalance);
}
