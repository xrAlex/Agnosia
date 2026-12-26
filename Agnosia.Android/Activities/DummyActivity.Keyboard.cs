using Agnosia.Android.Services;
using Android.Content;
using Android.Database;
using Android.OS;
using Android.Provider;
using Android.Views.InputMethods;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Activities;

public sealed partial class DummyActivity
{
    private const int KeyboardSettingsRequestCode = 7203;
    private const string KeyboardReady = "Клавиатура доступна в рабочем профиле.";
    private const string KeyboardUnavailable = "Android не подтвердил доступность рабочей клавиатуры.";
    private KeyboardRequest? _keyboardRequest;

    private void PrepareWorkInputMethodRemoval(string packageName)
    {
        try
        {
            if (!AndroidKeyboardApi.DeclaresInputMethod(this, packageName)) return;
            _removingWorkInputMethod = (_commandCorrelationId, packageName);
            // Settings can leave the work profile without a default until the next
            // user switch. Repair only an empty selection before opening the installer.
            var inventory = AndroidKeyboardApi.Read(this);
            if (inventory is not null && string.IsNullOrEmpty(inventory.SelectedId)
                && inventory.FallbackAfterRemoval(packageName) is { } fallback)
                AndroidKeyboardApi.TrySelect(this, fallback, inventory.SelectedId);
        }
        catch (Exception exception)
        {
            // The package may already be temporarily unhidden. Always proceed to
            // the installer, whose cancellation path restores the previous state.
            Log.Warn(LogTag, $"Cannot prepare input method removal: {exception.GetType().Name}.");
        }
    }

    private void CompleteSuccessfulRemoval()
    {
        if (_commandKind != AndroidCommandKind.UninstallPackage) return;
        if (_removingWorkInputMethod is not { } removal)
        {
            FinishWithResult(Result.Ok);
            return;
        }
        // Both the installer and its confirmation activity may report success.
        if (removal.Command != _commandCorrelationId || _settlingInputMethodRemoval == removal.Command) return;
        _settlingInputMethodRemoval = removal.Command;
        bool IsCurrent() => !_finishRequested && !_destroyCancellation.IsCancellationRequested
                            && removal.Command == _commandCorrelationId && !IsFinishing;
        RunAction(async token =>
        {
            try
            {
                // PackageInstaller can finish before InputMethodManager drops the
                // removed method. Give Android 15 time to reconcile its registry
                // before the work activity hands focus back to the personal profile.
                var settled = false;
                var requestedFallback = false;
                for (var attempt = 0; attempt < 10; attempt++)
                {
                    await Task.Delay(150, token);
                    if (!IsCurrent()) return;
                    var inventory = await Task.Run(() => AndroidKeyboardApi.Read(this), token);
                    if (!IsCurrent()) return;
                    if (inventory is null) continue;
                    if (inventory.IsRemovalSettled(removal.Package))
                    {
                        settled = true;
                        break;
                    }
                    if (!requestedFallback && !inventory.HasRegisteredMethod(removal.Package)
                        && inventory.FallbackAfterRemoval(removal.Package) is { } fallback)
                    {
                        requestedFallback = true;
                        AndroidKeyboardApi.TrySelect(this, fallback, inventory.SelectedId);
                    }
                }
                if (!settled) Log.Warn(LogTag, "Android did not confirm a replacement input method after removal.");
            }
            catch (Exception exception) when (exception is not System.OperationCanceledException)
            {
                // The package has already been removed. Never report it as still installed.
                Log.Warn(LogTag, $"Cannot confirm input method removal: {exception.GetType().Name}.");
            }
            if (IsCurrent()) FinishWithResult(Result.Ok);
        }, KeyboardUnavailable);
    }

