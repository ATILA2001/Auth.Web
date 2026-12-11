using System.Security.Claims;
using Auth.Web.Application.Admin.Dtos;
using Auth.Web.Services.Abstractions.Admin;
using Auth.Web.Services.Abstractions.Auth.Models;
using Auth.Web.Services.Abstractions.Routing;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace Auth.Web.Components.Account.Pages;

public partial class SelectApp : ComponentBase
{
    private List<AppPickerOption> _apps = [];

    [Inject] private IRoutingService RoutingService { get; set; } = default!;
    [Inject] private IAdminClientService AdminClientService { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthStateProvider { get; set; } = default!;
    [Inject] private NavigationManager NavigationManager { get; set; } = default!;
    [Inject] private IAntiforgery Antiforgery { get; set; } = default!;
    [Inject] private IHttpContextAccessor HttpContextAccessor { get; set; } = default!;

    public string? ErrorMessage { get; private set; }
    public bool IsAdmin { get; private set; }
    public string? AntiforgeryFieldName { get; private set; }
    public string? AntiforgeryToken { get; private set; }

    protected override async Task OnInitializedAsync()
    {
        var uri = new Uri(NavigationManager.Uri);
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        if (query["error"] == "access_denied")
        {
            ErrorMessage = "No tiene acceso a la aplicación seleccionada.";
        }

        // Generate antiforgery tokens for the logout POST form.
        // HttpContext is available here because App.razor.cs forces SSR (null render mode)
        // for all /Account/* routes, so this component always runs server-side.
        var httpContext = HttpContextAccessor.HttpContext;
        if (httpContext != null)
        {
            var tokens = Antiforgery.GetAndStoreTokens(httpContext);
            AntiforgeryFieldName = tokens.FormFieldName;
            AntiforgeryToken = tokens.RequestToken;
        }

        var authState = await AuthStateProvider.GetAuthenticationStateAsync();
        var user = authState.User;
        var userId = user.FindFirstValue(ClaimTypes.NameIdentifier);

        IsAdmin = user.IsInRole("Admin") || user.IsInRole("Administrador");

        if (!string.IsNullOrWhiteSpace(userId))
        {
            var routes = await RoutingService.ResolveAllForUserAsync(userId);
            var clients = (await AdminClientService.GetClientsAsync())
                .ToLookup(client => client.ClientId, StringComparer.OrdinalIgnoreCase);
            _apps = routes
                .Select(route => (Route: route, Client: clients[route.ClientId].FirstOrDefault()))
                .Where(option => option.Client is { IsActive: true })
                .Select(option => CreateAppPickerOption(option.Route, option.Client!))
                .ToList();
        }
    }

    private static AppPickerOption CreateAppPickerOption(
        (string ClientId, string ReturnUrl) route,
        ApplicationClientAdminDto client)
    {
        return new AppPickerOption(
            route.ClientId,
            route.ReturnUrl,
            client.Description,
            GetAppIcon(client.Icon));
    }

    private static string GetAppIcon(string? icon)
        => string.IsNullOrWhiteSpace(icon) ? "apps" : icon;

    private static string GetSwitchAppPath(string clientId)
        => $"/connect/switch-app?clientId={Uri.EscapeDataString(clientId)}";
}
