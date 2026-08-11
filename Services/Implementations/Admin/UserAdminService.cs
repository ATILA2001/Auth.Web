using Auth.Web.Services.Abstractions.Admin;
using Auth.Web.Application.Admin.Dtos;
using Auth.Web.Repositories.Abstractions.Admin;
using Auth.Web.Repositories.Abstractions.Routing;
using Auth.Web.Data.Entities;
using Auth.Web.Services.Abstractions.Permissions;
using Microsoft.AspNetCore.Identity;

namespace Auth.Web.Services.Implementations.Admin;

public sealed class UserAdminService : IAdminUserService
{
    private readonly IUserAdminRepository _repository;
    private readonly IRoutingRepository _routingRepository;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IPermissionAuditService _auditService;

    public UserAdminService(
        IUserAdminRepository repository,
        IRoutingRepository routingRepository,
        UserManager<ApplicationUser> userManager,
        IPermissionAuditService auditService)
    {
        _repository = repository;
        _routingRepository = routingRepository;
        _userManager = userManager;
        _auditService = auditService;
    }

    public async Task<IReadOnlyCollection<UserAdminDto>> GetUsersAsync(CancellationToken cancellationToken = default)
    {
        var users = await _repository.GetUsersAsync(cancellationToken);
        if (users.Count == 0)
        {
            return Array.Empty<UserAdminDto>();
        }

        var userIds = users.Select(u => u.Id).ToArray();
        var roleLinks = await _repository.GetUserRolesAsync(userIds, cancellationToken);
        var roleIds = roleLinks.Select(ur => ur.RoleId).Distinct().ToArray();
        var roles = await _repository.GetRolesByIdsAsync(roleIds, cancellationToken);
        var roleMap = roles.ToDictionary(r => r.Id, r => r.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase);
        var rolesByUser = roleLinks
            .GroupBy(ur => ur.UserId)
            .ToDictionary(g => g.Key,
                g => g.Select(ur => roleMap.TryGetValue(ur.RoleId, out var name) ? name : string.Empty)
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                    .ToList());

        var userAreas = await _repository.GetUserAreasAsync(userIds, cancellationToken);
        var areaIds = userAreas.Select(ua => ua.AreaId).Distinct().ToArray();
        var areas = await _repository.GetAreasByIdsAsync(areaIds, cancellationToken);
        var areaMap = areas.ToDictionary(a => a.Id, a => a.Name);
        var areaIdsByUser = userAreas
            .GroupBy(ua => ua.UserId)
            .ToDictionary(g => g.Key, g => g.Select(ua => ua.AreaId).Distinct().ToList());

        var userApplications = await _repository.GetUserApplicationsAsync(userIds, cancellationToken);
        var clientIdsByUser = userApplications
            .Where(application => application.Client is not null)
            .GroupBy(application => application.UserId)
            .ToDictionary(
                group => group.Key,
                group => group
                    .Select(application => application.Client!.ClientId)
                    .Where(clientId => !string.IsNullOrWhiteSpace(clientId))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(clientId => clientId, StringComparer.OrdinalIgnoreCase)
                    .ToList());

        return users.Select(user =>
        {
            var userAreaIds = areaIdsByUser.TryGetValue(user.Id, out var ids) ? ids : new List<int>();
            var clientIds = clientIdsByUser.TryGetValue(user.Id, out var assignedClientIds)
                ? assignedClientIds
                : new List<string>();

            return MapUser(
                user,
                rolesByUser.TryGetValue(user.Id, out var roleList) ? roleList : new List<string>(),
                userAreaIds,
                areaMap,
                clientIds);
        }).ToList();
    }

