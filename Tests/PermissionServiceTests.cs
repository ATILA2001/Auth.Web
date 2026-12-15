using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Auth.Web.Data;
using Auth.Web.Data.Entities;
using Auth.Web.Repositories.Implementations.Permissions;
using Auth.Web.Services.Implementations.Permissions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace Auth.Web.Tests;

public class PermissionServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetAsync_AppliesActionDenialAndGivesPageDenialPrecedence(bool denyPage)
    {
        using var db = CreateDb("override_denial_" + System.Guid.NewGuid());
        var user = new ApplicationUser { Id = "target", UserName = "target@corp" };
        var area = new Area { Name = "Area" };
        var client = new ApplicationClient { ClientId = "app" };
        var page = new Page { Name = "Page", Url = "/page", Client = client };
        var read = new ActionPermission { Name = "read" };
        var edit = new ActionPermission { Name = "edit" };
        db.AddRange(user, area, client, page, read, edit);
        await db.SaveChangesAsync();
        db.AreaRoutes.Add(new AreaRoute { AreaId = area.Id, ClientId = client.Id, IsActive = true });
        db.AreaPagePermissions.Add(new AreaPagePermission { AreaId = area.Id, PageId = page.Id, ActionPermissionId = read.Id });
        db.UserPageOverrides.AddRange(
            new UserPageOverride { UserId = user.Id, PageId = page.Id, ActionPermissionId = read.Id },
            new UserPageOverride { UserId = user.Id, PageId = page.Id, ActionPermissionId = edit.Id, IsAllowed = true });
        if (denyPage)
            db.UserPageOverrides.Add(new UserPageOverride { UserId = user.Id, PageId = page.Id });
        await db.SaveChangesAsync();

        var manager = new Mock<UserManager<ApplicationUser>>(new Mock<IUserStore<ApplicationUser>>().Object, null!, null!, null!, null!, null!, null!, null!, null!);
        manager.Setup(m => m.FindByNameAsync(user.UserName)).ReturnsAsync(user);
        var service = new PermissionService(new PermissionRepository(db), manager.Object);

        var result = await service.GetAsync(user.UserName, client.Id, ["Usuario"], [area.Id]);

        if (denyPage)
            Assert.Empty(result.Pages);
        else
            Assert.Equal(new[] { "edit" }, Assert.Single(result.Pages).Actions);
    }

    private static AuthDbContext CreateDb(string name)
    {
        var opts = new DbContextOptionsBuilder<AuthDbContext>()
            .UseInMemoryDatabase(name)
            .Options;
        return new AuthDbContext(opts);
    }

    [Fact]
    public async Task GetAsync_Returns_Empty_When_User_NotFound()
    {
        var db = CreateDb("perm1");
        var um = new Mock<UserManager<ApplicationUser>>(new Mock<IUserStore<ApplicationUser>>().Object, null!, null!, null!, null!, null!, null!, null!, null!);
        var svc = new PermissionService(new PermissionRepository(db), um.Object);
        var result = await svc.GetAsync("missing");
        Assert.NotNull(result);
        Assert.Empty(result.Pages);
        Assert.Empty(result.AreaIds);
    }

    [Fact]
    public async Task GetAsync_Returns_Empty_Pages_For_Admin_User()
    {
        // Admin bypass: sin importar qué AreaPagePermission exista, Admin recibe vacío
        var dbName = "perm_admin_" + System.Guid.NewGuid();
        using var db = CreateDb(dbName);
        var user = new ApplicationUser { Id = "u1", UserName = "admin@corp" };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var um = new Mock<UserManager<ApplicationUser>>(new Mock<IUserStore<ApplicationUser>>().Object, null!, null!, null!, null!, null!, null!, null!, null!);
        um.Setup(x => x.FindByNameAsync(user.UserName!)).ReturnsAsync(user);
        um.Setup(x => x.GetRolesAsync(user)).ReturnsAsync(new List<string> { "Admin" });

        var svc = new PermissionService(new PermissionRepository(db), um.Object);
        var result = await svc.GetAsync(user.UserName!);

        Assert.Empty(result.Pages);
        Assert.Empty(result.AreaIds);
    }

    [Fact]
    public async Task GetAsync_Returns_AreaIds_For_User()
    {
        var dbName = "perm_area_" + System.Guid.NewGuid();
        using var db = CreateDb(dbName);
        var user = new ApplicationUser { Id = "u2", UserName = "user@corp" };
        db.Users.Add(user);
        var area = new Area { Name = "Redeterminaciones" };
        db.Areas.Add(area);
        await db.SaveChangesAsync();
        db.UserAreas.Add(new UserArea { UserId = user.Id, AreaId = area.Id });
        await db.SaveChangesAsync();

        var um = new Mock<UserManager<ApplicationUser>>(new Mock<IUserStore<ApplicationUser>>().Object, null!, null!, null!, null!, null!, null!, null!, null!);
        um.Setup(x => x.FindByNameAsync(user.UserName!)).ReturnsAsync(user);
        um.Setup(x => x.GetRolesAsync(user)).ReturnsAsync(new List<string> { "Usuario" });

        var svc = new PermissionService(new PermissionRepository(db), um.Object);
        var result = await svc.GetAsync(user.UserName!);

        Assert.Contains(area.Id, result.AreaIds);
    }

    [Fact]
    public async Task GetAsync_Excludes_Permissions_From_Areas_Without_An_Active_Client_Route()
    {
        var dbName = "perm_active_route_" + System.Guid.NewGuid();
        using var db = CreateDb(dbName);
        var user = new ApplicationUser { Id = "u3", UserName = "user-routes@corp" };
        var activeArea = new Area { Name = "Área activa" };
        var inactiveArea = new Area { Name = "Área inactiva" };
        var client = new ApplicationClient { ClientId = "app", Description = "Aplicación" };
        var action = new ActionPermission { Name = "read" };
        var activePage = new Page { Name = "Activa", Url = "/active", Client = client };
        var inactivePage = new Page { Name = "Inactiva", Url = "/inactive", Client = client };
        db.AddRange(user, activeArea, inactiveArea, client, action, activePage, inactivePage);
        await db.SaveChangesAsync();

        db.UserAreas.AddRange(
            new UserArea { UserId = user.Id, AreaId = activeArea.Id },
            new UserArea { UserId = user.Id, AreaId = inactiveArea.Id });
        db.AreaRoutes.AddRange(
            new AreaRoute { AreaId = activeArea.Id, ClientId = client.Id, Priority = 1, IsActive = true },
            new AreaRoute { AreaId = inactiveArea.Id, ClientId = client.Id, Priority = 1, IsActive = false });
        db.AreaPagePermissions.AddRange(
            new AreaPagePermission { AreaId = activeArea.Id, PageId = activePage.Id, ActionPermissionId = action.Id },
            new AreaPagePermission { AreaId = inactiveArea.Id, PageId = inactivePage.Id, ActionPermissionId = action.Id });
        await db.SaveChangesAsync();

        var um = new Mock<UserManager<ApplicationUser>>(new Mock<IUserStore<ApplicationUser>>().Object, null!, null!, null!, null!, null!, null!, null!, null!);
        um.Setup(manager => manager.FindByNameAsync(user.UserName!)).ReturnsAsync(user);
        um.Setup(manager => manager.GetRolesAsync(user)).ReturnsAsync(new List<string> { "Usuario" });

        var service = new PermissionService(new PermissionRepository(db), um.Object);
        var result = await service.GetAsync(user.UserName!, client.Id);

        var page = Assert.Single(result.Pages);
        Assert.Equal("/active", page.Url);
    }
}
