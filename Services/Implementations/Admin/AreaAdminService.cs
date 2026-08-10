using Auth.Web.Data.Entities;
using Auth.Web.Services.Abstractions.Admin;
using Auth.Web.Application.Admin.Dtos;
using Auth.Web.Repositories.Abstractions.Admin;

namespace Auth.Web.Services.Implementations.Admin;

public sealed class AreaAdminService : IAdminAreaService
{
    private readonly IAreaAdminRepository _repository;
    
    public AreaAdminService(IAreaAdminRepository repository)
    {
        _repository = repository;
    }

    public Task<List<Area>> GetAreasAsync(CancellationToken ct = default)
        => _repository.GetAreasAsync(ct);

    public async Task<Area?> CreateAsync(string name, CancellationToken ct = default)
        => string.IsNullOrWhiteSpace(name) ? null : await _repository.CreateAsync(name, ct);

    public Task<bool> UpdateNameAsync(int id, string name, CancellationToken ct = default)
        => _repository.UpdateNameAsync(id, name, ct);

    public Task<bool> DeleteAsync(int id, CancellationToken ct = default)
        => _repository.DeleteAsync(id, ct);

    async Task<IReadOnlyCollection<AreaAdminDto>> IAdminAreaService.GetAreasAsync(CancellationToken cancellationToken)
    {
        var areas = await _repository.GetAreasAsync(cancellationToken);
        if (areas.Count == 0)
        {
            return Array.Empty<AreaAdminDto>();
        }
        var counts = await _repository.GetAreaUserCountsAsync(cancellationToken);
        var applicationsByArea = (await _repository.GetActiveAreaRoutesAsync(cancellationToken))
            .GroupBy(route => route.AreaId!.Value)
            .ToDictionary(group => group.Key, group => MapApplications(group));
        return areas.Select(area =>
        {
            applicationsByArea.TryGetValue(area.Id, out var applications);
            return MapArea(area, counts.TryGetValue(area.Id, out var count) ? count : 0, applications);
        }).ToList();
    }

    async Task<AreaAdminDto?> IAdminAreaService.GetAreaByIdAsync(int areaId, CancellationToken cancellationToken)
    {
        var area = await _repository.GetByIdAsync(areaId, cancellationToken);
        if (area is null)
        {
            return null;
        }
        var count = await _repository.GetAreaUserCountAsync(areaId, cancellationToken);
        var applications = MapApplications((await _repository.GetActiveAreaRoutesAsync(cancellationToken))
            .Where(route => route.AreaId == areaId));
        return MapArea(area, count, applications);
    }

    async Task<int> IAdminAreaService.CreateAreaAsync(string name, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name)) return 0;
        var area = await _repository.CreateAsync(name, cancellationToken);
        return area.Id;
    }

    Task IAdminAreaService.UpdateAreaAsync(int areaId, string name, CancellationToken cancellationToken)
        => _repository.UpdateNameAsync(areaId, name, cancellationToken);

    Task IAdminAreaService.DeleteAreaAsync(int areaId, CancellationToken cancellationToken)
        => _repository.DeleteAsync(areaId, cancellationToken);

    private static AreaAdminDto MapArea(
        Area area,
        int userCount,
        IReadOnlyCollection<AreaApplicationAdminDto>? applications = null) => new()
    {
        Id = area.Id,
        Name = area.Name,
        UserCount = userCount,
        Applications = applications ?? Array.Empty<AreaApplicationAdminDto>()
    };

    private static IReadOnlyCollection<AreaApplicationAdminDto> MapApplications(IEnumerable<AreaRoute> routes) =>
        routes
            .Where(route => route.ClientId.HasValue)
            .OrderBy(route => route.Priority)
            .ThenBy(route => route.Id)
            .Select(route => new AreaApplicationAdminDto
            {
                ClientId = route.ClientId!.Value,
                ClientName = route.Client?.Description ?? route.Client?.ClientId ?? string.Empty,
                Priority = route.Priority
            })
            .ToArray();
}
