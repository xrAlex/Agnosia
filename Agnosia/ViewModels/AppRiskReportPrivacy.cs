using Agnosia.Models;
using static Agnosia.Models.PrivacySignal;
using static Agnosia.ViewModels.AppRiskReportTextCatalog;

namespace Agnosia.ViewModels;

internal static class AppRiskReportPrivacy
{
    internal sealed record Result(Dictionary<Topic, List<string>> Topics,
        List<AppRiskReportSectionViewModel> Sections, List<string> AdditionalChecks);

    private static readonly (PrivacySignal Signal, string Name)[] AnalyticsProviders =
    [
        (Firebase, "Firebase Analytics"), (AppsFlyer, "AppsFlyer"), (Adjust, "Adjust"),
        (AppMetrica, "AppMetrica"), (MyTracker, "MyTracker"), (Amplitude, "Amplitude"), (Mixpanel, "Mixpanel")
    ];

    private static readonly Dictionary<string, string> PermissionNames = new(StringComparer.Ordinal)
    {
        ["android.permission.ACCESS_FINE_LOCATION"] = "точное местоположение",
        ["android.permission.ACCESS_COARSE_LOCATION"] = "приблизительное местоположение",
        ["android.permission.ACCESS_BACKGROUND_LOCATION"] = "местоположение в фоновом режиме",
        ["android.permission.READ_CONTACTS"] = "чтение контактов",
        ["android.permission.WRITE_CONTACTS"] = "изменение контактов",
        ["android.permission.READ_SMS"] = "чтение SMS",
        ["android.permission.RECEIVE_SMS"] = "получение SMS",
        ["android.permission.SEND_SMS"] = "отправка SMS",
        ["android.permission.READ_CALL_LOG"] = "журнал звонков",
        ["android.permission.READ_PHONE_STATE"] = "сведения о мобильной сети и текущем звонке",
        ["android.permission.READ_PHONE_NUMBERS"] = "номер телефона",
        ["android.permission.CAMERA"] = "камера",
        ["android.permission.RECORD_AUDIO"] = "микрофон",
        ["android.permission.READ_CALENDAR"] = "чтение календаря",
        ["android.permission.WRITE_CALENDAR"] = "изменение календаря",
        ["android.permission.GET_ACCOUNTS"] = "список аккаунтов",
        ["android.permission.ANSWER_PHONE_CALLS"] = "ответ на звонки",
        ["android.permission.CALL_PHONE"] = "исходящие звонки",
        ["android.permission.ACCEPT_HANDOVER"] = "продолжение звонков из других приложений",
        ["com.android.voicemail.permission.ADD_VOICEMAIL"] = "запись сообщений в голосовую почту",
        ["android.permission.ACCESS_LOCAL_NETWORK"] = "устройства в локальной сети",
        ["android.permission.WRITE_CALL_LOG"] = "изменение журнала звонков",
        ["android.permission.RECEIVE_MMS"] = "получение MMS",
        ["android.permission.RECEIVE_WAP_PUSH"] = "получение служебных сообщений WAP",
        ["android.permission.READ_MEDIA_VISUAL_USER_SELECTED"] = "выбранные фото и видео",
        ["android.permission.ACCESS_MEDIA_LOCATION"] = "геометки фотографий",
        ["android.permission.WRITE_EXTERNAL_STORAGE"] = "изменение общих файлов",
        ["android.permission.BODY_SENSORS_BACKGROUND"] = "показания датчиков здоровья в фоне",
        ["android.permission.BLUETOOTH_ADVERTISE"] = "обнаружение телефона по Bluetooth",
        ["android.permission.UWB_RANGING"] = "расстояние до устройств UWB",
        ["android.permission.RANGING"] = "расстояние до ближайших устройств",
        ["android.permission.health.READ_HEALTH_DATA_IN_BACKGROUND"] = "данные о здоровье в фоне",
        ["android.permission.health.READ_HEALTH_DATA_HISTORY"] = "история данных о здоровье",
        ["android.permission.READ_MEDIA_IMAGES"] = "фотографии",
        ["android.permission.READ_MEDIA_VIDEO"] = "видеозаписи",
        ["android.permission.READ_MEDIA_AUDIO"] = "аудиофайлы",
        ["android.permission.READ_EXTERNAL_STORAGE"] = "общие файлы",
        ["android.permission.MANAGE_EXTERNAL_STORAGE"] = "доступ ко всем общим файлам",
        ["android.permission.PACKAGE_USAGE_STATS"] = "история использования приложений",
        ["android.permission.QUERY_ALL_PACKAGES"] = "список установленных приложений",
        ["android.permission.SYSTEM_ALERT_WINDOW"] = "окна поверх других приложений",
        ["android.permission.REQUEST_INSTALL_PACKAGES"] = "установка приложений из файлов",
        ["android.permission.BIND_ACCESSIBILITY_SERVICE"] = "служба специальных возможностей",
        ["android.permission.BIND_NOTIFICATION_LISTENER_SERVICE"] = "чтение уведомлений",
        ["android.permission.BLUETOOTH_SCAN"] = "поиск устройств Bluetooth",
        ["android.permission.BLUETOOTH_CONNECT"] = "подключение устройств Bluetooth",
        ["android.permission.NEARBY_WIFI_DEVICES"] = "устройства Wi-Fi поблизости",
        ["android.permission.BODY_SENSORS"] = "показания датчиков здоровья",
        ["android.permission.ACTIVITY_RECOGNITION"] = "физическая активность"
    };

