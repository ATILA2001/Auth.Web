using System.Threading;
using System.Security.Claims;
using Auth.Web.Application.Permissions;
using Auth.Web.Application.Permissions.Dtos;
using Auth.Web.Configuration;
using Auth.Web.Contracts.Auth;
using Auth.Web.Controllers;
using Auth.Web.Data;
using Auth.Web.Data.Entities;
using Auth.Web.Repositories.Abstractions.Clients;
using Auth.Web.Repositories.Implementations.Admin;
using Auth.Web.Repositories.Implementations.Clients;
using Auth.Web.Repositories.Implementations.Routing;
using Auth.Web.Services.Abstractions.Auth;
using Auth.Web.Services.Abstractions.Auth.Models;
using Auth.Web.Services.Abstractions.Clients;
using Auth.Web.Services.Abstractions.Permissions;
using Auth.Web.Services.Abstractions.Routing;
using Auth.Web.Services.Abstractions.Users;
using Auth.Web.Services.Implementations.Auth;
using Auth.Web.Services.Implementations.Clients;
using Auth.Web.Services.Implementations.Routing;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Moq;
using Xunit;

namespace Auth.Web.Tests;

public class AuthFlowServiceTests
{
    private const string UrlA = "https://a.example.test/";
    private const string UrlB = "https://b.example.test/";
    private const string LocalA = "https://localhost:7444/a/";
    private const string LocalB = "https://localhost:7444/b/";

    [Fact]
    public async Task Toggle_Changes_Access_But_Not_First_Or_List_Routing_Across_Two_Areas()
    {
        var options = new DbContextOptionsBuilder<AuthDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new AuthDbContext(options);
        var (user, _, _) = MakeUser("route-user", "route@corp", "route@corp");
        var (otherUser, _, _) = MakeUser("other-route-user", "other@corp", "other@corp");
        var a = new ApplicationClient { ClientId = "A", AllowedReturnUrlsJson = $"[\"{UrlA}\"]" };
        var b = new ApplicationClient { ClientId = "B", AllowedReturnUrlsJson = $"[\"{UrlB}\"]" };
        var area1 = new Area { Name = "First" };
        var area2 = new Area { Name = "Second" };
        db.AddRange(a, b, area1, area2, user, otherUser);
        db.AddRange(new UserArea { UserId = user.Id, AreaId = area1.Id },
            new UserArea { UserId = user.Id, AreaId = area2.Id },
            new UserArea { UserId = otherUser.Id, AreaId = area2.Id },
            new AreaRoute { AreaId = area1.Id, ClientId = a.Id, IsActive = true, Priority = 1 },
            new AreaRoute { AreaId = area2.Id, ClientId = a.Id, IsActive = false, Priority = 0 },
            new AreaRoute { AreaId = area2.Id, ClientId = b.Id, IsActive = true, Priority = 2 },
            new UserApplication { UserId = user.Id, ClientId = a.Id },
            new UserApplication { UserId = user.Id, ClientId = b.Id },
            new UserApplication { UserId = otherUser.Id, ClientId = a.Id });
        await db.SaveChangesAsync();

        using var manager = new Mock<UserManager<ApplicationUser>>(Mock.Of<IUserStore<ApplicationUser>>(), null!, null!,
            null!, null!, null!, null!, null!, null!).Object;
        var client = new ClientService(new ClientRepository(db));
        var routing = new RoutingService(new RoutingRepository(db), manager, NullLogger<RoutingService>.Instance, client);
        var users = new Mock<IUserManagementService>();
        users.Setup(x => x.GetRolesAsync(user)).ReturnsAsync(new List<string> { "Usuario" });
        users.Setup(x => x.GetRolesAsync(otherUser)).ReturnsAsync(new List<string> { "Usuario" });
        var permissions = new Mock<IPermissionService>();
        permissions.Setup(x => x.GetAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<int>>()))
            .ReturnsAsync(new UserPermissionsDto());
        var flow = CreateService(userManagement: users, perms: permissions, signedInUser: user, clientService: client, routingService: routing);
        var otherFlow = CreateService(userManagement: users, perms: permissions, signedInUser: otherUser, clientService: client, routingService: routing);
        var admin = new ClientAdminRepository(new PooledDbContextFactory<AuthDbContext>(options));

