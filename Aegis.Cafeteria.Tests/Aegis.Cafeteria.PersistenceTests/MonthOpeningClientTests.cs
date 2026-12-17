using Aegis.Cafeteria.Infrastructure;
using Aegis.Cafeteria.Infrastructure.Security;
using Aegis.Cafeteria.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using System.Net;

namespace Aegis.Cafeteria.PersistenceTests;

public sealed class MonthOpeningClientTests
{
    [Fact]
    public async Task OpeningAndClosingUseExtendedAuthenticatedClient()
    {
        var services = new ServiceCollection();
        services.AddCafeteriaPos(new(new(), new(), new(), new(), new(), new() { Enabled = true }));
        services.AddHttpClient("Cafeteria.MonthLifecycle").ConfigurePrimaryHttpMessageHandler(() => new LifecycleHandler());
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<PosServicesSession>().Set("test", DateTimeOffset.UtcNow.AddMinutes(5));
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        using var lifecycle = factory.CreateClient("Cafeteria.MonthLifecycle");
        using var normal = factory.CreateClient(nameof(CafeteriaServicesClient));
        Assert.Equal(TimeSpan.FromMinutes(3), lifecycle.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(10), normal.Timeout);
        var client = provider.GetRequiredService<CafeteriaServicesClient>();
        Assert.Equal(3, (await client.RetryMonthOpeningAsync(2026, 12)).Created);
        var close = await client.RetryMonthCloseAsync(2026, 11);
        Assert.True(close.IsClosed);
        Assert.Equal(2, close.NewlyClosedEmployees);
    }

    [Fact]
    public async Task TimeoutExplainsPartialCompletionAndCallerCancellationIsPreserved()
    {
        using var http = new HttpClient(new WaitingHandler()) { BaseAddress = new Uri("https://localhost/"), Timeout = TimeSpan.FromMilliseconds(100) };
        var client = new CafeteriaServicesClient(http);
        var error = await Assert.ThrowsAsync<TimeoutException>(() => client.RetryMonthOpeningAsync(2026, 12));
        Assert.Contains("Some allocations may have been saved", error.Message);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.RetryMonthOpeningAsync(2026, 12, new CancellationToken(true)));
        var close = await Assert.ThrowsAsync<TimeoutException>(() => client.RetryMonthCloseAsync(2026, 11));
        Assert.Contains("2026-11", close.Message);
        Assert.Contains("Retry Month Close", close.Message);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.RetryMonthCloseAsync(2026, 11, new CancellationToken(true)));
    }

    private sealed class LifecycleHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            var body = request.RequestUri!.PathAndQuery switch
            {
                "/api/month-opening/run?year=2026&month=12" => """{"year":2026,"month":12,"created":3}""",
                "/api/month-closing/retry?year=2026&month=11" => """{"year":2026,"month":11,"newlyClosedEmployees":2,"isClosed":true}""",
                _ => throw new InvalidOperationException("Unexpected month operation")
            };
            Assert.Equal("test", Assert.Single(request.Headers.GetValues("X-Aegis-POS-Token")));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent(body)
            });
        }
    }

    private sealed class WaitingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        }
    }
}
