using AuthClaimsModel = Auth.Web.Application.Auth.AuthClaimsModel;
using Auth.Web.Contracts.Auth;
using Auth.Web.Services.Abstractions.Auth;
using Auth.Web.Services.Abstractions.Clients;
using Auth.Web.Services.Abstractions.Routing;
using Auth.Web.Services.Abstractions.Users;
using Auth.Web.Services.Abstractions.Permissions;
using Microsoft.AspNetCore.WebUtilities;
using Auth.Web.Services.Abstractions.Auth.Models;
using Auth.Web.Application.Permissions;
using Auth.Web.Data.Entities;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Auth.Web.Configuration;
using Microsoft.Extensions.Options;

namespace Auth.Web.Services.Implementations.Auth;

public sealed class AuthFlowService : IAuthFlowService
{
    private readonly IActiveDirectoryAuthService _adAuth;
    private readonly IUserManagementService _userManagement;
    private readonly IPermissionService _permissionService;
    private readonly IRoutingService _routingService;
    private readonly ILogger<AuthFlowService> _logger;
    private readonly IClientService _clientService;
    private readonly IUserProvisioningService _userProvisioningService;
    private readonly UserPermissionsAssembler _permissionsAssembler;
    private readonly IAdminSignInService _adminSignInService;
    private readonly IAuthenticationService _authenticationService;
    private readonly IUserClaimsPrincipalFactory<ApplicationUser> _claimsPrincipalFactory;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly TestUsersOptions _testUsers;
    private readonly UserManager<ApplicationUser> _userManager;

    public AuthFlowService(
        IActiveDirectoryAuthService adAuth,
        IUserManagementService userManagement,
        IPermissionService permissionService,
        IRoutingService routingService,
        IClientService clientService,
        IUserProvisioningService userProvisioningService,
        UserPermissionsAssembler permissionsAssembler,
        IAdminSignInService adminSignInService,
        IAuthenticationService authenticationService,
        IUserClaimsPrincipalFactory<ApplicationUser> claimsPrincipalFactory,
        IHttpContextAccessor httpContextAccessor,
        IOptions<TestUsersOptions> testUsersOptions,
        UserManager<ApplicationUser> userManager,
        ILogger<AuthFlowService> logger)
    {
        _adAuth = adAuth;
        _userManagement = userManagement;
        _permissionService = permissionService;
        _routingService = routingService;
        _clientService = clientService;
        _userProvisioningService = userProvisioningService;
        _permissionsAssembler = permissionsAssembler;
        _adminSignInService = adminSignInService;
        _authenticationService = authenticationService;
        _logger = logger;
        _claimsPrincipalFactory = claimsPrincipalFactory;
        _httpContextAccessor = httpContextAccessor;
        _testUsers = testUsersOptions.Value ?? new TestUsersOptions();
        _userManager = userManager;
    }

