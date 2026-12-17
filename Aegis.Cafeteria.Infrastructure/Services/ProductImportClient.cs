namespace Aegis.Cafeteria.Infrastructure.Services;

using Aegis.Cafeteria.Application.Abstractions;
using Aegis.Cafeteria.Application.Integration;
using Aegis.Cafeteria.Application.Security;
using Aegis.Cafeteria.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Http.Json;

public sealed record ProductImportOutcome(string Message, bool Reload = false);

public sealed class ProductImportClient(HttpClient http, ManagementEventWakeSignal wake,
    IDbContextFactory<LocalCafeteriaDbContext> factory, IManagerAuthorizationRegistry authorization,
    ILogger<ProductImportClient> logger)
{
    public async Task<ProductImportOutcome> ImportAsync(string manager, IProductCatalogMaintenance catalog,
        Func<string, Task<bool>> confirm, CancellationToken ct = default)
    {
        bool submitted = false;
        try
        {
            if (!authorization.IsAuthorized(manager)) return new("Reopen Price Maintenance to authorize the import.");
            var preview = await SendAsync(null, ct);
            if (preview.Products.Length == 0) return new("No products are available to import.");
            var existing = (await catalog.GetAllAsync(ct)).Select(p => p.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int missing = preview.Products.Count(p => !existing.Contains(p.Name));
            string message = $"{preview.Products.Length:N0} products available, {missing:N0} missing here. " +
                "Import new products and their prices to connected terminals? Existing prices will stay unchanged.";
            if (!await confirm(message)) return new("Import cancelled.");
            if (!authorization.IsAuthorized(manager)) return new("Reopen Price Maintenance to authorize the import.");
            submitted = true;
            var result = await SendAsync(preview.PreviewId, ct);
            wake.Pulse();
            string summary = $"Services accepted {result.ImportEventsCreated:N0} new products.";
            for (int i = 0; i < 20; i++)
            {
                await using var db = await factory.CreateDbContextAsync(ct);
                int applied = await db.ManagementEventInbox.CountAsync(row =>
                    row.ProcessedAt != null && result.OperationIds.Contains(row.OperationId), ct);
                if (applied == result.OperationIds.Length)
                    return new(summary + " Sync complete. Existing prices were preserved.", true);
                await Task.Delay(500, ct);
            }
            return new(summary + " Sync pending. Reopen Price Maintenance shortly.", true);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return new("Sign in to Cafeteria Services as a manager and retry Import.");
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            return new("The catalog changed during review. Select Import to review it again.");
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return new("Import is unavailable. Check the Cafeteria Services version.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Product import failed. Submitted: {Submitted}", submitted);
            return new(submitted ? "Import completion is unconfirmed. Check the catalog before retrying."
                : "Could not load products. Check the Cafeteria Services connection and retry.");
        }
    }

    private async Task<ProductImportResult> SendAsync(string? previewId, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync("api/management/products/import", new ProductImportRequest(previewId), ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ProductImportResult>(cancellationToken: ct)
            ?? throw new InvalidOperationException("Empty product import response.");
    }
}
