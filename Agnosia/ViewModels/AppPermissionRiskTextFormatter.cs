using Agnosia.Models;

namespace Agnosia.ViewModels;

internal static class AppPermissionRiskTextFormatter
{
    private const string AndroidPermissionPrefix = "android.permission.";
    private const string AndroidHealthPermissionPrefix = "android.permission.health.";
    private static readonly PermissionReasonRule[] SpecificPermissionReasonRules =
    [
        new(["READ_SMS"], "может читать сохранённые SMS"),
        new(["RECEIVE_SMS"], "может получать новые SMS"),
        new(["SEND_SMS"], "может отправлять SMS"),
        new(["ANSWER_PHONE_CALLS"], "может отвечать на телефонные звонки"),
        new(["READ_CALL_LOG"], "может читать журнал звонков"),
        new(["WRITE_CALL_LOG"], "может изменять журнал звонков"),
        new(["READ_PHONE_NUMBERS"], "может узнать ваш номер телефона"),
        new(["READ_PHONE_STATE"], "может узнать, идёт ли звонок"),
        new(["READ_CONTACTS"], "может читать контакты"),
        new(["GET_ACCOUNTS"], "может видеть доступные ему аккаунты"),
        new(["ACCESS_FINE_LOCATION", "ACCESS_COARSE_LOCATION", "ACCESS_BACKGROUND_LOCATION"], "имеет доступ к геолокации"),
        new(["ACCESS_MEDIA_LOCATION"], "может читать геометки внутри фото и видео"),
        new(["CAMERA"], "может использовать камеру"),
        new(["FOREGROUND_SERVICE_CAMERA"], "запрашивает разрешение продолжать съёмку в фоне"),
        new(["RECORD_AUDIO"], "может использовать микрофон"),
        new(["FOREGROUND_SERVICE_MICROPHONE"], "запрашивает разрешение продолжать запись звука в фоне"),
        new(["READ_MEDIA_IMAGES", "READ_MEDIA_VIDEO", "READ_MEDIA_AUDIO", "READ_EXTERNAL_STORAGE", "WRITE_EXTERNAL_STORAGE", "MANAGE_EXTERNAL_STORAGE"], "имеет доступ к файлам"),
        new(["READ_MEDIA_VISUAL_USER_SELECTED"], "имеет доступ к выбранным фото или видео"),
        new(["BIND_ACCESSIBILITY_SERVICE"], "может использовать службу специальных возможностей"),
        new(["BIND_NOTIFICATION_LISTENER_SERVICE"], "может читать уведомления"),
        new(["SYSTEM_ALERT_WINDOW"], "может показывать окна поверх других приложений"),
        new(["BIND_VPN_SERVICE"], "может направлять трафик через VPN-сервис"),
        new(["PACKAGE_USAGE_STATS"], "может видеть статистику использования приложений"),
        new(["QUERY_ALL_PACKAGES"], "может видеть список установленных приложений"),
        new(["FOREGROUND_SERVICE_MEDIA_PROJECTION"], "поддерживает запись или трансляцию экрана"),
        new(["READ_ASSIST_STRUCTURE_SCREEN_CONTENT"], "запрашивает доступ к экрану в роли помощника"),
        new(["REQUEST_INSTALL_PACKAGES"], "может предлагать установку приложений из APK-файлов"),
        new(["RECEIVE_BOOT_COMPLETED"], "может запускаться после перезагрузки устройства"),
        new(["SCHEDULE_EXACT_ALARM", "USE_EXACT_ALARM"], "может запускать задачи по расписанию"),
        new(["ACCESS_NETWORK_STATE"], "может отслеживать состояние сети"),
        new(["ACCESS_LOCAL_NETWORK"], "может обращаться к устройствам в локальной сети"),
        new(["NEARBY_WIFI_DEVICES"], "может находить устройства Wi-Fi поблизости"),
        new(["BLUETOOTH_SCAN"], "может искать устройства Bluetooth"),
        new(["BLUETOOTH_CONNECT"], "может обмениваться данными с подключёнными устройствами Bluetooth"),
        new(["NFC"], "может использовать NFC"),
        new(["RANGING", "UWB_RANGING"], "может измерять расстояние до устройств поблизости")
    ];