    public async Task<LoginResult> LoginAsync(LoginRequestDto request)
    {
        var dto = new LoginRequestDto
        {
            UserNameOrEmail = request.UserNameOrEmail?.Trim() ?? string.Empty,
            Password = request.Password ?? string.Empty,
            ReturnUrl = string.IsNullOrWhiteSpace(request.ReturnUrl) ? null : request.ReturnUrl.Trim(),
            ClientId = string.IsNullOrWhiteSpace(request.ClientId) ? null : request.ClientId.Trim()
        };

        _logger.LogInformation("Login intento: user='{User}' clientId='{ClientId}' returnUrl='{ReturnUrl}'",
            dto.UserNameOrEmail, dto.ClientId, dto.ReturnUrl);

        if (string.IsNullOrWhiteSpace(dto.UserNameOrEmail) || string.IsNullOrWhiteSpace(dto.Password))
        {
            return await FinalizeResultAsync(BuildLoginRedirect("invalid_credentials", "Usuario o contraseña requeridos.", dto.ReturnUrl, dto.ClientId));
        }

        AdUserInfo? adUserInfo = null;

#if DEBUG
        // .test users are DB-only: validate against PasswordHash and never touch AD or TestUsers password.
        // Other configured test users remain DEBUG-only and also never touch AD.
        var isDbTest = IsDbTestUserName(dto.UserNameOrEmail);
        var testUser = isDbTest ? null : TryGetTestUser(dto.UserNameOrEmail);
#else
        var testUser = (TestUserOptions?)null;
#endif

        // Prevalidación local obligatoria: ningún usuario inexistente, inactivo o sin
        // autorización básica debe enviar credenciales a Active Directory.
        var user = (ApplicationUser?)null;
        foreach (var localLookup in BuildLocalLookupCandidates(dto.UserNameOrEmail, testUser))
        {
            user = await _userManagement.FindByNameAsync(localLookup)
                   ?? await _userManagement.FindByEmailAsync(localLookup);
            if (user is not null)
            {
                break;
            }
        }

        if (user is null)
        {
            _logger.LogWarning("Login rechazado antes de AD: usuario local no encontrado para '{User}'.", dto.UserNameOrEmail);
            return await FinalizeResultAsync(BuildLoginRedirect("invalid_credentials", "Usuario o contraseña inválidos.", dto.ReturnUrl, dto.ClientId));
        }

        if (!user.IsActive)
        {
            _logger.LogWarning("Login rechazado antes de AD: usuario local '{UserId}' inactivo.", user.Id);
            return await FinalizeResultAsync(BuildLoginRedirect("user_disabled", "Usuario inactivo.", dto.ReturnUrl, dto.ClientId));
        }
        var rolesList = await _userManagement.GetRolesAsync(user);
        var roles = rolesList.ToArray();
        var effectiveRoles = roles
            .Concat(testUser?.Roles ?? Enumerable.Empty<string>())
            .Where(role => !string.IsNullOrWhiteSpace(role))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (effectiveRoles.Length == 0)
        {
            _logger.LogWarning("Login rechazado antes de AD: usuario local '{UserId}' sin roles.", user.Id);
            return await FinalizeResultAsync(BuildLoginRedirect("no_role", "El usuario no tiene un rol asignado.", dto.ReturnUrl, dto.ClientId));
        }

        var isAdmin = effectiveRoles.Contains("Admin") || effectiveRoles.Contains("Administrador");
        int? testAreaId = null;
        if (testUser is not null && !string.IsNullOrWhiteSpace(testUser.Area) && int.TryParse(testUser.Area, out var parsedArea))
        {
            testAreaId = parsedArea;
        }

        string? clientId = null;
        string? returnUrl = null;
        ApplicationClient? client = null;
        var target = new AppAccessTarget(dto.ClientId, dto.ReturnUrl);
        var hasDirectedDestination = dto.ClientId is not null && dto.ReturnUrl is not null;
        ApplicationClient? requestedClient = null;
        ApplicationClient[] requestedUrlMatches = [];
        IReadOnlyList<(string ClientId, string ReturnUrl)> allRoutes = Array.Empty<(string ClientId, string ReturnUrl)>();

        if (!isAdmin)
        {
            allRoutes = await _routingService.ResolveAllForUserAsync(user.Id) ?? Array.Empty<(string ClientId, string ReturnUrl)>();
            if (allRoutes.Count == 0)
            {
                _logger.LogWarning("Login rechazado antes de AD: usuario '{UserId}' sin áreas con rutas activas.", user.Id);
                return await FinalizeResultAsync(BuildLoginRedirect("no_route", "No tiene permisos para acceder a una aplicación.", dto.ReturnUrl, dto.ClientId));
            }

            if (dto.ClientId is not null && !HasRouteToClient(allRoutes, dto.ClientId))
            {
                _logger.LogWarning("Login rechazado antes de AD: usuario '{UserId}' sin ruta activa al cliente '{ClientId}'.", user.Id, dto.ClientId);
                return await FinalizeResultAsync(BuildLoginRedirect("no_route", "No tiene permisos para acceder a esta aplicación.", dto.ReturnUrl, dto.ClientId));
            }

            if (hasDirectedDestination)
            {
                client = await _clientService.GetAsync(dto.ClientId!);
                if (client is null)
                {
                    _logger.LogWarning("Login rechazado antes de AD: cliente '{ClientId}' inexistente.", dto.ClientId);
                    return await FinalizeResultAsync(BuildLoginRedirect("invalid_client", "Aplicación destino inválida.", dto.ReturnUrl, dto.ClientId));
                }

                if (!_clientService.IsReturnUrlAllowed(client, dto.ReturnUrl!))
                {
                    _logger.LogWarning("Login rechazado antes de AD: returnUrl '{ReturnUrl}' no permitida para cliente '{ClientId}'.", dto.ReturnUrl, dto.ClientId);
                    return await FinalizeResultAsync(BuildLoginRedirect("invalid_return_url", "URL de retorno inválida.", dto.ReturnUrl, dto.ClientId));
                }

                var catalog = await ReadAccessCatalogAsync();
                if (catalog is null)
                {
                    return BuildAccessDenied(dto);
                }

                requestedClient = catalog.FirstOrDefault(candidate => SameClient(candidate.ClientId, dto.ClientId));
                requestedUrlMatches = MatchReturnUrl(catalog, dto.ReturnUrl!);
                if (requestedClient is not null && requestedUrlMatches.Length > 0 &&
                    !requestedUrlMatches.Any(candidate => SameClient(candidate.ClientId, requestedClient.ClientId)))
                {
                    return BuildAccessDenied(dto);
                }

                clientId = dto.ClientId!;
                returnUrl = dto.ReturnUrl!;
            }
            else if (dto.ClientId is null && dto.ReturnUrl is not null)
            {
                var catalog = await ReadAccessCatalogAsync();
                if (catalog is null)
                {
                    return BuildAccessDenied(dto);
                }

                requestedUrlMatches = MatchReturnUrl(catalog, dto.ReturnUrl);
                // A shared URL with an unassigned match is denied regardless of suspension.
                if (requestedUrlMatches.Length > 1 &&
                    requestedUrlMatches.Any(candidate => !HasRouteToClient(allRoutes, candidate.ClientId)))
                {
                    return BuildAccessDenied(dto);
                }

                client = requestedUrlMatches.Length == 1 ? requestedUrlMatches[0] : null;
                if (client is not null)
                {
                    if (!HasRouteToClient(allRoutes, client.ClientId))
                    {
                        _logger.LogWarning("Login rechazado antes de AD: usuario '{UserId}' sin ruta activa al cliente inferido '{ClientId}'.", user.Id, client.ClientId);
                        return await FinalizeResultAsync(BuildLoginRedirect("no_route", "No tiene permisos para acceder a esta aplicación.", dto.ReturnUrl, dto.ClientId));
                    }

                    clientId = client.ClientId;
                    returnUrl = dto.ReturnUrl!;
                    hasDirectedDestination = true;
                }
            }

            if (dto.ClientId is not null && dto.ReturnUrl is null)
            {
                requestedClient = await _clientService.GetAsync(dto.ClientId);
            }

            if (!hasDirectedDestination && allRoutes.Count == 1)
            {
                var route = allRoutes[0];
                clientId = route.ClientId;
                client = await _clientService.GetAsync(clientId);
                returnUrl = dto.ReturnUrl ?? route.ReturnUrl;
            }
        }

#if DEBUG
        if (testUser is not null)
        {
            if (!PasswordMatches(dto.Password, testUser.Password))
            {
                return await FinalizeResultAsync(BuildLoginRedirect("invalid_credentials", "Usuario o contraseña inválidos.", dto.ReturnUrl, dto.ClientId));
            }
        }
        else if (isDbTest)
        {
            if (!VerifyPasswordHash(user.PasswordHash, dto.Password))
            {
                return await FinalizeResultAsync(BuildLoginRedirect("invalid_credentials", "Usuario o contraseña inválidos.", dto.ReturnUrl, dto.ClientId));
            }
        }
        else
        {
#else
        {
#endif
            var adResult = await _adAuth.AuthenticateAsync(dto.UserNameOrEmail, dto.Password);
            if (!adResult.Succeeded)
            {
                _logger.LogWarning(
                    "Login rechazado por AD: user='{User}' status='{Status}' diagnosticCode='{DiagnosticCode}' unlockAtUtc='{UnlockAtUtc}' requiresAdminUnlock={RequiresAdminUnlock} lockoutThreshold={LockoutThreshold}.",
                    dto.UserNameOrEmail,
                    adResult.Status,
                    adResult.DiagnosticCode,
                    adResult.UnlockAtUtc,
                    adResult.RequiresAdministratorUnlock,
                    adResult.LockoutThreshold);
                return await FinalizeResultAsync(BuildAdFailureRedirect(adResult, dto.ReturnUrl, dto.ClientId));
            }

            adUserInfo = adResult.UserInfo;
            if (adUserInfo is null)
            {
                _logger.LogError("AD devolvió autenticación exitosa sin información de usuario para '{User}'.", dto.UserNameOrEmail);
                return await FinalizeResultAsync(BuildAdFailureRedirect(
                    AdAuthenticationResult.UnexpectedError(),
                    dto.ReturnUrl,
                    dto.ClientId));
            }
        }
        if (isAdmin)
        {
            if (dto.ClientId is not null && dto.ReturnUrl is not null)
            {
                var requested = await _clientService.GetAsync(dto.ClientId);
                if (requested is null || !_clientService.IsReturnUrlAllowed(requested, dto.ReturnUrl))
                {
                    return BuildAccessDenied(dto);
                }
            }

            var adminPermissions = await _permissionService.GetAsync(
                user.UserName!,
                roleNamesOverride: effectiveRoles,
                areaIdsOverride: testAreaId.HasValue ? new[] { testAreaId.Value } : null);
            var adminClaims = _permissionsAssembler.BuildClaims(user, effectiveRoles, adminPermissions, Array.Empty<string>());
            adminClaims = MergeTestUserClaims(adminClaims, testUser);
            var adminRoutes = await _routingService.ResolveAllForUserAsync(user.Id) ?? Array.Empty<(string ClientId, string ReturnUrl)>();
            return await SignInAsync(user, adminClaims, adUserInfo?.EmployeeId, adminRoutes, target) == AccessDecision.Allowed
                ? new LoginResult { ShowAppPicker = true }
                : BuildAccessDenied(dto);
        }

        // Suspension can affect access only once the user has proved their credentials.
        if (requestedClient is { IsActive: false } || !AllowsDestination(requestedUrlMatches, requestedClient?.ClientId))
        {
            return BuildAccessDenied(dto);
        }

        if (!hasDirectedDestination && allRoutes.Count > 1)
        {
            var availableApps = await PartialSignInAsync(user, adUserInfo?.EmployeeId, allRoutes, target);
            if (availableApps is null)
            {
                return BuildAccessDenied(dto);
            }

            return new LoginResult { ShowAppPicker = true, AvailableApps = availableApps };
        }

        if (client is null || string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(returnUrl)
            || !_clientService.IsReturnUrlAllowed(client, returnUrl))
        {
            return await FinalizeResultAsync(BuildLoginRedirect("invalid_return_url", "Aplicación o URL de retorno inválida.", dto.ReturnUrl, dto.ClientId));
        }

        var isAutomaticDestination = dto.ReturnUrl is null && dto.ClientId is null;
        if (!client.IsActive)
        {
            return BuildAccessDenied(dto, automaticTargetSuspended: isAutomaticDestination);
        }

        var rawPermissions = await _permissionService.GetAsync(
            user.UserName!,
            clientId: client.Id,
            roleNamesOverride: effectiveRoles,
            areaIdsOverride: testAreaId.HasValue ? new[] { testAreaId.Value } : null);
        var apps = new List<string> { clientId };
        var claimsModel = _permissionsAssembler.BuildClaims(user, effectiveRoles, rawPermissions, apps);
        claimsModel = MergeTestUserClaims(claimsModel, testUser);
        var activeAppId = GetActiveAppId(claimsModel, clientId);

        var effectiveUrl = _clientService.ResolveReturnUrlForCurrentEnvironment(client, returnUrl, activeAppId);
        target = target with { Client = client, ReturnUrl = returnUrl, EffectiveUrl = effectiveUrl };
        var accessDecision = await SignInAsync(user, claimsModel, adUserInfo?.EmployeeId, allRoutes, target);
        if (accessDecision != AccessDecision.Allowed)
        {
            return BuildAccessDenied(dto, automaticTargetSuspended: isAutomaticDestination && accessDecision == AccessDecision.Suspended);
        }

        _logger.LogInformation("Login exitoso: user='{User}' app='{App}' clientId='{ClientId}' → redirectUrl='{RedirectUrl}' permsVersion={Version}",
            user.UserName, activeAppId, client.ClientId, effectiveUrl, rawPermissions.Version);

        return await FinalizeResultAsync(new LoginResult { RedirectUrl = effectiveUrl, SignInAdmin = false });
    }

    private async Task<IReadOnlyList<ApplicationClient>?> ReadAccessCatalogAsync(CancellationToken ct = default)
    {
        try
        {
            return await _clientService.GetAllAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "No se pudo comprobar la disponibilidad de las aplicaciones.");
            return null;
        }
    }

