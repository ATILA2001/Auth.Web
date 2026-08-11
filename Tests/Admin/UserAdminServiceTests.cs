using Auth.Web.Services.Implementations.Admin;
using Auth.Web.Data;
using Auth.Web.Data.Entities;
using Auth.Web.Services.Abstractions.Admin;
using Auth.Web.Services.Abstractions.Permissions;
using Auth.Web.Repositories.Abstractions.Admin;
using Auth.Web.Repositories.Abstractions.Routing;
using Auth.Web.Repositories.Implementations.Admin;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Xunit;
using Moq;

namespace Auth.Web.Tests.Admin;

public class UserAdminServiceTests
{
    private static IDbContextFactory<AuthDbContext> CreateFactory()
    {
        var opts = new DbContextOptionsBuilder<AuthDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new TestDbFactory(opts);
    }

    private sealed class TestDbFactory : IDbContextFactory<AuthDbContext>
    {
        private readonly DbContextOptions<AuthDbContext> _options;
        public TestDbFactory(DbContextOptions<AuthDbContext> options) => _options = options;
        public AuthDbContext CreateDbContext() => new(_options);
        public ValueTask<AuthDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => new(new AuthDbContext(_options));
    }

    private static Mock<UserManager<ApplicationUser>> CreateUserManagerMock()
    {
        var store = new Mock<IUserStore<ApplicationUser>> ();
        return new Mock<UserManager<ApplicationUser>> (store.Object, null!, null!, null!, null!, null!, null!, null!, null!);
    }

    [Fact]
    public async Task GetUsersAsync_Returns_Roles_And_Areas()
    {
        var factory = CreateFactory();
        int areaId;
        await using (var seed = factory.CreateDbContext())
        {
            var user = new ApplicationUser { Id = "u1", UserName = "user1", Email = "user1@test" };
            seed.Users.Add(user);
            var role = new IdentityRole("Admin") { Id = "r1" };
            seed.Roles.Add(role);
            await seed.SaveChangesAsync();
            seed.UserRoles.Add(new IdentityUserRole<string> { RoleId = role.Id, UserId = user.Id });
            var area = new Area { Name = "IT" };
            seed.Areas.Add(area);
            await seed.SaveChangesAsync();
            areaId = area.Id;
            seed.UserAreas.Add(new UserArea { UserId = user.Id, AreaId = areaId });
            await seed.SaveChangesAsync();
        }

        var umMock = CreateUserManagerMock();
        var userRef = new ApplicationUser { Id = "u1", UserName = "user1", Email = "user1@test" };
        umMock.Setup(m => m.GetRolesAsync(It.Is<ApplicationUser>(u => u.Id == "u1"))).ReturnsAsync(new List<string> { "Admin" });
        umMock.Setup(m => m.FindByIdAsync("u1")).ReturnsAsync(userRef);

        IUserAdminRepository repo = new UserAdminRepository(factory);
        var auditMock = new Mock<IPermissionAuditService>();
        var routingMock = new Mock<IRoutingRepository>();
        routingMock.Setup(r => r.GetClientIdByAreaIdAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<int, string>());
        IAdminUserService svc = new UserAdminService(repo, routingMock.Object, umMock.Object, auditMock.Object);
        var users = await svc.GetUsersAsync();
        var dto = users.Single();
        Assert.Contains("Admin", dto.Roles);
        Assert.Contains("IT", dto.Areas);
        Assert.Contains(areaId, dto.AreaIds);
        Assert.Contains(dto.RoleFilterOptions, option => option.Value == "Admin");
        Assert.Contains(dto.AreaFilterOptions, option => option.Value == "IT");
        Assert.Contains(dto.ClientFilterOptions, option => option.Value == "(VACÍO)");
        Assert.Equal("(VACÍO)", dto.FullNameFilterValue);
    }

