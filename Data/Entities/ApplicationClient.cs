namespace Auth.Web.Data.Entities;

public class ApplicationClient
{
    public int Id { get; set; }

    public string ClientId { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public bool IsActive { get; set; } = true;

    public string? Icon { get; set; }

    // Reserved for a future JWT/OIDC integration. It is not configured by this application today.
    public string? Audience { get; set; }

    public string AllowedReturnUrlsJson { get; set; } = string.Empty;

    public string? DefaultLandingPage { get; set; }

    public ICollection<UserApplication> Users { get; set; } = new List<UserApplication>();
}
