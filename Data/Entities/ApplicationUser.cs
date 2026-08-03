using Microsoft.AspNetCore.Identity;

namespace Auth.Web.Data.Entities;

public class ApplicationUser : IdentityUser
{
    public string? Nombre { get; set; }

    public int PermissionVersion { get; set; } = 1;

    public bool IsActive { get; set; }

    public ICollection<UserApplication> Applications { get; set; } = new List<UserApplication>();
}