    [Fact]
    public async Task GetUsersAsync_Exposes_Empty_Access_Values_As_Filter_Options()
    {
        var factory = CreateFactory();
        await using (var seed = factory.CreateDbContext())
        {
            seed.Users.Add(new ApplicationUser { Id = "u-empty", UserName = "empty" });
            await seed.SaveChangesAsync();
        }

        var service = new UserAdminService(
            new UserAdminRepository(factory),
            new Mock<IRoutingRepository>().Object,
            CreateUserManagerMock().Object,
            new Mock<IPermissionAuditService>().Object);

        var user = Assert.Single(await service.GetUsersAsync());

        Assert.Contains(user.RoleFilterOptions, option => option.Value == "(VACÍO)");
        Assert.Contains(user.AreaFilterOptions, option => option.Value == "(VACÍO)");
        Assert.Contains(user.ClientFilterOptions, option => option.Value == "(VACÍO)");
    }

    [Fact]
    public async Task UpdateUserRolesAndAreasAsync_Updates_Roles_And_Areas()
    {
        var factory = CreateFactory();
        int area1Id;
        int area2Id;
        await using (var seed = factory.CreateDbContext())
        {
            var user = new ApplicationUser { Id = "user-1", UserName = "user1", Email = "user1@test" };
            seed.Users.Add(user);
            var area1 = new Area { Name = "Area1" };
            var area2 = new Area { Name = "Area2" };
            seed.Areas.AddRange(area1, area2);
            await seed.SaveChangesAsync();
            area1Id = area1.Id;
            area2Id = area2.Id;
            seed.UserAreas.Add(new UserArea { UserId = user.Id, AreaId = area1Id });
            await seed.SaveChangesAsync();
        }

        var umMock = CreateUserManagerMock();
        var userRef = new ApplicationUser { Id = "user-1", UserName = "user1", Email = "user1@test" };
        umMock.Setup(m => m.FindByIdAsync("user-1")).ReturnsAsync(userRef);
        umMock.Setup(m => m.GetRolesAsync(It.Is<ApplicationUser>(u => u.Id == "user-1"))).ReturnsAsync(new List<string> { "RoleA" });
        umMock.Setup(m => m.AddToRolesAsync(It.Is<ApplicationUser>(u => u.Id == "user-1"), It.Is<IEnumerable<string>>(r => r.Single() == "RoleB")))
            .ReturnsAsync(IdentityResult.Success);
        umMock.Setup(m => m.RemoveFromRolesAsync(It.Is<ApplicationUser>(u => u.Id == "user-1"), It.Is<IEnumerable<string>>(r => r.Single() == "RoleA")))
            .ReturnsAsync(IdentityResult.Success);

        IUserAdminRepository repo = new UserAdminRepository(factory);
        var auditMock = new Mock<IPermissionAuditService>();
        auditMock.Setup(a => a.IncrementUserPermissionVersionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var routingMock = new Mock<IRoutingRepository>();
        routingMock.Setup(r => r.GetDefaultAreaIdPerClientAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, int>());
        IAdminUserService svc = new UserAdminService(repo, routingMock.Object, umMock.Object, auditMock.Object);
        await svc.UpdateUserRolesAndAreasAsync("user-1", new[] { "RoleB" }, new[] { area2Id });

        umMock.Verify(m => m.AddToRolesAsync(It.Is<ApplicationUser>(u => u.Id == "user-1"), It.Is<IEnumerable<string>>(r => r.Single() == "RoleB")), Times.Once);
        umMock.Verify(m => m.RemoveFromRolesAsync(It.Is<ApplicationUser>(u => u.Id == "user-1"), It.Is<IEnumerable<string>>(r => r.Single() == "RoleA")), Times.Once);

        await using var verify = factory.CreateDbContext();
        var userAreas = await verify.UserAreas.Where(ua => ua.UserId == "user-1").ToListAsync();
        Assert.Single(userAreas);
        Assert.Equal(area2Id, userAreas.Single().AreaId);
        Assert.DoesNotContain(userAreas, ua => ua.AreaId == area1Id);
    }

    [Fact]
    public async Task UpdateUserRolesAndAreasAsync_Updates_IsActive()
    {
        var factory = CreateFactory();
        await using (var seed = factory.CreateDbContext())
        {
            seed.Users.Add(new ApplicationUser { Id = "user-2", UserName = "user2", Email = "user2@test", IsActive = true });
            await seed.SaveChangesAsync();
        }

        var umMock = CreateUserManagerMock();
        var userRef = new ApplicationUser { Id = "user-2", UserName = "user2", Email = "user2@test", IsActive = true };
        umMock.Setup(m => m.FindByIdAsync("user-2")).ReturnsAsync(userRef);
        umMock.Setup(m => m.UpdateAsync(It.Is<ApplicationUser>(u => u.Id == "user-2" && !u.IsActive)))
            .ReturnsAsync(IdentityResult.Success);
        umMock.Setup(m => m.GetRolesAsync(It.Is<ApplicationUser>(u => u.Id == "user-2"))).ReturnsAsync(new List<string> { "RoleA" });

        IUserAdminRepository repo = new UserAdminRepository(factory);
        var auditMock = new Mock<IPermissionAuditService>();
        auditMock.Setup(a => a.IncrementUserPermissionVersionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var routingMock = new Mock<IRoutingRepository>();
        IAdminUserService svc = new UserAdminService(repo, routingMock.Object, umMock.Object, auditMock.Object);

        await svc.UpdateUserRolesAndAreasAsync("user-2", new[] { "RoleA" }, Array.Empty<int>(), isActive: false);

        Assert.False(userRef.IsActive);
        umMock.Verify(m => m.UpdateAsync(It.Is<ApplicationUser>(u => u.Id == "user-2" && !u.IsActive)), Times.Once);
    }

    [Fact]
    public async Task GetUsersAsync_Returns_Explicitly_Assigned_Applications()
    {
        var factory = CreateFactory();
        await using (var seed = factory.CreateDbContext())
        {
            var user = new ApplicationUser { Id = "user-apps", UserName = "user-apps" };
            var area = new Area { Name = "Area multi app" };
            var clientA = new ApplicationClient { ClientId = "app-a", Description = "Aplicación A" };
            var clientB = new ApplicationClient { ClientId = "app-b", Description = "Aplicación B" };
            seed.AddRange(user, area, clientA, clientB);
            await seed.SaveChangesAsync();
            seed.UserAreas.Add(new UserArea { UserId = user.Id, AreaId = area.Id });
            seed.AreaRoutes.AddRange(
                new AreaRoute { AreaId = area.Id, ClientId = clientA.Id, IsActive = true, Priority = 1 },
                new AreaRoute { AreaId = area.Id, ClientId = clientB.Id, IsActive = true, Priority = 2 });
            seed.UserApplications.Add(new UserApplication { UserId = user.Id, ClientId = clientB.Id });
            await seed.SaveChangesAsync();
        }

        var userManager = CreateUserManagerMock();
        var service = new UserAdminService(
            new UserAdminRepository(factory),
            new Mock<IRoutingRepository>().Object,
            userManager.Object,
            new Mock<IPermissionAuditService>().Object);

        var userDto = Assert.Single(await service.GetUsersAsync());

        Assert.Equal(new[] { "app-b" }, userDto.ClientIds);
    }

    [Fact]
    public async Task UpdateUserAccessAsync_Persists_Areas_And_Explicit_Applications()
    {
        var factory = CreateFactory();
        int areaId;
        int clientBId;
        await using (var seed = factory.CreateDbContext())
        {
            var user = new ApplicationUser { Id = "user-access", UserName = "user-access" };
            var area = new Area { Name = "Area multi app" };
            var clientA = new ApplicationClient { ClientId = "app-a", Description = "Aplicación A" };
            var clientB = new ApplicationClient { ClientId = "app-b", Description = "Aplicación B" };
            seed.AddRange(user, area, clientA, clientB);
            await seed.SaveChangesAsync();
            areaId = area.Id;
            clientBId = clientB.Id;
        }

        var userManager = CreateUserManagerMock();
        var userRef = new ApplicationUser { Id = "user-access", UserName = "user-access" };
        userManager.Setup(manager => manager.FindByIdAsync(userRef.Id)).ReturnsAsync(userRef);
        userManager.Setup(manager => manager.GetRolesAsync(userRef)).ReturnsAsync(new List<string> { "Operador" });
        var routingRepository = new Mock<IRoutingRepository>();
        routingRepository
            .Setup(repository => repository.GetClientIdsForAreasAsync(
                It.Is<IEnumerable<int>>(ids => ids.Single() == areaId),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { "app-a", "app-b" });
        var auditService = new Mock<IPermissionAuditService>();
        auditService
            .Setup(service => service.IncrementUserPermissionVersionAsync(userRef.Id, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var service = new UserAdminService(
            new UserAdminRepository(factory),
            routingRepository.Object,
            userManager.Object,
            auditService.Object);

        await service.UpdateUserAccessAsync(
            userRef.Id,
            new[] { "Operador" },
            new[] { areaId },
            new[] { "app-b" });

        await using var verify = factory.CreateDbContext();
        Assert.Equal(areaId, Assert.Single(await verify.UserAreas.ToListAsync()).AreaId);
        Assert.Equal(clientBId, Assert.Single(await verify.UserApplications.ToListAsync()).ClientId);
    }

    [Fact]
    public async Task UpdateUserAccessAsync_Does_Not_Persist_Access_When_Adding_Roles_Fails()
    {
        var factory = CreateFactory();
        int currentAreaId;
        int requestedAreaId;
        await using (var seed = factory.CreateDbContext())
        {
            var user = new ApplicationUser { Id = "user-role-error", UserName = "user-role-error" };
            var currentArea = new Area { Name = "Área actual" };
            var requestedArea = new Area { Name = "Área solicitada" };
            seed.AddRange(user, currentArea, requestedArea);
            await seed.SaveChangesAsync();
            currentAreaId = currentArea.Id;
            requestedAreaId = requestedArea.Id;
            seed.UserAreas.Add(new UserArea { UserId = user.Id, AreaId = currentAreaId });
            await seed.SaveChangesAsync();
        }

        var userManager = CreateUserManagerMock();
        var userRef = new ApplicationUser { Id = "user-role-error", UserName = "user-role-error" };
        userManager.Setup(manager => manager.FindByIdAsync(userRef.Id)).ReturnsAsync(userRef);
        userManager.Setup(manager => manager.GetRolesAsync(userRef)).ReturnsAsync(new List<string> { "RoleA" });
        userManager
            .Setup(manager => manager.AddToRolesAsync(
                userRef,
                It.Is<IEnumerable<string>>(roles => roles.Single() == "RoleB")))
            .ReturnsAsync(IdentityResult.Failed(new IdentityError { Description = "No se pudo asignar RoleB." }));
        var routingRepository = new Mock<IRoutingRepository>();
        routingRepository
            .Setup(repository => repository.GetClientIdsForAreasAsync(
                It.IsAny<IEnumerable<int>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<string>());
        var auditService = new Mock<IPermissionAuditService>();
        var service = new UserAdminService(
            new UserAdminRepository(factory),
            routingRepository.Object,
            userManager.Object,
            auditService.Object);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.UpdateUserAccessAsync(
                userRef.Id,
                new[] { "RoleB" },
                new[] { requestedAreaId },
                Array.Empty<string>()));

        Assert.Equal("No se pudo asignar RoleB.", exception.Message);
        await using var verify = factory.CreateDbContext();
        Assert.Equal(currentAreaId, Assert.Single(await verify.UserAreas.ToListAsync()).AreaId);
        auditService.Verify(
            audit => audit.IncrementUserPermissionVersionAsync(
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
