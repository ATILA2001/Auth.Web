using System.Threading.Tasks;
using Auth.Web.Data;
using Auth.Web.Data.Entities;
using Auth.Web.Repositories.Implementations.Routing;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Auth.Web.Tests;

public class RoutingServiceTests
{
    private static AuthDbContext CreateDb(string name)
    {
        var opts = new DbContextOptionsBuilder<AuthDbContext>()
            .UseInMemoryDatabase(name)
            .Options;
        return new AuthDbContext(opts);
    }

    private static IServiceScopeFactory CreateScopeFactory(AuthDbContext db)
    {
        var sp = new ServiceCollection().AddScoped(_ => db).BuildServiceProvider();
        var scopeFactory = new Mock<IServiceScopeFactory>();
        scopeFactory.Setup(x => x.CreateScope()).Returns(() =>
        {
            var scope = new Mock<IServiceScope>();
            scope.Setup(s => s.ServiceProvider).Returns(sp);
            return scope.Object;
        });
        return scopeFactory.Object;
    }

    [Fact]
    public async Task ResolveForUserAsync_Returns_Null_For_Admin_User()
    {
        var um = new Mock<UserManager<ApplicationUser>>(new Mock<IUserStore<ApplicationUser>>().Object, null!, null!, null!, null!, null!, null!, null!, null!);
        var user = new ApplicationUser { Id = "u1", UserName = "admin@corp" };
        um.Setup(x => x.FindByIdAsync(user.Id)).ReturnsAsync(user);
        um.Setup(x => x.IsInRoleAsync(user, "Admin")).ReturnsAsync(true);

        var clientService = new Mock<Auth.Web.Services.Abstractions.Clients.IClientService>();
        var svc = new Auth.Web.Services.Implementations.Routing.RoutingService(new RoutingRepository(CreateDb("r1")), um.Object, new Mock<Microsoft.Extensions.Logging.ILogger<Auth.Web.Services.Implementations.Routing.RoutingService>>().Object, clientService.Object);
        var res = await svc.ResolveForUserAsync(user.Id);
        Assert.Null(res);
    }

    [Fact]
    public async Task ResolveForUserAsync_Returns_Rule_For_User_With_Area()
    {
        var dbName = "r2" + System.Guid.NewGuid();
        using var db = CreateDb(dbName);
        var area = new Area { Name = "IT" };
        db.Areas.Add(area);
        var client = new ApplicationClient
        {
            ClientId = "cli",
            Description = "Cliente",
            AllowedReturnUrlsJson = "[\"https://app/\"]",
            DefaultLandingPage = "/admin-home"
        };
        db.ApplicationClients.Add(client);
        db.UserAreas.Add(new UserArea { UserId = "u2", AreaId = area.Id });
        var route = new AreaRoute { AreaId = area.Id, ClientId = client.Id, IsActive = true, Priority = 1 };
        db.AreaRoutes.Add(route);
        db.UserApplications.Add(new UserApplication { UserId = "u2", ClientId = client.Id });
        await db.SaveChangesAsync();

        var um = new Mock<UserManager<ApplicationUser>>(new Mock<IUserStore<ApplicationUser>>().Object, null!, null!, null!, null!, null!, null!, null!, null!);
        var user = new ApplicationUser { Id = "u2", UserName = "user@corp" };
        um.Setup(x => x.FindByIdAsync(user.Id)).ReturnsAsync(user);
        um.Setup(x => x.IsInRoleAsync(user, "Admin")).ReturnsAsync(false);

        var svc2 = new Auth.Web.Services.Implementations.Routing.RoutingService(new RoutingRepository(db), um.Object, new Mock<Microsoft.Extensions.Logging.ILogger<Auth.Web.Services.Implementations.Routing.RoutingService>>().Object, new Auth.Web.Services.Implementations.Clients.ClientService(new Auth.Web.Repositories.Implementations.Clients.ClientRepository(db)));
        var res = await svc2.ResolveForUserAsync(user.Id);
        Assert.NotNull(res);
        Assert.Equal("cli", res!.Value.ClientId);
        Assert.Equal("https://app/admin-home", res.Value.ReturnUrl);
    }