    private async Task ConfigureWorkKeyboardAsync(CancellationToken token)
    {
        var id = Intent?.GetStringExtra(AndroidCommandContract.ExtraInputMethodId);
        using var component = id is null ? null : ComponentName.UnflattenFromString(id);
        var deadline = Intent?.GetLongExtra(AndroidCommandContract.ExtraKeyboardDeadline, 0) ?? 0;
        if (!_isProfileOwner || _policyManager is null
            || !Enum.TryParse<KeyboardSetup>(Intent?.GetStringExtra(AndroidCommandContract.ExtraKeyboardSetup), out var mode)
            || !Enum.IsDefined(mode) || (id is null && mode != KeyboardSetup.Onboarding)
            || (id is not null && component is null) || deadline <= SystemClock.ElapsedRealtime())
        {
            FinishWithError(KeyboardUnavailable);
            return;
        }

        var command = _commandCorrelationId;
        // A new keyboard needs no hide command. Never turn a deliberate isolation
        // or a running isolated session into permanent visibility on a repeated copy.
        if (mode != KeyboardSetup.Onboarding && component?.PackageName is { } packageName
            && (_policyManager.IsApplicationHidden(AgnosiaUtilities.GetAdminComponent(this, AdminReceiverType), packageName)
                || HiddenAppSessionMonitorService.GetPackagesAwaitingHide().Contains(packageName)))
        {
            FinishWithError("У этой клавиатуры включена изоляция. Отключите её в рабочей карточке, и Agnosia продолжит настройку.");
            return;
        }

        // Android can populate a new profile's list of enabled methods just
        // after the first work activity resumes. Avoid flashing Settings or
        // offering an unnecessary copy while the system keyboard is loading.
        var inventory = await AndroidKeyboardApi.ReadAfterChangeAsync(this, mode switch
        {
            KeyboardSetup.Onboarding => state => state.ChooseForOnboarding(id) is not null,
            KeyboardSetup.Copy => state => state.Keyboards.Any(keyboard => keyboard.Id == id),
            _ => null
        }, token);
        var request = new KeyboardRequest(command, id, inventory?.SelectedId, deadline);
        if (!CanContinueKeyboardSetup(request)) return;
        if (inventory is null)
        {
            FinishWithError(KeyboardUnavailable);
            return;
        }

        var target = inventory.Keyboards.FirstOrDefault(keyboard => keyboard.Id == id);
        if (mode == KeyboardSetup.VerifyMove)
        {
            if (target is { Enabled: true } && IsPackageAvailable(target.PackageName, false))
                FinishWithSuccessMessage(KeyboardReady);
            else
                FinishWithError("Рабочая клавиатура не включена. Личная копия сохранена.");
            return;
        }

        if (mode == KeyboardSetup.Onboarding)
        {
            if (inventory.ChooseForOnboarding(id) is { } existing)
            {
                CompleteKeyboardSelection(existing, inventory.SelectedId);
                return;
            }
            if (target is null && component is not null && !IsPackageInstalledForRecovery(component.PackageName))
            {
                var data = new Intent();
                data.PutExtra(AndroidCommandContract.ResultKeyboardInstallNeeded, true);
                FinishWithResult(Result.Ok, data);
                return;
            }
        }
        else if (target is null)
        {
            FinishWithError(KeyboardUnavailable);
            return;
        }
        else if (target.Enabled)
        {
            // A different selected method may be a handwriting or voice service.
            if (inventory.CanSelectOnRepeatCopy)
                CompleteKeyboardSelection(target, inventory.SelectedId);
            else
                FinishWithSuccessMessage(KeyboardReady);
            return;
        }

        _keyboardRequest = request with { Id = target?.Id };
        Log.Info(LogTag, $"Opening keyboard settings in the work profile. mode={mode}.");
        var settings = new Intent(Settings.ActionInputMethodSettings);
        // AOSP Settings can show the personal tab even when launched by the work user.
        // Other Settings implementations may ignore this optional navigation hint.
        var arguments = new Bundle();
        arguments.PutInt(":settings:show_fragment_tab", 1);
        settings.PutExtra(":settings:show_fragment_args", arguments);
        StartActivityForResult(settings, KeyboardSettingsRequestCode);
        await WaitForKeyboardSwitchAsync(_keyboardRequest, token);
    }

