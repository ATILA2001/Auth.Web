using Auth.Web.Application.Admin.Dtos;
using Auth.Web.Components.Admin.Users;
using Auth.Web.Services.Abstractions.Admin;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Moq;
using Radzen;
using Xunit;

namespace Auth.Web.Tests.Admin;

public class UserOverridesPanelTests
{
    [Theory]
    [InlineData("Ana Pérez", "Ana Pérez")]
    [InlineData(null, "aperez")]
    [InlineData("  ", "aperez")]
    public async Task OpenAsync_PublishesTitleAndEscapeBehaviorWhenOpened(string? fullName, string displayName)
    {
        using var dialogService = new DialogService(new TestNavigationManager(), Mock.Of<IJSRuntime>());
        var user = new UserAdminDto { Id = "user-id", UserName = "aperez", FullName = fullName };
        string? openedTitle = null;
        bool? closeOnEscape = null;
        dialogService.OnOpen += (title, _, _, options) =>
        {
            openedTitle = title;
            closeOnEscape = options.CloseDialogOnEsc;
        };

        var dialogTask = UserOverridesPanel.OpenAsync(
            user,
            dialogService,
            Mock.Of<IAdminUserPageOverrideService>(),
            Mock.Of<IAdminPageService>(),
            Mock.Of<IAdminActionPermissionService>(),
            new NotificationService());

        Assert.Equal($"Permisos avanzados — {displayName}", openedTitle);
        Assert.True(closeOnEscape);

        dialogService.Close();
        await dialogTask;
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager()
        {
            Initialize("http://localhost/", "http://localhost/");
        }
    }
}