    private ApplicationClient[] MatchReturnUrl(IReadOnlyList<ApplicationClient> catalog, string returnUrl)
        => catalog.Where(client => _clientService.MatchesReturnUrl(client, returnUrl)).ToArray();

    private static bool HasRouteToClient(IReadOnlyList<(string ClientId, string ReturnUrl)> routes, string clientId)
        => routes.Any(route => SameClient(route.ClientId, clientId));

    private AccessDecision CheckAccess(IReadOnlyList<ApplicationClient> catalog, AppAccessTarget target)
    {
        var requested = catalog.FirstOrDefault(client => SameClient(client.ClientId, target.RequestedClientId));
        if (requested is { IsActive: false })
        {
            return AccessDecision.Denied;
        }

        if (target.RequestedUrl is not null)
        {
            var matches = MatchReturnUrl(catalog, target.RequestedUrl);
            // A shared URL does not identify an active app merely because another match is suspended.
            if (!AllowsDestination(matches, requested?.ClientId))
            {
                return AccessDecision.Denied;
            }
        }

        if (target.Client is null)
        {
            return AccessDecision.Allowed;
        }

        var current = catalog.FirstOrDefault(client =>
            client.Id == target.Client.Id && SameClient(client.ClientId, target.Client.ClientId));
        if (current is null
            || !_clientService.IsReturnUrlAllowed(current, target.ReturnUrl!)
            || !MatchesSelectedClient(MatchReturnUrl(catalog, target.ReturnUrl!), current.ClientId, current.Id)
            || !MatchesSelectedClient(MatchReturnUrl(catalog, target.EffectiveUrl!), current.ClientId, current.Id))
        {
            return AccessDecision.Denied;
        }

        return current.IsActive ? AccessDecision.Allowed : AccessDecision.Suspended;
    }

