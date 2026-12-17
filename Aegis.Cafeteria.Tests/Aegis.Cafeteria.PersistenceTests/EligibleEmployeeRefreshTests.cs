namespace Aegis.Cafeteria.PersistenceTests;

using Aegis.Cafeteria.Application.Integration;
using Aegis.Cafeteria.Infrastructure.Configuration;
using Aegis.Cafeteria.Infrastructure.Persistence;
using Aegis.Cafeteria.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

public sealed class EligibleEmployeeRefreshTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Refresh_OnlyLoadsEligibleEmployees_AndRetiresOldRoster(bool paged)
    {
        string file = SqliteTestDatabase.CreatePath("eligible-roster");
        try
        {
            LocalDbContextFactory factory = new(DbContextOptionsFactory.CreateLocal(new CafeteriaPersistenceOptions { LocalSqliteConnectionString = $"Data Source={file}" }));
            await using (LocalCafeteriaDbContext db = factory.CreateDbContext()) await db.Database.EnsureCreatedAsync();
            EfWorkforceReferenceCache cache = new(factory);
            await cache.ReplaceCustomersAsync([new() { CustomerId = 1, Name = "Former Employee", IsEligibleForCafeteriaCredit = true, Code = "OLD" }]);
            ExternalCustomerSnapshot[] employees =
            [
                new() { CustomerId = 1, Name = "Former Employee", IsActive = false, IsEligibleForCafeteriaCredit = true, Code = "OLD" },
                new() { CustomerId = 2, Name = "Ineligible", Code = "NO" },
                new() { CustomerId = 3, Name = "Eligible", IsEligibleForCafeteriaCredit = true, Code = "YES" }
            ];
            IWorkforceReferenceSource source = paged ? new PagedSource(employees) : new Source(employees);
            EfCustomerReferenceCacheStatus status = new(factory);
            ReferenceDataRefreshService refresh = new(source, cache, status, NullLogger<ReferenceDataRefreshService>.Instance);

            Assert.Equal(1, await refresh.RefreshCustomersAsync());
            Assert.Equal(1, (await status.GetAsync()).EmployeeCount);
            await using LocalCafeteriaDbContext final = factory.CreateDbContext();
            Assert.False((await final.Customers.SingleAsync(customer => customer.Id == 1)).IsEligibleForCredit);
            Assert.False((await final.Customers.SingleAsync(customer => customer.Id == 1)).IsActive);
            Assert.False(await final.Customers.AnyAsync(customer => customer.Id == 2));
            Assert.Equal(3, (await final.CustomerIdentifiers.SingleAsync()).CustomerId);
            Assert.True((await final.Customers.SingleAsync(customer => customer.Id == 3)).IsEligibleForCredit);
        }
        finally { SqliteTestDatabase.Delete(file); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnchangedRoster_RecordsCompletionAcrossRestart_ButNotPartialBatches(bool paged)
    {
        string file = SqliteTestDatabase.CreatePath("employee-cache-age");
        try
        {
            LocalDbContextFactory factory = new(DbContextOptionsFactory.CreateLocal(
                new CafeteriaPersistenceOptions { LocalSqliteConnectionString = $"Data Source={file}" }));
            var initializer = new PersistenceInitializer(factory, NullLogger<PersistenceInitializer>.Instance);
            await initializer.InitializeLocalAsync();
            var cache = new EfWorkforceReferenceCache(factory);
            ExternalCustomerSnapshot employee = new() { CustomerId = 1, Name = "Test", Code = "A", IsEligibleForCafeteriaCredit = true };
            await cache.ReplaceCustomersAsync([employee]);
            await using var db = factory.CreateDbContext();
            var original = (await db.CustomerIdentifiers.AsNoTracking().SingleAsync()).UpdatedAt;
            // Simulate a pre-upgrade cache with identifiers but no completed-refresh timestamp.
            await db.Database.ExecuteSqlRawAsync("DROP TABLE EmployeeCacheRefresh");
            await initializer.InitializeLocalAsync();
            var status = new EfCustomerReferenceCacheStatus(factory);
            Assert.Null((await status.GetAsync()).CacheUpdatedAtUtc);
            var before = DateTimeOffset.UtcNow;
            if (paged)
            {
                await cache.UpsertCustomerBatchAsync([employee], new HashSet<int>());
                Assert.Null((await status.GetAsync()).CacheUpdatedAtUtc);
                await cache.CompleteCustomerRefreshAsync(new HashSet<int> { 1 });
            }
            else await cache.ReplaceCustomersAsync([employee]);
            var completed = await new EfCustomerReferenceCacheStatus(factory).GetAsync();
            Assert.InRange(completed.CacheUpdatedAtUtc!.Value, before, DateTimeOffset.UtcNow);
            Assert.Equal(completed.CacheUpdatedAtUtc, completed.LastSuccessUtc);
            Assert.Equal(original, (await db.CustomerIdentifiers.AsNoTracking().SingleAsync()).UpdatedAt);
            await cache.UpsertCustomerBatchAsync([employee with { Code = "B" }], new HashSet<int>());
            status.RefreshFailed(new IOException("Interrupted"));
            Assert.Equal(completed.CacheUpdatedAtUtc, (await status.GetAsync()).CacheUpdatedAtUtc);
        }
        finally { SqliteTestDatabase.Delete(file); }
    }

    [Fact]
    public async Task Worker_refreshes_existing_roster_without_timestamp_after_short_grace_period()
    {
        string file = SqliteTestDatabase.CreatePath("employee-cache-first-refresh");
        try
        {
            LocalDbContextFactory factory = new(DbContextOptionsFactory.CreateLocal(
                new CafeteriaPersistenceOptions { LocalSqliteConnectionString = $"Data Source={file}" }));
            await using var db = factory.CreateDbContext();
            await db.Database.EnsureCreatedAsync();
            var cache = new EfWorkforceReferenceCache(factory);
            ExternalCustomerSnapshot employee = new() { CustomerId = 1, Name = "Test", Code = "A", IsEligibleForCafeteriaCredit = true };
            await cache.UpsertCustomerBatchAsync([employee], new HashSet<int>());
            var status = new EfCustomerReferenceCacheStatus(factory);
            Assert.Equal(1, (await status.GetAsync()).EmployeeCount);
            Assert.Null((await status.GetAsync()).CacheUpdatedAtUtc);
            var refresh = new ReferenceDataRefreshService(new Source([employee]), cache, status,
                NullLogger<ReferenceDataRefreshService>.Instance);
            using var worker = new ReferenceRefreshWorker(refresh,
                new() { Enabled = true, EmptyCacheRefreshDelaySeconds = 1, ReferenceRefreshIntervalMinutes = 15 },
                status, NullLogger<ReferenceRefreshWorker>.Instance);
            await worker.StartAsync(default);
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while (!(await status.GetAsync(timeout.Token)).CacheUpdatedAtUtc.HasValue)
                    await Task.Delay(100, timeout.Token);
            }
            finally { await worker.StopAsync(default); }
            Assert.NotNull((await new EfCustomerReferenceCacheStatus(factory).GetAsync()).LastSuccessUtc);
        }
        finally { SqliteTestDatabase.Delete(file); }
    }

    private class Source(ExternalCustomerSnapshot[] employees) : IWorkforceReferenceSource
    {
        protected ExternalCustomerSnapshot[] Employees { get; } = employees;
        public Task<IReadOnlyList<ExternalCustomerSnapshot>> GetCustomersAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ExternalCustomerSnapshot>>(Employees);
        public Task<IReadOnlyCollection<DateOnly>> GetHolidaysAsync(int year, int month, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyCollection<DateOnly>>([]);
    }

    private sealed class PagedSource(ExternalCustomerSnapshot[] employees) : Source(employees), IPagedWorkforceReferenceSource
    {
        public Task<CustomerReferenceBatch> GetCustomerBatchAsync(int? afterCustomerId, int take, CancellationToken cancellationToken = default)
            => Task.FromResult(new CustomerReferenceBatch(Employees, null));
    }
}