        foreach (var active in new[] { true, false, true })
        {
            await admin.SetActiveAsync(a.Id, active);

            Assert.True(a.IsActive); // This request's tracked entity still has the original value.
            Assert.Equal(("A", UrlA), await routing.ResolveForUserAsync(user.Id));
            Assert.Equal([("A", UrlA), ("B", UrlB)], await routing.ResolveAllForUserAsync(user.Id));
            Assert.Null(await routing.ResolveForUserAsync(otherUser.Id));
            Assert.Empty(await routing.ResolveAllForUserAsync(otherUser.Id));
            Assert.Equal(active ? UrlA : null, await flow.SelectAppAsync("A"));
            Assert.Equal(UrlB, await flow.SelectAppAsync("B"));
            Assert.Null(await otherFlow.SelectAppAsync("A"));
            Assert.Null(await otherFlow.SelectAppAsync("B"));
        }
    }

    [Theory]
    [InlineData("Usuario", "A", UrlA)]
    [InlineData("Usuario", "A", null)]
    [InlineData("Usuario", null, UrlA)]
    [InlineData("Usuario", null, LocalA)]
    [InlineData("Admin", "A", UrlA)]
    [InlineData("Administrador", "A", null)]
    [InlineData("Admin", null, LocalA)]
    public async Task Login_Rejects_Suspended_Target_Without_Falling_Back(string role, string? clientId, string? url)
    {
        var scenario = new SuspensionScenario(role, local: true, [("B", UrlB), ("A", UrlA)]);
        scenario.A.IsActive = false;

        var result = await scenario.Login(clientId, url);

        Assert.StartsWith("/Account/Login?errorCode=access_denied", result.RedirectUrl);
        Assert.False(result.ShowAppPicker);
        Assert.Empty(scenario.Cookies);
        scenario.Ad.Verify(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task Shared_Url_Does_Not_Become_Unambiguous_When_One_App_Is_Suspended()
    {
        var scenario = new SuspensionScenario("Usuario", local: false, [("B", UrlB)]);
        scenario.A.IsActive = false;
        scenario.A.AllowedReturnUrlsJson = $"[\"{UrlA}\",\"{UrlB}\"]";

        var inferred = await scenario.Login(null, UrlB);
        Assert.StartsWith("/Account/Login?errorCode=access_denied", inferred.RedirectUrl);
        Assert.Empty(scenario.Cookies);
        Assert.Equal(UrlB, (await scenario.Login("B", UrlB)).RedirectUrl);
        Assert.Equal(["B"], scenario.PublishedApps());
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(false, UrlA)]
    [InlineData(true, null)]
    [InlineData(true, UrlA)]
    public async Task Login_Posts_Refuse_Explicit_Client_Without_A_Route_Regardless_Of_Catalog_State(bool portal, string? returnUrl)
    {
        var scenario = new SuspensionScenario("Usuario", local: false, [("B", UrlB)]);
        var active = await scenario.PostLogin(portal, "A", returnUrl);
        scenario.A.IsActive = false;
        var suspended = await scenario.PostLogin(portal, "A", returnUrl);
        scenario.HasA = false;
        var absent = await scenario.PostLogin(portal, "A", returnUrl);

        Assert.Equal(active, suspended);
        Assert.Equal(active, absent);
        AssertLocalLoginError(active, "no_route");
        Assert.Empty(scenario.Cookies);
        scenario.Ad.Verify(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Login_Posts_Refuse_Shared_Url_With_An_Unassigned_Match_Regardless_Of_Suspension(bool portal)
    {
        var scenario = new SuspensionScenario("Usuario", local: false, [("B", UrlB)]);
        scenario.A.AllowedReturnUrlsJson = $"[\"{UrlA}\",\"{UrlB}\"]";
        var active = await scenario.PostLogin(portal, null, UrlB);
        scenario.A.IsActive = false;
        var suspended = await scenario.PostLogin(portal, null, UrlB);

        Assert.Equal(active, suspended);
        AssertLocalLoginError(active, "access_denied");
        Assert.Empty(scenario.Cookies);
        scenario.Ad.Verify(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);

        Assert.Equal(UrlB, await scenario.PostLogin(portal, "B", UrlB));
        scenario.HasA = false;
        Assert.Equal(UrlB, await scenario.PostLogin(portal, null, UrlB));
        Assert.Equal(2, scenario.Cookies.Count);
        Assert.Equal(["B"], scenario.PublishedApps());
        scenario.Ad.Verify(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Login_Posts_Refuse_Unique_Inferred_Client_Without_A_Route_Regardless_Of_Suspension(bool portal)
    {
        var scenario = new SuspensionScenario("Usuario", local: false, [("B", UrlB)]);
        var active = await scenario.PostLoginResponse(portal, null, UrlA);
        scenario.A.IsActive = false;
        var suspended = await scenario.PostLoginResponse(portal, null, UrlA);

        Assert.Equal(active, suspended);
        Assert.Equal(StatusCodes.Status302Found, active.StatusCode);
        AssertLocalLoginError(active.Location, "no_route");
        Assert.Empty(scenario.Cookies);
        scenario.Ad.Verify(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Login_Keeps_Authorized_Shared_Url_Picker_And_Denies_Suspension_After_Credentials()
    {
        var scenario = new SuspensionScenario("Usuario", local: false, [("B", UrlB), ("A", UrlA)]);
        scenario.A.AllowedReturnUrlsJson = $"[\"{UrlA}\",\"{UrlB}\"]";
        scenario.A.IsActive = false;

        var suspended = await scenario.Login(null, UrlB);

        AssertLocalLoginError(suspended.RedirectUrl, "access_denied");
        Assert.False(suspended.ShowAppPicker);
        Assert.Empty(scenario.Cookies);
        scenario.Ad.Verify(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Once);

        scenario.A.IsActive = true;
        var active = await scenario.Login(null, UrlB);

        Assert.True(active.ShowAppPicker);
        Assert.Equal(["B", "A"], active.AvailableApps!.Select(app => app.ClientId));
        Assert.Single(scenario.Cookies);
        scenario.Ad.Verify(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Exactly(2));
    }

    public static TheoryData<bool, string, bool, string?, string?, bool, string, string> EligibleLoginTargets
    {
        get
        {
            const string picker = "/Account/SelectApp";
            var targets = new TheoryData<bool, string, bool, string?, string?, bool, string, string>();
            foreach (var portal in new[] { false, true })
            {
                targets.Add(portal, "Usuario", true, "A", UrlA, false, UrlA, "access_denied");
                targets.Add(portal, "Usuario", false, "A", null, false, UrlA, "access_denied");
                targets.Add(portal, "Usuario", true, "A", null, false, picker, "access_denied");
                targets.Add(portal, "Usuario", true, null, UrlA, false, UrlA, "access_denied");
                targets.Add(portal, "Usuario", false, null, null, false, UrlA, "application_unavailable");
                targets.Add(portal, "Usuario", true, null, null, false, picker, picker);
                targets.Add(portal, "Usuario", true, null, "https://unknown.example.test/", false, picker, picker);
                targets.Add(portal, "Usuario", true, null, UrlB, true, picker, "access_denied");
                targets.Add(portal, "Usuario", true, null, UrlB, false, UrlB, UrlB);
                targets.Add(portal, "Usuario", true, "B", UrlB, true, UrlB, UrlB);
                foreach (var role in new[] { "Admin", "Administrador" })
                {
                    targets.Add(portal, role, true, "A", UrlA, false, picker, "access_denied");
                    targets.Add(portal, role, true, null, null, false, picker, picker);
                }
            }

            return targets;
        }
    }

    [Theory]
    [MemberData(nameof(EligibleLoginTargets))]
    public Task Login_Posts_Apply_Suspension_Only_After_Ad_Credentials(
        bool portal, string role, bool withB, string? clientId, string? returnUrl, bool sharedUrl,
        string activeLocation, string suspendedOutcome)
        => AssertEligibleLoginPair(portal, role, withB, clientId, returnUrl, sharedUrl, activeLocation, suspendedOutcome, dbTestUser: false);

#if DEBUG
    [Theory]
    [MemberData(nameof(EligibleLoginTargets))]
    public Task Login_Posts_Apply_Suspension_Only_After_Identity_PasswordHash(
        bool portal, string role, bool withB, string? clientId, string? returnUrl, bool sharedUrl,
        string activeLocation, string suspendedOutcome)
        => AssertEligibleLoginPair(portal, role, withB, clientId, returnUrl, sharedUrl, activeLocation, suspendedOutcome, dbTestUser: true);
#endif

    private static async Task AssertEligibleLoginPair(
        bool portal, string role, bool withB, string? clientId, string? returnUrl, bool sharedUrl,
        string activeLocation, string suspendedOutcome, bool dbTestUser)
    {
        var scenario = new SuspensionScenario(role, local: false, withB ? [("B", UrlB), ("A", UrlA)] : [("A", UrlA)], dbTestUser);
        if (sharedUrl)
        {
            scenario.A.AllowedReturnUrlsJson = $"[\"{UrlA}\",\"{UrlB}\"]";
        }

        var invalidPassword = dbTestUser ? "configured-password" : "wrong-password";
        var activeInvalid = await scenario.PostLoginResponse(portal, clientId, returnUrl, invalidPassword);
        scenario.A.IsActive = false;
        var suspendedInvalid = await scenario.PostLoginResponse(portal, clientId, returnUrl, invalidPassword);

        Assert.Equal(activeInvalid, suspendedInvalid);
        Assert.Equal((StatusCodes.Status302Found, ExpectedLoginError("invalid_credentials",
            dbTestUser ? "Usuario o contraseña inválidos." : null, clientId, returnUrl)), suspendedInvalid);
        Assert.Empty(scenario.Cookies);

        scenario.A.IsActive = true;
        Assert.Equal((StatusCodes.Status302Found, activeLocation), await scenario.PostLoginResponse(portal, clientId, returnUrl));
        Assert.Single(scenario.Cookies);
        AssertSuccessfulLogin(scenario, role, withB, activeLocation, active: true);

        scenario.A.IsActive = false;
        var suspended = await scenario.PostLoginResponse(portal, clientId, returnUrl);
        var expectedLocation = suspendedOutcome switch
        {
            "application_unavailable" => ExpectedLoginError(suspendedOutcome, "Aplicación no disponible", null, null),
            "access_denied" => ExpectedLoginError(suspendedOutcome, "No tiene permisos para acceder a esta aplicación.", clientId, returnUrl),
            _ => suspendedOutcome
        };
        Assert.Equal((StatusCodes.Status302Found, expectedLocation), suspended);
        if (suspendedOutcome == expectedLocation)
        {
            Assert.Equal(2, scenario.Cookies.Count);
            AssertSuccessfulLogin(scenario, role, withB, expectedLocation, active: false);
        }
        else
        {
            Assert.Single(scenario.Cookies);
        }

        scenario.Ad.Verify(x => x.AuthenticateAsync("user@corp", invalidPassword), Times.Exactly(dbTestUser ? 0 : 2));
        scenario.Ad.Verify(x => x.AuthenticateAsync("user@corp", "pwd"), Times.Exactly(dbTestUser ? 0 : 2));
        scenario.Ad.VerifyNoOtherCalls();
    }

    private static void AssertSuccessfulLogin(SuspensionScenario scenario, string role, bool withB, string location, bool active)
    {
        var principal = scenario.Cookies[^1];
        var apps = principal.FindAll("app").Select(claim => claim.Value);
        Assert.Equal(location == UrlA ? ["A"] : location == UrlB ? ["B"] : Array.Empty<string>(), apps);
        if (role == "Usuario" && location == "/Account/SelectApp")
        {
            Assert.Empty(scenario.PublishedApps()); // The existing partial cookie contains no available_app claims.
        }
        else
        {
            Assert.True(principal.IsInRole(role));
            Assert.Equal(new[] { withB ? "B" : null, active ? "A" : null }.OfType<string>(), scenario.PublishedApps());
        }
    }

    private static string ExpectedLoginError(string code, string? message, string? clientId, string? returnUrl)
        => QueryHelpers.AddQueryString("/Account/Login", new Dictionary<string, string?>
        {
            ["errorCode"] = code, ["error"] = message, ["returnUrl"] = returnUrl, ["clientId"] = clientId
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Login_Posts_Keep_Independent_Prevalidation_Without_Calling_Ad(bool portal, bool missingRoutes)
    {
        const string invalidUrl = "not a URL";
        var scenario = new SuspensionScenario("Usuario", local: false, missingRoutes ? [] : [("A", UrlA)]);
        var active = await scenario.PostLoginResponse(portal, "A", invalidUrl);
        scenario.A.IsActive = false;
        var suspended = await scenario.PostLoginResponse(portal, "A", invalidUrl);

        Assert.Equal(active, suspended);
        Assert.Equal(StatusCodes.Status302Found, active.StatusCode);
        AssertLocalLoginError(active.Location, missingRoutes ? "no_route" : "invalid_return_url");
        Assert.Empty(scenario.Cookies);
        scenario.Ad.VerifyNoOtherCalls();
    }

    private static void AssertLocalLoginError(string redirectUrl, string code)
    {
        Assert.StartsWith("/Account/Login?", redirectUrl);
        Assert.Equal(code, QueryHelpers.ParseQuery(new Uri("https://auth.example.test" + redirectUrl).Query)["errorCode"].ToString());
    }

    [Theory]
    [InlineData("not a URL")]
    [InlineData("https://unknown.example.test/")]
    [InlineData(UrlA)]
    public async Task Login_Rejects_Invalid_Unknown_Or_Incongruent_Explicit_ReturnUrl(string returnUrl)
    {
        var scenario = new SuspensionScenario("Usuario", local: false, [("B", UrlB)]);
        var result = await scenario.Login("B", returnUrl);

        Assert.StartsWith("/Account/Login?errorCode=invalid_return_url", result.RedirectUrl);
        Assert.Empty(scenario.Cookies);
        scenario.Ad.Verify(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Login_Local_Allowance_Does_Not_Identify_An_App_And_Valid_B_Rewrite_Still_Works()
    {
        var scenario = new SuspensionScenario("Usuario", local: true, [("B", UrlB), ("A", UrlA)]);
        scenario.A.IsActive = false;

        Assert.True((await scenario.Login(null, "https://localhost:7999/unmapped")).ShowAppPicker);
        Assert.Equal(LocalB + "page", (await scenario.Login("B", UrlB + "page")).RedirectUrl);
        Assert.Equal(["B"], scenario.PublishedApps());
        Assert.DoesNotContain(scenario.Cookies, principal => principal.HasClaim("app", "A"));
    }

    [Theory]
    [InlineData(UrlB + "page")] // The formerly B-specific rewrite is reassigned while the request is in flight.
    [InlineData(LocalA + "page")] // Broad local allowance does not override known ownership.
    public async Task Login_B_Cannot_Redirect_To_A_Suspended_Local_Destination(string returnUrl)
    {
        var scenario = new SuspensionScenario("Usuario", local: true, [("B", UrlB)]);
        scenario.A.IsActive = false;
        if (returnUrl.StartsWith(UrlB, StringComparison.Ordinal))
        {
            scenario.BeforePrincipal = () => scenario.DevelopmentRedirects["DevelopmentRedirects:B"] = "https://localhost:7998/";
            scenario.A.AllowedReturnUrlsJson = $"[\"{UrlA}\",\"{LocalB}page\"]";
        }
        var result = await scenario.Login("B", returnUrl);

        Assert.StartsWith("/Account/Login?errorCode=access_denied", result.RedirectUrl);
        Assert.Empty(scenario.Cookies);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Login_Multiple_Routes_Remain_A_Picker_With_Only_Active_Options(int visible)
    {
        var scenario = new SuspensionScenario("Usuario", local: false, [("B", UrlB), ("A", UrlA)]);
        scenario.A.IsActive = visible == 2;
        scenario.B.IsActive = visible > 0;
        var result = await scenario.Login();

        Assert.True(result.ShowAppPicker);
        Assert.Equal(visible, result.AvailableApps!.Count);
        Assert.Equal(new[] { "B", "A" }.Take(visible), result.AvailableApps.Select(x => x.ClientId));
        Assert.Empty(scenario.PublishedApps());
    }

    [Theory]
    [InlineData("Admin")]
    [InlineData("Administrador")]
    public async Task Admin_Generic_Login_Keeps_Picker_And_Filters_Claims(string role)
    {
        var scenario = new SuspensionScenario(role, local: false, [("B", UrlB), ("A", UrlA)]);
        scenario.A.IsActive = false;
        Assert.True((await scenario.Login()).ShowAppPicker);
        Assert.Equal(["B"], scenario.PublishedApps());

        scenario.B.IsActive = false;
        Assert.True((await scenario.Login()).ShowAppPicker);
        Assert.Empty(scenario.PublishedApps());
        Assert.True(scenario.Cookies[^1].IsInRole(role));
    }

    [Theory]
    [InlineData(false, "suspension", "application_unavailable", "Aplicación no disponible")]
    [InlineData(true, "suspension", "application_unavailable", "Aplicación no disponible")]
    [InlineData(false, "catalog_failure", "access_denied", "No tiene permisos para acceder a esta aplicación.")]
    [InlineData(true, "catalog_failure", "access_denied", "No tiene permisos para acceder a esta aplicación.")]
    [InlineData(false, "revoked_url", "access_denied", "No tiene permisos para acceder a esta aplicación.")]
    [InlineData(true, "revoked_url", "access_denied", "No tiene permisos para acceder a esta aplicación.")]
    [InlineData(false, "suspension_and_revoked_url", "access_denied", "No tiene permisos para acceder a esta aplicación.")]
    [InlineData(true, "suspension_and_revoked_url", "access_denied", "No tiene permisos para acceder a esta aplicación.")]
    [InlineData(false, "suspension_and_reassigned_redirect", "access_denied", "No tiene permisos para acceder a esta aplicación.")]
    [InlineData(true, "suspension_and_reassigned_redirect", "access_denied", "No tiene permisos para acceder a esta aplicación.")]
    public async Task Login_Posts_Distinguish_Automatic_Suspension_From_Other_Final_Denials(
        bool portal, string change, string expectedCode, string expectedMessage)
    {
        var scenario = new SuspensionScenario("Usuario", local: change == "suspension_and_reassigned_redirect", [("A", UrlA)]);
        scenario.BeforePrincipal = change switch
        {
            "suspension" => () => scenario.A.IsActive = false,
            "catalog_failure" => () => scenario.ReadError = true,
            "revoked_url" => () => scenario.A.AllowedReturnUrlsJson = "[]",
            "suspension_and_revoked_url" => () =>
            {
                scenario.A.IsActive = false;
                scenario.A.AllowedReturnUrlsJson = "[]";
            },
            "suspension_and_reassigned_redirect" => () =>
            {
                scenario.A.IsActive = false;
                scenario.DevelopmentRedirects["DevelopmentRedirects:A"] = "https://localhost:7998/";
                scenario.B.AllowedReturnUrlsJson = $"[\"{UrlB}\",\"{LocalA}\"]";
            },
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        };

        var result = await scenario.PostLoginResponse(portal, clientId: null, returnUrl: null);

        Assert.Equal((StatusCodes.Status302Found, ExpectedLoginError(expectedCode, expectedMessage, null, null)), result);
        Assert.Empty(scenario.Cookies);
        scenario.Ad.Verify(x => x.AuthenticateAsync("user@corp", "pwd"), Times.Once);
        scenario.Ad.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("Usuario", false)]
    [InlineData("Admin", true)]
    [InlineData("Administrador", false)]
    public async Task SelectApp_Rejects_Stale_Cookie_And_Suspension_Or_Read_Error_In_Flight(string role, bool failRead)
    {
        var scenario = new SuspensionScenario(role, local: false, [("A", UrlA), ("B", UrlB)]);
        scenario.A.IsActive = false;
        Assert.Null(await scenario.Service.SelectAppAsync("A"));
        Assert.Empty(scenario.Cookies);

        scenario.A.IsActive = true;
        scenario.BeforePrincipal = () =>
        {
            if (failRead)
            {
                scenario.ReadError = true;
            }
            else
            {
                scenario.A.IsActive = false;
            }
        };
        Assert.Null(await scenario.Service.SelectAppAsync("A"));
        Assert.Empty(scenario.Cookies);

        scenario.BeforePrincipal = null;
        scenario.ReadError = false;
        scenario.A.IsActive = false;
        Assert.Equal(UrlB, await scenario.Service.SelectAppAsync("B"));
        Assert.Equal(["B"], scenario.PublishedApps());
    }

    private sealed class SuspensionScenario
    {
        private readonly ApplicationUser _user;
        private readonly DefaultHttpContext _context = new();
        public ApplicationClient A { get; } = new() { Id = 1, ClientId = "A", AllowedReturnUrlsJson = $"[\"{UrlA}\"]" };
        public ApplicationClient B { get; } = new() { Id = 2, ClientId = "B", AllowedReturnUrlsJson = $"[\"{UrlB}\"]" };
        public Mock<IActiveDirectoryAuthService> Ad { get; } = new();
        public List<ClaimsPrincipal> Cookies { get; } = [];
        public Action? BeforePrincipal { get; set; }
        public bool HasA { get; set; } = true;
        public bool ReadError { get; set; }
        public AuthFlowService Service { get; }
        public IConfiguration DevelopmentRedirects { get; }

        public SuspensionScenario(string role, bool local, IReadOnlyList<(string ClientId, string ReturnUrl)> routes, bool dbTestUser = false)
        {
            _user = new ApplicationUser { Id = "suspension-user", UserName = dbTestUser ? "user.test@corp" : "user@corp", IsActive = true };
            var testUsers = new TestUsersOptions();
            if (dbTestUser)
            {
                _user.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(_user, "pwd");
                testUsers.Users = [new TestUserOptions { Email = _user.UserName, Password = "configured-password" }];
            }

            _context.Request.Host = new HostString(local ? "localhost" : "auth.example.test");
            var accessor = new HttpContextAccessor { HttpContext = _context };
            var users = new Mock<IUserManagementService>();
            users.Setup(x => x.FindByNameAsync(_user.UserName!)).ReturnsAsync(_user);
            users.Setup(x => x.GetRolesAsync(_user)).ReturnsAsync(new List<string> { role });
            Ad.Setup(x => x.AuthenticateAsync(_user.UserName!, "pwd"))
                .ReturnsAsync(AdAuthenticationResult.Success(new AdUserInfo { UserName = _user.UserName! }));
            Ad.Setup(x => x.AuthenticateAsync(_user.UserName!, "wrong-password"))
                .ReturnsAsync(AdAuthenticationResult.InvalidCredentials());
            var routing = new Mock<IRoutingService>();
            routing.Setup(x => x.ResolveAllForUserAsync(_user.Id, It.IsAny<CancellationToken>())).ReturnsAsync(routes);

            var repository = new Mock<IClientRepository>();
            repository.Setup(x => x.GetAllAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => ReadError ? throw new InvalidOperationException("Read failed") : HasA ? [Copy(A), Copy(B)] : [Copy(B)]);
            repository.Setup(x => x.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string id, CancellationToken _) => id == "A" && HasA ? Copy(A) : id == "B" ? Copy(B) : null);
            DevelopmentRedirects = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DevelopmentRedirects:A"] = LocalA,
                ["DevelopmentRedirects:B"] = LocalB
            }).Build();
            var clients = new ClientService(repository.Object, configuration: DevelopmentRedirects, httpContextAccessor: accessor);
            var permissions = new Mock<IPermissionService>();
            permissions.Setup(x => x.GetAsync(_user.UserName!, It.IsAny<int?>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<int>>()))
                .ReturnsAsync(new UserPermissionsDto());
            var authentication = new Mock<IAuthenticationService>(MockBehavior.Strict);
            authentication.Setup(x => x.SignInAsync(_context, IdentityConstants.ApplicationScheme, It.IsAny<ClaimsPrincipal>(), It.IsAny<AuthenticationProperties>()))
                .Callback<HttpContext, string, ClaimsPrincipal, AuthenticationProperties>((_, _, principal, _) => Cookies.Add(principal))
                .Returns(Task.CompletedTask);
            var factory = new Mock<IUserClaimsPrincipalFactory<ApplicationUser>>();
            Service = CreateService(ad: Ad, userManagement: users, routing: routing, perms: permissions,
                authService: authentication, claimsFactory: factory, httpContextAccessor: accessor, signedInUser: _user,
                clientService: clients, testUsers: testUsers);
            factory.Setup(x => x.CreateAsync(_user)).ReturnsAsync(() =>
            {
                BeforePrincipal?.Invoke();
                return new ClaimsPrincipal(new ClaimsIdentity([new Claim("available_app", "A")], IdentityConstants.ApplicationScheme));
            });
        }

        public Task<LoginResult> Login(string? clientId = null, string? returnUrl = null)
            => Service.LoginAsync(CreateRequest(clientId, returnUrl));

        public async Task<string> PostLogin(bool portal, string? clientId, string? returnUrl)
            => (await PostLoginResponse(portal, clientId, returnUrl)).Location;

        public async Task<(int StatusCode, string Location)> PostLoginResponse(bool portal, string? clientId, string? returnUrl, string password = "pwd")
        {
            using var services = new ServiceCollection().AddLogging().AddMvcCore().Services.BuildServiceProvider();
            _context.RequestServices = services;
            _context.Response.StatusCode = StatusCodes.Status200OK;
            _context.Response.Headers.Clear();
            var antiforgery = new Mock<IAntiforgery>();
            antiforgery.Setup(x => x.ValidateRequestAsync(_context)).Returns(Task.CompletedTask);
            var controller = new ConnectController(Service, antiforgery.Object, NullLogger<ConnectController>.Instance)
            {
                ControllerContext = new ControllerContext(new ActionContext(_context, new RouteData(), new ControllerActionDescriptor()))
            };
            var request = CreateRequest(clientId, returnUrl, password);
            var result = portal ? await controller.PortalLogin(request) : await controller.Login(request);
            antiforgery.Verify(x => x.ValidateRequestAsync(_context), Times.Once);
            await Assert.IsType<RedirectResult>(result).ExecuteResultAsync(controller.ControllerContext);
            return (_context.Response.StatusCode, _context.Response.Headers.Location.ToString());
        }

        private LoginRequestDto CreateRequest(string? clientId, string? returnUrl, string password = "pwd")
            => new() { UserNameOrEmail = _user.UserName!, Password = password, ClientId = clientId, ReturnUrl = returnUrl };

        public IEnumerable<string> PublishedApps() => Cookies[^1].FindAll("available_app").Select(claim => claim.Value);

        private static ApplicationClient Copy(ApplicationClient app) => new()
        {
            Id = app.Id, ClientId = app.ClientId, IsActive = app.IsActive, AllowedReturnUrlsJson = app.AllowedReturnUrlsJson
        };
    }

    private static AuthFlowService CreateService(
        Mock<IActiveDirectoryAuthService>? ad = null,
        Mock<IClientService>? client = null,
        Mock<IRoutingService>? routing = null,
        Mock<IPermissionService>? perms = null,
        Mock<IUserManagementService>? userManagement = null,
        Mock<IUserProvisioningService>? provisioning = null,
        UserPermissionsAssembler? assembler = null,
        Mock<IAdminSignInService>? adminSignIn = null,
        Mock<IAuthenticationService>? authService = null,
        Mock<IUserClaimsPrincipalFactory<ApplicationUser>>? claimsFactory = null,
        IHttpContextAccessor? httpContextAccessor = null,
        Auth.Web.Configuration.TestUsersOptions? testUsers = null,
        ApplicationUser? signedInUser = null,
        IClientService? clientService = null,
        IRoutingService? routingService = null)
    {
        ad ??= new Mock<IActiveDirectoryAuthService>();
        if (client is null)
        {
            client = new Mock<IClientService>();
            client.Setup(x => x.GetAllAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<ApplicationClient>());
        }
        routing ??= new Mock<IRoutingService>();
        perms ??= new Mock<IPermissionService>();

        userManagement ??= new Mock<IUserManagementService>();
        provisioning ??= new Mock<IUserProvisioningService>();
        assembler ??= new UserPermissionsAssembler();
        adminSignIn ??= new Mock<IAdminSignInService>();

        var ctx = new DefaultHttpContext();
        httpContextAccessor ??= Mock.Of<IHttpContextAccessor>(x => x.HttpContext == ctx);
        authService ??= new Mock<IAuthenticationService>();
        claimsFactory ??= new Mock<IUserClaimsPrincipalFactory<ApplicationUser>>();
        claimsFactory
            .Setup(x => x.CreateAsync(It.IsAny<ApplicationUser>()))
            .ReturnsAsync(new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(IdentityConstants.ApplicationScheme)));

        var options = Microsoft.Extensions.Options.Options.Create(testUsers ?? new Auth.Web.Configuration.TestUsersOptions());
        var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger<AuthFlowService>.Instance;
        var userStore = new Mock<Microsoft.AspNetCore.Identity.IUserStore<ApplicationUser>>();
        var userManager = new Mock<Microsoft.AspNetCore.Identity.UserManager<ApplicationUser>>(
            userStore.Object,
            Microsoft.Extensions.Options.Options.Create(new Microsoft.AspNetCore.Identity.IdentityOptions()),
            Mock.Of<Microsoft.AspNetCore.Identity.IPasswordHasher<ApplicationUser>>(),
            Array.Empty<Microsoft.AspNetCore.Identity.IUserValidator<ApplicationUser>>(),
            Array.Empty<Microsoft.AspNetCore.Identity.IPasswordValidator<ApplicationUser>>(),
            Mock.Of<Microsoft.AspNetCore.Identity.ILookupNormalizer>(),
            new Microsoft.AspNetCore.Identity.IdentityErrorDescriber(),
            Mock.Of<IServiceProvider>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Microsoft.AspNetCore.Identity.UserManager<ApplicationUser>>.Instance);
        if (signedInUser is not null)
        {
            userManager.Setup(x => x.FindByIdAsync(signedInUser.Id)).ReturnsAsync(signedInUser);
            httpContextAccessor.HttpContext!.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, signedInUser.Id), new Claim("available_app", "A")],
                IdentityConstants.ApplicationScheme));
        }

        return new AuthFlowService(ad.Object, userManagement.Object, perms.Object, routingService ?? routing.Object, clientService ?? client.Object, provisioning.Object, assembler, adminSignIn.Object, authService.Object, claimsFactory.Object, httpContextAccessor, options, userManager.Object, logger);
    }

    private static (ApplicationUser User, string UserName, string Email) MakeUser(string id, string userName, string email)
    {
        ArgumentNullException.ThrowIfNull(userName);
        ArgumentNullException.ThrowIfNull(email);
        var user = new ApplicationUser { Id = id, UserName = userName, Email = email, IsActive = true };
        return (user, userName, email);
    }

    [Fact]
    public async Task Login_Failure_InvalidCredentials()
    {
        var ad = new Mock<IActiveDirectoryAuthService>();
        ad.Setup(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(AdAuthenticationResult.InvalidCredentials());
        var svc = CreateService(ad: ad);
        var outcome = await svc.LoginAsync(new LoginRequestDto { UserNameOrEmail = "user", Password = "pwd" });
        Assert.Equal("/Account/Login", outcome.RedirectUrl[..14]);
        Assert.False(outcome.SignInAdmin);
        ad.Verify(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Login_AdminSuccess()
    {
        var ad = new Mock<IActiveDirectoryAuthService>();
        ad.Setup(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(AdAuthenticationResult.Success(new AdUserInfo { UserName = "ad-user" }));

        var userManagement = new Mock<IUserManagementService>();
        var (user, userName, email) = MakeUser("u1", "admin@corp", "admin@corp");
        userManagement.Setup(x => x.FindByNameAsync(userName)).ReturnsAsync(user);
        userManagement.Setup(x => x.FindByEmailAsync(email)).ReturnsAsync(user);
        userManagement.Setup(x => x.GetRolesAsync(user)).ReturnsAsync(new List<string> { "Admin" });

        var adminSignIn = new Mock<IAdminSignInService>();
        var routing = new Mock<IRoutingService>();
        routing.Setup(x => x.ResolveAllForUserAsync(user.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<(string ClientId, string ReturnUrl)> { ("SAI", "https://app/admin") });

        var perms = new Mock<IPermissionService>();
        perms.Setup(x => x.GetAsync(userName, It.IsAny<int?>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<int>>()))
            .ReturnsAsync(new UserPermissionsDto { AreaIds = new List<int>(), Version = 1 });

        var authService = new Mock<IAuthenticationService>();

        var svc = CreateService(ad: ad, userManagement: userManagement, routing: routing, adminSignIn: adminSignIn, perms: perms, authService: authService);
        var outcome = await svc.LoginAsync(new LoginRequestDto { UserNameOrEmail = userName, Password = "pwd" });
        Assert.True(outcome.ShowAppPicker);
        Assert.False(outcome.SignInAdmin);
        Assert.True(string.IsNullOrWhiteSpace(outcome.AdminUserId));
        adminSignIn.Verify(x => x.SignInAsync(user.Id, It.IsAny<CancellationToken>()), Times.Never);
        authService.Verify(x => x.SignInAsync(It.IsAny<HttpContext>(), IdentityConstants.ApplicationScheme, It.IsAny<System.Security.Claims.ClaimsPrincipal>(), It.IsAny<AuthenticationProperties>()), Times.Once);
    }

    [Fact]
    public async Task Login_DbTestUser_UsesDatabaseHashInsteadOfConfiguredPassword_OnlyInDebug()
    {
        var ad = new Mock<IActiveDirectoryAuthService>();
        var password = "db-test-password";

        var testUsers = new Auth.Web.Configuration.TestUsersOptions
        {
            Users = new List<Auth.Web.Configuration.TestUserOptions>
            {
                new()
                {
                    Email = "configured.test@example.local",
                    Password = "stale-config-password",
                    Roles = new List<string> { "Admin" }
                }
            }
        };

        var userManagement = new Mock<IUserManagementService>();
        var (user, userName, email) = MakeUser("u-configured-db-test", "configured.test", "configured.test@example.local");
        user.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(user, password);
        userManagement.Setup(x => x.FindByNameAsync(email)).ReturnsAsync((ApplicationUser?)null);
        userManagement.Setup(x => x.FindByEmailAsync(email)).ReturnsAsync(user);
        userManagement.Setup(x => x.GetRolesAsync(user)).ReturnsAsync(new List<string> { "Admin" });

        var routing = new Mock<IRoutingService>();
        routing.Setup(x => x.ResolveAllForUserAsync(user.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<(string ClientId, string ReturnUrl)> { ("SAI", "https://app/admin") });

        var perms = new Mock<IPermissionService>();
        perms.Setup(x => x.GetAsync(userName, It.IsAny<int?>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<int>>()))
            .ReturnsAsync(new UserPermissionsDto { AreaIds = new List<int>(), Version = 1 });

        var authService = new Mock<IAuthenticationService>();
        var svc = CreateService(
            ad: ad,
            userManagement: userManagement,
            routing: routing,
            perms: perms,
            authService: authService,
            testUsers: testUsers);

        await AssertTestUserValidator(svc, ad, authService, email, password);
    }

    [Fact]
    public async Task Login_ConfiguredTestUserWithoutDotTestSuffix_UsesConfiguredPassword_OnlyInDebug()
    {
        var ad = new Mock<IActiveDirectoryAuthService>();
        var password = "configured-test-password";

        var testUsers = new Auth.Web.Configuration.TestUsersOptions
        {
            Users = new List<Auth.Web.Configuration.TestUserOptions>
            {
                new()
                {
                    Email = "qa@example.local",
                    Password = password,
                    Roles = new List<string> { "Admin" }
                }
            }
        };

        var userManagement = new Mock<IUserManagementService>();
        var (user, userName, email) = MakeUser("u-configured-test-no-dot", "qa", "qa@example.local");
        userManagement.Setup(x => x.FindByNameAsync(email)).ReturnsAsync((ApplicationUser?)null);
        userManagement.Setup(x => x.FindByEmailAsync(email)).ReturnsAsync(user);
        userManagement.Setup(x => x.GetRolesAsync(user)).ReturnsAsync(new List<string> { "Admin" });

        var routing = new Mock<IRoutingService>();
        routing.Setup(x => x.ResolveAllForUserAsync(user.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<(string ClientId, string ReturnUrl)> { ("SAI", "https://app/admin") });

        var perms = new Mock<IPermissionService>();
        perms.Setup(x => x.GetAsync(userName, It.IsAny<int?>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<int>>()))
            .ReturnsAsync(new UserPermissionsDto { AreaIds = new List<int>(), Version = 1 });

        var authService = new Mock<IAuthenticationService>();
        var svc = CreateService(
            ad: ad,
            userManagement: userManagement,
            routing: routing,
            perms: perms,
            authService: authService,
            testUsers: testUsers);

        await AssertTestUserValidator(svc, ad, authService, email, password);
    }

    [Fact]
    public async Task Login_DbTestFullEmailEndingInTest_UsesDatabaseHash_OnlyInDebug()
    {
        var ad = new Mock<IActiveDirectoryAuthService>();
        var password = "pwd-test-domain";

        var userManagement = new Mock<IUserManagementService>();
        var (user, userName, email) = MakeUser("u-db-test-domain", "dev", "dev@example.test");
        user.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(user, password);
        userManagement.Setup(x => x.FindByNameAsync(email)).ReturnsAsync((ApplicationUser?)null);
        userManagement.Setup(x => x.FindByEmailAsync(email)).ReturnsAsync(user);
        userManagement.Setup(x => x.FindByNameAsync(userName)).ReturnsAsync(user);
        userManagement.Setup(x => x.GetRolesAsync(user)).ReturnsAsync(new List<string> { "Admin" });

        var routing = new Mock<IRoutingService>();
        routing.Setup(x => x.ResolveAllForUserAsync(user.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<(string ClientId, string ReturnUrl)> { ("SAI", "https://app/admin") });

        var perms = new Mock<IPermissionService>();
        perms.Setup(x => x.GetAsync(userName, It.IsAny<int?>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<int>>()))
            .ReturnsAsync(new UserPermissionsDto { AreaIds = new List<int>(), Version = 1 });

        var authService = new Mock<IAuthenticationService>();
        var svc = CreateService(ad: ad, userManagement: userManagement, routing: routing, perms: perms, authService: authService);

        await AssertTestUserValidator(svc, ad, authService, email, password);
    }

    [Fact]
    public async Task Login_DbTestEmailLocalPart_UsesDatabaseHash_OnlyInDebug()
    {
        var ad = new Mock<IActiveDirectoryAuthService>();
        var password = "pwd-test";

        var userManagement = new Mock<IUserManagementService>();
        var (user, userName, email) = MakeUser("u-db-test", "dev.test", "dev.test@example.local");
        user.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(user, password);
        userManagement.Setup(x => x.FindByNameAsync(email)).ReturnsAsync((ApplicationUser?)null);
        userManagement.Setup(x => x.FindByEmailAsync(email)).ReturnsAsync(user);
        userManagement.Setup(x => x.FindByNameAsync(userName)).ReturnsAsync(user);
        userManagement.Setup(x => x.GetRolesAsync(user)).ReturnsAsync(new List<string> { "Admin" });

        var routing = new Mock<IRoutingService>();
        routing.Setup(x => x.ResolveAllForUserAsync(user.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<(string ClientId, string ReturnUrl)> { ("SAI", "https://app/admin") });

        var perms = new Mock<IPermissionService>();
        perms.Setup(x => x.GetAsync(userName, It.IsAny<int?>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<int>>()))
            .ReturnsAsync(new UserPermissionsDto { AreaIds = new List<int>(), Version = 1 });

        var authService = new Mock<IAuthenticationService>();
        var svc = CreateService(ad: ad, userManagement: userManagement, routing: routing, perms: perms, authService: authService);

        await AssertTestUserValidator(svc, ad, authService, email, password);
    }

    private static async Task AssertTestUserValidator(AuthFlowService svc, Mock<IActiveDirectoryAuthService> ad,
        Mock<IAuthenticationService> authService, string email, string password)
    {
        ad.Setup(x => x.AuthenticateAsync(email, password)).ReturnsAsync(AdAuthenticationResult.InvalidCredentials());

        var outcome = await svc.LoginAsync(new LoginRequestDto { UserNameOrEmail = email, Password = password });

#if DEBUG
        Assert.True(outcome.ShowAppPicker);
        ad.Verify(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        authService.Verify(x => x.SignInAsync(It.IsAny<HttpContext>(), IdentityConstants.ApplicationScheme, It.IsAny<System.Security.Claims.ClaimsPrincipal>(), It.IsAny<AuthenticationProperties>()), Times.Once);
#else
        Assert.False(outcome.ShowAppPicker);
        AssertLocalLoginError(outcome.RedirectUrl, "invalid_credentials");
        ad.Verify(x => x.AuthenticateAsync(email, password), Times.Once);
        ad.VerifyNoOtherCalls();
        authService.Verify(x => x.SignInAsync(It.IsAny<HttpContext>(), It.IsAny<string>(), It.IsAny<ClaimsPrincipal>(), It.IsAny<AuthenticationProperties>()), Times.Never);
#endif
    }

    [Fact]
    public async Task Login_Implicit_Suspended_App_Shows_Local_Error_Without_Signing_In()
    {
        var (user, userName, _) = MakeUser("suspended", "suspended@corp", "suspended@corp");
        var users = new Mock<IUserManagementService>();
        users.Setup(x => x.FindByNameAsync(userName)).ReturnsAsync(user);
        users.Setup(x => x.GetRolesAsync(user)).ReturnsAsync(new List<string> { "Usuario" });
        var ad = new Mock<IActiveDirectoryAuthService>();
        ad.Setup(x => x.AuthenticateAsync(userName, "pwd")).ReturnsAsync(AdAuthenticationResult.Success(new AdUserInfo { UserName = userName }));
        var routing = new Mock<IRoutingService>();
        routing.Setup(x => x.ResolveAllForUserAsync(user.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([("A", "https://a.example.test/")]);
        var app = new ApplicationClient { ClientId = "A", IsActive = false };
        var clients = new Mock<IClientService>();
        clients.Setup(x => x.GetAsync("A")).ReturnsAsync(app);
        clients.Setup(x => x.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([app]);
        clients.Setup(x => x.IsReturnUrlAllowed(app, "https://a.example.test/")).Returns(true);
        var auth = new Mock<IAuthenticationService>();
        var service = CreateService(ad: ad, userManagement: users, routing: routing, client: clients, authService: auth);

        var result = await service.LoginAsync(new LoginRequestDto { UserNameOrEmail = userName, Password = "pwd" });

        Assert.False(result.ShowAppPicker);
        Assert.StartsWith("/Account/Login?", result.RedirectUrl);
        var query = System.Web.HttpUtility.ParseQueryString(new Uri("http://local" + result.RedirectUrl).Query);
        Assert.Equal("Aplicación no disponible", query["error"]);
        auth.Verify(x => x.SignInAsync(It.IsAny<HttpContext>(), It.IsAny<string>(), It.IsAny<System.Security.Claims.ClaimsPrincipal>(), It.IsAny<AuthenticationProperties>()), Times.Never);
        ad.Verify(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task Login_NonAdmin_Success_With_Cookie_SignIn()
    {
        var ad = new Mock<IActiveDirectoryAuthService>();
        ad.Setup(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(AdAuthenticationResult.Success(new AdUserInfo { UserName = "ad-user" }));

        var userManagement = new Mock<IUserManagementService>();
        var (user, userName, email) = MakeUser("u2", "user@corp", "user@corp");
        userManagement.Setup(x => x.FindByNameAsync(userName)).ReturnsAsync(user);
        userManagement.Setup(x => x.FindByEmailAsync(email)).ReturnsAsync(user);
        userManagement.Setup(x => x.GetRolesAsync(user)).ReturnsAsync(new List<string> { "Usuario" });

        var routing = new Mock<IRoutingService>();
        routing.Setup(x => x.ResolveAllForUserAsync(user.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<(string ClientId, string ReturnUrl)> { ("clientA", "https://app/landing") });

        var clientSvc = new Mock<IClientService>();
        var client = new ApplicationClient { Description = "Cliente A", ClientId = "clientA" };
        clientSvc.Setup(x => x.GetAsync("clientA")).ReturnsAsync(client);
        clientSvc.Setup(x => x.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([client]);
        clientSvc.Setup(x => x.IsReturnUrlAllowed(client, "https://app/landing")).Returns(true);
        clientSvc.Setup(x => x.ResolveReturnUrlForCurrentEnvironment(client, "https://app/landing", It.IsAny<string?>()))
            .Returns("https://app/landing");

        var perms = new Mock<IPermissionService>();
        perms.Setup(x => x.GetAsync(userName, It.IsAny<int?>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<int>>()))
            .ReturnsAsync(new UserPermissionsDto { AreaIds = new List<int> { 1 }, Version = 1 });

        var authService = new Mock<IAuthenticationService>();
        var assembler = new UserPermissionsAssembler();

        var svc = CreateService(ad: ad, client: clientSvc, routing: routing, perms: perms, userManagement: userManagement, assembler: assembler, authService: authService);
        var outcome = await svc.LoginAsync(new LoginRequestDto { UserNameOrEmail = userName, Password = "pwd" });

        Assert.False(outcome.SignInAdmin);
        Assert.NotNull(outcome.RedirectUrl);
        Assert.Equal("https://app/landing", outcome.RedirectUrl);
        authService.Verify(x => x.SignInAsync(It.IsAny<HttpContext>(), IdentityConstants.ApplicationScheme, It.IsAny<System.Security.Claims.ClaimsPrincipal>(), It.IsAny<AuthenticationProperties>()), Times.Once);
    }

    [Fact]
    public async Task Login_InactiveUser_Failure()
    {
        var ad = new Mock<IActiveDirectoryAuthService>();
        ad.Setup(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(AdAuthenticationResult.Success(new AdUserInfo { UserName = "ad-user" }));

        var userManagement = new Mock<IUserManagementService>();
        var (user, userName, email) = MakeUser("u-inactive", "inactive@corp", "inactive@corp");
        user.IsActive = false;
        userManagement.Setup(x => x.FindByNameAsync(userName)).ReturnsAsync(user);
        userManagement.Setup(x => x.FindByEmailAsync(email)).ReturnsAsync(user);

        var authService = new Mock<IAuthenticationService>();
        var svc = CreateService(ad: ad, userManagement: userManagement, authService: authService);

        var outcome = await svc.LoginAsync(new LoginRequestDto { UserNameOrEmail = userName, Password = "pwd" });

        Assert.StartsWith("/Account/Login?", outcome.RedirectUrl);
        var uri = new Uri("http://local" + outcome.RedirectUrl);
        var qs = System.Web.HttpUtility.ParseQueryString(uri.Query);
        Assert.Equal("user_disabled", qs["errorCode"]);
        ad.Verify(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        authService.Verify(x => x.SignInAsync(It.IsAny<HttpContext>(), IdentityConstants.ApplicationScheme, It.IsAny<System.Security.Claims.ClaimsPrincipal>(), It.IsAny<AuthenticationProperties>()), Times.Never);
    }

    [Fact]
    public async Task Login_With_ReturnUrl_Infers_Client_From_Allowed_Urls()
    {
        var ad = new Mock<IActiveDirectoryAuthService>();
        ad.Setup(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(AdAuthenticationResult.Success(new AdUserInfo { UserName = "ad-user" }));

        var userManagement = new Mock<IUserManagementService>();
        var (user, userName, email) = MakeUser("u5", "user5@corp", "user5@corp");
        userManagement.Setup(x => x.FindByNameAsync(userName)).ReturnsAsync(user);
        userManagement.Setup(x => x.FindByEmailAsync(email)).ReturnsAsync(user);
        userManagement.Setup(x => x.GetRolesAsync(user)).ReturnsAsync(new List<string> { "Usuario" });

        var returnUrl = "https://sai.test/inventory";
        var inferredClient = new ApplicationClient { Id = 42, Description = "SAI TEST", ClientId = "SAI TEST" };
        var otherClient = new ApplicationClient { Id = 43, Description = "PLAFI TEST", ClientId = "Plani TEST" };

        var clientSvc = new Mock<IClientService>();
        clientSvc.Setup(x => x.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { inferredClient, otherClient });
        clientSvc.Setup(x => x.IsReturnUrlAllowed(inferredClient, returnUrl)).Returns(true);
        clientSvc.Setup(x => x.IsReturnUrlAllowed(otherClient, returnUrl)).Returns(false);
        clientSvc.Setup(x => x.MatchesReturnUrl(inferredClient, returnUrl)).Returns(true);
        clientSvc.Setup(x => x.ResolveReturnUrlForCurrentEnvironment(inferredClient, returnUrl, It.IsAny<string?>()))
            .Returns(returnUrl);

        var routing = new Mock<IRoutingService>();
        routing.Setup(x => x.ResolveAllForUserAsync(user.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<(string ClientId, string ReturnUrl)> { ("SAI TEST", "https://sai.test/") });

        var perms = new Mock<IPermissionService>();
        perms.Setup(x => x.GetAsync(userName, inferredClient.Id, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<int>>()))
            .ReturnsAsync(new UserPermissionsDto { AreaIds = new List<int> { 1 }, Version = 1 });

        var authService = new Mock<IAuthenticationService>();

        var svc = CreateService(ad: ad, client: clientSvc, routing: routing, perms: perms, userManagement: userManagement, authService: authService);
        var outcome = await svc.LoginAsync(new LoginRequestDto { UserNameOrEmail = userName, Password = "pwd", ReturnUrl = returnUrl });

        Assert.Equal(returnUrl, outcome.RedirectUrl);
        perms.Verify(x => x.GetAsync(userName, inferredClient.Id, It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<int>>()), Times.Once);
        authService.Verify(x => x.SignInAsync(It.IsAny<HttpContext>(), IdentityConstants.ApplicationScheme, It.IsAny<System.Security.Claims.ClaimsPrincipal>(), It.IsAny<AuthenticationProperties>()), Times.Once);
    }

    [Fact]
    public async Task Login_NoRouting_Failure()
    {
        var ad = new Mock<IActiveDirectoryAuthService>();
        ad.Setup(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(AdAuthenticationResult.Success(new AdUserInfo { UserName = "ad-user" }));
        var userManagement = new Mock<IUserManagementService>();
        var (user, userName, email) = MakeUser("u3", "user3@corp", "user3@corp");
        userManagement.Setup(x => x.FindByNameAsync(userName)).ReturnsAsync(user);
        userManagement.Setup(x => x.FindByEmailAsync(email)).ReturnsAsync(user);
        userManagement.Setup(x => x.GetRolesAsync(user)).ReturnsAsync(new List<string> { "Usuario" });

        var routing = new Mock<IRoutingService>();
        routing.Setup(x => x.ResolveAllForUserAsync(user.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<(string ClientId, string ReturnUrl)>());

        var svc = CreateService(ad: ad, routing: routing, userManagement: userManagement);
        var outcome = await svc.LoginAsync(new LoginRequestDto { UserNameOrEmail = userName, Password = "pwd" });
        Assert.False(outcome.SignInAdmin);
        Assert.Contains("/Account/Login", outcome.RedirectUrl);
        ad.Verify(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Login_InvalidReturnUrl_Failure()
    {
        var ad = new Mock<IActiveDirectoryAuthService>();
        ad.Setup(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(AdAuthenticationResult.Success(new AdUserInfo { UserName = "ad-user" }));
        var userManagement = new Mock<IUserManagementService>();
        var (user, userName, email) = MakeUser("u4", "user4@corp", "user4@corp");
        userManagement.Setup(x => x.FindByNameAsync(userName)).ReturnsAsync(user);
        userManagement.Setup(x => x.FindByEmailAsync(email)).ReturnsAsync(user);
        userManagement.Setup(x => x.GetRolesAsync(user)).ReturnsAsync(new List<string> { "Usuario" });

        var routing = new Mock<IRoutingService>();
        routing.Setup(x => x.ResolveAllForUserAsync(user.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<(string ClientId, string ReturnUrl)> { ("clientB", "https://bad/forbidden") });

        var clientSvc = new Mock<IClientService>();
        var client = new ApplicationClient { Description = "Cliente B", ClientId = "clientB" };
        clientSvc.Setup(x => x.GetAsync("clientB")).ReturnsAsync(client);
        clientSvc.Setup(x => x.IsReturnUrlAllowed(client, "https://bad/forbidden")).Returns(false);

        var svc = CreateService(ad: ad, client: clientSvc, routing: routing, userManagement: userManagement);
        var outcome = await svc.LoginAsync(new LoginRequestDto { UserNameOrEmail = userName, Password = "pwd" });

        Assert.StartsWith("/Account/Login?", outcome.RedirectUrl);
        var uri = new Uri("http://local" + outcome.RedirectUrl);
        var qs = System.Web.HttpUtility.ParseQueryString(uri.Query);
        Assert.False(string.IsNullOrWhiteSpace(qs["error"]));
        Assert.Equal("invalid_return_url", qs["errorCode"]);
    }

    [Fact]
    public async Task Login_UserWithoutRoles_DoesNotCallActiveDirectory()
    {
        var ad = new Mock<IActiveDirectoryAuthService>();
        var userManagement = new Mock<IUserManagementService>();
        var (user, userName, email) = MakeUser("u-no-role", "norole@corp", "norole@corp");
        userManagement.Setup(x => x.FindByNameAsync(userName)).ReturnsAsync(user);
        userManagement.Setup(x => x.FindByEmailAsync(email)).ReturnsAsync(user);
        userManagement.Setup(x => x.GetRolesAsync(user)).ReturnsAsync([]);

        var svc = CreateService(ad: ad, userManagement: userManagement);
        var outcome = await svc.LoginAsync(new LoginRequestDto { UserNameOrEmail = userName, Password = "pwd" });

        var uri = new Uri("http://local" + outcome.RedirectUrl);
        var qs = System.Web.HttpUtility.ParseQueryString(uri.Query);
        Assert.Equal("no_role", qs["errorCode"]);
        ad.Verify(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Login_ClientWithoutAssignedRoute_DoesNotCallActiveDirectory()
    {
        var ad = new Mock<IActiveDirectoryAuthService>();
        var userManagement = new Mock<IUserManagementService>();
        var (user, userName, email) = MakeUser("u-client", "clientuser@corp", "clientuser@corp");
        userManagement.Setup(x => x.FindByNameAsync(userName)).ReturnsAsync(user);
        userManagement.Setup(x => x.FindByEmailAsync(email)).ReturnsAsync(user);
        userManagement.Setup(x => x.GetRolesAsync(user)).ReturnsAsync(new List<string> { "Usuario" });

        var routing = new Mock<IRoutingService>();
        routing.Setup(x => x.ResolveAllForUserAsync(user.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<(string ClientId, string ReturnUrl)> { ("clientA", "https://app-a/") });

        var requestedClient = new ApplicationClient
        {
            Id = 2,
            ClientId = "clientB",
            Description = "Cliente B",
            AllowedReturnUrlsJson = "[\"https://app-b/\"]"
        };
        var clientSvc = new Mock<IClientService>();
        clientSvc.Setup(x => x.GetAsync("clientB")).ReturnsAsync(requestedClient);
        clientSvc.Setup(x => x.IsReturnUrlAllowed(requestedClient, "https://app-b/home")).Returns(true);

        var svc = CreateService(ad: ad, client: clientSvc, routing: routing, userManagement: userManagement);
        var outcome = await svc.LoginAsync(new LoginRequestDto
        {
            UserNameOrEmail = userName,
            Password = "pwd",
            ClientId = "clientB",
            ReturnUrl = "https://app-b/home"
        });

        var uri = new Uri("http://local" + outcome.RedirectUrl);
        var qs = System.Web.HttpUtility.ParseQueryString(uri.Query);
        Assert.Equal("no_route", qs["errorCode"]);
        ad.Verify(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Login_InvalidAdCredentials_ReturnsGenericError()
    {
        var ad = new Mock<IActiveDirectoryAuthService>();
        ad.Setup(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(AdAuthenticationResult.InvalidCredentials());
        var userManagement = new Mock<IUserManagementService>();
        var (user, userName, email) = MakeUser("u-invalid-ad", "invalid@corp", "invalid@corp");
        userManagement.Setup(x => x.FindByNameAsync(userName)).ReturnsAsync(user);
        userManagement.Setup(x => x.FindByEmailAsync(email)).ReturnsAsync(user);
        userManagement.Setup(x => x.GetRolesAsync(user)).ReturnsAsync(new List<string> { "Admin" });

        var svc = CreateService(ad: ad, userManagement: userManagement);
        var outcome = await svc.LoginAsync(new LoginRequestDto { UserNameOrEmail = userName, Password = "bad" });

        var query = System.Web.HttpUtility.ParseQueryString(new Uri("http://local" + outcome.RedirectUrl).Query);
        Assert.Equal("invalid_credentials", query["errorCode"]);
        Assert.Null(query["error"]);
        ad.Verify(x => x.AuthenticateAsync(userName, "bad"), Times.Once);
    }

    [Fact]
    public async Task Login_AdLockedOut_IncludesUnlockTime()
    {
        var unlockAt = DateTimeOffset.UtcNow.AddMinutes(12);
        var ad = new Mock<IActiveDirectoryAuthService>();
        ad.Setup(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(AdAuthenticationResult.LockedOut(unlockAt, false, 5));
        var userManagement = new Mock<IUserManagementService>();
        var (user, userName, email) = MakeUser("u-locked", "locked@corp", "locked@corp");
        userManagement.Setup(x => x.FindByNameAsync(userName)).ReturnsAsync(user);
        userManagement.Setup(x => x.FindByEmailAsync(email)).ReturnsAsync(user);
        userManagement.Setup(x => x.GetRolesAsync(user)).ReturnsAsync(new List<string> { "Admin" });

        var svc = CreateService(ad: ad, userManagement: userManagement);
        var outcome = await svc.LoginAsync(new LoginRequestDto { UserNameOrEmail = userName, Password = "pwd" });

        var query = System.Web.HttpUtility.ParseQueryString(new Uri("http://local" + outcome.RedirectUrl).Query);
        Assert.Equal("account_locked", query["errorCode"]);
        Assert.Equal(unlockAt.ToString("O"), query["unlockAt"]);
        Assert.Null(query["requiresAdminUnlock"]);
    }

    [Fact]
    public async Task Login_AdLockedOutUntilAdministrator_IncludesAdminFlag()
    {
        var ad = new Mock<IActiveDirectoryAuthService>();
        ad.Setup(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(AdAuthenticationResult.LockedOut(null, true, 5));
        var userManagement = new Mock<IUserManagementService>();
        var (user, userName, email) = MakeUser("u-admin-unlock", "adminunlock@corp", "adminunlock@corp");
        userManagement.Setup(x => x.FindByNameAsync(userName)).ReturnsAsync(user);
        userManagement.Setup(x => x.FindByEmailAsync(email)).ReturnsAsync(user);
        userManagement.Setup(x => x.GetRolesAsync(user)).ReturnsAsync(new List<string> { "Admin" });

        var svc = CreateService(ad: ad, userManagement: userManagement);
        var outcome = await svc.LoginAsync(new LoginRequestDto { UserNameOrEmail = userName, Password = "pwd" });

        var query = System.Web.HttpUtility.ParseQueryString(new Uri("http://local" + outcome.RedirectUrl).Query);
        Assert.Equal("account_locked", query["errorCode"]);
        Assert.Equal("true", query["requiresAdminUnlock"]);
        Assert.Null(query["unlockAt"]);
    }

    [Fact]
    public async Task Login_AdUnavailable_ReturnsServiceUnavailableCode()
    {
        var ad = new Mock<IActiveDirectoryAuthService>();
        ad.Setup(x => x.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(AdAuthenticationResult.ServerUnavailable());
        var userManagement = new Mock<IUserManagementService>();
        var (user, userName, email) = MakeUser("u-ad-down", "addown@corp", "addown@corp");
        userManagement.Setup(x => x.FindByNameAsync(userName)).ReturnsAsync(user);
        userManagement.Setup(x => x.FindByEmailAsync(email)).ReturnsAsync(user);
        userManagement.Setup(x => x.GetRolesAsync(user)).ReturnsAsync(new List<string> { "Admin" });

        var svc = CreateService(ad: ad, userManagement: userManagement);
        var outcome = await svc.LoginAsync(new LoginRequestDto { UserNameOrEmail = userName, Password = "pwd" });

        var query = System.Web.HttpUtility.ParseQueryString(new Uri("http://local" + outcome.RedirectUrl).Query);
        Assert.Equal("ad_unavailable", query["errorCode"]);
        Assert.Null(query["error"]);
    }
}
