using Auth.Web.Application.Admin.Dtos;
using Auth.Web.Services.Abstractions.Admin;

namespace Auth.Web.Components.Admin.Users;

public enum UsersVmOutcome
{
    Success,
    ValidationError,
    Error
}

public sealed class UsersVmResult
{
    public UsersVmOutcome Outcome { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public bool RequiresReload { get; init; }

    public static UsersVmResult Success(string title, string message, bool requiresReload = true) =>
        new() { Outcome = UsersVmOutcome.Success, Title = title, Message = message, RequiresReload = requiresReload };

    public static UsersVmResult ValidationFailed(string title, string message) =>
        new() { Outcome = UsersVmOutcome.ValidationError, Title = title, Message = message, RequiresReload = false };

    public static UsersVmResult Failed(string title, string message) =>
        new() { Outcome = UsersVmOutcome.Error, Title = title, Message = message, RequiresReload = false };
}

public sealed class UsersViewModel
{
    private readonly IAdminUserService _userService;
    private readonly IAdminRoleService _roleService;
    private readonly IAdminAreaService _areaService;
    private readonly IAdminClientService _clientService;
    private readonly IAdminRoutingService _routingService;
    private List<string> _selectedRoles = new();
    private List<int> _selectedAreaIds = new();
    private List<string> _selectedClientIds = new();
    private bool _selectedIsActive = true;

    public UsersViewModel(
        IAdminUserService userService,
        IAdminRoleService roleService,
        IAdminAreaService areaService,
        IAdminClientService clientService,
        IAdminRoutingService routingService)
    {
        ArgumentNullException.ThrowIfNull(userService);
        ArgumentNullException.ThrowIfNull(roleService);
        ArgumentNullException.ThrowIfNull(areaService);
        ArgumentNullException.ThrowIfNull(clientService);
        ArgumentNullException.ThrowIfNull(routingService);
        _userService = userService;
        _roleService = roleService;
        _areaService = areaService;
        _clientService = clientService;
        _routingService = routingService;
    }

    public List<UserAdminDto> Users { get; private set; } = new();
    public UserAdminDto? SelectedUser { get; private set; }
    public List<RoleAdminDto> AllRoles { get; private set; } = new();
    public List<AreaAdminDto> AllAreas { get; private set; } = new();
    public List<ApplicationClientAdminDto> AllClients { get; private set; } = new();
    public List<AreaRouteAdminDto> AllRoutes { get; private set; } = new();

    public List<string> SelectedRoles
    {
        get => _selectedRoles;
        set => _selectedRoles = value ?? new();
    }

    public List<int> SelectedAreaIds
    {
        get => _selectedAreaIds;
        set => _selectedAreaIds = value ?? new();
    }

    public List<string> SelectedClientIds
    {
        get => _selectedClientIds;
        set => _selectedClientIds = value ?? new();
    }

    public bool SelectedIsActive
    {
        get => _selectedIsActive;
        set => _selectedIsActive = value;
    }

    public async Task LoadAsync()
    {
        Users = (await _userService.GetUsersAsync()).ToList();
        AllRoles = (await _roleService.GetRolesAsync()).ToList();
        AllAreas = (await _areaService.GetAreasAsync()).ToList();
        AllClients = (await _clientService.GetClientsAsync()).ToList();
        AllRoutes = (await _routingService.GetRoutesAsync()).ToList();
    }

    public void BeginEdit(UserAdminDto user)
    {
        ArgumentNullException.ThrowIfNull(user);
        var roles = user.Roles ?? Array.Empty<string>();
        var areas = user.Areas ?? Array.Empty<string>();
        var areaIds = user.AreaIds ?? Array.Empty<int>();

        SelectedUser = new UserAdminDto
        {
            Id = user.Id,
            UserName = user.UserName,
            Email = user.Email,
            Roles = roles.ToArray(),
            Areas = areas.ToArray(),
            AreaIds = areaIds.ToArray(),
            ClientIds = (user.ClientIds ?? Array.Empty<string>()).ToArray(),
            IsActive = user.IsActive
        };
        SelectedRoles = roles.ToList();
        SelectedAreaIds = areaIds.ToList();
        SelectedClientIds = (user.ClientIds ?? Array.Empty<string>()).ToList();
        SelectedIsActive = user.IsActive;
    }

    public async Task<UsersVmResult> SaveAsync()
    {
        var validation = ValidateOnly();
        if (validation.Outcome != UsersVmOutcome.Success)
        {
            return validation;
        }

        if (SelectedUser is null)
        {
            return UsersVmResult.ValidationFailed("Validación", "No hay usuario seleccionado.");
        }

        try
        {
            var userName = string.IsNullOrWhiteSpace(SelectedUser.UserName) ? "(sin nombre)" : SelectedUser.UserName;
            await _userService.UpdateUserAccessAsync(
                SelectedUser.Id,
                SelectedRoles,
                SelectedAreaIds,
                SelectedClientIds,
                SelectedIsActive);
            SelectedUser = null;
            return UsersVmResult.Success("Usuario actualizado", $"Se actualizaron roles, áreas y aplicaciones de {userName}.");
        }
        catch (Exception ex)
        {
            return UsersVmResult.Failed("Error al actualizar usuario", ex.Message);
        }
    }

    public UsersVmResult ValidateOnly()
    {
        if (SelectedRoles.Count == 0)
        {
            return UsersVmResult.ValidationFailed("Validación", "Debe seleccionar al menos un rol.");
        }

        var availableClientIds = GetAvailableClients(SelectedAreaIds)
            .Select(client => client.ClientId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var invalidClientIds = SelectedClientIds
            .Where(clientId => !availableClientIds.Contains(clientId))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (invalidClientIds.Length > 0)
        {
            return UsersVmResult.ValidationFailed(
                "Validación",
                $"Las aplicaciones {string.Join(", ", invalidClientIds)} no pertenecen a las áreas seleccionadas.");
        }

        return UsersVmResult.Success("Válido", "", requiresReload: false);
    }

    public IReadOnlyCollection<ApplicationClientAdminDto> GetAvailableClients(IEnumerable<int> areaIds)
    {
        var selectedAreaIds = areaIds?.ToHashSet() ?? new HashSet<int>();
        if (selectedAreaIds.Count == 0)
        {
            return Array.Empty<ApplicationClientAdminDto>();
        }

        var clientIdentifiers = AllRoutes
            .Where(route => route.AreaId.HasValue && selectedAreaIds.Contains(route.AreaId.Value))
            .Select(route => route.ClientIdentifier)
            .Where(clientId => !string.IsNullOrWhiteSpace(clientId))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return AllClients
            .Where(client => clientIdentifiers.Contains(client.ClientId))
            .OrderBy(client => client.ClientId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<UsersVmResult> DeleteAsync(string userId)
    {
        try
        {
            await _userService.DeleteUserAsync(userId);
            // DELETE: reload required to remove row from grid
            return UsersVmResult.Success("Usuario eliminado", $"Id {userId} removido.", requiresReload: true);
        }
        catch (Exception ex)
        {
            return UsersVmResult.Failed("Error al eliminar usuario", ex.Message);
        }
    }

    public void CancelEdit()
    {
        SelectedUser = null;
    }
}
