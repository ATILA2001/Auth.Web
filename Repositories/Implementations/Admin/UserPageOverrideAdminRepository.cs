using Auth.Web.Application.Admin;
using Auth.Web.Data;
using Auth.Web.Data.Entities;
using Auth.Web.Repositories.Abstractions.Admin;
using Microsoft.EntityFrameworkCore;

namespace Auth.Web.Repositories.Implementations.Admin;

public sealed class UserPageOverrideAdminRepository : IUserPageOverrideAdminRepository
{
    private readonly IDbContextFactory<AuthDbContext> _dbFactory;
    private readonly ILogger<UserPageOverrideAdminRepository> _logger;

    public UserPageOverrideAdminRepository(
        IDbContextFactory<AuthDbContext> dbFactory,
        ILogger<UserPageOverrideAdminRepository> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
    }

    public async Task<IReadOnlyCollection<UserPageOverride>> GetByUserIdAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.UserPageOverrides
            .AsNoTracking()
            .Include(o => o.Page)
            .Include(o => o.ActionPermission)
            .Where(o => o.UserId == userId)
            .OrderBy(o => o.Page != null ? o.Page.Name : string.Empty)
            .ThenBy(o => o.ActionPermission != null ? o.ActionPermission.Name : string.Empty)
            .ToListAsync(ct);
    }

    public async Task<UserPageOverride?> GetByIdAsync(int id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.UserPageOverrides
            .AsNoTracking()
            .Include(o => o.Page)
            .Include(o => o.ActionPermission)
            .FirstOrDefaultAsync(o => o.Id == id, ct);
    }

    public async Task<UserPageOverrideCreateOutcome> CreateBatchAsync(string userId, int pageId, IReadOnlyCollection<int> actionPermissionIds, bool isAllowed, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        // The increment serializes batches for this user, even when no override exists yet.
        var updated = await db.Users.Where(user => user.Id == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(user => user.PermissionVersion, user => user.PermissionVersion + 1), ct);
        if (updated != 1)
            throw new InvalidOperationException("El usuario ya no existe.");

        await ValidateCatalogAsync(db, pageId, actionPermissionIds, ct);

        var existing = db.UserPageOverrides.Where(o => o.UserId == userId && o.PageId == pageId);
        var hasConflict = actionPermissionIds.Count == 0
            ? await existing.AnyAsync(o => o.ActionPermissionId == null, ct)
            : await existing.AnyAsync(o => o.ActionPermissionId.HasValue && actionPermissionIds.Contains(o.ActionPermissionId.Value), ct);
        if (hasConflict)
            throw new InvalidOperationException("Ya existe un override para este usuario, página y acción.");

        IEnumerable<int?> actions = actionPermissionIds.Count == 0 ? [null] : actionPermissionIds.Select(id => (int?)id);
        db.UserPageOverrides.AddRange(actions.Select(actionId => new UserPageOverride
        {
            UserId = userId,
            PageId = pageId,
            ActionPermissionId = actionId,
            IsAllowed = isAllowed
        }));

        await db.SaveChangesAsync(ct);

        try
        {
            await transaction.CommitAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not confirm the user override batch commit.");
            return UserPageOverrideCreateOutcome.CommitUnknown;
        }

        return UserPageOverrideCreateOutcome.Committed;
    }

    private static async Task ValidateCatalogAsync(AuthDbContext db, int pageId, IReadOnlyCollection<int> actionPermissionIds, CancellationToken ct)
    {
        if (!await db.Pages.AnyAsync(page => page.Id == pageId, ct))
            throw new InvalidOperationException("La página seleccionada ya no existe.");

        if (actionPermissionIds.Count == 0)
            return;

        var existingActions = await db.ActionPermissions.CountAsync(action => actionPermissionIds.Contains(action.Id), ct);
        if (existingActions != actionPermissionIds.Count)
            throw new InvalidOperationException("Una o más acciones seleccionadas ya no existen.");
    }

    public async Task DeleteAsync(int id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entity = await db.UserPageOverrides.FindAsync(new object[] { id }, ct);
        if (entity is null) return;
        db.UserPageOverrides.Remove(entity);
        await db.SaveChangesAsync(ct);
    }
}
