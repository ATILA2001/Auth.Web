using System.Data.Common;
using Auth.Web.Application.Admin;
using Auth.Web.Data;
using Auth.Web.Data.Entities;
using Auth.Web.Repositories.Implementations.Admin;
using Auth.Web.Services.Abstractions.Permissions;
using Auth.Web.Services.Implementations.Admin;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Auth.Web.Tests.Admin;

public class UserPageOverrideSqlServerTests : IAsyncLifetime
{
    private const string UserId = "override-test-user";
    private const int InitialVersion = 7;
    private readonly string _connectionString = new SqlConnectionStringBuilder
    {
        DataSource = @"(localdb)\MSSQLLocalDB",
        InitialCatalog = $"AuthWeb_OverridesTest_{Guid.NewGuid():N}",
        IntegratedSecurity = true,
        TrustServerCertificate = true,
        ConnectTimeout = 15
    }.ConnectionString;

    private bool _databaseCreated;
    private int _pageId;
    private int[] _actionIds = [];

    public async Task InitializeAsync()
    {
        await using var db = new AuthDbContext(CreateOptions());
        _databaseCreated = await db.Database.EnsureCreatedAsync();
        Assert.True(_databaseCreated);

        var page = new Page { Name = "Overrides test", Url = "/test" };
        ActionPermission[] actions =
            [new() { Name = "read" }, new() { Name = "EDIT" }, new() { Name = "create" }, new() { Name = "delete" }];
        db.Users.Add(new ApplicationUser { Id = UserId, PermissionVersion = InitialVersion });
        db.Pages.Add(page);
        db.ActionPermissions.AddRange(actions);
        await db.SaveChangesAsync();
        _pageId = page.Id;
        _actionIds = actions.Select(action => action.Id).ToArray();
    }

    public async Task DisposeAsync()
    {
        if (!_databaseCreated)
            return;

        await using var db = new AuthDbContext(CreateOptions());
        await db.Database.EnsureDeletedAsync();
    }

    [LocalDbFact]
    public async Task SavesBothTypesAndPageDenialWithOneIncrementPerBatch()
    {
        var service = CreateService();
        Assert.Equal(UserPageOverrideCreateOutcome.Committed,
            await service.CreateOverridesAsync(UserId, _pageId, [_actionIds[0], _actionIds[1], _actionIds[0]], true));
        await AssertState(InitialVersion + 1, (_actionIds[0], true), (_actionIds[1], true));

        Assert.Equal(UserPageOverrideCreateOutcome.Committed,
            await service.CreateOverridesAsync(UserId, _pageId, [_actionIds[2], _actionIds[3]], false));
        await AssertState(InitialVersion + 2, (_actionIds[0], true), (_actionIds[1], true), (_actionIds[2], false), (_actionIds[3], false));

        Assert.Equal(UserPageOverrideCreateOutcome.Committed,
            await service.CreateOverridesAsync(UserId, _pageId, [], false));
        await AssertState(InitialVersion + 3, (null, false), (_actionIds[0], true), (_actionIds[1], true), (_actionIds[2], false), (_actionIds[3], false));
    }

