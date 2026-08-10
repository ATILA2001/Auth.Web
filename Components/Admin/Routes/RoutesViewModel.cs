using Auth.Web.Application.Admin.Dtos;
using Auth.Web.Services.Abstractions.Admin;

namespace Auth.Web.Components.Admin.Routes;

public enum RoutesVmOutcome
{
    Success,
    ValidationError,
    Error
}

public sealed class RoutesVmResult
{
    public RoutesVmOutcome Outcome { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public bool RequiresReload { get; init; }

    public static RoutesVmResult Success(string title, string message, bool requiresReload = true) =>
        new() { Outcome = RoutesVmOutcome.Success, Title = title, Message = message, RequiresReload = requiresReload };

    public static RoutesVmResult ValidationFailed(string title, string message) =>
        new() { Outcome = RoutesVmOutcome.ValidationError, Title = title, Message = message };

    public static RoutesVmResult Failed(string title, string message) =>
        new() { Outcome = RoutesVmOutcome.Error, Title = title, Message = message };
}

public sealed class RoutesViewModel
{
    private readonly IAdminRoutingService _routingService;
    private readonly IAdminAreaService _areaService;
    private readonly IAdminClientService _clientService;

    public RoutesViewModel(
        IAdminRoutingService routingService,
        IAdminAreaService areaService,
        IAdminClientService clientService)
    {
        _routingService = routingService ?? throw new ArgumentNullException(nameof(routingService));
        _areaService = areaService ?? throw new ArgumentNullException(nameof(areaService));
        _clientService = clientService ?? throw new ArgumentNullException(nameof(clientService));
    }

    public List<AreaRouteGroupAdminDto> RouteGroups { get; private set; } = new();
    public List<ApplicationClientAdminDto> Clients { get; private set; } = new();

    public async Task LoadAsync(CancellationToken ct = default)
    {
        var routesTask = _routingService.GetRoutesAsync(ct);
        var areasTask = _areaService.GetAreasAsync(ct);
        var clientsTask = _clientService.GetClientsAsync(ct);
        await Task.WhenAll(routesTask, areasTask, clientsTask);

        var routes = (await routesTask).ToList();
        var areas = (await areasTask).ToList();
        Clients = (await clientsTask).ToList();
        var clientsById = Clients.ToDictionary(client => client.Id);

        RouteGroups = areas
            .OrderBy(area => area.Name, StringComparer.OrdinalIgnoreCase)
            .Select(area => new AreaRouteGroupAdminDto
            {
                AreaId = area.Id,
                AreaName = area.Name,
                Applications = routes
                    .Where(route => route.AreaId == area.Id && route.ClientId.HasValue)
                    .OrderBy(route => route.Priority)
                    .ThenBy(route => route.Id)
                    .Select(route => MapApplication(route, clientsById))
                    .ToList()
            })
            .ToList();
    }

    public RoutesVmResult ValidateOnly(
        AreaRouteGroupAdminDto group,
        IReadOnlyCollection<AreaRouteApplicationAdminDto> applications)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(applications);

        if (group.AreaId <= 0)
        {
            return RoutesVmResult.ValidationFailed("Validación", "El área seleccionada no es válida.");
        }
        if (applications.Any(application => application.ClientId <= 0))
        {
            return RoutesVmResult.ValidationFailed("Validación", "Una o más aplicaciones no son válidas.");
        }
        if (applications.Any(application => application.Priority <= 0))
        {
            return RoutesVmResult.ValidationFailed("Validación", "La prioridad debe ser mayor a 0.");
        }
        if (applications.Select(application => application.ClientId).Distinct().Count() != applications.Count)
        {
            return RoutesVmResult.ValidationFailed("Validación", "No se puede repetir una aplicación para la misma área.");
        }

        return RoutesVmResult.Success("Válido", string.Empty, requiresReload: false);
    }

    public async Task<RoutesVmResult> SaveAsync(
        AreaRouteGroupAdminDto group,
        IReadOnlyCollection<AreaRouteApplicationAdminDto> applications,
        CancellationToken ct = default)
    {
        var validation = ValidateOnly(group, applications);
        if (validation.Outcome != RoutesVmOutcome.Success)
        {
            return validation;
        }

        try
        {
            await _routingService.SyncAreaRoutesAsync(group.AreaId, applications, ct);
            return RoutesVmResult.Success(
                "Rutas actualizadas",
                applications.Count == 0
                    ? $"El área {group.AreaName} quedó sin aplicaciones asignadas."
                    : $"Se actualizaron las aplicaciones del área {group.AreaName}.");
        }
        catch (Exception ex)
        {
            var message = ex.GetBaseException().Message;
            return RoutesVmResult.Failed(
                "Error al guardar rutas",
                string.IsNullOrWhiteSpace(message) ? "Error inesperado al guardar las rutas." : message);
        }
    }

    private static AreaRouteApplicationAdminDto MapApplication(
        AreaRouteAdminDto route,
        IReadOnlyDictionary<int, ApplicationClientAdminDto> clientsById)
    {
        clientsById.TryGetValue(route.ClientId!.Value, out var client);
        return new AreaRouteApplicationAdminDto
        {
            RouteId = route.Id,
            ClientId = route.ClientId.Value,
            ClientIdentifier = client?.ClientId ?? route.ClientIdentifier,
            ApplicationName = client?.Description ?? route.ApplicationName ?? route.ClientIdentifier,
            Priority = route.Priority > 0 ? route.Priority : 1,
            IsActive = route.IsActive
        };
    }
}
