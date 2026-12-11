using Auth.Web.Application.Admin.Dtos;

namespace Auth.Web.Services.Abstractions.Admin;

public interface IAdminClientService
{
    Task<IReadOnlyCollection<ApplicationClientAdminDto>> GetClientsAsync(CancellationToken cancellationToken = default);
    Task<ApplicationClientAdminDto?> GetClientAsync(int id, CancellationToken cancellationToken = default);
    Task<int> CreateClientAsync(string clientId, string description, string? icon, IEnumerable<string> allowedUrls, string? defaultLandingPage, CancellationToken cancellationToken = default);
    Task UpdateClientAsync(int id, string clientId, string description, string? icon, IEnumerable<string> allowedUrls, string? defaultLandingPage, CancellationToken cancellationToken = default);
    Task DeleteClientAsync(int id, CancellationToken cancellationToken = default);
    Task SetActiveAsync(int id, bool isActive, CancellationToken cancellationToken = default);
}
