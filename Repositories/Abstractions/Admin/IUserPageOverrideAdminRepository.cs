using Auth.Web.Application.Admin;
using Auth.Web.Data.Entities;

namespace Auth.Web.Repositories.Abstractions.Admin;

public interface IUserPageOverrideAdminRepository
{
    Task<IReadOnlyCollection<UserPageOverride>> GetByUserIdAsync(string userId, CancellationToken ct = default);
    Task<UserPageOverride?> GetByIdAsync(int id, CancellationToken ct = default);
    Task<UserPageOverrideCreateOutcome> CreateBatchAsync(string userId, int pageId, IReadOnlyCollection<int> actionPermissionIds, bool isAllowed, CancellationToken ct = default);
    Task DeleteAsync(int id, CancellationToken ct = default);
}
