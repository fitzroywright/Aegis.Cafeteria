namespace Aegis.Cafeteria.PersistenceTests;

using Aegis.Cafeteria.Infrastructure.Security;
using Aegis.Cafeteria.Infrastructure.Configuration;
using Common.Security.Abstractions;
using Common.Security.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.EntityFrameworkCore;

public sealed class CommonSecurityOperatorAuthenticatorTests
{
    [Fact]
    public async Task VerifiedDirectoryIdentityStartsPendingWithoutAnAutomaticOperatorRole()
    {
        using var fixture = new SecurityAccountFixture();
        var authenticator = new FakeAuthenticator(AuthenticationResult.Succeeded(fixture.Identity()));
        var result = await Create(fixture, authenticator).AuthenticateAsync("fwright", "secret");
        Assert.Null(result);
        Assert.Equal(SecurityAccountStatus.PendingAccess, Assert.Single(fixture.Accounts.List()).Status);
    }

    [Fact]
    public async Task ApprovedOperatorPreservesBusinessAliasAndUsesApplicationManagerPermissions()
    {
        using var fixture = new SecurityAccountFixture();
        VerifiedIdentity identity = fixture.Identity();
        fixture.Approve(identity);
        var options = new OperatorSecurityOptions();
        var roles = new CafeteriaAuthorizationStore(fixture.Factory, options);
        await roles.EnsureInitializedAsync();
        await using (var db = fixture.Factory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("INSERT INTO CafeteriaSecurityUserRoles(UserId,RoleKey) VALUES('fwright','Manager')");
        var result = await Create(fixture, new FakeAuthenticator(AuthenticationResult.Succeeded(identity)), options).AuthenticateAsync("FFTPJ\\fwright", "secret");
        Assert.NotNull(result);
        Assert.Equal("fwright", result.UserId);
        Assert.Equal("approved-account", result.AccountId);
        Assert.True(result.IsManager);
    }

    [Fact]
    public async Task ActiveAccountWithoutAnApplicationRoleCannotUseThePos()
    {
        using var fixture = new SecurityAccountFixture();
        var identity = fixture.Identity(); fixture.Approve(identity);
        Assert.Null(await Create(fixture, new FakeAuthenticator(AuthenticationResult.Succeeded(identity))).AuthenticateAsync("fwright", "secret"));
    }

    [Fact]
    public async Task ApprovalRestoresAccessThroughTheExistingRoleAndKeepsCredentialRejectionDistinct()
    {
        using var fixture = new SecurityAccountFixture();
        VerifiedIdentity identity = fixture.Identity();
        var roles = new CafeteriaAuthorizationStore(fixture.Factory, new());
        await roles.EnsureInitializedAsync();
        await using (var db = fixture.Factory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("INSERT INTO CafeteriaSecurityUserRoles(UserId,RoleKey) VALUES('fwright','Operator')");

        var log = new LoginLog();
        var provider = new FakeAuthenticator(AuthenticationResult.Succeeded(identity));
        var authenticator = Create(fixture, provider, logger: log);
        string testPassword = "fixture-only-password";
        Assert.Null(await authenticator.AuthenticateAsync("fwright", testPassword));
        Assert.Contains("PendingAccess", Assert.Single(log.Entries).Message);
        Assert.Equal("OperatorAccountInactive", log.Entries[0].Name);

        var account = Assert.Single(fixture.Accounts.List());
        fixture.Accounts.SetStatus(account.Id, SecurityAccountStatus.Active, "test-administrator");
        var authorized = await authenticator.AuthenticateAsync("fwright", testPassword);
        Assert.NotNull(authorized);
        Assert.Equal(account.Id, authorized.AccountId);
        Assert.Equal("fwright", authorized.UserId);
        Assert.False(authorized.IsManager);
        Assert.Equal(identity.Key, Assert.Single(fixture.Accounts.GetIdentities(account.Id)).Key);

        provider.Result = AuthenticationResult.Failed();
        Assert.Null(await authenticator.AuthenticateAsync("fwright", testPassword));
        Assert.Equal("OperatorProviderRejected", log.Entries[^1].Name);
        Assert.Contains("InvalidCredentials", log.Entries[^1].Message);
        Assert.All(log.Entries, entry => Assert.DoesNotContain(testPassword, entry.Message));
    }

    [Fact]
    public async Task DifferentImmutableIdentityWithTheSameAliasRequiresBindingApproval()
    {
        using var fixture = new SecurityAccountFixture();
        var original = fixture.Identity();
        var account = fixture.Approve(original);
        var log = new LoginLog();
        var provider = new FakeAuthenticator(AuthenticationResult.Succeeded(fixture.Identity(subject: "different-directory-user")));

        Assert.Null(await Create(fixture, provider, logger: log).AuthenticateAsync("fwright", "test-password"));
        Assert.Equal("OperatorBindingApprovalRequired", Assert.Single(log.Entries).Name);
        Assert.Equal(original.Key, Assert.Single(fixture.Accounts.GetIdentities(account.Id)).Key);
    }

    [Fact]
    public async Task DirectoryManagerGroupCannotBypassPendingAccess()
    {
        using var fixture = new SecurityAccountFixture();
        var identity = fixture.Identity("fwright", "immutable-directory-user", "Cafeteria Managers");
        Assert.Null(await Create(fixture, new FakeAuthenticator(AuthenticationResult.Succeeded(identity)),
            new OperatorSecurityOptions { AdministrativeGroups = ["Cafeteria Managers"] }).AuthenticateAsync("fwright", "secret"));
    }

    [Fact]
    public async Task DisabledAccountCannotAuthenticateEvenWithDirectoryProof()
    {
        using var fixture = new SecurityAccountFixture();
        var identity = fixture.Identity(); var account = fixture.Approve(identity);
        fixture.Accounts.SetStatus(account.Id, SecurityAccountStatus.Disabled, "administrator");
        Assert.Null(await Create(fixture, new FakeAuthenticator(AuthenticationResult.Succeeded(identity))).AuthenticateAsync("fwright", "secret"));
    }

    [Fact]
    public async Task EmptyCredentialsDoNotReachTheDirectoryProvider()
    {
        using var fixture = new SecurityAccountFixture();
        var provider = new FakeAuthenticator(AuthenticationResult.Failed());
        Assert.Null(await Create(fixture, provider).AuthenticateAsync("", "secret"));
        Assert.Equal(0, provider.Calls);
    }

    private static CommonSecurityOperatorAuthenticator Create(SecurityAccountFixture fixture, FakeAuthenticator provider,
        OperatorSecurityOptions? options = null, ILogger<CommonSecurityOperatorAuthenticator>? logger = null)
        => new(provider, fixture.Factory, options ?? new(), fixture.Accounts,
            logger ?? NullLogger<CommonSecurityOperatorAuthenticator>.Instance);

    private sealed class FakeAuthenticator(AuthenticationResult result) : IAuthenticator
    {
        public int Calls { get; private set; }
        public AuthenticationResult Result { get; set; } = result;
        public AuthenticationResult Authenticate(string loginName, string password) { Calls++; return Result; }
    }

    private sealed class LoginLog : ILogger<CommonSecurityOperatorAuthenticator>
    {
        public List<(string? Name, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((eventId.Name, formatter(state, exception)));
    }
}