    private void CompleteKeyboardSettings()
    {
        var request = _keyboardRequest;
        _keyboardRequest = null;
        if (request is null || !CanContinueKeyboardSetup(request)) return;
        RunAction(async token =>
        {
            // Settings normally returns RESULT_CANCELED even when a switch changed.
            var inventory = await AndroidKeyboardApi.ReadAfterChangeAsync(this, null, token);
            if (!CanContinueKeyboardSetup(request)) return;
            var enabled = inventory?.ConfirmedKeyboard(request.Id);
            if (inventory is null || enabled is null)
            {
                FinishWithError("Клавиатура не включена. Чтобы повторить настройку, снова скопируйте её или включите на рабочей вкладке экранных клавиатур.");
                return;
            }

            if (inventory.ShouldSelectAfterConfirmation(enabled.Id, request.PreviousSelection))
                CompleteKeyboardSelection(enabled, inventory.SelectedId);
            else
                FinishWithSuccessMessage(KeyboardReady);
        }, KeyboardUnavailable);
    }

    private bool CanContinueKeyboardSetup(KeyboardRequest request)
    {
        if (_finishRequested || _destroyCancellation.IsCancellationRequested || request.Command != _commandCorrelationId)
            return false;
        if (request.IsCurrent(_commandCorrelationId, SystemClock.ElapsedRealtime())) return true;
        FinishWithError("Время настройки клавиатуры истекло.");
        return false;
    }

    private async Task WaitForKeyboardSwitchAsync(KeyboardRequest request, CancellationToken token)
    {
        using var changes = new KeyboardChanges();
        var resolver = ApplicationContext?.ContentResolver;
        var registered = false;
        try
        {
            if (GetSystemService(InputMethodService) is not InputMethodManager manager) return;
            // A background process may be suspended while the user reads the prompt.
            // Observe a change only, never read or write the private secure setting.
            try
            {
                if (resolver is not null && Settings.Secure.GetUriFor(Settings.Secure.EnabledInputMethods) is { } uri)
                {
                    resolver.RegisterContentObserver(uri, false, changes);
                    registered = true;
                }
            }
            catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
            {
                Log.Warn(LogTag, $"Cannot observe keyboard changes: {exception.GetType().Name}.");
            }

            while (_keyboardRequest == request && !_finishRequested)
            {
                // Background notifications can also be delayed. Check promptly
                // while our own Settings request is active and Android lets us run.
                await changes.WaitAsync(token);
                if (_keyboardRequest != request || !CanContinueKeyboardSetup(request)) return;
                var enabled = await Task.Run(() => request.Id is null
                    ? AndroidKeyboardApi.Read(this)?.ConfirmedKeyboard(null) is not null
                    : manager.EnabledInputMethodList?.Any(method => method.Id == request.Id) == true, token);
                if (!enabled) continue;
                if (_keyboardRequest == request && CanContinueKeyboardSetup(request))
                    FinishActivity(KeyboardSettingsRequestCode);
                return;
            }
        }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
        {
            Log.Warn(LogTag, $"Keyboard settings will be checked on return: {exception.GetType().Name}.");
        }
        finally
        {
            try
            {
                if (registered) resolver?.UnregisterContentObserver(changes);
            }
            catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
            {
                Log.Warn(LogTag, $"Cannot stop observing keyboard changes: {exception.GetType().Name}.");
            }
        }
    }

    private sealed class KeyboardChanges() : ContentObserver(new Handler(Looper.MainLooper!))
    {
        private TaskCompletionSource _change = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void OnChange(bool selfChange) => _change.TrySetResult();

        public async Task WaitAsync(CancellationToken token)
        {
            await Task.WhenAny(_change.Task, Task.Delay(500, token));
            token.ThrowIfCancellationRequested();
            if (_change.Task.IsCompleted) _change = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private void CompleteKeyboardSelection(TextKeyboard keyboard, string? selectedId)
    {
        if (keyboard.Id == selectedId || AndroidKeyboardApi.TrySelect(this, keyboard, selectedId))
            FinishWithSuccessMessage(KeyboardReady);
        else
            FinishWithError("Клавиатура включена. Откройте поле ввода в рабочем приложении и выберите её через системный переключатель клавиатур.");
    }
}
