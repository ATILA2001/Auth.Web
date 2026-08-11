namespace Auth.Web.Application.Admin.Dtos;

public sealed class UserAdminDto
{
    public string Id { get; set; } = default!;
    public string UserName { get; set; } = default!;
    public string? FullName { get; set; }
    public string FullNameFilterValue => string.IsNullOrWhiteSpace(FullName) ? "(VACÍO)" : FullName;
    public string? Email { get; set; }
    public IReadOnlyCollection<string> Roles { get; set; } = Array.Empty<string>();
    public IReadOnlyCollection<string> Areas { get; set; } = Array.Empty<string>();
    public IReadOnlyCollection<int> AreaIds { get; set; } = Array.Empty<int>();
    public IReadOnlyCollection<string> ClientIds { get; set; } = Array.Empty<string>();
    public IReadOnlyCollection<UserFilterOptionDto> RoleFilterOptions { get; set; } = Array.Empty<UserFilterOptionDto>();
    public IReadOnlyCollection<UserFilterOptionDto> AreaFilterOptions { get; set; } = Array.Empty<UserFilterOptionDto>();
    public IReadOnlyCollection<UserFilterOptionDto> ClientFilterOptions { get; set; } = Array.Empty<UserFilterOptionDto>();
    public int PermissionVersion { get; set; }
    public bool IsActive { get; set; } = true;
    public string IsActiveText => IsActive ? "Sí" : "No";
}

public sealed class UserFilterOptionDto
{
    public string Value { get; init; } = string.Empty;
}