    [Fact]
    public async Task ResolveAllForUserAsync_Returns_Only_Explicitly_Assigned_Applications()
    {
        using var db = CreateDb("r3" + Guid.NewGuid());
        var area = new Area { Name = "Operaciones" };
        var clientA = new ApplicationClient
        {
            ClientId = "app-a",
            Description = "Aplicación A",
            AllowedReturnUrlsJson = "[\"https://app-a/\"]"
        };
        var clientB = new ApplicationClient
        {
            ClientId = "app-b",
            Description = "Aplicación B",
            AllowedReturnUrlsJson = "[\"https://app-b/\"]"
        };
        db.AddRange(area, clientA, clientB);
        await db.SaveChangesAsync();
        db.UserAreas.Add(new UserArea { UserId = "u3", AreaId = area.Id });
        db.AreaRoutes.AddRange(
            new AreaRoute { AreaId = area.Id, ClientId = clientA.Id, IsActive = true, Priority = 1 },
            new AreaRoute { AreaId = area.Id, ClientId = clientB.Id, IsActive = true, Priority = 2 });
        db.UserApplications.Add(new UserApplication { UserId = "u3", ClientId = clientB.Id });
        await db.SaveChangesAsync();

        var um = new Mock<UserManager<ApplicationUser>>(new Mock<IUserStore<ApplicationUser>>().Object, null!, null!, null!, null!, null!, null!, null!, null!);
        var user = new ApplicationUser { Id = "u3", UserName = "user@corp" };
        um.Setup(manager => manager.FindByIdAsync(user.Id)).ReturnsAsync(user);
        um.Setup(manager => manager.IsInRoleAsync(user, "Admin")).ReturnsAsync(false);

        var service = new Auth.Web.Services.Implementations.Routing.RoutingService(
            new RoutingRepository(db),
            um.Object,
            new Mock<Microsoft.Extensions.Logging.ILogger<Auth.Web.Services.Implementations.Routing.RoutingService>>().Object,
            new Auth.Web.Services.Implementations.Clients.ClientService(new Auth.Web.Repositories.Implementations.Clients.ClientRepository(db)));

        var routes = await service.ResolveAllForUserAsync(user.Id);

        var route = Assert.Single(routes);
        Assert.Equal("app-b", route.ClientId);
    }

    [Fact]
    public async Task ResolveAllForUserAsync_Admin_Returns_Only_Active_Applications()
    {
        using var db = CreateDb("admin-routes" + Guid.NewGuid());
        var area = new Area { Name = "Operaciones" };
        var activeClient = new ApplicationClient
        {
            ClientId = "active-app",
            Description = "Aplicación activa",
            AllowedReturnUrlsJson = "[\"https://active-app/\"]"
        };
        var inactiveClient = new ApplicationClient
        {
            ClientId = "inactive-app",
            Description = "Aplicación desactivada",
            AllowedReturnUrlsJson = "[\"https://inactive-app/\"]"
        };
        db.AddRange(area, activeClient, inactiveClient);
        await db.SaveChangesAsync();
        db.AreaRoutes.AddRange(
            new AreaRoute { AreaId = area.Id, ClientId = activeClient.Id, IsActive = true, Priority = 1 },
            new AreaRoute { AreaId = area.Id, ClientId = inactiveClient.Id, IsActive = false, Priority = 2 });
        await db.SaveChangesAsync();

        var userManager = new Mock<UserManager<ApplicationUser>>(new Mock<IUserStore<ApplicationUser>>().Object, null!, null!, null!, null!, null!, null!, null!, null!);
        var admin = new ApplicationUser { Id = "admin-1", UserName = "admin@corp" };
        userManager.Setup(manager => manager.FindByIdAsync(admin.Id)).ReturnsAsync(admin);
        userManager.Setup(manager => manager.IsInRoleAsync(admin, "Admin")).ReturnsAsync(true);

        var service = new Auth.Web.Services.Implementations.Routing.RoutingService(
            new RoutingRepository(db),
            userManager.Object,
            new Mock<Microsoft.Extensions.Logging.ILogger<Auth.Web.Services.Implementations.Routing.RoutingService>>().Object,
            new Auth.Web.Services.Implementations.Clients.ClientService(new Auth.Web.Repositories.Implementations.Clients.ClientRepository(db)));

        var routes = await service.ResolveAllForUserAsync(admin.Id);

        var route = Assert.Single(routes);
        Assert.Equal(activeClient.ClientId, route.ClientId);
    }
}
