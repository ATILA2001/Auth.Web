using Radzen;
using Auth.Web.Components;
using Auth.Web.Components.Account;
using Auth.Web.Configuration;
using Auth.Web.Data;
using Auth.Web.Data.Entities;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Auth.Web.Services.Abstractions.Auth;
using Auth.Web.Services.Abstractions.Users;
using Auth.Web.Services.Abstractions.Admin;
using Auth.Web.Application.Permissions;
using Auth.Web.Services.Abstractions.Permissions;
using Auth.Web.Services.Abstractions.Routing;
using Auth.Web.Services.Abstractions.Clients;
using Auth.Web.Security.Auth;
using Auth.Web.Security;
using Auth.Web.Services.Implementations.Auth;
using Auth.Web.Services.Implementations.Clients;
using Auth.Web.Services.Implementations.Permissions;
using Auth.Web.Services.Implementations.Routing;
using Auth.Web.Services.Implementations.Admin;
using Auth.Web.Services.Implementations.Users;
using Auth.Web.Repositories.Abstractions;
using Auth.Web.Repositories.Abstractions.Admin;
using Auth.Web.Repositories.Implementations;
using Auth.Web.Repositories.Implementations.Admin;
using Auth.Web.Repositories.Abstractions.Permissions;
using Auth.Web.Repositories.Implementations.Permissions;
using Auth.Web.Repositories.Abstractions.Routing;
using Auth.Web.Repositories.Implementations.Routing;
using Auth.Web.Repositories.Abstractions.Clients;
using Auth.Web.Repositories.Implementations.Clients;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.HttpOverrides;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddRadzenComponents();

builder.Services.Configure<AdOptions>(builder.Configuration.GetSection("ActiveDirectory"));
builder.Services.Configure<TestUsersOptions>(builder.Configuration.GetSection("TestUsers"));

// El nombre de la cookie y el ApplicationName del keyring definen el contrato del SSO:
// si difieren de los de las apps cliente (SAF/SAI/Plani) el login falla en silencio.
var sharedCookieName = RequireConfig(builder.Configuration, "SharedCookie:Name");
var dataProtectionAppName = RequireConfig(builder.Configuration, "SharedCookie:ApplicationName");
// Domain es opcional: sin valor la cookie queda acotada al host actual (dev sin subdominios).
var sharedCookieDomain = builder.Configuration["SharedCookie:Domain"];

var connectionString = RequireConnectionString(builder.Configuration, "DefaultConnection");

static string RequireConfig(IConfiguration cfg, string key)
{
    var value = cfg[key];
    if (string.IsNullOrWhiteSpace(value))
        throw new InvalidOperationException(
            $"Configuration value '{key}' not found or empty. " +
            "Configuralo por variable de entorno o user-secrets antes de iniciar la aplicación.");
    return value;
}

static string RequireConnectionString(IConfiguration cfg, string name)
{
    var cs = cfg.GetConnectionString(name);
    if (string.IsNullOrWhiteSpace(cs))
        throw new InvalidOperationException(
            $"Connection string '{name}' not found or empty. " +
            "Configurala por variable de entorno o user-secrets antes de iniciar la aplicación.");
    return cs;
}

builder.Services.AddDbContextFactory<AuthDbContext>(options => options.UseSqlServer(connectionString));
builder.Services.AddDbContext<AuthDbContext>(
    options => options.UseSqlServer(connectionString),
    optionsLifetime: ServiceLifetime.Singleton);

builder.Services.AddIdentityCore<ApplicationUser>(options =>
    {
        options.SignIn.RequireConfirmedAccount = false;
        options.User.RequireUniqueEmail = true;
    })
    .AddRoles<IdentityRole>()
    .AddEntityFrameworkStores<AuthDbContext>()
    .AddClaimsPrincipalFactory<ApplicationUserClaimsPrincipalFactory>()
    .AddSignInManager()
    .AddDefaultTokenProviders();

builder.Services.AddDataProtection()
    .PersistKeysToDbContext<AuthDbContext>()
    .SetApplicationName(dataProtectionAppName);

builder.Services.AddAuthentication(options =>
    {
        options.DefaultScheme = IdentityConstants.ApplicationScheme;
        options.DefaultSignInScheme = IdentityConstants.ExternalScheme;
    })
    .AddIdentityCookies();

builder.Services.ConfigureApplicationCookie(options =>
{
    options.Cookie.Name = sharedCookieName;
    options.Cookie.Path = "/";
    options.Cookie.Domain = string.IsNullOrWhiteSpace(sharedCookieDomain) ? null : sharedCookieDomain;
    options.Cookie.SameSite = SameSiteMode.None;
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.Cookie.HttpOnly = true;
    options.SlidingExpiration = true;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
});

// Use a shared, net48-compatible ticket format for the shared cookie (run after ConfigureApplicationCookie)
builder.Services.AddOptions<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme)
    .PostConfigure<IDataProtectionProvider>((options, dp) =>
    {
        var protector = dp.CreateProtector(
            "Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationMiddleware",
            IdentityConstants.ApplicationScheme,
            "v2");
        options.TicketDataFormat = new Auth.Web.Security.SharedCookieTicketDataFormat(protector);
    });