    public static string FormatPermissionInlineList(IReadOnlyList<string> permissions)
    {
        return string.Join(", ", permissions.Select(FormatPermissionName));
    }

    public static string FormatPermissionBlockList(IReadOnlyList<string> permissions)
    {
        return permissions.Count == 0
            ? "Нет"
            : string.Join(Environment.NewLine, permissions.Select(FormatPermissionName));
    }

    public static string BuildRiskSummary(AppPermissionRiskLevel permissionRiskLevel)
    {
        return permissionRiskLevel switch
        {
            AppPermissionRiskLevel.Critical => "Критический риск",
            AppPermissionRiskLevel.Dangerous => "Повышенный риск",
            _ => "Признаков повышенного риска не найдено"
        };
    }

    public static string[] BuildRiskReasons(
        AppPermissionRiskLevel permissionRiskLevel,
        IReadOnlyList<string> riskyPermissions,
        AppPermissionRiskScoreBreakdown breakdown,
        IReadOnlyList<string> matchedPermissionRiskRuleIds)
    {
        if (permissionRiskLevel == AppPermissionRiskLevel.Safe) return [];

        var reasons = new List<string>();

        AddSpecificPermissionReasons(riskyPermissions, reasons);

        bool Has(string name) => riskyPermissions.Contains(name) || riskyPermissions.Contains(AndroidPermissionPrefix + name);
        if (breakdown.PersistenceScore > 0 && !Has("RECEIVE_BOOT_COMPLETED") &&
            !Has("FOREGROUND_SERVICE_CAMERA") && !Has("FOREGROUND_SERVICE_MICROPHONE"))
            reasons.Add("может продолжать работу в фоне");

        if (breakdown.ExfiltrationScore > 0 && Has("INTERNET"))
            reasons.Add("имеет доступ в интернет");

        if (breakdown.ControlSurfaceScore > 0)
            reasons.Add("включены особые разрешения Android");

        if (breakdown.StealthScore > 0)
            reasons.Add("для приложения отключена оптимизация расхода батареи");
        else if (Has("REQUEST_IGNORE_BATTERY_OPTIMIZATIONS"))
            reasons.Add("просит не ограничивать работу в фоне для экономии батареи");

        return reasons.Count == 0 ? [] : reasons.ToArray();
    }

    private static string FormatPermissionName(string permission)
    {
        var trimmed = permission.Trim();
        if (trimmed.StartsWith(AndroidHealthPermissionPrefix, StringComparison.Ordinal))
            return trimmed[AndroidHealthPermissionPrefix.Length..];

        return trimmed.StartsWith(AndroidPermissionPrefix, StringComparison.Ordinal) ? trimmed[AndroidPermissionPrefix.Length..] : trimmed;
    }

    private static void AddSpecificPermissionReasons(IReadOnlyList<string> permissions, List<string> reasons)
    {
        if (permissions.Count == 0) return;

        var matchedRules = new bool[SpecificPermissionReasonRules.Length];
        foreach (var permission in permissions)
        {
            for (var ruleIndex = 0; ruleIndex < SpecificPermissionReasonRules.Length; ruleIndex++)
            {
                if (!matchedRules[ruleIndex] && SpecificPermissionReasonRules[ruleIndex].Matches(permission))
                    matchedRules[ruleIndex] = true;
            }
        }

        for (var ruleIndex = 0; ruleIndex < SpecificPermissionReasonRules.Length; ruleIndex++)
        {
            if (matchedRules[ruleIndex]) reasons.Add(SpecificPermissionReasonRules[ruleIndex].Reason);
        }
    }

    private readonly record struct PermissionReasonRule(string[] Tokens, string Reason)
    {
        public bool Matches(string permission)
        {
            var name = permission.AsSpan();
            if (name.StartsWith(AndroidPermissionPrefix, StringComparison.Ordinal))
                name = name[AndroidPermissionPrefix.Length..];
            foreach (var token in Tokens)
            {
                if (name.SequenceEqual(token)) return true;
            }

            return false;
        }
    }
}
