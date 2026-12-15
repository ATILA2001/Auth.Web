using Auth.Web.Application.Admin;
using Auth.Web.Repositories.Abstractions.Admin;
using Auth.Web.Services.Abstractions.Permissions;
using Auth.Web.Services.Implementations.Admin;
using Moq;
using Xunit;

namespace Auth.Web.Tests.Admin;

public class UserPageOverrideAdminServiceTests
{
    private readonly Mock<IUserPageOverrideAdminRepository> _repository = new(MockBehavior.Strict);
    private readonly Mock<IPermissionAuditService> _audit = new(MockBehavior.Strict);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateOverridesAsync_SubmitsDistinctActionIdsInOneBatch(bool isAllowed)
    {
        using var cts = new CancellationTokenSource();
        _repository.Setup(repo => repo.CreateBatchAsync("user", 17,
                It.Is<IReadOnlyCollection<int>>(ids => ids.SequenceEqual(new[] { 71, 92 })),
                isAllowed, cts.Token))
            .ReturnsAsync(UserPageOverrideCreateOutcome.Committed);

        var outcome = await CreateService().CreateOverridesAsync("user", 17, [71, 92, 71], isAllowed, cts.Token);

        Assert.Equal(UserPageOverrideCreateOutcome.Committed, outcome);
        _repository.VerifyAll();
        _repository.VerifyNoOtherCalls();
        _audit.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CreateOverridesAsync_SubmitsEmptySelectionForPageDenial()
    {
        _repository.Setup(repo => repo.CreateBatchAsync("user", 17,
                It.Is<IReadOnlyCollection<int>>(ids => ids.Count == 0), false, default))
            .ReturnsAsync(UserPageOverrideCreateOutcome.Committed);

        await CreateService().CreateOverridesAsync("user", 17, [], false);

        _repository.VerifyAll();
        _audit.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CreateOverridesAsync_PropagatesUnknownCommitWithoutRetryOrSeparateInvalidation()
    {
        _repository.Setup(repo => repo.CreateBatchAsync("user", 17,
                It.IsAny<IReadOnlyCollection<int>>(), true, default))
            .ReturnsAsync(UserPageOverrideCreateOutcome.CommitUnknown);

        var outcome = await CreateService().CreateOverridesAsync("user", 17, [71], true);

        Assert.Equal(UserPageOverrideCreateOutcome.CommitUnknown, outcome);
        _repository.Verify(repo => repo.CreateBatchAsync("user", 17, It.IsAny<IReadOnlyCollection<int>>(), true, default), Times.Once);
        _repository.VerifyNoOtherCalls();
        _audit.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(null, false)]
    [InlineData(17, true)]
    public async Task CreateOverridesAsync_RejectsInvalidSelectionWithoutWrites(int? pageId, bool isAllowed)
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => CreateService().CreateOverridesAsync("user", pageId, [], isAllowed));

        _repository.VerifyNoOtherCalls();
        _audit.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CreateOverridesAsync_PropagatesConflictWithoutSeparateInvalidation()
    {
        var conflict = new InvalidOperationException("Conflict");
        _repository.Setup(repo => repo.CreateBatchAsync("user", 17,
                It.IsAny<IReadOnlyCollection<int>>(), false, default))
            .ThrowsAsync(conflict);

        var result = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateService().CreateOverridesAsync("user", 17, [71, 92], false));

        Assert.Same(conflict, result);
        _repository.VerifyAll();
        _audit.VerifyNoOtherCalls();
    }

    private UserPageOverrideAdminService CreateService() => new(_repository.Object, _audit.Object);
}