    public async Task<UserAdminDto?> GetUserByIdAsync(string userId, CancellationToken cancellationToken = default)
    {
        var user = await _repository.GetUserByIdAsync(userId, cancellationToken);
        if (user is null)
        {
            return null;
        }

        var rolesLinks = await _repository.GetUserRolesAsync(new[] { user.Id }, cancellationToken);
        var roleIds = rolesLinks.Select(ur => ur.RoleId).Distinct().ToArray();
        var roles = await _repository.GetRolesByIdsAsync(roleIds, cancellationToken);
        var roleMap = roles.ToDictionary(r => r.Id, r => r.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase);
        var roleList = rolesLinks
            .Select(ur => roleMap.TryGetValue(ur.RoleId, out var name) ? name : string.Empty)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var userAreas = await _repository.GetUserAreasAsync(new[] { user.Id }, cancellationToken);
        var areaIds = userAreas.Select(ua => ua.AreaId).Distinct().ToList();
        var areas = await _repository.GetAreasByIdsAsync(areaIds, cancellationToken);
        var areaMap = areas.ToDictionary(a => a.Id, a => a.Name);
        var clientIds = (await _repository.GetUserApplicationsAsync(new[] { user.Id }, cancellationToken))
            .Where(application => application.Client is not null && !string.IsNullOrWhiteSpace(application.Client.ClientId))
            .Select(application => application.Client!.ClientId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(clientId => clientId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return MapUser(user, roleList, areaIds, areaMap, clientIds);
    }

    public async Task UpdateUserRolesAndAreasAsync(string userId, IEnumerable<string> roles, IEnumerable<int> areaIds, bool? isActive = null, CancellationToken cancellationToken = default)
    {
        var user = await _userManager.FindByIdAsync(userId);
        if (user is null) return;

        await UpdateUserIdentityAsync(user, roles, isActive);

        await _repository.UpdateUserAreasAsync(userId, areaIds, cancellationToken);
        await _auditService.IncrementUserPermissionVersionAsync(userId, cancellationToken);
    }

    public async Task UpdateUserAccessAsync(
        string userId,
        IEnumerable<string> roles,
        IEnumerable<int> areaIds,
        IEnumerable<string> clientIds,
        bool? isActive = null,
        CancellationToken cancellationToken = default)
    {
        var user = await _userManager.FindByIdAsync(userId);
        if (user is null) return;

        var desiredAreaIds = areaIds?.Distinct().ToArray() ?? Array.Empty<int>();
        var desiredClientIds = Normalize(clientIds);
        var allowedClientIds = (await _routingRepository.GetClientIdsForAreasAsync(desiredAreaIds, cancellationToken))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var invalidClientIds = desiredClientIds.Where(clientId => !allowedClientIds.Contains(clientId)).ToArray();
        if (invalidClientIds.Length > 0)
        {
            throw new InvalidOperationException($"Las siguientes aplicaciones no pertenecen a las áreas seleccionadas: {string.Join(", ", invalidClientIds)}.");
        }

        await UpdateUserIdentityAsync(user, roles, isActive);
        await _repository.UpdateUserAreasAndApplicationsAsync(userId, desiredAreaIds, desiredClientIds, cancellationToken);
        await _auditService.IncrementUserPermissionVersionAsync(userId, cancellationToken);
    }

    public async Task UpdateUserRolesAndClientAppsAsync(string userId, IEnumerable<string> roles, IEnumerable<string> clientIds, CancellationToken cancellationToken = default)
    {
        var currentAreas = await _repository.GetUserAreasAsync(new[] { userId }, cancellationToken);
        await UpdateUserAccessAsync(
            userId,
            roles,
            currentAreas.Select(area => area.AreaId),
            clientIds,
            cancellationToken: cancellationToken);
    }

    public async Task DeleteUserAsync(string userId, CancellationToken cancellationToken = default)
    {
        var user = await _userManager.FindByIdAsync(userId);
        if (user is null) return;
        await _userManager.DeleteAsync(user);
    }

    private static UserAdminDto MapUser(ApplicationUser user, List<string> roles, List<int> areaIds, IReadOnlyDictionary<int, string> areaNameMap, List<string> clientIds)
    {
        var areaNames = areaIds
            .Select(id => areaNameMap.TryGetValue(id, out var name) ? name : string.Empty)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new UserAdminDto
        {
            Id = user.Id,
            UserName = user.UserName ?? string.Empty,
            FullName = user.Nombre,
            Email = user.Email,
            Roles = roles,
            Areas = areaNames,
            AreaIds = areaIds,
            ClientIds = clientIds,
            RoleFilterOptions = ToFilterOptions(roles, "(VACÍO)"),
            AreaFilterOptions = ToFilterOptions(areaNames, "(VACÍO)"),
            ClientFilterOptions = ToFilterOptions(clientIds, "(VACÍO)"),
            PermissionVersion = user.PermissionVersion,
            IsActive = user.IsActive
        };
    }

    private static IReadOnlyCollection<UserFilterOptionDto> ToFilterOptions(IEnumerable<string> values, string emptyLabel)
    {
        var options = values
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .Select(value => new UserFilterOptionDto { Value = value })
            .ToArray();

        return options.Length > 0
            ? options
            : new[] { new UserFilterOptionDto { Value = emptyLabel } };
    }

    private async Task UpdateUserIdentityAsync(ApplicationUser user, IEnumerable<string> roles, bool? isActive)
    {
        if (isActive.HasValue)
        {
            user.IsActive = isActive.Value;
            EnsureIdentitySucceeded(
                await _userManager.UpdateAsync(user),
                "No se pudo actualizar el estado del usuario.");
        }

        var currentRoles = await _userManager.GetRolesAsync(user);
        var desiredRoles = Normalize(roles);
        var toAddRoles = desiredRoles.Except(currentRoles, StringComparer.OrdinalIgnoreCase).ToArray();
        var toRemoveRoles = currentRoles.Except(desiredRoles, StringComparer.OrdinalIgnoreCase).ToArray();
        if (toAddRoles.Length > 0)
        {
            EnsureIdentitySucceeded(
                await _userManager.AddToRolesAsync(user, toAddRoles),
                "No se pudieron agregar los roles del usuario.");
        }
        if (toRemoveRoles.Length > 0)
        {
            EnsureIdentitySucceeded(
                await _userManager.RemoveFromRolesAsync(user, toRemoveRoles),
                "No se pudieron quitar los roles del usuario.");
        }
    }

    private static void EnsureIdentitySucceeded(IdentityResult result, string fallbackMessage)
    {
        if (result.Succeeded)
        {
            return;
        }

        var errors = string.Join("; ", result.Errors.Select(error => error.Description));
        throw new InvalidOperationException(string.IsNullOrWhiteSpace(errors) ? fallbackMessage : errors);
    }

    private static string[] Normalize(IEnumerable<string> values) =>
        values?
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray()
        ?? Array.Empty<string>();
}
