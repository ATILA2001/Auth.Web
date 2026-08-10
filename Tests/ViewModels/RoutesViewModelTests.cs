using Auth.Web.Application.Admin.Dtos;
using Auth.Web.Components.Admin.Routes;
using Auth.Web.Services.Abstractions.Admin;
using Moq;
using Xunit;

namespace Auth.Web.Tests.ViewModels;

public sealed class RoutesViewModelTests
{
    [Fact]
    public async Task LoadAsync_Groups_Multiple_Applications_In_One_Area_Row()
    {
        var routingService = new Mock<IAdminRoutingService>();
        var areaService = new Mock<IAdminAreaService>();
        var clientService = new Mock<IAdminClientService>();
        areaService.Setup(service => service.GetAreasAsync(default)).ReturnsAsync(
        [
            new AreaAdminDto { Id = 1, Name = "IT" },
            new AreaAdminDto { Id = 2, Name = "Legal" }
        ]);
        clientService.Setup(service => service.GetClientsAsync(default)).ReturnsAsync(
        [
            new ApplicationClientAdminDto { Id = 10, ClientId = "SAI", Description = "SAI" },
            new ApplicationClientAdminDto { Id = 20, ClientId = "PLAFI", Description = "PLAFI" }
        ]);
        routingService.Setup(service => service.GetRoutesAsync(default)).ReturnsAsync(
        [
            new AreaRouteAdminDto { Id = 100, AreaId = 1, ClientId = 10, Priority = 1, IsActive = true },
            new AreaRouteAdminDto { Id = 200, AreaId = 1, ClientId = 20, Priority = 2, IsActive = false }
        ]);
        var viewModel = new RoutesViewModel(routingService.Object, areaService.Object, clientService.Object);

        await viewModel.LoadAsync();

        Assert.Equal(2, viewModel.RouteGroups.Count);
        var it = viewModel.RouteGroups.Single(group => group.AreaId == 1);
        Assert.Equal([10, 20], it.Applications.Select(application => application.ClientId));
        Assert.True(it.Applications.Single(application => application.ClientId == 10).IsActive);
        Assert.False(it.Applications.Single(application => application.ClientId == 20).IsActive);
        Assert.Empty(viewModel.RouteGroups.Single(group => group.AreaId == 2).Applications);
    }

    [Fact]
    public async Task SaveAsync_Synchronizes_All_Selected_Applications()
    {
        var routingService = new Mock<IAdminRoutingService>();
        var areaService = new Mock<IAdminAreaService>();
        var clientService = new Mock<IAdminClientService>();
        var viewModel = new RoutesViewModel(routingService.Object, areaService.Object, clientService.Object);
        var group = new AreaRouteGroupAdminDto { AreaId = 1, AreaName = "IT" };
        AreaRouteApplicationAdminDto[] applications =
        [
            new() { ClientId = 10, Priority = 1, IsActive = true },
            new() { ClientId = 20, Priority = 2, IsActive = true }
        ];

        var result = await viewModel.SaveAsync(group, applications);

        Assert.Equal(RoutesVmOutcome.Success, result.Outcome);
        Assert.True(result.RequiresReload);
        routingService.Verify(service => service.SyncAreaRoutesAsync(
            1,
            It.Is<IReadOnlyCollection<AreaRouteApplicationAdminDto>>(items => items.Count == 2),
            default), Times.Once);
    }
}
