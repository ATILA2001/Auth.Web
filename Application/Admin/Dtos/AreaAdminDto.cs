namespace Auth.Web.Application.Admin.Dtos;

public sealed class AreaAdminDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int UserCount { get; set; }
    public IReadOnlyCollection<AreaApplicationAdminDto> Applications { get; set; } = Array.Empty<AreaApplicationAdminDto>();
}

public sealed class AreaApplicationAdminDto
{
    public int ClientId { get; set; }
    public string ClientName { get; set; } = string.Empty;
    public int Priority { get; set; }
}