    [LocalDbFact]
    public async Task RejectsMixedConflictAndNullConflictWithoutChangingRowsOrVersion()
    {
        var service = CreateService();
        await service.CreateOverridesAsync(UserId, _pageId, [_actionIds[0]], false);
        await service.CreateOverridesAsync(UserId, _pageId, [], false);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CreateOverridesAsync(UserId, _pageId, [_actionIds[1], _actionIds[0]], true));
        await AssertState(InitialVersion + 2, (null, false), (_actionIds[0], false));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CreateOverridesAsync(UserId, _pageId, [], false));
        await AssertState(InitialVersion + 2, (null, false), (_actionIds[0], false));
    }

    [LocalDbFact]
    public async Task RejectsMissingPageOrActionWithoutSavingPageDenial()
    {
        var service = CreateService();
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CreateOverridesAsync(UserId, int.MaxValue, [], false));
        await AssertState(InitialVersion);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CreateOverridesAsync(UserId, _pageId, [_actionIds[0], int.MaxValue], false));
        await AssertState(InitialVersion);
    }

    [LocalDbFact]
    public async Task RollsBackWhenRowWriteFails()
    {
        await using var db = new AuthDbContext(CreateOptions());
        await db.Database.ExecuteSqlRawAsync(
            "ALTER TABLE UserPageOverrides ADD CONSTRAINT CK_Test_RejectSecondRow CHECK (Id % 2 = 1)");

        var versionAtRowWrite = new ObserveVersionAtRowWrite();
        var failure = await Assert.ThrowsAsync<DbUpdateException>(
            () => CreateService(versionAtRowWrite).CreateOverridesAsync(UserId, _pageId, [_actionIds[0], _actionIds[1]], false));
        Assert.Contains("CK_Test_RejectSecondRow", Assert.IsType<SqlException>(failure.InnerException).Message);
        Assert.Equal(InitialVersion + 1, versionAtRowWrite.Version);
        await AssertState(InitialVersion);
    }

    [LocalDbFact]
    public async Task ReportsUnknownOutcomeWhenCommitAcknowledgmentFails()
    {
        var outcome = await CreateService(new FailedCommitAcknowledgment())
            .CreateOverridesAsync(UserId, _pageId, [_actionIds[0]], true);

        Assert.Equal(UserPageOverrideCreateOutcome.CommitUnknown, outcome);
        await AssertState(InitialVersion + 1, (_actionIds[0], true));
    }

    [LocalDbFact]
    public async Task RollsBackWhenVersionWriteFails()
    {
        await using var db = new AuthDbContext(CreateOptions());
        await db.Database.ExecuteSqlRawAsync(
            "ALTER TABLE AspNetUsers ADD CONSTRAINT CK_Test_RejectVersion CHECK (PermissionVersion = 7)");

        var failure = await Assert.ThrowsAsync<SqlException>(
            () => CreateService().CreateOverridesAsync(UserId, _pageId, [_actionIds[0], _actionIds[1]], true));
        Assert.Contains("CK_Test_RejectVersion", failure.Message);
        await AssertState(InitialVersion);
    }

    [LocalDbFact]
    public async Task DoesNotWriteOverridesForMissingUser()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateService().CreateOverridesAsync("missing", _pageId, [_actionIds[0]], true));
        await AssertState(InitialVersion);
    }

    [LocalDbFact]
    public async Task ConcurrentOverlappingBatchesCommitAtMostOnce()
    {
        var service = CreateService(new OverlappingTransactions());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var errors = await Task.WhenAll(
            Record.ExceptionAsync(() => service.CreateOverridesAsync(UserId, _pageId, [_actionIds[0], _actionIds[1]], true, timeout.Token)),
            Record.ExceptionAsync(() => service.CreateOverridesAsync(UserId, _pageId, [_actionIds[1], _actionIds[2]], false, timeout.Token)));

        Assert.IsType<InvalidOperationException>(Assert.Single(errors.OfType<Exception>()));
        if (errors[0] is null)
            await AssertState(InitialVersion + 1, (_actionIds[0], true), (_actionIds[1], true));
        else
            await AssertState(InitialVersion + 1, (_actionIds[1], false), (_actionIds[2], false));
    }

    private async Task AssertState(int expectedVersion, params (int? ActionId, bool IsAllowed)[] expected)
    {
        await using var reader = new AuthDbContext(CreateOptions());
        Assert.Equal(expectedVersion, await reader.Users.Where(user => user.Id == UserId)
            .Select(user => user.PermissionVersion).SingleAsync());
        var rows = await reader.UserPageOverrides.OrderBy(row => row.ActionPermissionId).ToListAsync();
        Assert.All(rows, row =>
        {
            Assert.Equal(UserId, row.UserId);
            Assert.Equal(_pageId, row.PageId);
        });
        Assert.Equal(expected.OrderBy(row => row.ActionId), rows.Select(row => (row.ActionPermissionId, row.IsAllowed)));
    }

    private UserPageOverrideAdminService CreateService(params IInterceptor[] interceptors) =>
        new(new UserPageOverrideAdminRepository(new ContextFactory(CreateOptions(interceptors)),
                NullLogger<UserPageOverrideAdminRepository>.Instance),
            new Mock<IPermissionAuditService>(MockBehavior.Strict).Object);

    private DbContextOptions<AuthDbContext> CreateOptions(params IInterceptor[] interceptors) =>
        new DbContextOptionsBuilder<AuthDbContext>().UseSqlServer(_connectionString).AddInterceptors(interceptors).Options;

    private sealed class ContextFactory(DbContextOptions<AuthDbContext> options) : IDbContextFactory<AuthDbContext>
    {
        public AuthDbContext CreateDbContext() => new(options);
    }

    private sealed class OverlappingTransactions : DbTransactionInterceptor
    {
        private readonly TaskCompletionSource _bothStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _started;

        public override async ValueTask<DbTransaction> TransactionStartedAsync(
            DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _started) == 2)
                _bothStarted.SetResult();

            await _bothStarted.Task.WaitAsync(cancellationToken);
            return result;
        }
    }

    private sealed class LocalDbFactAttribute : FactAttribute
    {
        public LocalDbFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("AUTHWEB_TEST_OVERRIDES_LOCALDB") != "1")
                Skip = "Requires opt-in to disposable SQL Server LocalDB.";
        }
    }

    private sealed class ObserveVersionAtRowWrite : SaveChangesInterceptor
    {
        public int? Version { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var db = (AuthDbContext)eventData.Context!;
            Version = await db.Users.Where(user => user.Id == UserId)
                .Select(user => user.PermissionVersion).SingleAsync(cancellationToken);
            return result;
        }
    }

    private sealed class FailedCommitAcknowledgment : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
            => throw new TimeoutException("Simulated failure after SQL Server commits.");
    }
}
