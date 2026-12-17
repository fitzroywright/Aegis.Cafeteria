namespace Aegis.Cafeteria.Infrastructure.Security;

using Aegis.Cafeteria.Application.Security;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Http.Json;

public sealed class PosServicesSession
{
    private readonly object syncRoot = new();
    private string? token;
    private DateTimeOffset expiresAt;
    private Task<string?> signIn = Task.FromResult<string?>(null);

    public bool RequiresSignIn
    {
        get
        {
            lock (syncRoot)
                return signIn.IsCompleted && (token is null || expiresAt <= DateTimeOffset.UtcNow);
        }
    }

    internal void RejectToken(string? rejected)
    {
        lock (syncRoot)
        {
            if (token == rejected) token = null;
        }
    }

    public void StartSignIn(Func<Task> authenticate)
    {
        lock (syncRoot)
        {
            token = null;
            signIn = Task.Run<string?>(async () =>
            {
                try
                {
                    await authenticate();
                    return null;
                }
                catch (CafeteriaServicesAuthenticationException error)
                {
                    return error.Message;
                }
            });
        }
    }

    internal Task<string?> WaitForSignInAsync(CancellationToken cancellationToken)
    {
        lock (syncRoot)
        {
            return signIn.WaitAsync(cancellationToken);
        }
    }

    public string? Token
    {
        get
        {
            lock (syncRoot)
            {
                return expiresAt > DateTimeOffset.UtcNow ? token : null;
            }
        }
    }

    public void Set(string value, DateTimeOffset expiration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        lock (syncRoot)
        {
            token = value;
            expiresAt = expiration;
        }
    }

    public void Clear()
    {
        lock (syncRoot)
        {
            token = null;
            expiresAt = default;
        }
    }
}

public sealed class PosServicesTokenHandler(PosServicesSession session) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        bool reference = request.RequestUri!.AbsolutePath.Contains("/api/reference/", StringComparison.OrdinalIgnoreCase);
        bool import = request.RequestUri.AbsolutePath.EndsWith("/api/management/products/import", StringComparison.OrdinalIgnoreCase);
        string? failure = reference || import ? await session.WaitForSignInAsync(cancellationToken) : null;

        string? token = session.Token;
        if (import && string.IsNullOrWhiteSpace(token))
            throw new HttpRequestException("Sign in to import products.", null, HttpStatusCode.Unauthorized);
        if (reference && string.IsNullOrWhiteSpace(token))
            throw new CafeteriaServicesAuthenticationException(
                failure ?? "No active Cafeteria Services session. Sign in again.");
        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.Remove("X-Aegis-POS-Token");
            request.Headers.TryAddWithoutValidation("X-Aegis-POS-Token", token);
        }

        HttpResponseMessage response = await base.SendAsync(request, cancellationToken);
        if (import && response.StatusCode == HttpStatusCode.Unauthorized)
            session.RejectToken(token);
        if (reference && response.StatusCode == HttpStatusCode.Unauthorized)
        {
            session.RejectToken(token);
            response.Dispose();
            throw new HttpRequestException("Cafeteria Services rejected the POS session (401). Sign in again and retry the refresh.",
                null, HttpStatusCode.Unauthorized);
        }
        return response;
    }
}

/// <summary>
/// Indicates that Cafeteria Services could not process an authentication request.
/// This is deliberately distinct from rejected credentials.
/// </summary>
public sealed class CafeteriaServicesAuthenticationException : Exception
{
    public CafeteriaServicesAuthenticationException(string message)
        : base(message)
    {
    }

    public CafeteriaServicesAuthenticationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

public sealed class ServicesOperatorAuthenticator
(
      HttpClient http
    , PosServicesSession servicesSession
    , ILogger<ServicesOperatorAuthenticator> logger
) : IOperatorAuthenticator
{
    internal PosServicesSession Session => servicesSession;

    public async Task<OperatorIdentity?> AuthenticateAsync
    (
          string loginName
        , string password
        , CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrWhiteSpace(loginName) || string.IsNullOrWhiteSpace(password))
        {
            return null;
        }

        string normalizedLogin = loginName.Trim();
        HttpResponseMessage response;
        try
        {
            response = await http.PostAsJsonAsync
            (
                  "api/pos/authenticate"
                , new PosAuthenticationRequest(normalizedLogin, normalizedLogin, password)
                , cancellationToken
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException exception)
        {
            servicesSession.Clear();
            logger.LogWarning(exception, "Cafeteria Services authentication request timed out for {LoginName}", Normalize(loginName));
            throw new CafeteriaServicesAuthenticationException(
                "Cafeteria Services did not respond to the authentication request in time. Your credentials were not rejected.",
                exception);
        }
        catch (HttpRequestException exception)
        {
            servicesSession.Clear();
            logger.LogWarning(exception, "Cafeteria Services authentication request could not be sent for {LoginName}", Normalize(loginName));
            throw new CafeteriaServicesAuthenticationException(
                "Cafeteria Services could not be reached. Your credentials were not rejected.",
                exception);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                servicesSession.Clear();
                logger.LogWarning("Cafeteria Services denied operator sign-in (HTTP 401) for {LoginName}", Normalize(loginName));
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                servicesSession.Clear();
                string detail = $"Cafeteria Services returned HTTP {(int)response.StatusCode} ({response.StatusCode}) while processing authentication.";
                logger.LogWarning("{AuthenticationFailure} Login={LoginName}", detail, Normalize(loginName));
                throw new CafeteriaServicesAuthenticationException(detail + " Your credentials were not reported as invalid.");
            }

            PosAuthenticationResponse? authentication;
            try
            {
                authentication = await response.Content.ReadFromJsonAsync<PosAuthenticationResponse>
                (
                    cancellationToken: cancellationToken
                );
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                servicesSession.Clear();
                logger.LogWarning(exception, "Cafeteria Services returned an invalid authentication response for {LoginName}", Normalize(loginName));
                throw new CafeteriaServicesAuthenticationException(
                    "Cafeteria Services returned an invalid authentication response. Your credentials were not rejected.",
                    exception);
            }

            if (authentication is null || string.IsNullOrWhiteSpace(authentication.Token) ||
                string.IsNullOrWhiteSpace(authentication.AccountId) || authentication.SessionVersion < 1)
            {
                servicesSession.Clear();
                throw new CafeteriaServicesAuthenticationException(
                    "Cafeteria Services returned an incomplete authentication response. Your credentials were not rejected.");
            }

            servicesSession.Set(authentication.Token, authentication.ExpiresAt);
            logger.LogInformation
            (
                  "Cafeteria operator {UserId} authenticated through Cafeteria Services. Manager={IsManager}"
                , authentication.UserName
                , authentication.IsManager
            );

            return new OperatorIdentity
            (
                  authentication.UserName
                , authentication.DisplayName
                , authentication.IsManager
                , DateTimeOffset.UtcNow
                , authentication.AccountId
                , authentication.SessionVersion
            );
        }
    }

    private static string Normalize(string loginName)
    {
        string value = loginName.Trim();
        int slash = value.LastIndexOf('\\');
        if (slash >= 0 && slash < value.Length - 1)
        {
            value = value[(slash + 1)..];
        }

        int at = value.IndexOf('@');
        if (at > 0)
        {
            value = value[..at];
        }

        return value.ToLowerInvariant();
    }

    private sealed record PosAuthenticationRequest(string LoginName, string UserName, string Password);

    private sealed record PosAuthenticationResponse
    (
          string Token
        , string UserName
        , string DisplayName
        , bool IsManager
        , DateTimeOffset ExpiresAt
        , string AuthenticationSource
        , string AccountId
        , long SessionVersion
    );
}