    private static bool AllowsDestination(ApplicationClient[] matches, string? clientId)
        => clientId is null ? matches.All(client => client.IsActive) : MatchesSelectedClient(matches, clientId);

    // An already resolved client can match its own URL before its suspension is evaluated.
    private static bool MatchesSelectedClient(ApplicationClient[] matches, string clientId, int? selectedCatalogId = null)
        => matches.Length == 0 || matches.Any(client =>
            SameClient(client.ClientId, clientId) && (client.IsActive || client.Id == selectedCatalogId));

    private static bool SameClient(string clientId, string? otherId)
        => string.Equals(clientId, otherId, StringComparison.OrdinalIgnoreCase);

    private static LoginResult BuildAccessDenied(LoginRequestDto dto, bool automaticTargetSuspended = false)
        => automaticTargetSuspended
            ? BuildLoginRedirect("application_unavailable", "Aplicación no disponible", null, null)
            : BuildLoginRedirect("access_denied", "No tiene permisos para acceder a esta aplicación.", dto.ReturnUrl, dto.ClientId);

    private enum AccessDecision
    {
        Denied,
        Suspended,
        Allowed
    }

    private sealed record AppAccessTarget(
        string? RequestedClientId,
        string? RequestedUrl,
        ApplicationClient? Client = null,
        string? ReturnUrl = null,
        string? EffectiveUrl = null);

