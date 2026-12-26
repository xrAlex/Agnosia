using Agnosia.Android.Files;
using Agnosia.Models;

namespace Agnosia.Android.Platform;

internal sealed class AndroidSettingsCoordinator(Func<Activity> getInitializedActivity)
{
    public Task<bool> LoadOnboardingCompletedAsync(CancellationToken cancellationToken = default)
    {
        _ = getInitializedActivity();
        return Task.FromResult(ServiceRegistry.GetRequiredService<LocalStorageManager>().GetBoolean(StorageKeys.OnboardingCompleted));
    }

    public Task<OperationResult> CompleteOnboardingAsync(CancellationToken cancellationToken = default)
    {
        _ = getInitializedActivity();
        ServiceRegistry.GetRequiredService<LocalStorageManager>().SetBoolean(StorageKeys.OnboardingCompleted, true);
        return Task.FromResult(OperationResult.Success("Первичная настройка завершена."));
    }

    public Task<OperationResult> SaveSettingsAsync(
        AppSettingsSnapshot settings,
        bool includeModuleSettings,
        CancellationToken cancellationToken = default)
    {
        var activity = getInitializedActivity();
        return AndroidSettingsStore.SaveAsync(activity, settings, includeModuleSettings, cancellationToken);
    }

    public Task<OperationResult> PinFileShuttleShortcutAsync(CancellationToken cancellationToken = default)
    {
        var activity = getInitializedActivity();
        return Task.Run(() => FileShuttleShortcutManager.RequestPin(activity), cancellationToken);
    }

    public async Task<OperationResult> OpenDocumentsUiAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (getInitializedActivity() is not MainActivity mainActivity)
            return OperationResult.Failure("Android не смог определить активный экран Agnosia.");

        var connected = await FileShuttleDocuments.PrepareAsync(mainActivity, cancellationToken);
        if (!connected.Succeeded) return connected;
        var result = await mainActivity.StartWhenResumedAsync(FileShuttleDocuments.CreateIntent(), cancellationToken)
            .ConfigureAwait(false);
        var error = AndroidActivityResultApi.ExtractError(result);
        return string.IsNullOrWhiteSpace(error)
            ? OperationResult.Success("Открываем системный файловый интерфейс.")
            : OperationResult.Failure(error);
    }
}
