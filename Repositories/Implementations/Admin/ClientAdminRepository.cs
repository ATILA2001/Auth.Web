using System.Text.Json;
using Auth.Web.Data;
using Auth.Web.Data.Entities;
using Auth.Web.Repositories.Abstractions.Admin;
using Microsoft.EntityFrameworkCore;

namespace Auth.Web.Repositories.Implementations.Admin;

public sealed class ClientAdminRepository : IClientAdminRepository
{
    private readonly IDbContextFactory<AuthDbContext> _dbFactory;

    public ClientAdminRepository(IDbContextFactory<AuthDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public async Task<IReadOnlyCollection<ApplicationClient>> GetClientsAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.ApplicationClients.AsNoTracking().OrderBy(c => c.ClientId).ToListAsync(ct);
    }

    public async Task<ApplicationClient?> GetClientAsync(int id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.ApplicationClients.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
    }

    public async Task<int> CreateClientAsync(string clientId, string description, string? icon, IEnumerable<string> allowedUrls, string? defaultLandingPage, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        clientId = clientId.Trim();
        description = description.Trim();
        EnsureDescription(description);
        icon = NormalizeIcon(icon);
        if (await db.ApplicationClients.AnyAsync(c => c.ClientId == clientId, ct))
            throw new InvalidOperationException("ClientId duplicado.");
        var list = NormalizeUrls(allowedUrls);
        var entity = new ApplicationClient
        {
            ClientId = clientId,
            Description = description,
            Icon = icon,
            AllowedReturnUrlsJson = JsonSerializer.Serialize(list),
            DefaultLandingPage = NormalizePath(defaultLandingPage)
        };
        db.ApplicationClients.Add(entity);
        await db.SaveChangesAsync(ct);
        return entity.Id;
    }

    public async Task UpdateClientAsync(int id, string clientId, string description, string? icon, IEnumerable<string> allowedUrls, string? defaultLandingPage, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entity = await db.ApplicationClients.FindAsync(new object[] { id }, ct) ?? throw new KeyNotFoundException("Cliente no encontrado.");
        clientId = clientId.Trim();
        description = description.Trim();
        EnsureDescription(description);
        icon = NormalizeIcon(icon);
        if (entity.ClientId != clientId && await db.ApplicationClients.AnyAsync(c => c.ClientId == clientId, ct))
            throw new InvalidOperationException("ClientId duplicado.");
        var list = NormalizeUrls(allowedUrls);
        entity.ClientId = clientId;
        entity.Description = description;
        entity.Icon = icon;
        entity.AllowedReturnUrlsJson = JsonSerializer.Serialize(list);
        entity.DefaultLandingPage = NormalizePath(defaultLandingPage);
        await db.SaveChangesAsync(ct);
    }

    public async Task SetActiveAsync(int id, bool isActive, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entity = await db.ApplicationClients.FindAsync(new object[] { id }, ct)
            ?? throw new KeyNotFoundException("Cliente no encontrado.");
        entity.IsActive = isActive;
        db.Entry(entity).Property(client => client.IsActive).IsModified = true;
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteClientAsync(int id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entity = await db.ApplicationClients.FindAsync(new object[] { id }, ct);
        if (entity is null) return;
        db.ApplicationClients.Remove(entity);
        await db.SaveChangesAsync(ct);
    }

    private static List<string> NormalizeUrls(IEnumerable<string> urls)
        => urls.Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static string? NormalizePath(string? path)
        => string.IsNullOrWhiteSpace(path) ? null : "/" + path.Trim().TrimStart('/');

    private static void EnsureDescription(string description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            throw new InvalidOperationException("La descripción no puede estar vacía.");
        }
    }

    private static string? NormalizeIcon(string? icon)
    {
        if (string.IsNullOrWhiteSpace(icon))
        {
            return null;
        }

        var normalized = icon.Trim();
        if (normalized.Any(character => !char.IsLower(character) && !char.IsDigit(character) && character != '_'))
        {
            throw new InvalidOperationException("El ícono debe usar letras minúsculas, números o guiones bajos.");
        }

        return normalized;
    }
}
