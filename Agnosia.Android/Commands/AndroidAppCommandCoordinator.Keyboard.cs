using Agnosia.Models;
using Android.Content;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Commands;

internal sealed partial class AndroidAppCommandCoordinator
{
    internal async Task PrepareInitialKeyboardAsync(CancellationToken token)
    {
        try
        {
            var activity = commandRunner.CurrentActivity;
            if (WorkProfileLaunchPreflight.GetPausedProfileError(activity) is not null) return;

            var preferred = await Task.Run(() => AndroidKeyboardApi.Read(activity)?.Selected, token)
                .ConfigureAwait(false);
            var response = await RunKeyboardSetupAsync(KeyboardSetup.Onboarding, preferred?.Id, token)
                .ConfigureAwait(false);
            if (response.ResultCode != Result.Ok || preferred is null
                || response.Data?.GetBooleanExtra(AndroidCommandContract.ResultKeyboardInstallNeeded, false) != true)
                return;

            // The work profile has no usable keyboard. Copy only the actual personal
            // selection, using the same system installer and confirmation as a manual copy.
            var current = await Task.Run(() => AndroidKeyboardApi.Read(activity)?.Selected, token).ConfigureAwait(false);
            if (current?.Id != preferred.Id) return;
            var source = new AppSnapshot(current.PackageName, current.PackageName, null, [], ProfileKind.Personal,
                current.IsSystem, IsHidden: false, CanLaunch: false, IsInstalled: true, InteractionAllowed: false);
            var result = await CloneAsync(source, forMove: false, token).ConfigureAwait(false);
            if (!result.Succeeded) Log.Warn(ActivityResultLogTag, "Initial keyboard setup was not completed.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Keyboard setup is optional. The work profile is already provisioned.
            Log.Warn(ActivityResultLogTag, $"Cannot prepare the initial keyboard: {exception.GetType().Name}.");
        }
    }

    private Task<TextKeyboard?> ReadPersonalKeyboardAsync(string packageName, CancellationToken token)
    {
        var activity = commandRunner.CurrentActivity;
        return Task.Run(() => AndroidKeyboardApi.Read(activity)?.ForPackage(packageName), token);
    }

    private async Task<OperationResult> PrepareCopiedKeyboardAsync(string id, CancellationToken token)
    {
        var response = await RunKeyboardSetupAsync(KeyboardSetup.Copy, id, token).ConfigureAwait(false);
        return AndroidActivityResultApi.ToVoidOperationResult(response, "Клавиатура доступна в рабочем профиле.");
    }

    private Task<AndroidActivityResult> RunKeyboardSetupAsync(
        KeyboardSetup mode, string? id, CancellationToken token)
    {
        var intent = new Intent(AgnosiaActions.ConfigureWorkKeyboard);
        intent.PutExtra(AndroidCommandContract.ExtraKeyboardSetup, mode.ToString());
        if (id is not null) intent.PutExtra(AndroidCommandContract.ExtraInputMethodId, id);
        return commandRunner.StartActivityForResultAsync(intent, true, token);
    }
}
