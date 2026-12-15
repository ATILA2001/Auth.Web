using Auth.Web.Application.Admin;
using Auth.Web.Application.Admin.Dtos;
using Auth.Web.Services.Abstractions.Admin;
using Microsoft.AspNetCore.Components;
using Radzen;

namespace Auth.Web.Components.Admin.Users;

public partial class UserOverridesPanel
{
    [Parameter] public string UserId { get; set; } = string.Empty;
    [Parameter] public string UserName { get; set; } = string.Empty;
    [Parameter] public IAdminUserPageOverrideService OverrideService { get; set; } = null!;
    [Parameter] public IAdminPageService PageService { get; set; } = null!;
    [Parameter] public IAdminActionPermissionService ActionService { get; set; } = null!;
    [Parameter] public NotificationService NotificationService { get; set; } = null!;
    [Parameter] public DialogService DialogService { get; set; } = null!;
    [Inject] private ILogger<UserOverridesPanel> Logger { get; set; } = null!;

    private bool _isLoading;
    private bool _isAdding;
    private bool _isSaving;
    private bool _catalogLoaded;

    private List<UserPageOverrideAdminDto> _overrides = new();
    private List<PageAdminDto> _allPages = new();
    private List<OverrideActionOption> _allActions = new();

    private static readonly Dictionary<string, string> ActionLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["read"] = "Ver",
        ["create"] = "Agregar",
        ["edit"] = "Modificar",
        ["delete"] = "Eliminar"
    };

    private List<OverrideTypeOption> _typeOptions = new()
    {
        new("Permitir", true),
        new("Denegar", false)
    };

    private int? _newPageId;
    private int[] _newActionIds = [];
    private bool _newIsAllowed = true;

    internal static Task OpenAsync(
        UserAdminDto user,
        DialogService dialogService,
        IAdminUserPageOverrideService overrideService,
        IAdminPageService pageService,
        IAdminActionPermissionService actionService,
        NotificationService notificationService)
    {
        var userName = string.IsNullOrWhiteSpace(user.FullName) ? user.UserName : user.FullName;
        var parameters = new Dictionary<string, object?>
        {
            [nameof(UserId)] = user.Id,
            [nameof(UserName)] = userName,
            [nameof(OverrideService)] = overrideService,
            [nameof(PageService)] = pageService,
            [nameof(ActionService)] = actionService,
            [nameof(NotificationService)] = notificationService,
            [nameof(DialogService)] = dialogService
        };
        var options = new DialogOptions
        {
            Width = "80%",
            Height = "80%",
            CloseDialogOnEsc = true
        };

        return dialogService.OpenAsync<UserOverridesPanel>($"Permisos avanzados — {userName}", parameters, options);
    }

    protected override async Task OnInitializedAsync()
    {
        await LoadDataAsync();
    }

    private async Task LoadDataAsync()
    {
        _isLoading = true;
        _catalogLoaded = false;
        try
        {
            _allPages = (await PageService.GetPagesAsync()).ToList();
            _allActions = (await ActionService.GetActionsAsync())
                .Select(action => new OverrideActionOption(action.Id, ActionLabels.GetValueOrDefault(action.Name, action.Name)))
                .ToList();
            _catalogLoaded = true;
            await ReloadOverridesAsync();
        }
        catch (Exception ex)
        {
            NotificationService.Notify(NotificationSeverity.Error, "Error", ex.Message);
        }
        finally
        {
            _isLoading = false;
        }
    }

    private void BeginAdd()
    {
        _isAdding = true;
        _newPageId = null;
        _newActionIds = [];
        _newIsAllowed = true;
    }

    private void CancelAdd()
    {
        _isAdding = false;
    }

    private async Task SaveAdd()
    {
        if (_isSaving || !_isAdding || !_catalogLoaded)
            return;

        if (_newPageId is null)
        {
            NotificationService.Notify(NotificationSeverity.Warning, "Validación", "Debe seleccionar página.");
            return;
        }

        if (_newIsAllowed && _newActionIds.Length == 0)
        {
            NotificationService.Notify(NotificationSeverity.Warning, "Validación", "Para permitir debe seleccionar al menos una acción.");
            return;
        }

        _isSaving = true;
        try
        {
            var outcome = await OverrideService.CreateOverridesAsync(UserId, _newPageId, _newActionIds, _newIsAllowed);
            _isAdding = false;
            if (outcome == UserPageOverrideCreateOutcome.Committed)
            {
                await RefreshAfterCreateAsync();
                return;
            }

            NotificationService.Notify(NotificationSeverity.Warning, "Confirmación pendiente",
                "No se pudo confirmar el guardado. Verifique la grilla antes de volver a intentar.");
            await LoadDataAsync();
        }
        catch (InvalidOperationException ex)
        {
            NotificationService.Notify(NotificationSeverity.Error, "Error", ex.Message);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Could not save the user override batch.");
            NotificationService.Notify(NotificationSeverity.Error, "Error", "No se pudieron guardar las reglas.");
        }
        finally
        {
            _isSaving = false;
        }
    }

    private async Task RefreshAfterCreateAsync()
    {
        try
        {
            await ReloadOverridesAsync();
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Overrides were saved but could not be reloaded.");
            NotificationService.Notify(NotificationSeverity.Warning, "Reglas guardadas",
                "Se guardaron los overrides, pero no se pudo recargar la grilla.");
            return;
        }

        NotificationService.Notify(NotificationSeverity.Success, "Éxito", "Reglas creadas.");
    }

    private async Task ReloadOverridesAsync()
    {
        _overrides = (await OverrideService.GetOverridesByUserAsync(UserId)).ToList();
    }

    private async Task DeleteOverride(int id)
    {
        var confirm = await DialogService.Confirm("¿Eliminar Regla?", "Confirmar", new ConfirmOptions { OkButtonText = "Eliminar", CancelButtonText = "Cancelar" });
        if (confirm != true)
        {
            return;
        }

        _isSaving = true;
        try
        {
            await OverrideService.DeleteOverrideAsync(id);
            await LoadDataAsync();
            NotificationService.Notify(NotificationSeverity.Success, "Éxito", "Regla eliminada.");
        }
        catch (Exception ex)
        {
            NotificationService.Notify(NotificationSeverity.Error, "Error", ex.Message);
        }
        finally
        {
            _isSaving = false;
        }
    }

    private static string TranslateOverrideType(bool isAllowed)
        => isAllowed ? "Permitir" : "Denegar";

    private sealed record OverrideTypeOption(string Text, bool Value);
    private sealed record OverrideActionOption(int Id, string Text);
}