    private static LoginResult BuildAdFailureRedirect(
        AdAuthenticationResult result,
        string? returnUrl,
        string? clientId)
    {
        var errorCode = result.Status switch
        {
            AdAuthenticationStatus.InvalidCredentials => "invalid_credentials",
            AdAuthenticationStatus.LockedOut => "account_locked",
            AdAuthenticationStatus.ServerUnavailable => "ad_unavailable",
            AdAuthenticationStatus.LookupFailed => "ad_unavailable",
            _ => "ad_error"
        };

        var query = new Dictionary<string, string?>
        {
            ["errorCode"] = errorCode,
            ["returnUrl"] = returnUrl,
            ["clientId"] = clientId,
            ["unlockAt"] = result.UnlockAtUtc?.ToString("O"),
            ["requiresAdminUnlock"] = result.RequiresAdministratorUnlock ? "true" : null
        };

        var url = QueryHelpers.AddQueryString("/Account/Login", query!);
        return new LoginResult { RedirectUrl = url, SignInAdmin = false };
    }
    private static LoginResult BuildLoginRedirect(string errorCode, string errorMessage, string? returnUrl, string? clientId)
    {
        var query = new Dictionary<string, string?>
        {
            ["errorCode"] = errorCode,
            ["error"] = errorMessage,
            ["returnUrl"] = returnUrl,
            ["clientId"] = clientId
        };
        var url = QueryHelpers.AddQueryString("/Account/Login", query!);
        return new LoginResult { RedirectUrl = url, SignInAdmin = false };
    }

