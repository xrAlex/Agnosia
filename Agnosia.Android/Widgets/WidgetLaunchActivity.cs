using System.Text.Json;
using Agnosia.Android.Commands.Handlers;
using Agnosia.Android.Commands.Transports;
using Agnosia.Android.Infrastructure;
using Agnosia.Models;
using Android.Appwidget;
using Android.Content;
using Android.Content.PM;
using Android.Widget;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Widgets;

[Activity(
    Name = "com.agnosia.app.WidgetLaunchActivity",
    Theme = "@style/Agnosia.CommandFallbackTheme",
    Exported = false,
    ExcludeFromRecents = true,
    TaskAffinity = "",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public sealed class WidgetLaunchActivity : Activity
{
    private const string WidgetAction = "com.agnosia.app.WIDGET_LAUNCH";
    private const string WidgetIdExtra = "widgetId";
    private const string ProfileSerialExtra = "profileSerial";
    private const string PackageExtra = "packageName";
    private const string LogTag = "AgnosiaWidgetLaunch";

    private readonly CancellationTokenSource _lifetime = new();
    private StandaloneActivityCommandHost? _commands;

    internal static PendingIntent CreatePendingIntent(Context context, int widgetId, long profileSerial, string? packageName = null)
    {
        var intent = new Intent(context, typeof(WidgetLaunchActivity));
        intent.SetAction(WidgetAction);
        intent.AddFlags(ActivityFlags.NoAnimation);
        // PendingIntent identity includes the data URI, but excludes extras.
        intent.SetData(global::Android.Net.Uri.Parse(
            $"agnosia-widget://launch/{widgetId}/{profileSerial}/{Uri.EscapeDataString(packageName ?? "")}"));
        intent.PutExtra(WidgetIdExtra, widgetId);
        intent.PutExtra(ProfileSerialExtra, profileSerial);
        if (packageName is not null) intent.PutExtra(PackageExtra, packageName);
        return PendingIntent.GetActivity(context, widgetId, intent,
                   PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)
               ?? throw new InvalidOperationException("Android не смог создать действие виджета.");
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        if (savedInstanceState is not null)
        {
            Finish();
            return;
        }
        _ = HandleAsync();
    }

    private async Task HandleAsync()
    {
        var appContext = ApplicationContext ?? this;
        var token = _lifetime.Token;
        var started = false;
        var refresh = false;
        var dialogOpen = false;
        WidgetFreezeUpdate? freeze = null;
        try
        {
            AgnosiaRuntime.Initialize(this);
            var intent = Intent;
            var id = intent?.GetIntExtra(WidgetIdExtra, -1) ?? -1;
            var serial = intent?.GetLongExtra(ProfileSerialExtra, -1) ?? -1;
            var package = intent?.GetStringExtra(PackageExtra);
            if (intent?.Action != WidgetAction || id < 0 || AgnosiaUtilities.IsProfileOwner(this)
                || AppWidgetManager.GetInstance(this) is not { } manager
                || !WidgetStore.Instances(this, manager).TryGetValue(id, out var kind)) return;

            var profile = WidgetProfile.Read(this);
            if (serial < 0 || profile.Serial != serial)
            {
                refresh = true;
                OpenAgnosia(null);
                return;
            }
            if (profile.Paused)
            {
                refresh = true;
                ShowPausedProfile();
                dialogOpen = true;
                return;
            }

            WidgetApp? target = null;
            if (kind != WidgetKind.FreezeAll)
            {
                if (package is null)
                {
                    OpenAgnosia(new WidgetNavigation(id));
                    return;
                }
                var store = new WidgetStore(this);
                var snapshot = store.ReadSnapshot();
                if (snapshot?.ProfileSerial == serial)
                    target = snapshot.Select(kind, store.ReadSettings(id, kind)).FirstOrDefault(a => a.PackageName == package);
                if (target is null)
                {
                    ShowMessage("Приложение больше недоступно в виджете.");
                    refresh = true;
                    return;
                }
                if (target.Status == WidgetStatus.HideFailed)
                {
                    OpenAgnosia(new WidgetNavigation(id, target.PackageName));
                    refresh = true;
                    return;
                }
            }
            else if (package is not null) return;

            started = WidgetActionGate.Shared.TryStart(package, Environment.TickCount64);
            if (!started) return;
            if (ProviderTransportOptions.Enabled)
                ServiceRegistry.GetRequiredService<CommandAccessCoordinator>().NotifyForegroundSession();
            _ = AppWidgetCatalog.RedrawAsync(appContext);
            var host = _commands = new StandaloneActivityCommandHost(this, () => token);
            var gateway = new AndroidActivityCommandGateway(() => host);
            var center = ServiceRegistry.GetRequiredService<AndroidCommandCenter>()
                .WithActivityTransport(new ActivityCommandTransport(gateway));
            if (target is null)
            {
                refresh = true;
                var (message, processed) = await Task.Run(() => FreezeAllAsync(center, token), token);
                if (processed is not null) freeze = new WidgetFreezeUpdate(serial, processed);
                if (!token.IsCancellationRequested) ShowMessage(message);
            }
            else
            {
                var coordinator = new AndroidAppCommandCoordinator(gateway,
                    ServiceRegistry.GetRequiredService<AndroidPermissionCoordinator>(), center,
                    ServiceRegistry.GetRequiredService<VpnRestoreOwnershipCoordinator>());
                var app = new AppSnapshot(target.PackageName, target.Label, null, [], ProfileKind.Work, false,
                    target.Status == WidgetStatus.Frozen, true, true, false, IsIsolationEnabled: target.IsIsolated);
                var result = await Task.Run(() => coordinator.LaunchAsync(app, token), token);
                if (!result.Succeeded && !token.IsCancellationRequested)
                {
                    ShowMessage(result.Message);
                    // A failed start can still leave the app visible if rollback failed.
                    // Only this foreground host can query an Activity-only work profile.
                    await Task.Run(() => AppWidgetCatalog.UpdateAsync(appContext,
                        change: new(target.PackageName, null, null, serial, center)), token);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { refresh = true; }
        catch (Exception exception)
        {
            refresh = true;
            Log.Warn(LogTag, $"Widget action failed: {exception}");
            if (!token.IsCancellationRequested) ShowMessage("Не удалось выполнить действие. Откройте Agnosia и проверьте рабочий профиль.");
        }
        finally
        {
            if (started) WidgetActionGate.Shared.Complete();
            if (refresh && freeze is null) _ = AppWidgetCatalog.RefreshAsync(appContext);
            else if (started)
                _ = Task.Run(() => AppWidgetCatalog.UpdateAsync(appContext, WidgetRefresh.Interaction, freeze: freeze));
            if (!dialogOpen && !IsDestroyed && !IsFinishing) Finish();
        }
    }

    private static async Task<(string Message, WidgetFreezeOutcome[]? Outcomes)> FreezeAllAsync(
        AndroidCommandCenter center, CancellationToken token)
    {
        var command = new AndroidCommandEnvelope(Guid.NewGuid(), AndroidCommandKind.FreezeIsolatedApps,
            AndroidCommandTargetProfile.Work, AndroidCommandInteractivity.NonInteractive,
            AndroidCommandPriority.Mutation, TimeSpan.FromSeconds(30), null);
        var result = await center.ExecuteAsync(command, token).ConfigureAwait(false);
        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.PayloadJson))
            return ("Рабочий профиль не подтвердил заморозку. Проверьте состояние в Agnosia.", null);
        var response = JsonSerializer.Deserialize(result.PayloadJson, CommandJsonContext.Default.FreezeIsolatedAppsResult);
        if (response is null) return ("Не удалось проверить заморозку.", null);
        var message = response.Failed != 0
            ? $"Не удалось заморозить {response.Failed} из {response.Requested}. Agnosia повторит попытку."
            : response.Requested == 0 ? "Нет открытых изолированных приложений." : "Изолированные приложения заморожены.";
        return (message, response.Outcomes);
    }

    private void OpenAgnosia(WidgetNavigation? destination)
    {
        if (destination is not null) ServiceRegistry.GetRequiredService<AndroidPlatformBridge>().QueueWidgetNavigation(destination);
        var open = new Intent(this, typeof(MainActivity));
        open.AddFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop | ActivityFlags.SingleTop);
        StartActivity(open);
    }

    private void ShowPausedProfile()
    {
        var dialog = new AlertDialog.Builder(this)
            .SetTitle("Рабочий профиль недоступен")!
            .SetMessage("Включите рабочий профиль в быстрых настройках Android или разблокируйте его, затем повторите действие.")!
            .SetPositiveButton("Настройки", (_, _) =>
            {
                var settings = new Intent("android.settings.MANAGED_PROFILE_SETTINGS");
                if (settings.ResolveActivity(PackageManager!) is null) settings = new Intent(global::Android.Provider.Settings.ActionSyncSettings);
                try { StartActivity(settings); }
                catch (ActivityNotFoundException) { OpenAgnosia(null); }
            })!
            .SetNegativeButton("Закрыть", (_, _) => { })!.Create()!;
        dialog.DismissEvent += (_, _) => Finish();
        dialog.Show();
    }

    private void ShowMessage(string message) => Toast.MakeText(this, message, ToastLength.Short)?.Show();

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        _commands?.OnActivityResult(requestCode, resultCode, data);
    }

    protected override void OnDestroy()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
        base.OnDestroy();
    }
}