    public static Result Build(AppPrivacyReport? report, Func<string, bool> available)
    {
        var result = new Result([], [], []);
        if (report is null) return result;
        var signals = report.Signals.ToHashSet();

        void Add(Topic topic, string text)
        {
            if (!result.Topics.TryGetValue(topic, out var paragraphs))
                result.Topics[topic] = paragraphs = [];
            paragraphs.Add(text);
        }

        var purpose = report.Category switch
        {
            PrivacyCategory.Game => "игры", PrivacyCategory.Maps => "карт и навигации",
            PrivacyCategory.News => "новостного приложения", PrivacyCategory.Audio => "аудиоприложения",
            PrivacyCategory.Video => "видеоприложения", PrivacyCategory.Image => "работы с фотографиями",
            PrivacyCategory.Calculator => "калькулятора",
            _ => "этого типа приложений"
        };
        var vpnLookup = signals.Contains(VpnLookup);
        var checks = new List<string>();
        if (!available("inventory"))
        {
            if (signals.Contains(PackageList))
                Add(Topic.Usage, "Может запросить у Android список установленных приложений.");
            else if (signals.Contains(LegacyInventory))
                result.AdditionalChecks.Add("Из-за поддержки старых версий Android приложению может быть виден список программ в этом профиле.");
            else if (signals.Contains(PackageLookup) && !vpnLookup)
                result.AdditionalChecks.Add("Проверка, установлено ли конкретное приложение.");
        }

        if (vpnLookup) checks.Add("установлено ли конкретное VPN-приложение");
        if (signals.Contains(VpnTransport)) checks.Add("идёт ли соединение через VPN");
        var search = signals.Contains(VpnServiceLookup);
        if (!search && signals.Contains(QueriesVpnServices))
            Add(Topic.Usage, "В приложении предусмотрен поиск VPN-сервисов.");
        if (checks.Count > 0)
        {
            var lead = search ? "Может искать VPN-приложения и проверять, " : "Может проверить, ";
            var text = lead + Join(checks.ToArray()) + ".";
            if (vpnLookup && signals.Contains(UnusualVpnLookup)) text += $" Для {purpose} это необычно.";
            Add(Topic.Usage, text);
        }
        else if (search) Add(Topic.Usage, "Может искать VPN-приложения.");

        // The manifest lists requested packages. Android reports visibility for both manifest and code targets.
        var showTargets = vpnLookup
            ? report.VpnTargetCount > 1
            : report.VpnTargetCount > 0 && report.VisibleVpnCount != report.VpnTargetCount;
        if (showTargets)
            Add(Topic.Usage, report.VpnTargetCount == 1
                ? "Для поиска указано одно VPN-приложение."
                : $"В списке для поиска — {VpnApps(report.VpnTargetCount)}.");
        if (report.VisibleVpnCount is int visible && visible > 0)
            Add(Topic.Usage, $"В этом профиле может видеть {VpnApps(visible)}.");
        if (signals.Contains(DeclaredVpnService))
            Add(Topic.Usage, "Приложение может работать как VPN. Для подключения нужно разрешение.");
        if (signals.Contains(UsageHistory) && !available("usage"))
            Add(Topic.Usage, "С вашего разрешения может узнать, какие приложения вы открывали и когда.");

        var ids = new List<string>();
        if (signals.Contains(DeviceId)) ids.Add("идентификатор телефона или SIM-карты");
        if (signals.Contains(AndroidId)) ids.Add("идентификатор Android");
        if (signals.Contains(AdvertisingId) && !available("ads-id")) ids.Add("рекламный идентификатор");
        if (ids.Count > 0)
            Add(Topic.Ads, (signals.Contains(AndroidId) ? "Может запросить " : "Может запросить у Android ") + Join(ids.ToArray()) + "." +
                (ids is ["рекламный идентификатор"] ? " По нему можно связать ваши действия в разных приложениях." : ""));
        if (signals.Contains(DeviceProfile))
            Add(Topic.Ads, "По идентификатору и характеристикам телефона приложение может узнать его при следующем запуске.");
        if (signals.Contains(Analytics))
        {
            var providers = AnalyticsProviders.Where(p => signals.Contains(p.Signal)).Select(p => p.Name).ToArray();
            Add(Topic.Ads, providers.Length == 0
                ? "Может собирать данные о том, как вы пользуетесь приложением."
                : "В коде есть обращения к " + Join(providers) + " для сбора статистики.");
        }

        var actions = new List<string>();
        if (signals.Contains(AccessibilityWindows)) actions.Add("читать содержимое окон");
        if (signals.Contains(AccessibilityGestures)) actions.Add("имитировать нажатия и прокрутку");
        if (signals.Contains(AccessibilityScreenshots)) actions.Add("делать снимки экрана");
        if (signals.Contains(AccessibilityKeys)) actions.Add("отслеживать нажатия клавиш");
        if (actions.Count > 0)
            Add(Topic.Screen, "Служба специальных возможностей может " + Join(actions.ToArray()) + ".");
        if (signals.Contains(DeclaredScreenCapture) && !available("screen-capture"))
            Add(Topic.Screen, "В приложении предусмотрена запись или трансляция экрана.");
        if (signals.Contains(DeclaredAssistantScreenAccess) && !available("assistant-screen"))
            Add(Topic.Screen, "Приложение просит разрешения читать экран в роли помощника. Android не подтвердил доступ.");

        var code = new List<string>();
        var newLoader = signals.Contains(NewCodeLoading);
        if (signals.Contains(RemoteCode))
            code.Add((newLoader ? "После обновления приложение" : "Приложение") + " может скачивать и запускать дополнительный код.");
        else if (signals.Contains(DynamicCode))
            code.Add((newLoader ? "После обновления приложение" : "Приложение") + " может запускать дополнительные модули. Их источник неизвестен.");
        else if (newLoader)
            code.Add("После обновления приложение может загружать дополнительные модули.");
        if (signals.Contains(WebBridge))
            code.Add("Страницы, открытые внутри приложения, могут использовать его функции.");
        if (code.Count > 0)
        {
            var title = !signals.Contains(WebBridge) ? "Загрузка кода"
                : code.Count == 1 ? "Веб-страницы" : "Загрузка кода и веб-страницы";
            result.Sections.Add(new(title, code));
        }

        var added = report.AddedPermissions.ToHashSet(StringComparer.Ordinal);
        var denied = report.PotentialPermissions.ToHashSet(StringComparer.Ordinal);
        var unusual = new HashSet<string>(StringComparer.Ordinal);
        var unusualRequests = new List<string>();
        void NoteRequest(PrivacySignal signal, string name, params string[] permissions)
        {
            if (!signals.Contains(signal)) return;
            var requests = permissions.Select(p => "android.permission." + p).Where(denied.Contains).ToArray();
            if (requests.Length > 0) unusual.UnionWith(requests);
            else unusualRequests.Add(name);
        }

        NoteRequest(UnusualSms, "к SMS", "READ_SMS", "RECEIVE_SMS", "SEND_SMS");
        NoteRequest(UnusualCallLog, "к журналу звонков", "READ_CALL_LOG", "WRITE_CALL_LOG");
        NoteRequest(UnusualBackgroundLocation, "к местоположению в фоновом режиме", "ACCESS_BACKGROUND_LOCATION");
        NoteRequest(UnusualContacts, "к контактам", "READ_CONTACTS", "WRITE_CONTACTS");
        if (unusualRequests.Count > 0)
            result.Sections.Add(new("Необычно для " + purpose, ["Запрос доступа " + Join(unusualRequests.ToArray()) + "."]));

        var changes = new List<string>();
        if (signals.Contains(NewVpnLookup)) changes.Add("Появилась проверка, установлено ли VPN-приложение.");
        else if (signals.Contains(NewVpnTargets)) changes.Add("В список для поиска добавлены VPN-приложения.");
        if (signals.Contains(NewAnalytics)) changes.Add("Появились обращения к новой системе аналитики.");
        if (signals.Contains(NewIdentifiers)) changes.Add("Появились новые запросы идентификаторов.");
        if (signals.Contains(NewPackageInventory))
        {
            changes.Add("Приложение запросило доступ к списку установленных программ.");
            added.Remove("android.permission.QUERY_ALL_PACKAGES");
        }
        if (denied.Count > 0)
        {
            string NewRequest(string permission) => added.Contains(permission) ? " (новый запрос)" : "";
            var requests = new List<string>();
            if (unusual.Count > 0)
                requests.Add("Необычно для " + purpose + " — " + PermissionList(unusual, NewRequest, false) + ".");
            denied.ExceptWith(unusual);
            if (denied.Count > 0) requests.Add(PermissionList(denied, NewRequest) + ".");
            result.Sections.Add(new("Доступ запрошен, но не выдан", requests));
            added.ExceptWith(unusual);
        }
        added.ExceptWith(denied);
        if (added.Count > 0) changes.Add("Новые запросы — " + PermissionList(added, _ => "", false) + ".");
        if (report.RemovedPermissions.Length > 0)
            changes.Add("Удалённые запросы — " + PermissionList(report.RemovedPermissions, _ => "", false) + ".");
        if (changes.Count > 0) result.Sections.Add(new("После обновления", changes));
        AddOtherChecks(signals, result.AdditionalChecks);
        if (report.Coverage is { NativeFiles: > 0 } coverage)
            result.Sections.Add(new("Встроенные библиотеки", LibraryDetails(coverage)));
        return result;
    }

