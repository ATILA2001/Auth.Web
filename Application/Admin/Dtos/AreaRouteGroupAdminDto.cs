namespace Auth.Web.Application.Admin.Dtos;

public sealed class AreaRouteGroupAdminDto
{
    public int AreaId { get; set; }
    public string AreaName { get; set; } = string.Empty;
    public List<AreaRouteApplicationAdminDto> Applications { get; set; } = new();
    public IReadOnlyCollection<string> ApplicationNames => Applications
        .Select(application => application.ApplicationName)
        .ToArray();
}

public sealed class AreaRouteApplicationAdminDto
{
    public int? RouteId { get; set; }
    public int ClientId { get; set; }
    public string ClientIdentifier { get; set; } = string.Empty;
    public string ApplicationName { get; set; } = string.Empty;
    public int Priority { get; set; } = 1;
    public bool IsActive { get; set; } = true;
}
