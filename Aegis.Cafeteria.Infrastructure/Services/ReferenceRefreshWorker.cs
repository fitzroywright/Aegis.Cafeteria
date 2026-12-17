namespace Aegis.Cafeteria.Infrastructure.Services;

using Aegis.Cafeteria.Application.Integration;
using Aegis.Cafeteria.Infrastructure.Configuration;
using Aegis.Cafeteria.Infrastructure.Security;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

public sealed class ReferenceRefreshWorker(
    ReferenceDataRefreshService refresh,
    CafeteriaServicesOptions options,
    ICustomerReferenceCacheStatus cacheStatus,
    ILogger<ReferenceRefreshWorker> logger,
    PosServicesSession? session = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
            return;

        TimeSpan refreshInterval = TimeSpan.FromMinutes(Math.Max(1, options.ReferenceRefreshIntervalMinutes));

        // A pre-upgrade roster is usable, but has no verified refresh time yet.
        // Give it the same background refresh grace period as an empty cache.
        CustomerReferenceCacheStatus initialStatus = await cacheStatus.GetAsync(stoppingToken);
        TimeSpan initialDelay = initialStatus.EmployeeCount > 0 && initialStatus.CacheUpdatedAtUtc.HasValue
            ? refreshInterval
            : TimeSpan.FromSeconds(Math.Max(1, options.EmptyCacheRefreshDelaySeconds));

        try
        {
            await Task.Delay(initialDelay, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            if (session?.RequiresSignIn == true)
            {
                await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
                continue;
            }

            CustomerReferenceCacheStatus status = await cacheStatus.GetAsync(stoppingToken);
            DateTimeOffset? freshness = status.LastSuccessUtc ?? status.CacheUpdatedAtUtc;

            if (freshness.HasValue)
            {
                TimeSpan age = DateTimeOffset.UtcNow - freshness.Value;
                if (age < refreshInterval)
                {
                    try
                    {
                        await Task.Delay(refreshInterval - age, stoppingToken);
                        continue;
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                }
            }

            DateOnly today = DateOnly.FromDateTime(DateTime.Today);

            await TryRefreshAsync(
                "customers",
                () => refresh.RefreshCustomersAsync(stoppingToken),
                stoppingToken);

            if (session?.RequiresSignIn == true) continue;

            await TryRefreshAsync(
                "holidays",
                () => refresh.RefreshHolidaysAsync(today, stoppingToken),
                stoppingToken);

            try
            {
                await Task.Delay(refreshInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task TryRefreshAsync(
        string component,
        Func<Task<int>> action,
        CancellationToken stoppingToken)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "Reference {Component} refresh failed; POS continues with its last durable local cache",
                component);
        }
    }
}
