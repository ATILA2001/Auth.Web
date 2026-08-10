using Auth.Web.Application.Admin.Dtos;
using Auth.Web.Services.Abstractions.Admin;
using Microsoft.AspNetCore.Components;
using Radzen;
using Radzen.Blazor;

namespace Auth.Web.Components.Admin.Routes;

public partial class Routes : ComponentBase
{
    [Inject] private IAdminRoutingService RoutingService { get; set; } = null!;
    [Inject] private IAdminAreaService AreaService { get; set; } = null!;
    [Inject] private IAdminClientService ClientService { get; set; } = null!;
    [Inject] private NotificationService NotificationService { get; set; } = null!;
    [Inject] private DialogService DialogService { get; set; } = null!;

    private RoutesViewModel _vm = null!;
    private RadzenDataGrid<AreaRouteGroupAdminDto> grid = null!;
    private readonly Dictionary<AreaRouteGroupAdminDto, List<int>> _selectedClientsBuffer = new();
    private readonly Dictionary<AreaRouteGroupAdminDto, Dictionary<int, int>> _prioritiesBuffer = new();
    private readonly Dictionary<AreaRouteGroupAdminDto, Dictionary<int, bool>> _activeBuffer = new();

    private List<AreaRouteGroupAdminDto> routeGroups => _vm.RouteGroups;
    private List<ApplicationClientAdminDto> clients => _vm.Clients;

    private bool IsLoading { get; set; }
    private bool IsSaving { get; set; }

    protected override void OnInitialized()
    {
        _vm = new RoutesViewModel(RoutingService, AreaService, ClientService);
    }

    protected override async Task OnInitializedAsync()
    {
        await LoadAsync(reloadGrid: false);
    }

    private async Task LoadAsync(bool reloadGrid)
    {
        if (IsLoading)
        {
            return;
        }

        IsLoading = true;
        try
        {
            await _vm.LoadAsync();
            ClearBuffers();

            if (reloadGrid && grid is not null)
            {
                await grid.Reload();
            }
        }
        catch (Exception ex)
        {
            NotificationService.Notify(NotificationSeverity.Error, "No se pudieron cargar las rutas.", ex.Message);
        }
        finally
        {
            IsLoading = false;
            StateHasChanged();
        }
    }

    private IEnumerable<int> GetSelectedClientIds(AreaRouteGroupAdminDto group)
    {
        if (!_selectedClientsBuffer.TryGetValue(group, out var selectedClientIds))
        {
            selectedClientIds = group.Applications
                .Select(application => application.ClientId)
                .Distinct()
                .ToList();
            _selectedClientsBuffer[group] = selectedClientIds;
        }

        return selectedClientIds;
    }

    private void SetSelectedClientIds(AreaRouteGroupAdminDto group, List<int> selectedClientIds)
    {
        var normalizedIds = selectedClientIds
            .Where(clientId => clientId > 0)
            .Distinct()
            .ToList();
        _selectedClientsBuffer[group] = normalizedIds;

        var priorities = GetPrioritiesBuffer(group);
        var activeStates = GetActiveBuffer(group);
        var nextPriority = priorities.Values.DefaultIfEmpty(0).Max();

        foreach (var clientId in normalizedIds)
        {
            if (!priorities.ContainsKey(clientId))
            {
                priorities[clientId] = ++nextPriority;
            }
            if (!activeStates.ContainsKey(clientId))
            {
                activeStates[clientId] = true;
            }
        }
    }

    private int GetPriority(AreaRouteGroupAdminDto group, int clientId)
    {
        var priorities = GetPrioritiesBuffer(group);
        return priorities.TryGetValue(clientId, out var priority) ? priority : 1;
    }

    private void SetPriority(AreaRouteGroupAdminDto group, int clientId, int priority)
    {
        GetPrioritiesBuffer(group)[clientId] = priority;
    }

    private bool GetActive(AreaRouteGroupAdminDto group, int clientId)
    {
        var activeStates = GetActiveBuffer(group);
        return activeStates.TryGetValue(clientId, out var isActive) ? isActive : true;
    }

    private void SetActive(AreaRouteGroupAdminDto group, int clientId, bool isActive)
    {
        GetActiveBuffer(group)[clientId] = isActive;
    }

    private Dictionary<int, int> GetPrioritiesBuffer(AreaRouteGroupAdminDto group)
    {
        if (!_prioritiesBuffer.TryGetValue(group, out var priorities))
        {
            priorities = group.Applications.ToDictionary(
                application => application.ClientId,
                application => application.Priority > 0 ? application.Priority : 1);
            _prioritiesBuffer[group] = priorities;
        }

        return priorities;
    }

