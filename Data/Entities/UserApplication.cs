namespace Auth.Web.Data.Entities;

public sealed class UserApplication
{
    public string UserId { get; set; } = string.Empty;
    public int ClientId { get; set; }

    public ApplicationUser? User { get; set; }
    public ApplicationClient? Client { get; set; }
}