builder.Services.AddAuthorization();

builder.Services.AddControllers();

builder.Services.AddHttpContextAccessor();

builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<AuthenticationStateProvider, IdentityRevalidatingAuthenticationStateProvider>();

// Services
if (OperatingSystem.IsWindows())
{
    builder.Services.AddScoped<IActiveDirectoryAuthService, AdAuthService>();
}
else
{
    builder.Services.AddScoped<IActiveDirectoryAuthService, NoopAdAuthService>();
}
builder.Services.AddScoped<IAdminSignInService, AdminSignInService>();
builder.Services.AddScoped<IPermissionService, PermissionService>();
builder.Services.AddScoped<IPermissionAuditService, PermissionAuditService>();
builder.Services.AddScoped<IClientService, ClientService>();
builder.Services.AddScoped<IRoutingService, RoutingService>();

// Orchestrators and user-related services
builder.Services.AddScoped<IAuthFlowService, AuthFlowService>();
builder.Services.AddScoped<IUserManagementService, UserManagementService>();
builder.Services.AddScoped<IUserProvisioningService, UserProvisioningService>();
builder.Services.AddScoped<IUserRegistrationService, UserRegistrationService>();
builder.Services.AddScoped<UserPermissionsAssembler>();

// Admin services
builder.Services.AddScoped<IAdminUserService, UserAdminService>();
builder.Services.AddScoped<IAdminRoleService, RoleAdminService>();
builder.Services.AddScoped<IAdminAreaService, AreaAdminService>();
builder.Services.AddScoped<IAdminClientService, ClientAdminService>();
builder.Services.AddScoped<IAdminRoutingService, RoutingAdminService>();
builder.Services.AddScoped<IAdminPageService, PageAdminService>();
builder.Services.AddScoped<IAdminActionPermissionService, ActionPermissionAdminService>();
builder.Services.AddScoped<IAdminRolePagePermissionService, RolePagePermissionAdminService>();
builder.Services.AddScoped<IAdminAreaPagePermissionService, AreaPagePermissionAdminService>();
builder.Services.AddScoped<IAdminUserPageOverrideService, UserPageOverrideAdminService>();

// Admin repositories
builder.Services.AddScoped<IAreaAdminRepository, AreaAdminRepository>();
builder.Services.AddScoped<IClientAdminRepository, ClientAdminRepository>();
builder.Services.AddScoped<IRoutingAdminRepository, RoutingAdminRepository>();
builder.Services.AddScoped<IRoleAdminRepository, RoleAdminRepository>();
builder.Services.AddScoped<IUserAdminRepository, UserAdminRepository>();
builder.Services.AddScoped<IPageAdminRepository, PageAdminRepository>();
builder.Services.AddScoped<IActionPermissionAdminRepository, ActionPermissionAdminRepository>();
builder.Services.AddScoped<IRolePagePermissionAdminRepository, RolePagePermissionAdminRepository>();
builder.Services.AddScoped<IAreaPagePermissionAdminRepository, AreaPagePermissionAdminRepository>();
builder.Services.AddScoped<IUserPageOverrideAdminRepository, UserPageOverrideAdminRepository>();

// Non-admin repositories
builder.Services.AddScoped<IPermissionRepository, PermissionRepository>();
builder.Services.AddScoped<IRoutingRepository, RoutingRepository>();
builder.Services.AddScoped<IClientRepository, ClientRepository>();
builder.Services.AddScoped<IAreaRepository, AreaRepository>();

builder.Services.AddAuthorizationBuilder()
    .AddPolicy("AdminOnly", p => p.RequireRole("Admin"));

builder.Services.AddHsts(options =>
{
    options.MaxAge = TimeSpan.FromDays(365);
    options.IncludeSubDomains = true;
    options.Preload = false; // set true only after registering in the HSTS preload list
});

builder.Services.AddHttpsRedirection(options =>
{
    options.RedirectStatusCode = StatusCodes.Status308PermanentRedirect;
});

var app = builder.Build();


if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
});

app.UseHttpsRedirection();

// Security headers
app.Use(async (ctx, next) =>
{
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    ctx.Response.Headers["X-Frame-Options"] = "DENY";
    ctx.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    ctx.Response.Headers["X-XSS-Protection"] = "0"; // rely on CSP, not legacy IE filter
    await next();
});

app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

// Redirección inmediata del root a /Account/Login (HTTP 302) para evitar delay en cliente
app.MapGet("/", (HttpContext ctx) =>
{
    var returnUrl = ctx.Request.Query["returnUrl"].ToString();
    var target = string.IsNullOrEmpty(returnUrl)
        ? "/Account/Login"
        : $"/Account/Login?returnUrl={Uri.EscapeDataString(returnUrl)}";
    return Results.Redirect(target, permanent: false);
});

app.MapControllers();
app.MapAdditionalIdentityEndpoints();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