    private static void AddOtherChecks(HashSet<PrivacySignal> signals, List<string> details)
    {
        if (signals.Contains(ClipboardRead)) details.Add("Чтение буфера обмена.");
        if (signals.Contains(KeyboardLookup)) details.Add("Проверка, какая клавиатура выбрана.");
        if (signals.Contains(AccessibilityLookup)) details.Add("Запрос списка включённых служб специальных возможностей.");
        if (signals.Contains(DeveloperSettings)) details.Add("Проверка, включён ли режим разработчика.");
        var network = new List<string>();
        if (signals.Contains(WifiIdentity)) network.Add("сведений о сети Wi-Fi");
        if (signals.Contains(ProxyLookup)) network.Add("настроек прокси");
        if (network.Count > 0)
            details.Add("Запрос " + Join(network.ToArray()) + "." +
                (signals.Contains(NetworkChecks) ? " В той же части кода проверяется подключение через VPN." : ""));
        if (signals.Contains(DeviceCharacteristics) && !signals.Contains(DeviceProfile))
            details.Add("Запрос характеристик телефона.");
    }

    private static List<string> LibraryDetails(ApkCodeCoverage coverage)
    {
        if (coverage.NativeInspected == 0)
            return ["Не удалось узнать, какие функции есть в библиотеках."];
        var complete = coverage.NativeInspected - coverage.NativePartial;
        var details = new List<string>();
        if (complete == 0)
            details.Add("Списки функций прочитаны лишь частично. Код библиотек не проверялся.");
        else if (complete < coverage.NativeFiles)
        {
            var noun = coverage.NativeFiles % 10 == 1 && coverage.NativeFiles % 100 != 11 ? "библиотеки" : "библиотек";
            details.Add($"Проверены только списки функций у {complete} из {coverage.NativeFiles} {noun}.");
        }
        else
            details.Add("Проверены только названия функций.");
        var functions = new List<string>();
        if (coverage.ImportsLibraryLoader) functions.Add("подключать другие библиотеки");
        if (coverage.ImportsProcessExecution) functions.Add("запускать отдельные процессы");
        if (functions.Count > 0)
            details.Add("Некоторые функции позволяют " + Join(functions.ToArray()) + ". Неизвестно, используются ли они.");
        return details;
    }