    private async Task<LoginResult> FinalizeResultAsync(LoginResult result)
    {
        if (result.SignInAdmin && !string.IsNullOrWhiteSpace(result.AdminUserId))
        {
            await _adminSignInService.SignInAsync(result.AdminUserId);
        }

        return result;
    }

    public async Task<string?> SelectAppAsync(string clientId, CancellationToken ct = default)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        if (httpContext is null)
            return null;

        var userId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
            return null;

        var user = await _userManager.FindByIdAsync(userId);
        if (user is null)
            return null;

        var roles = (IReadOnlyCollection<string>)await _userManagement.GetRolesAsync(user);

        var catalog = await ReadAccessCatalogAsync(ct);
        var client = catalog?.FirstOrDefault(candidate => SameClient(candidate.ClientId, clientId));
        if (client is not { IsActive: true })
            return null;

        var allRoutes = await _routingService.ResolveAllForUserAsync(userId, ct);
        var route = allRoutes.FirstOrDefault(r => string.Equals(r.ClientId, clientId, StringComparison.OrdinalIgnoreCase));
        if (route == default)
        {
            _logger.LogWarning("SelectApp: usuario '{UserId}' no tiene acceso a la aplicación activa '{ClientId}'.", userId, clientId);
            return null;
        }

        var returnUrl = route.ReturnUrl;
        if (string.IsNullOrWhiteSpace(returnUrl) || !_clientService.IsReturnUrlAllowed(client, returnUrl))
            return null;

        var rawPermissions = await _permissionService.GetAsync(user.UserName!, clientId: client.Id, roleNamesOverride: roles);
        var apps = new List<string> { clientId };
        var claimsModel = _permissionsAssembler.BuildClaims(user, roles, rawPermissions, apps);
        var activeAppId = GetActiveAppId(claimsModel, clientId);
        var effectiveUrl = _clientService.ResolveReturnUrlForCurrentEnvironment(client, returnUrl, activeAppId);
        var target = new AppAccessTarget(clientId, null, client, returnUrl, effectiveUrl);
        if (await SignInAsync(user, claimsModel, null, allRoutes, target, ct) != AccessDecision.Allowed)
        {
            return null;
        }

