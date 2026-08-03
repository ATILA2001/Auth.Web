using Auth.Web.Services.Abstractions.Admin;
using Auth.Web.Application.Admin.Dtos;
using Auth.Web.Services.Abstractions.Clients;
using Auth.Web.Repositories.Abstractions.Admin;
using Auth.Web.Repositories.Abstractions;
using Auth.Web.Data.Entities;
using Auth.Web.Services.Abstractions.Permissions;

namespace Auth.Web.Services.Implementations.Admin;

public sealed class RoutingAdminService : IAdminRoutingService
{
    private readonly IRoutingAdminRepository _repository;
    private readonly IClientService _clientService;
    private readonly IClientAdminRepository _clientAdminRepository;
    private readonly IAreaRepository _areaRepository;
    private readonly IPermissionAuditService _permissionAuditService;

    public RoutingAdminService(
        IRoutingAdminRepository repository,
        IClientService clientService,
        IClientAdminRepository clientAdminRepository,
        IAreaRepository areaRepository,
        IPermissionAuditService permissionAuditService)
    {
        _repository = repository;
        _clientService = clientService;
        _clientAdminRepository = clientAdminRepository;
        _areaRepository = areaRepository;
        _permissionAuditService = permissionAuditService;
    }

    public async Task<IReadOnlyCollection<AreaRouteAdminDto>> GetRoutesAsync(CancellationToken cancellationToken = default)
    {
        var routes = await _repository.GetRoutesAsync(cancellationToken);
        if (routes.Count == 0)
        {
            return Array.Empty<AreaRouteAdminDto>();
        }

        var areaNames = await _areaRepository.GetAreaNamesAsync(cancellationToken);
        var clients = await _clientAdminRepository.GetClientsAsync(cancellationToken);
        var clientMap = clients.ToDictionary(c => c.Id, c => c);

        return routes.Select(r => MapRoute(r,
            r.AreaId.HasValue && areaNames.TryGetValue(r.AreaId.Value, out var areaName) ? areaName : null,
            r.ClientId.HasValue && clientMap.TryGetValue(r.ClientId.Value, out var client) ? client : null)).ToList();
    }

    public async Task<AreaRouteAdminDto?> GetRouteAsync(int id, CancellationToken cancellationToken = default)
    {
        var route = await _repository.GetRouteAsync(id, cancellationToken);
        if (route is null)
        {
            return null;
        }

        var areaName = route.AreaId.HasValue
            ? await _areaRepository.GetAreaNameAsync(route.AreaId.Value, cancellationToken)
            : null;
        var client = route.ClientId.HasValue
            ? await _clientAdminRepository.GetClientAsync(route.ClientId.Value, cancellationToken)
            : null;
        return MapRoute(route, areaName, client);
    }

    public async Task<int> CreateRouteAsync(int areaId, int clientId, int priority, bool isActive, CancellationToken cancellationToken = default)
    {
        var clientEntity = await _clientAdminRepository.GetClientAsync(clientId, cancellationToken) ?? throw new InvalidOperationException("Cliente inexistente.");
        var domainClient = await _clientService.GetAsync(clientEntity.ClientId);
        if (domainClient is null)
        {
            throw new InvalidOperationException("Cliente inexistente.");
        }

        var routeId = await _repository.CreateRouteAsync(areaId, clientId, priority, isActive, cancellationToken);
        await IncrementPermissionVersionsAsync([areaId], cancellationToken);
        return routeId;
    }

    public async Task UpdateRouteAsync(int id, int areaId, int clientId, int priority, bool isActive, CancellationToken cancellationToken = default)
    {
        var clientEntity = await _clientAdminRepository.GetClientAsync(clientId, cancellationToken) ?? throw new InvalidOperationException("Cliente inexistente.");
        var domainClient = await _clientService.GetAsync(clientEntity.ClientId);
        if (domainClient is null)
        {
            throw new InvalidOperationException("Cliente inexistente.");
        }

        var previousRoute = await _repository.GetRouteAsync(id, cancellationToken);
        await _repository.UpdateRouteAsync(id, areaId, clientId, priority, isActive, cancellationToken);
        await IncrementPermissionVersionsAsync([previousRoute?.AreaId, areaId], cancellationToken);
    }

    public async Task SyncAreaRoutesAsync(
        int areaId,
        IReadOnlyCollection<AreaRouteApplicationAdminDto> applications,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(applications);

        if (applications.Any(application => application.ClientId <= 0))
        {
            throw new InvalidOperationException("Debe seleccionar aplicaciones válidas.");
        }
        if (applications.Any(application => application.Priority <= 0))
        {
            throw new InvalidOperationException("La prioridad debe ser mayor a 0.");
        }
        if (applications.Select(application => application.ClientId).Distinct().Count() != applications.Count)
        {
            throw new InvalidOperationException("No se puede repetir una aplicación para la misma área.");
        }

        var availableClientIds = (await _clientAdminRepository.GetClientsAsync(cancellationToken))
            .Select(client => client.Id)
            .ToHashSet();
        if (applications.Any(application => !availableClientIds.Contains(application.ClientId)))
        {
            throw new InvalidOperationException("Una o más aplicaciones no existen.");
        }

        var routes = applications
            .Select(application => (application.ClientId, application.Priority, application.IsActive))
            .ToArray();
        await _repository.SyncAreaRoutesAsync(areaId, routes, cancellationToken);
        await IncrementPermissionVersionsAsync([areaId], cancellationToken);
    }

    public async Task DeleteRouteAsync(int id, CancellationToken cancellationToken = default)
    {
        var route = await _repository.GetRouteAsync(id, cancellationToken);
        await _repository.DeleteRouteAsync(id, cancellationToken);
        await IncrementPermissionVersionsAsync([route?.AreaId], cancellationToken);
    }

    private async Task IncrementPermissionVersionsAsync(
        IEnumerable<int?> areaIds,
        CancellationToken cancellationToken)
    {
        foreach (var areaId in areaIds.Where(id => id.HasValue).Select(id => id!.Value).Distinct())
        {
            await _permissionAuditService.IncrementAreaPermissionVersionAsync(areaId, cancellationToken);
        }
    }

    private static AreaRouteAdminDto MapRoute(AreaRoute route, string? areaName, ApplicationClient? client)
        => new()
        {
            Id = route.Id,
            AreaId = route.AreaId,
            ClientId = client?.Id,
            ClientIdentifier = client?.ClientId ?? string.Empty,
            Priority = route.Priority,
            IsActive = route.IsActive,
            AreaName = areaName ?? "Sin asignar",
            ApplicationName = client?.ClientId ?? "Sin asignar"
        };
}