    public static string Coverage(AppPrivacyReport? report, bool unknownPermissions)
    {
        var missing = new List<string>();
        if (unknownPermissions) missing.Add("некоторые разрешения");
        if (report?.ManifestState is ApkCheckState.Partial or ApkCheckState.LimitReached or ApkCheckState.Unavailable)
            missing.Add("настройки приложения");
        if (report is { CodeState: ApkCheckState.Partial, Coverage: null }) missing.Add("часть кода");
        if (report is { CodeState: ApkCheckState.Unavailable, Coverage: null }) missing.Add("код приложения");
        var status = missing.Count > 0 ? "Не удалось проверить " + Join(missing.ToArray()) + "." : "";
        var reason = report?.Coverage is { } coverage ? CodeDetails(coverage) : report?.CodeState switch
        {
            ApkCheckState.NotChecked => "Код ещё не проверен.",
            ApkCheckState.Protected => "Часть кода помечена как зашифрованная. Проверены доступные файлы.",
            ApkCheckState.LimitReached => "Код проверен частично из-за ограничения времени или размера.",
            _ => ""
        };
        return string.Join(" ", new[] { status, reason }.Where(s => s.Length > 0));
    }

    private static string CodeDetails(ApkCodeCoverage coverage)
    {
        var gaps = coverage.Gaps;
        if (coverage.HasMore)
            return $"Проверяем основной код. Прочитано {coverage.DexRead} из {coverage.DexFiles} частей.";
        if (gaps == ApkCoverageGap.None && coverage.DexRead == coverage.DexFiles && coverage.DexPartial == 0)
            return coverage.DexFiles == 0 ? "Основной код не найден."
                : "Основной код проверен.";

        var reasons = new List<string>();
        if (gaps.HasFlag(ApkCoverageGap.Encrypted)) reasons.Add("Часть кода помечена как зашифрованная.");
        if (gaps.HasFlag(ApkCoverageGap.ArchiveLimit)) reasons.Add("Архив приложения слишком большой для проверки.");
        if (gaps.HasFlag(ApkCoverageGap.CodeLimit)) reasons.Add("Часть кода не удалось проверить из-за размера файлов.");
        if (gaps.HasFlag(ApkCoverageGap.Timeout)) reasons.Add("На проверку не хватило времени.");
        if (gaps.HasFlag(ApkCoverageGap.UnsupportedDex)) reasons.Add("Формат части кода пока не поддерживается.");
        if ((gaps & (ApkCoverageGap.IncompleteDex | ApkCoverageGap.ReadError)) != 0)
            reasons.Add(coverage.DexRead == 0 ? "Не удалось прочитать основной код." : "Не удалось прочитать часть кода.");
        if (gaps.HasFlag(ApkCoverageGap.DynamicCall))
            reasons.Add("Некоторые функции приложение выбирает во время работы. Заранее проверить их не удалось.");
        if (coverage.DexRead > 0 && coverage.DexRead < coverage.DexFiles)
            reasons.Insert(0, $"Прочитано {coverage.DexRead} из {coverage.DexFiles} частей основного кода.");
        return reasons.Count == 0 ? "Основной код проверен частично." : string.Join(" ", reasons);
    }

