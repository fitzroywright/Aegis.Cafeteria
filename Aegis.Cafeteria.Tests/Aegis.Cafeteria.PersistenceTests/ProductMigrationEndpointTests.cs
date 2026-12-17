namespace Aegis.Cafeteria.PersistenceTests;

using Aegis.Cafeteria.Application.Security;
using Aegis.Cafeteria.Infrastructure.Persistence;
using Aegis.Cafeteria.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using Aegis.Cafeteria.Application.Integration;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Aegis.Cafeteria.Domain.Services;
using Aegis.Cafeteria.Services;
using Aegis.Cafeteria.Services.Persistence;
using Aegis.Cafeteria.Services.Realtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

public sealed class ProductMigrationEndpointTests
{
    [Fact]
    public async Task RejectsReservedProductsBeforeWritingAnyEventsAndAcceptsSaleableProducts()
    {
        string file = SqliteTestDatabase.CreatePath("product-migration");
        try
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.Configuration["Migration:Enabled"] = "true";
            builder.WebHost.UseTestServer();
            builder.Services.AddDbContextFactory<ServiceDbContext>(options => options.UseSqlite($"Data Source={file}"));
            builder.Services.AddSignalR();
            builder.Services.AddSingleton<ServiceEventRealtimePublisher>();
            builder.Services.AddSingleton<CafeteriaOperationsFlowPublisher>();
            builder.Services.AddSingleton<ServiceEventStore>();
            builder.Services.AddAuthorization(options => options.AddPolicy("CafeteriaManagement", policy => policy.RequireAuthenticatedUser()));

            await using WebApplication app = builder.Build();
            app.Use((context, next) =>
            {
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "Test Manager")], "Test"));
                return next(context);
            });
            app.UseAuthorization();
            MigrationEndpoints.Map(app);
            await app.StartAsync();

            var factory = app.Services.GetRequiredService<IDbContextFactory<ServiceDbContext>>();
            await using var db = await factory.CreateDbContextAsync();
            await db.Database.EnsureCreatedAsync();
            using HttpClient client = app.GetTestClient();

            string[] reservedCodes = [.. Enumerable.Range(0, 10).Select(i => $"FFP{i:D2}"),
                "ffp01", "fFp02", "  FFP03  ", "\t\u00A0fFp04\r\n", "FFP-JUICE", "FFP"];
            var lunch = new MigrationEndpoints.ProductMigrationItem(42, " LUNCH ", "Lunch", 700m);
            var reserved = reservedCodes.Select((code, index) =>
                new MigrationEndpoints.ProductMigrationItem(100 + index, code, "Reserved", 1m)).ToArray();

            using var rejected = await client.PostAsJsonAsync("/api/migration/products",
                new MigrationEndpoints.ProductMigrationRequest([lunch, .. reserved, new(0, "FFP-X", "", -1m)]));
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            var problem = Assert.IsType<ValidationProblemDetails>(await rejected.Content.ReadFromJsonAsync<ValidationProblemDetails>());
            Assert.Equal(reserved.Length + 1, problem.Errors.Count);
            for (int index = 1; index <= reserved.Length + 1; index++)
                Assert.Equal("Product codes starting with FFP are reserved.", Assert.Single(problem.Errors[$"products[{index}].code"]));
            Assert.Empty(await db.Events.ToArrayAsync());
            Assert.Empty(await db.AuditTrail.ToArrayAsync());

            using var accepted = await client.PostAsJsonAsync("/api/migration/products",
                new MigrationEndpoints.ProductMigrationRequest([lunch, new(43, "JUICE-FFP", "Juice", 200m)]));
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
            var events = await db.Events.OrderBy(row => row.Sequence).ToArrayAsync();
            Assert.All(events, row => Assert.Equal((int)CafeteriaServiceEventKind.ProductCatalogImport, row.Kind));
            Assert.Equal(new[] { "LUNCH", "JUICE-FFP" }, events.Select(row =>
                JsonSerializer.Deserialize<ProductCatalogImportServiceEvent>(row.PayloadJson)!.SourceCode));
        }
        finally
        {
            SqliteTestDatabase.Delete(file);
        }
    }
    [Fact]
    public async Task Manager_import_previews_validates_and_reuses_events_without_enabling_migrations()
    {
        string file = SqliteTestDatabase.CreatePath("product-manager-import");
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Configuration["Migration:Enabled"] = "false";
            var source = new CatalogSource();
            builder.Services.AddSingleton<ILegacyCafeteriaMigrationSource>(source);
            builder.Services.AddDbContextFactory<ServiceDbContext>(options => options.UseSqlite($"Data Source={file}"));
            builder.Services.AddSignalR();
            builder.Services.AddSingleton<ServiceEventRealtimePublisher>();
            builder.Services.AddSingleton<CafeteriaOperationsFlowPublisher>();
            builder.Services.AddSingleton<ServiceEventStore>();
            builder.Services.AddAuthorization(o => o.AddPolicy("CafeteriaManagement", policy => policy.RequireRole("Manager")));
            await using var app = builder.Build();
            app.Use((context, next) =>
            {
                context.User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.Name, "Test Manager"), new Claim(ClaimTypes.Role, "Manager")], "Test"));
                return next(context);
            });
            app.UseAuthorization();
            MigrationEndpoints.Map(app);
            app.MapGet("/api/pos/events", (long afterSequence, int take, ServiceEventStore store) =>
                store.GetAfterAsync(afterSequence, take));
            await app.StartAsync();
            var factory = app.Services.GetRequiredService<IDbContextFactory<ServiceDbContext>>();
            await using var db = await factory.CreateDbContextAsync();
            await db.Database.EnsureCreatedAsync();
            using var client = app.GetTestClient();
            using var disabled = await client.PostAsJsonAsync("/api/migration/products", new { });
            Assert.Equal(HttpStatusCode.NotFound, disabled.StatusCode);
            const string path = "/api/management/products/import";
            async Task<ProductImportResult> Send(string? id)
            {
                using var response = await client.PostAsJsonAsync(path, new ProductImportRequest(id));
                response.EnsureSuccessStatusCode();
                return (await response.Content.ReadFromJsonAsync<ProductImportResult>())!;
            }
            var preview = await Send(null);
            Assert.Equal("Lunch", Assert.Single(preview.Products).Name);
            source.Price = 725m;
            using var conflict = await client.PostAsJsonAsync(path, new ProductImportRequest(preview.PreviewId));
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            Assert.False(await db.Events.AnyAsync());
            await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var local = new LocalDbContextFactory(new DbContextOptionsBuilder<LocalCafeteriaDbContext>().UseSqlite(connection).Options);
            await using var pos = local.CreateDbContext();
            await pos.Database.EnsureCreatedAsync();
            var catalog = new EfProductCatalogMaintenance(local);
            var wake = new ManagementEventWakeSignal();
            var importer = new ProductImportClient(client, wake, local, new Manager(), NullLogger<ProductImportClient>.Instance);
            var denied = await importer.ImportAsync("cashier", catalog, _ => Task.FromResult(true));
            Assert.Contains("authorize", denied.Message);
            var cancelled = await importer.ImportAsync("manager", catalog, _ => Task.FromResult(false));
            Assert.False(cancelled.Reload);
            Assert.False(await db.Events.AnyAsync());
            using var worker = new ManagementEventSyncWorker(new CafeteriaServicesClient(client), new(), local,
                null!, null!, null!, wake, NullLogger<ManagementEventSyncWorker>.Instance);
            var importing = importer.ImportAsync("manager", catalog, _ => Task.FromResult(true));
            await wake.WaitAsync(TimeSpan.FromSeconds(5), default);
            Assert.Equal(1, await worker.PullAndApplyAsync(default));
            Assert.True((await importing).Reload);
            Assert.Equal(725m, Assert.Single(await catalog.GetAllAsync()).Price);
            Assert.Equal(0, (await Send((await Send(null)).PreviewId)).ImportEventsCreated);
            var row = await db.Events.SingleAsync();
            Assert.Equal(725m, JsonSerializer.Deserialize<ProductCatalogImportServiceEvent>(row.PayloadJson)!.Price);
        }
        finally { SqliteTestDatabase.Delete(file); }
    }

    private sealed class Manager : IManagerAuthorizationRegistry
    {
        public void Grant(OperatorIdentity manager) => throw new NotSupportedException();
        public bool IsAuthorized(string userId) => userId == "manager";
    }

    private sealed class CatalogSource : ILegacyCafeteriaMigrationSource
    {
        public decimal Price { get; set; } = 700m;
        public Task<IReadOnlyList<LegacyCafeteriaProductSnapshot>> ReadConfiguredProductsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<LegacyCafeteriaProductSnapshot>>(
                [new(42, "LUNCH", "Lunch", Price), new(52, " fFp00", "Policy", 1), new(62, "OTHER", " lunch ", 2)]);
        public Task<IReadOnlyList<LegacyCafeteriaProductSnapshot>> ReadProductsAsync(string connectionString,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<LegacyCafeteriaMonthSnapshot> ReadMonthAsync(string connectionString, int year, int month,
            DateTimeOffset throughAt, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
