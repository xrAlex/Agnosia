using Agnosia.Models;
using Avalonia.Threading;

namespace Agnosia.ViewModels;

public partial class DashboardWorkspaceViewModel
{
    private void StartInventoryLoad(
        DashboardSnapshot profileSnapshot,
        bool preserveCurrentWorkAppsOnEmpty = false,
        bool showProgress = true)
    {
        var generation = BeginInventoryLoad(out var inventoryCancellation);
        if (showProgress)
        {
            HasLoadedInventory = false;
            IsInventoryLoading = true;
        }

        StatusIsError = false;
        _ = LoadInventoryForGenerationAsync(
            profileSnapshot,
            generation,
            inventoryCancellation,
            preserveCurrentWorkAppsOnEmpty);
    }

    private void StartInventoryLoadIfNeeded()
    {
        if (!IsDashboardVisible
            || HasLoadedInventory
            || IsInventoryLoadInProgress
            || _lastProfileSnapshot is null)
            return;

        StartInventoryLoad(
            _lastProfileSnapshot,
            showProgress: SelectedSection == DashboardSection.Apps);
    }

    private int BeginInventoryLoad(out CancellationTokenSource inventoryCancellation)
    {
        CancelInventoryLoad(false);
        inventoryCancellation = new CancellationTokenSource();
        _inventoryLoadCancellation = inventoryCancellation;
        IsInventoryLoadInProgress = true;
        LastInventoryLoadSucceeded = null;
        return ++_inventoryLoadGeneration;
    }

    private void CancelInventoryLoad(bool updateProgressState)
    {
        CancelBackgroundRiskChecks();
        if (_inventoryLoadCancellation is not null)
        {
            _inventoryLoadCancellation.Cancel();
            _inventoryLoadCancellation = null;
        }

        ++_inventoryLoadGeneration;
        IsInventoryLoadInProgress = false;
        if (updateProgressState) IsInventoryLoading = false;
    }

    private async Task LoadInventoryForGenerationAsync(
        DashboardSnapshot profileSnapshot,
        int generation,
        CancellationTokenSource inventoryCancellation,
        bool preserveCurrentWorkAppsOnEmpty)
    {
        try
        {
            var inventory = await _dashboardService
                .LoadAppInventoryAsync(profileSnapshot, inventoryCancellation.Token)
                .ConfigureAwait(false);

            await InvokeOnUiThreadActionAsync(() =>
            {
                if (!IsCurrentInventoryLoad(generation, inventoryCancellation)) return;

                ApplyInventorySnapshot(preserveCurrentWorkAppsOnEmpty
                    ? PreserveCurrentWorkAppsOnEmpty(profileSnapshot, inventory)
                    : inventory);
                LastInventoryLoadSucceeded = true;
                HasLoadedInventory = true;
                IsInventoryLoading = false;
                if (!StatusIsError && StatusMessage == "LoadingApps") StatusMessage = "Updated";
            }, DispatcherPriority.Background);
        }
        catch (OperationCanceledException) when (inventoryCancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            await InvokeOnUiThreadActionAsync(() =>
            {
                if (!IsCurrentInventoryLoad(generation, inventoryCancellation)) return;

                StatusMessage = ResolveExceptionMessage(ex, "LoadAppsFailed");
                HasLoadedInventory = true;
                LastInventoryLoadSucceeded = false;
                IsInventoryLoading = false;
                StatusIsError = true;
            }, DispatcherPriority.Background);
        }
        finally
        {
            await InvokeOnUiThreadActionAsync(() =>
            {
                if (!ReferenceEquals(_inventoryLoadCancellation, inventoryCancellation)) return;
                _inventoryLoadCancellation = null;
                IsInventoryLoadInProgress = false;
                IsInventoryLoading = false;
            }, DispatcherPriority.Background);
            inventoryCancellation.Dispose();
        }
    }

    private bool IsCurrentInventoryLoad(int generation, CancellationTokenSource inventoryCancellation)
    {
        return generation == _inventoryLoadGeneration
               && ReferenceEquals(_inventoryLoadCancellation, inventoryCancellation)
               && !inventoryCancellation.IsCancellationRequested;
    }
}
