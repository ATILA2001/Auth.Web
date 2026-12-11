namespace Auth.Web.Application.Admin.Dtos;

public sealed class ApplicationClientAdminDto
{
    public int Id { get; set; }
    public string ClientId { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;
    public string? Icon { get; set; }
    public IReadOnlyCollection<string> AllowedReturnUrls { get; set; } = Array.Empty<string>();

    public string? DefaultLandingPage { get; set; }
}