    private static string VpnApps(int count)
    {
        var noun = (count % 100) is >= 11 and <= 14 ? "приложений" : (count % 10) switch
        {
            1 => "приложение",
            2 or 3 or 4 => "приложения",
            _ => "приложений"
        };
        return $"{count} VPN-{noun}";
    }

    private static string PermissionList(IEnumerable<string> permissions, Func<string, string> suffix, bool capitalize = true)
    {
        var labels = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in permissions.GroupBy(suffix))
        {
            var remaining = group.ToHashSet(StringComparer.Ordinal);
            void Combine(string first, string second, string label)
            {
                var left = "android.permission." + first;
                var right = "android.permission." + second;
                if (!remaining.Contains(left) || !remaining.Contains(right)) return;
                remaining.Remove(left);
                remaining.Remove(right);
                labels.Add(label + group.Key);
            }
            Combine("ACCESS_FINE_LOCATION", "ACCESS_COARSE_LOCATION", "точное и приблизительное местоположение");
            Combine("READ_CONTACTS", "WRITE_CONTACTS", "чтение и изменение контактов");
            Combine("READ_CALENDAR", "WRITE_CALENDAR", "чтение и изменение календаря");
            Combine("READ_MEDIA_IMAGES", "READ_MEDIA_VIDEO", "фотографии и видео");
            foreach (var permission in remaining) labels.Add(PermissionName(permission) + group.Key);
        }
        var names = labels.Order(StringComparer.Ordinal).ToArray();
        var text = Join(names);
        return capitalize ? Capitalize(text) : text;
    }

    private static string Capitalize(string text) => char.ToUpperInvariant(text[0]) + text[1..];

    private static string PermissionName(string permission) =>
        PermissionNames.GetValueOrDefault(permission) ?? (permission switch
        {
            _ when permission.StartsWith("android.permission.health.READ_", StringComparison.Ordinal) =>
                "чтение данных о здоровье",
            _ when permission.StartsWith("android.permission.health.WRITE_", StringComparison.Ordinal) =>
                "запись данных о здоровье",
            _ => "другой доступ"
        });

    private static string Join(string[] items) => items.Length < 2 ? items[0]
        : string.Join(", ", items[..^1]) + " и " + items[^1];
}