        _logger.LogInformation("SelectApp: usuario '{UserId}' seleccionó '{ClientId}' → '{ReturnUrl}'.", userId, clientId, effectiveUrl);
        return effectiveUrl;
    }

    private static string GetActiveAppId(AuthClaimsModel claimsModel, string fallbackClientId)
    {
        return claimsModel.Apps.FirstOrDefault(app => !string.IsNullOrWhiteSpace(app))
            ?? fallbackClientId;
    }

    private async Task<IReadOnlyList<AppPickerOption>?> PartialSignInAsync(
        ApplicationUser user, string? employeeId, IReadOnlyList<(string ClientId, string ReturnUrl)> routes, AppAccessTarget target)
    {
        var httpContext = _httpContextAccessor.HttpContext
            ?? throw new InvalidOperationException("HttpContext no disponible para iniciar sesión.");

        var basePrincipal = await _claimsPrincipalFactory.CreateAsync(user);
        var baseIdentity = basePrincipal.Identity as ClaimsIdentity;
        var identity = new ClaimsIdentity(
            basePrincipal.Claims,
            IdentityConstants.ApplicationScheme,
            baseIdentity?.NameClaimType ?? ClaimTypes.Name,
            baseIdentity?.RoleClaimType ?? ClaimTypes.Role);
        RemoveClaimsOfType(identity, "available_app");

        if (!string.IsNullOrWhiteSpace(employeeId))
        {
            identity.AddClaim(new Claim("employee_id", employeeId));
        }

        var catalog = await ReadAccessCatalogAsync();
        if (catalog is null || CheckAccess(catalog, target) != AccessDecision.Allowed)
        {
            return null;
        }

        var availableApps = GetAvailableRoutes(routes, catalog)
            .Select(route => new AppPickerOption(route.ClientId, route.ReturnUrl, route.ClientId, "apps"))
            .ToList();
        var principal = new ClaimsPrincipal(identity);
        var authProps = new AuthenticationProperties { IsPersistent = false, AllowRefresh = true };
        await _authenticationService.SignInAsync(httpContext, IdentityConstants.ApplicationScheme, principal, authProps);
        return availableApps;
    }

    private async Task<AccessDecision> SignInAsync(
        ApplicationUser user, AuthClaimsModel claimsModel, string? employeeId,
        IReadOnlyList<(string ClientId, string ReturnUrl)> routes, AppAccessTarget target, CancellationToken ct = default)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        if (httpContext is null)
        {
            throw new InvalidOperationException("HttpContext no disponible para iniciar sesión.");
        }

        var basePrincipal = await _claimsPrincipalFactory.CreateAsync(user);
        var baseIdentity = basePrincipal.Identity as ClaimsIdentity;
        var identity = new ClaimsIdentity(
            basePrincipal.Claims,
            IdentityConstants.ApplicationScheme,
            baseIdentity?.NameClaimType ?? ClaimTypes.Name,
            baseIdentity?.RoleClaimType ?? ClaimTypes.Role);

        RemoveClaimsOfType(identity, ClaimTypes.NameIdentifier);
        RemoveClaimsOfType(identity, ClaimTypes.Name);
        RemoveClaimsOfType(identity, ClaimTypes.Email);
        RemoveClaimsOfType(identity, ClaimTypes.Role);
        RemoveClaimsOfType(identity, "area");
        RemoveClaimsOfType(identity, "app");
        RemoveClaimsOfType(identity, "available_app");
        RemoveClaimsOfType(identity, "perms_json");
        RemoveClaimsOfType(identity, "perms_version");

        var displayName = claimsModel.DisplayName;
        if (!string.IsNullOrWhiteSpace(claimsModel.Email)
            && !string.IsNullOrWhiteSpace(displayName)
            && displayName.Equals(claimsModel.Email, StringComparison.OrdinalIgnoreCase))
        {
            displayName = displayName.Split('@')[0];
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, claimsModel.UserId),
            new(ClaimTypes.Name, displayName ?? claimsModel.UserId)
        };

        if (!string.IsNullOrWhiteSpace(claimsModel.Email))
        {
            claims.Add(new Claim(ClaimTypes.Email, claimsModel.Email));
        }

        foreach (var role in claimsModel.Roles.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        foreach (var area in claimsModel.Areas.Distinct())
        {
            claims.Add(new Claim("area", area));
        }

        claims.Add(new Claim("perms_version", claimsModel.PermissionsVersion.ToString()));

        var permissionsJson = string.IsNullOrWhiteSpace(claimsModel.PermissionsJson)
            ? "{\"pages\":[],\"version\":" + claimsModel.PermissionsVersion + "}"
            : claimsModel.PermissionsJson;
        claims.Add(new Claim("perms_json", permissionsJson));

        foreach (var app in claimsModel.Apps)
        {
            claims.Add(new Claim("app", app));
        }

        if (!string.IsNullOrWhiteSpace(employeeId))
        {
            claims.Add(new Claim("employee_id", employeeId));
        }

        // Check fresh state after building the principal and immediately before publishing it.
        var catalog = await ReadAccessCatalogAsync(ct);
        if (catalog is null)
        {
            return AccessDecision.Denied;
        }

        var accessDecision = CheckAccess(catalog, target);
        if (accessDecision != AccessDecision.Allowed)
        {
            return accessDecision;
        }

        foreach (var availableApp in GetAvailableRoutes(routes, catalog).Select(route => route.ClientId).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            claims.Add(new Claim("available_app", availableApp));
        }

        identity.AddClaims(claims);
        var principal = new ClaimsPrincipal(identity);
        var authProps = new AuthenticationProperties
        {
            IsPersistent = false,
            AllowRefresh = true
        };

        await _authenticationService.SignInAsync(httpContext, IdentityConstants.ApplicationScheme, principal, authProps);
        return AccessDecision.Allowed;
    }

    private static IEnumerable<(string ClientId, string ReturnUrl)> GetAvailableRoutes(
        IReadOnlyList<(string ClientId, string ReturnUrl)> routes, IReadOnlyList<ApplicationClient> catalog)
    {
        var activeIds = catalog.Where(client => client.IsActive)
            .Select(client => client.ClientId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return routes.Where(route => activeIds.Contains(route.ClientId));
    }

    private static void RemoveClaimsOfType(ClaimsIdentity identity, string claimType)
    {
        var existing = identity.Claims.Where(c => string.Equals(c.Type, claimType, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var claim in existing)
        {
            identity.RemoveClaim(claim);
        }
    }

    private static IReadOnlyList<string> BuildLocalLookupCandidates(string userNameOrEmail, TestUserOptions? testUser)
    {
        var candidates = new List<string>();

        AddLookupCandidate(candidates, testUser?.Email);
        AddLookupCandidate(candidates, userNameOrEmail);
        AddLookupCandidate(candidates, GetLocalPart(testUser?.Email));
        AddLookupCandidate(candidates, GetLocalPart(userNameOrEmail));

        return candidates;
    }

    private static void AddLookupCandidate(List<string> candidates, string? value)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return;
        }

        if (!candidates.Any(candidate => candidate.Equals(normalized, StringComparison.OrdinalIgnoreCase)))
        {
            candidates.Add(normalized);
        }
    }

    private static string? GetLocalPart(string? userNameOrEmail)
    {
        var normalized = userNameOrEmail?.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        var atIndex = normalized.IndexOf('@');
        return atIndex > 0 ? normalized[..atIndex] : normalized;
    }

    private static bool IsDbTestUserName(string userNameOrEmail)
    {
        var normalized = userNameOrEmail?.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return false;
        }

        // Preserve the original contract: any login value ending in .test is DB-only.
        // Also support email addresses whose local part ends in .test.
        if (normalized.EndsWith(".test", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var localPart = GetLocalPart(normalized);
        return !string.IsNullOrWhiteSpace(localPart)
            && localPart.EndsWith(".test", StringComparison.OrdinalIgnoreCase);
    }

    private TestUserOptions? TryGetTestUser(string userNameOrEmail)
    {
        if (_testUsers.Users is null || _testUsers.Users.Count == 0)
        {
            return null;
        }

        var normalized = userNameOrEmail.Trim();
        var localPart = normalized.Contains('@') ? normalized.Split('@')[0] : normalized;

        foreach (var candidate in _testUsers.Users)
        {
            if (string.IsNullOrWhiteSpace(candidate.Email))
            {
                continue;
            }

            if (normalized.Equals(candidate.Email, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }

            var candidateLocal = candidate.Email.Split('@')[0];
            if (localPart.Equals(candidateLocal, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return null;
    }

    private static AuthClaimsModel MergeTestUserClaims(AuthClaimsModel claimsModel, TestUserOptions? testUser)
    {
        if (testUser is null)
        {
            return claimsModel;
        }

        var mergedRoles = claimsModel.Roles
            .Concat(testUser.Roles ?? new List<string>())
            .Where(role => !string.IsNullOrWhiteSpace(role))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var mergedAreas = claimsModel.Areas
            .Concat(string.IsNullOrWhiteSpace(testUser.Area) ? Array.Empty<string>() : new[] { testUser.Area })
            .Where(area => !string.IsNullOrWhiteSpace(area))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var mergedDisplayName = claimsModel.DisplayName;
        if (!string.IsNullOrWhiteSpace(testUser.DisplayName))
        {
            if (string.IsNullOrWhiteSpace(mergedDisplayName)
                || mergedDisplayName.Contains('@')
                || (claimsModel.Email is not null && mergedDisplayName.Equals(claimsModel.Email, StringComparison.OrdinalIgnoreCase)))
            {
                mergedDisplayName = testUser.DisplayName;
            }
        }

        return new AuthClaimsModel
        {
            UserId = claimsModel.UserId,
            Email = claimsModel.Email,
            DisplayName = mergedDisplayName,
            Roles = mergedRoles,
            Areas = mergedAreas,
            Apps = claimsModel.Apps,
            Pages = claimsModel.Pages,
            PermissionsVersion = claimsModel.PermissionsVersion,
            PermissionsJson = claimsModel.PermissionsJson,
            FirstPageUrl = claimsModel.FirstPageUrl
        };
    }

    private static bool PasswordMatches(string inputPassword, string expectedPassword)
    {
        if (string.IsNullOrEmpty(expectedPassword))
        {
            return false;
        }

        // Use constant-time comparison to prevent timing oracle attacks.
        var inputBytes = System.Text.Encoding.UTF8.GetBytes(inputPassword ?? string.Empty);
        var expectedBytes = System.Text.Encoding.UTF8.GetBytes(expectedPassword);
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(inputBytes, expectedBytes);
    }

    private static bool VerifyPasswordHash(string? passwordHash, string inputPassword)
    {
        if (string.IsNullOrEmpty(passwordHash))
        {
            return false;
        }

        var hasher = new PasswordHasher<ApplicationUser>();
        var dummy = new ApplicationUser();
        var result = hasher.VerifyHashedPassword(dummy, passwordHash, inputPassword ?? string.Empty);
        return result == PasswordVerificationResult.Success || result == PasswordVerificationResult.SuccessRehashNeeded;
    }
}
