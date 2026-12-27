using _Microsoft.Android.Resource.Designer;
using Android.Content.PM;
using Android.OS;

namespace Agnosia.Android.Services;

public sealed partial class HiddenAppSessionMonitorService
{
    private void StartForegroundServiceNotification(HiddenAppSessionStoreState state)
    {
        var pending = state.PendingHides.FirstOrDefault();
        var session = pending?.Session ?? state.ActiveSession;
        var storage = ServiceRegistry.GetRequiredService<LocalStorageManager>();
        var remaining = state.ActiveSession?.ShareDelay is { } delay
                        && storage.GetBoolean(StorageKeys.AllowSharingToPersonalProfile)
                        && delay.StartedAtUnixTimeMilliseconds >= storage.GetLong(StorageKeys.SharingEnabledAt)
            ? delay.Remaining(SystemClock.ElapsedRealtime())
            : TimeSpan.Zero;
        var title = session is null
            ? "Проверка изоляции приложений"
            : pending is not null
            ? $"Не удалось скрыть: {session.DisplayName}"
            : $"Открыто: {session.DisplayName}";
        var message = session is null
            ? "Agnosia завершает обработку сессии."
            : pending is not null
            ? "Agnosia продолжает попытки восстановить изоляцию приложения."
            : $"Приложение снова скроется через {UserBackgroundHideDelay.TotalSeconds:0} секунд после сворачивания или закрытия.";
        if (remaining > TimeSpan.Zero)
        {
            message = pending is null
                ? "Автозаморозка отложена на время отправки."
                : $"{message} Для «{state.ActiveSession!.DisplayName}» автозаморозка отложена.";
            if (storage.GetBoolean(StorageKeys.DisableVpnBeforeWorkLaunch))
                message += " Личный VPN может оставаться отключённым дольше.";
        }
        var notification = AndroidNotificationApi.BuildNotification(
            this,
            NotificationChannelId,
            NotificationChannelName,
            NotificationChannelDescription,
            title,
            message,
            ResourceConstant.Drawable.icon,
            countdownEndUnixMilliseconds: remaining > TimeSpan.Zero
                ? DateTimeOffset.UtcNow.Add(remaining).ToUnixTimeMilliseconds() : null);

        if (OperatingSystem.IsAndroidVersionAtLeast(34))
        {
            StartForeground(NotificationId, notification, ForegroundService.TypeSpecialUse);
            return;
        }

        StartForeground(NotificationId, notification);
    }
}
