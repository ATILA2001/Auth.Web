using Auth.Web.Services.Implementations.Admin;
using Auth.Web.Data;
using Auth.Web.Data.Entities;
using Auth.Web.Services.Abstractions.Admin;
using Auth.Web.Services.Abstractions.Clients;
using Auth.Web.Repositories.Abstractions;
using Auth.Web.Repositories.Abstractions.Admin;
using Auth.Web.Repositories.Implementations;
using Auth.Web.Repositories.Implementations.Admin;
using Auth.Web.Services.Abstractions.Permissions;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore.Storage;

namespace Auth.Web.Tests.Admin;

public class RoutingAdminServiceTests
{
    [Fact]
    public async Task CreateRouteAsync_Inserts_With_Client_And_Area()
    {
        var clientSvc = new Mock<IClientService>();
        var dbName = Guid.NewGuid().ToString();
        var root = new InMemoryDatabaseRoot();
        var services = new ServiceCollection();
        services.AddDbContext<AuthDbContext>(opts => opts.UseInMemoryDatabase(dbName, root));
        services.AddDbContextFactory<AuthDbContext>(opts => opts.UseInMemoryDatabase(dbName, root));
        services.AddScoped<IClientService>(_ => clientSvc.Object);
        services.AddScoped<IClientAdminRepository, ClientAdminRepository>();
        services.AddScoped<IAreaAdminRepository, AreaAdminRepository>();
        services.AddScoped<IAreaRepository, AreaRepository>();
        services.AddScoped<IRoutingAdminRepository, RoutingAdminRepository>();
        var permissionAuditService = new Mock<IPermissionAuditService>();
        permissionAuditService
            .Setup(service => service.IncrementAreaPermissionVersionAsync(
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        services.AddScoped<IPermissionAuditService>(_ => permissionAuditService.Object);
        services.AddScoped<IAdminRoutingService, RoutingAdminService>();
        var provider = services.BuildServiceProvider();

        Area area;
        ApplicationClient client;
        using (var seedScope = provider.CreateScope())
        {
            var dbSeed = seedScope.ServiceProvider.GetRequiredService<AuthDbContext>();
            area = new Area { Name = "IT" };
            client = new ApplicationClient { ClientId = "cli1", Description = "Cliente", AllowedReturnUrlsJson = System.Text.Json.JsonSerializer.Serialize(new[] { "https://app/x" }) };
            dbSeed.Areas.Add(area);
            dbSeed.ApplicationClients.Add(client);
            await dbSeed.SaveChangesAsync();
        }

        clientSvc.Setup(x => x.GetAsync("cli1")).ReturnsAsync(client);

        var admin = provider.GetRequiredService<IAdminRoutingService>();
        var id = await admin.CreateRouteAsync(area.Id, client.Id, 1, true);
        Assert.True(id > 0);
        var routes = await admin.GetRoutesAsync();
        Assert.Single(routes);
        Assert.Contains(routes, r => r.AreaName == "IT");
        permissionAuditService.Verify(
            service => service.IncrementAreaPermissionVersionAsync(
                area.Id,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task UpdateRouteAsync_Invalidates_Previous_And_New_Areas()
    {
        var repository = new Mock<IRoutingAdminRepository>();
        repository
            .Setup(repo => repo.GetRouteAsync(7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AreaRoute { Id = 7, AreaId = 1, ClientId = 10 });
        repository
            .Setup(repo => repo.UpdateRouteAsync(
                7,
                2,
                10,
                1,
                true,
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var client = new ApplicationClient { Id = 10, ClientId = "app", Description = "Aplicación" };
        var clientService = new Mock<IClientService>();
        clientService.Setup(service => service.GetAsync(client.ClientId)).ReturnsAsync(client);
        var clientRepository = new Mock<IClientAdminRepository>();
        clientRepository
            .Setup(repo => repo.GetClientAsync(client.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(client);
        var permissionAuditService = new Mock<IPermissionAuditService>();
        permissionAuditService
            .Setup(service => service.IncrementAreaPermissionVersionAsync(
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var service = new RoutingAdminService(
            repository.Object,
            clientService.Object,
            clientRepository.Object,
            new Mock<IAreaRepository>().Object,
            permissionAuditService.Object);

        await service.UpdateRouteAsync(7, 2, 10, 1, true);

        permissionAuditService.Verify(
            audit => audit.IncrementAreaPermissionVersionAsync(1, It.IsAny<CancellationToken>()),
            Times.Once);
        permissionAuditService.Verify(
            audit => audit.IncrementAreaPermissionVersionAsync(2, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task DeleteRouteAsync_Invalidates_Route_Area()
    {
        var repository = new Mock<IRoutingAdminRepository>();
        repository
            .Setup(repo => repo.GetRouteAsync(7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AreaRoute { Id = 7, AreaId = 1, ClientId = 10 });
        repository
            .Setup(repo => repo.DeleteRouteAsync(7, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var permissionAuditService = new Mock<IPermissionAuditService>();
        permissionAuditService
            .Setup(service => service.IncrementAreaPermissionVersionAsync(
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var service = new RoutingAdminService(
            repository.Object,
            new Mock<IClientService>().Object,
            new Mock<IClientAdminRepository>().Object,
            new Mock<IAreaRepository>().Object,
            permissionAuditService.Object);

        await service.DeleteRouteAsync(7);

        repository.Verify(
            repo => repo.DeleteRouteAsync(7, It.IsAny<CancellationToken>()),
            Times.Once);
        permissionAuditService.Verify(
            audit => audit.IncrementAreaPermissionVersionAsync(1, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task SyncAreaRoutesAsync_Creates_Updates_And_Removes_Applications_In_One_Save()
    {
        var clientSvc = new Mock<IClientService>();
        var dbName = Guid.NewGuid().ToString();
        var root = new InMemoryDatabaseRoot();
        var services = new ServiceCollection();
        services.AddDbContext<AuthDbContext>(options => options.UseInMemoryDatabase(dbName, root));
        services.AddDbContextFactory<AuthDbContext>(options => options.UseInMemoryDatabase(dbName, root));
        services.AddScoped<IClientService>(_ => clientSvc.Object);
        services.AddScoped<IClientAdminRepository, ClientAdminRepository>();
        services.AddScoped<IAreaAdminRepository, AreaAdminRepository>();
        services.AddScoped<IAreaRepository, AreaRepository>();
        services.AddScoped<IRoutingAdminRepository, RoutingAdminRepository>();
        var permissionAuditService = new Mock<IPermissionAuditService>();
        permissionAuditService
            .Setup(service => service.IncrementAreaPermissionVersionAsync(
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        services.AddScoped<IPermissionAuditService>(_ => permissionAuditService.Object);
        services.AddScoped<IAdminRoutingService, RoutingAdminService>();
        var provider = services.BuildServiceProvider();

        Area area;
        ApplicationClient firstClient;
        ApplicationClient secondClient;
        ApplicationClient thirdClient;
        using (var seedScope = provider.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AuthDbContext>();
            area = new Area { Name = "IT" };
            firstClient = new ApplicationClient { ClientId = "SAI", Description = "SAI" };
            secondClient = new ApplicationClient { ClientId = "PLAFI", Description = "PLAFI" };
            thirdClient = new ApplicationClient { ClientId = "SAF", Description = "SAF" };
            db.AddRange(area, firstClient, secondClient, thirdClient);
            await db.SaveChangesAsync();
        }

        var admin = provider.GetRequiredService<IAdminRoutingService>();
        await admin.SyncAreaRoutesAsync(area.Id,
        [
            new() { ClientId = firstClient.Id, Priority = 1, IsActive = true },
            new() { ClientId = secondClient.Id, Priority = 2, IsActive = false }
        ]);

        int secondRouteId;
        using (var verifyScope = provider.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AuthDbContext>();
            var routes = await db.AreaRoutes.Where(route => route.AreaId == area.Id).ToListAsync();
            Assert.Equal(2, routes.Count);
            Assert.Contains(routes, route => route.ClientId == firstClient.Id && route.Priority == 1 && route.IsActive);
            var secondRoute = Assert.Single(routes, route => route.ClientId == secondClient.Id);
            Assert.False(secondRoute.IsActive);
            secondRouteId = secondRoute.Id;
        }

        await admin.SyncAreaRoutesAsync(area.Id,
        [
            new() { ClientId = secondClient.Id, Priority = 5, IsActive = true },
            new() { ClientId = thirdClient.Id, Priority = 6, IsActive = true }
        ]);

        using (var verifyScope = provider.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AuthDbContext>();
            var routes = await db.AreaRoutes.Where(route => route.AreaId == area.Id).ToListAsync();
            Assert.Equal(2, routes.Count);
            Assert.DoesNotContain(routes, route => route.ClientId == firstClient.Id);
            Assert.Contains(routes, route => route.Id == secondRouteId && route.ClientId == secondClient.Id && route.Priority == 5 && route.IsActive);
            Assert.Contains(routes, route => route.ClientId == thirdClient.Id && route.Priority == 6 && route.IsActive);
        }

        permissionAuditService.Verify(
            service => service.IncrementAreaPermissionVersionAsync(
                area.Id,
                It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }
}