    private Dictionary<int, bool> GetActiveBuffer(AreaRouteGroupAdminDto group)
    {
        if (!_activeBuffer.TryGetValue(group, out var activeStates))
        {
            activeStates = group.Applications.ToDictionary(
                application => application.ClientId,
                application => application.IsActive);
            _activeBuffer[group] = activeStates;
        }

        return activeStates;
    }

    private async Task EditRow(AreaRouteGroupAdminDto group)
    {
        if (IsLoading || IsSaving)
        {
            return;
        }

        _ = GetSelectedClientIds(group);
        _ = GetPrioritiesBuffer(group);
        _ = GetActiveBuffer(group);
        await grid.EditRow(group);
    }

    private async Task ValidateAndSave(AreaRouteGroupAdminDto group)
    {
        if (IsLoading || IsSaving)
        {
            return;
        }

        var applications = BuildApplications(group);
        var validation = _vm.ValidateOnly(group, applications);
        if (validation.Outcome != RoutesVmOutcome.Success)
        {
            NotifyUser(validation);
            return;
        }

        var removedApplications = group.Applications
            .Where(existing => applications.All(selected => selected.ClientId != existing.ClientId))
            .Select(application => application.ApplicationName)
            .ToArray();
        if (removedApplications.Length > 0)
        {
            var confirm = await DialogService.Confirm(
                $"Se quitarán del área: {string.Join(", ", removedApplications)}. ¿Desea continuar?",
                "Confirmar cambios",
                new ConfirmOptions { OkButtonText = "Guardar", CancelButtonText = "Cancelar", Icon = "warning" });
            if (confirm != true)
            {
                return;
            }
        }

        await grid.UpdateRow(group);
    }

    private async Task OnRowUpdate(AreaRouteGroupAdminDto group)
    {
        if (IsSaving)
        {
            return;
        }

        IsSaving = true;
        try
        {
            var result = await _vm.SaveAsync(group, BuildApplications(group));
            NotifyUser(result);

            if (result.RequiresReload)
            {
                await LoadAsync(reloadGrid: true);
            }
            else if (result.Outcome != RoutesVmOutcome.Success)
            {
                await grid.EditRow(group);
            }
        }
        finally
        {
            IsSaving = false;
        }
    }

    private IReadOnlyCollection<AreaRouteApplicationAdminDto> BuildApplications(AreaRouteGroupAdminDto group)
    {
        return GetSelectedClientIds(group)
            .Select(clientId =>
            {
                var client = clients.FirstOrDefault(item => item.Id == clientId);
                var existing = group.Applications.FirstOrDefault(application => application.ClientId == clientId);
                return new AreaRouteApplicationAdminDto
                {
                    RouteId = existing?.RouteId,
                    ClientId = clientId,
                    ClientIdentifier = client?.ClientId ?? existing?.ClientIdentifier ?? string.Empty,
                    ApplicationName = client?.Description ?? existing?.ApplicationName ?? string.Empty,
                    Priority = GetPriority(group, clientId),
                    IsActive = GetActive(group, clientId)
                };
            })
            .ToArray();
    }

    private void CancelEditRow(AreaRouteGroupAdminDto group)
    {
        if (IsSaving)
        {
            return;
        }

        grid.CancelEditRow(group);
        ClearBuffers(group);
    }

    private void ClearFilters()
    {
        if (!IsLoading && !IsSaving)
        {
            grid.Reset(true);
        }
    }

    private void ClearBuffers(AreaRouteGroupAdminDto? group = null)
    {
        if (group is null)
        {
            _selectedClientsBuffer.Clear();
            _prioritiesBuffer.Clear();
            _activeBuffer.Clear();
            return;
        }

        _selectedClientsBuffer.Remove(group);
        _prioritiesBuffer.Remove(group);
        _activeBuffer.Remove(group);
    }

    private void NotifyUser(RoutesVmResult result)
    {
        var severity = result.Outcome switch
        {
            RoutesVmOutcome.Success => NotificationSeverity.Success,
            RoutesVmOutcome.ValidationError => NotificationSeverity.Warning,
            RoutesVmOutcome.Error => NotificationSeverity.Error,
            _ => NotificationSeverity.Info
        };

        NotificationService.Notify(severity, result.Title, result.Message);
    }
}
