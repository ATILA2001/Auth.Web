using Auth.Web.Application.Admin;
using Auth.Web.Application.Admin.Dtos;

namespace Auth.Web.Services.Abstractions.Admin;

public interface IAdminUserPageOverrideService
{
    Task<IReadOnlyCollection<UserPageOverrideAdminDto>> GetOverridesByUserAsync(string userId, CancellationToken ct = default);
    Task<UserPageOverrideCreateOutcome> CreateOverridesAsync(string userId, int? pageId, IReadOnlyCollection<int> actionPermissionIds, bool isAllowed, CancellationToken ct = default);
    Task DeleteOverrideAsync(int id, CancellationToken ct = default);
}
