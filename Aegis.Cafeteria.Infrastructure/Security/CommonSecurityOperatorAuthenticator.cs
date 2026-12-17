namespace Aegis.Cafeteria.Infrastructure.Security;

using Aegis.Cafeteria.Application.Security;
using Aegis.Cafeteria.Infrastructure.Configuration;
using Aegis.Cafeteria.Infrastructure.Persistence;
using Common.Security.Abstractions;
using Common.Security.Authorization;
using Common.Security.Models;
using Common.Security.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

public sealed class CommonSecurityOperatorAuthenticator(
    IAuthenticator authenticator,
    IDbContextFactory<LocalCafeteriaDbContext> localFactory,
    OperatorSecurityOptions options,
    IAccountStore accounts,
    ILogger<CommonSecurityOperatorAuthenticator> logger) : IOperatorAuthenticator
{
    public async Task<OperatorIdentity?> AuthenticateAsync(string loginName, string password, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(loginName) || string.IsNullOrWhiteSpace(password))
            return null;

        AuthenticationResult result;
        try
        {
            result = authenticator.Authenticate(loginName, password);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(new EventId(2101, "OperatorProviderError"),
                "Operator authentication provider threw {ExceptionType}", exception.GetType().Name);
            return null;
        }

        if (result.Identity is not { } identity)
        {
            logger.LogInformation(new EventId(2102, "OperatorProviderRejected"),
                "Operator authentication provider returned no verified identity. Reported failure: {ProviderFailure}", result.Failure);
            return null;
        }

        return await AuthorizeVerifiedIdentityAsync(identity, cancellationToken);
    }

    public async Task<OperatorIdentity?> AuthorizeVerifiedIdentityAsync(
        VerifiedIdentity identity, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string stage = "ImmutableAccountBinding";
        try
        {
            AccountResolution resolution = new AccountProvisioningService(accounts).Provision(identity, AccountPopulation.Operator);
            SecurityAccount account = resolution.Account;
            if (account.Status != SecurityAccountStatus.Active)
            {
                logger.LogInformation(new EventId(2103, "OperatorAccountInactive"),
                    "Verified operator denied by account status {AccountStatus}. Newly provisioned: {AccountCreated}",
                    account.Status, resolution.Created);
                return null;
            }

            stage = "ApplicationPermission";
            var roles = new CafeteriaAuthorizationStore(localFactory, options);
            await roles.EnsureInitializedAsync(cancellationToken);
            var authorizer = new PermissionAuthorizer(roles);
            var subject = AuthorizationSubject.Create(account.LoginName, identity.GroupNames);
            if (!(await authorizer.AuthorizeAsync(subject, CafeteriaPermissions.Access, cancellationToken)).Allowed)
            {
                logger.LogInformation(new EventId(2104, "OperatorPermissionDenied"),
                    "Verified active operator denied by missing permission {Permission}", CafeteriaPermissions.Access);
                return null;
            }

            bool manager = (await authorizer.AuthorizeAsync(subject, CafeteriaPermissions.ManagerAuthorize, cancellationToken)).Allowed;
            logger.LogInformation("Cafeteria operator {UserId} authenticated. Manager={IsManager}", account.LoginName, manager);
            return new OperatorIdentity(account.LoginName, account.DisplayName, manager, identity.AuthenticatedAt,
                account.Id, account.SessionVersion);
        }
        catch (IdentityEnrollmentRequiredException)
        {
            logger.LogInformation(new EventId(2105, "OperatorBindingApprovalRequired"),
                "Verified operator denied because the immutable identity binding requires approval");
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(new EventId(2106, "OperatorAuthorizationError"),
                "Verified operator authorization failed at {Stage} with {ExceptionType}", stage, exception.GetType().Name);
            return null;
        }
    }
}
