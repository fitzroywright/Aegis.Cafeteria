using System.Net;
using System.Text;
using Aegis.Cafeteria.Infrastructure.Security;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aegis.Cafeteria.UnitTests;

public sealed class ServicesOperatorAuthenticatorTests
{
    [Fact]
    public async Task AuthenticateAsync_Unauthorized_ReturnsNullForRejectedCredentials()
    {
        ServicesOperatorAuthenticator sut = CreateAuthenticator(
            _ => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var result = await sut.AuthenticateAsync("fwright", "wrong-password");

        Assert.Null(result);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task AuthenticateAsync_ServiceHttpFailure_DoesNotReportBadCredentials(HttpStatusCode statusCode)
    {
        ServicesOperatorAuthenticator sut = CreateAuthenticator(
            _ => new HttpResponseMessage(statusCode));

        CafeteriaServicesAuthenticationException exception = await Assert.ThrowsAsync<CafeteriaServicesAuthenticationException>(
            () => sut.AuthenticateAsync("fwright", "password"));

        Assert.Contains("credentials", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(((int)statusCode).ToString(), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuthenticateAsync_TransportFailure_DoesNotReportBadCredentials()
    {
        var session = new PosServicesSession();
        using HttpClient http = new(new ThrowingHandler())
        {
            BaseAddress = new Uri("http://localhost:5088/")
        };
        var sut = new ServicesOperatorAuthenticator(
            http,
            session,
            NullLogger<ServicesOperatorAuthenticator>.Instance);

        CafeteriaServicesAuthenticationException exception = await Assert.ThrowsAsync<CafeteriaServicesAuthenticationException>(
            () => sut.AuthenticateAsync("fwright", "password"));

        Assert.Contains("could not be reached", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(session.Token);
    }

    [Fact]
    public async Task AuthenticateAsync_InvalidSuccessPayload_IsServiceFailure()
    {
        ServicesOperatorAuthenticator sut = CreateAuthenticator(
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            });

        await Assert.ThrowsAsync<CafeteriaServicesAuthenticationException>(
            () => sut.AuthenticateAsync("fwright", "password"));
    }

    [Fact]
    public async Task AuthenticateAsync_ValidResponse_ReturnsIdentityAndStoresToken()
    {
        DateTimeOffset expiresAt = DateTimeOffset.UtcNow.AddMinutes(30);
        var session = new PosServicesSession();
        using HttpClient http = new(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                $$"""{"token":"ABC123","userName":"fwright","displayName":"Fitzroy Wright","isManager":true,"expiresAt":"{{expiresAt:O}}","authenticationSource":"Common.Security","accountId":"approved-account","sessionVersion":1}""",
                Encoding.UTF8,
                "application/json")
        }))
        {
            BaseAddress = new Uri("http://localhost:5088/")
        };
        var sut = new ServicesOperatorAuthenticator(
            http,
            session,
            NullLogger<ServicesOperatorAuthenticator>.Instance);

        var result = await sut.AuthenticateAsync("fwright", "password");

        Assert.NotNull(result);
        Assert.Equal("fwright", result.UserId);
        Assert.Equal("Fitzroy Wright", result.DisplayName);
        Assert.True(result.IsManager);
        Assert.Equal("ABC123", session.Token);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmployeeRefresh_WaitsForSignIn_AndRequiresToken(bool accepted)
    {
        var session = new PosServicesSession();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.StartSignIn(async () =>
        {
            await release.Task;
            if (accepted) session.Set("issued", DateTimeOffset.UtcNow.AddMinutes(5));
        });
        int sent = 0;
        using var client = new HttpClient(new PosServicesTokenHandler(session)
        {
            InnerHandler = new StubHandler(request =>
            {
                sent++;
                Assert.Equal("issued", Assert.Single(request.Headers.GetValues("X-Aegis-POS-Token")));
                return new HttpResponseMessage(HttpStatusCode.OK);
            })
        });
        var refresh = client.GetAsync("https://localhost/api/reference/customers/batch");
        Assert.False(refresh.IsCompleted);
        release.SetResult();
        if (accepted)
        {
            using var response = await refresh;
            Assert.Equal(1, sent);
        }
        else
        {
            await Assert.ThrowsAsync<CafeteriaServicesAuthenticationException>(() => refresh);
            Assert.Equal(0, sent);
        }
    }

    [Fact]
    public async Task EmployeeRefresh_ReportsSignInFailureUntilNextSuccessfulLogin()
    {
        var session = new PosServicesSession();
        using var client = new HttpClient(new PosServicesTokenHandler(session)
        {
            InnerHandler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))
        });
        const string url = "https://localhost/api/reference/customers/batch";
        session.StartSignIn(() => throw new CafeteriaServicesAuthenticationException("HTTP 503"));
        var failure = await Assert.ThrowsAsync<CafeteriaServicesAuthenticationException>(() => client.GetAsync(url));
        Assert.Equal("HTTP 503", failure.Message);
        session.StartSignIn(() =>
        {
            session.Set("issued", DateTimeOffset.UtcNow.AddMinutes(5));
            return Task.CompletedTask;
        });
        using var response = await client.GetAsync(url);
        Assert.True(response.IsSuccessStatusCode);
    }

    [Fact]
    public async Task ExpiredSessionRequiresSignInUntilNewTokenIsIssued()
    {
        var session = new PosServicesSession();
        session.Set("expired", DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.True(session.RequiresSignIn);
        Assert.Null(session.Token);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.StartSignIn(async () =>
        {
            await release.Task;
            session.Set("fresh", DateTimeOffset.UtcNow.AddMinutes(5));
        });
        Assert.False(session.RequiresSignIn);
        release.SetResult();
        using var client = new HttpClient(new PosServicesTokenHandler(session)
        {
            InnerHandler = new StubHandler(request =>
            {
                Assert.Equal("fresh", Assert.Single(request.Headers.GetValues("X-Aegis-POS-Token")));
                return new HttpResponseMessage(HttpStatusCode.OK);
            })
        });
        using var response = await client.GetAsync("https://localhost/api/reference/customers/batch");
        Assert.False(session.RequiresSignIn);
        Assert.True(response.IsSuccessStatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedReferenceRequestOnlyInvalidatesItsOwnToken(bool replaced)
    {
        var session = new PosServicesSession();
        session.Set("first", DateTimeOffset.UtcNow.AddMinutes(5));
        using var client = new HttpClient(new PosServicesTokenHandler(session)
        {
            InnerHandler = new StubHandler(_ =>
            {
                if (replaced) session.Set("second", DateTimeOffset.UtcNow.AddMinutes(5));
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            })
        });
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("https://localhost/api/reference/holidays"));
        Assert.Equal(!replaced, session.RequiresSignIn);
        Assert.Equal(replaced ? "second" : null, session.Token);
    }

    private static ServicesOperatorAuthenticator CreateAuthenticator(
        Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var session = new PosServicesSession();
        var http = new HttpClient(new StubHandler(responder))
        {
            BaseAddress = new Uri("http://localhost:5088/")
        };
        return new ServicesOperatorAuthenticator(
            http,
            session,
            NullLogger<ServicesOperatorAuthenticator>.Instance);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => throw new HttpRequestException("Synthetic connection failure.");
    }
}
