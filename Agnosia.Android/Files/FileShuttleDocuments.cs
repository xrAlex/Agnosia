using Agnosia.Models;
using Android.Content;

namespace Agnosia.Android.Files;

internal static class FileShuttleDocuments
{
    public static Intent CreateIntent()
    {
        var intent = new Intent(Intent.ActionView);
        intent.SetDataAndType(null, "vnd.android.document/root");
        return intent;
    }

    public static async Task<OperationResult> PrepareAsync(Context context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (AgnosiaUtilities.IsProfileOwner(context))
            return OperationResult.Failure("Откройте File Shuttle в личном профиле.");
        if (!ServiceRegistry.GetRequiredService<LocalStorageManager>().GetBoolean(StorageKeys.CrossProfileFileShuttleEnabled))
            return OperationResult.Failure("Модуль File Shuttle выключен.");
        if (!AndroidPermissionApi.HasAllFilesAccess(context))
            return OperationResult.Failure("Разрешите Agnosia доступ ко всем файлам в личном профиле.");
        if (!AndroidModuleCoordinator.IsFileShuttleProviderEnabled(context))
            return OperationResult.Failure("Провайдер File Shuttle недоступен. Выключите и снова включите модуль.");

        var profile = AndroidWorkProfileDiagnosticsReader.Read(context);
        if (profile.QuietModeEnabled == true || profile.UserRunning == false)
            return OperationResult.Failure("Рабочий профиль приостановлен. Включите рабочие приложения в Android.");
        if (profile.UserUnlocked == false)
            return OperationResult.Failure("Разблокируйте рабочий профиль.");
        if (!profile.ManagedProfileExists)
            return OperationResult.Failure("Рабочий профиль недоступен. Проверьте его состояние в Agnosia.");

        try
        {
            await AgnosiaFileShuttleClientBroker.PreconnectAsync(context, token);
            return OperationResult.Success(string.Empty);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (InvalidOperationException exception)
        {
            return OperationResult.Failure(exception.Message);
        }
    }
}
