using Agnosia.Models;
using System.Globalization;
using static Agnosia.ViewModels.AppRiskReportTextCatalog;

namespace Agnosia.ViewModels;

public static class AppRiskReportBuilder
{
    private enum Access { Unknown, Requested, Foreground, Available }

    public static AppRiskReportViewModel Build(AppSnapshot snapshot, bool isModuleEnabled,
        bool isRefreshing, bool refreshFailed, TimeZoneInfo? zone = null)
    {
        if (!isModuleEnabled || snapshot.IsSystem) return Empty(string.Empty);
        if (!snapshot.PermissionRiskAvailable)
            return Empty(isRefreshing ? "Проверяем доступы приложения…"
                : refreshFailed ? "Не удалось выполнить проверку" : "Оценка пока недоступна");

        var findings = snapshot.PermissionRiskFindings ?? [];
        var context = new ReportContext(findings, snapshot.PrivacyReport);
        var sections = context.BuildSections(snapshot.IsInternetBlocked, out var additionalChecks);
        var level = snapshot.PermissionRiskLevel;
        var coverage = AppRiskReportPrivacy.Coverage(snapshot.PrivacyReport,
            snapshot.PermissionRiskUnavailableChecks is { Count: > 0 });
        var status = isRefreshing
            ? snapshot.PrivacyReport?.Coverage?.HasMore == true ? coverage
                : snapshot.PrivacyReport?.CodeState == ApkCheckState.NotChecked ? "Проверяем код…" : "Обновляем оценку…"
            : refreshFailed ? ("Не удалось обновить оценку. Показаны данные предыдущей проверки. " + coverage).TrimEnd()
            : coverage;
        // A summary should add information, not repeat the first two paragraphs.
        var checkedWithoutFindings = !refreshFailed && !isRefreshing && level == AppPermissionRiskLevel.Safe &&
            snapshot.PrivacyReport is { CodeState: ApkCheckState.Checked, ManifestState: ApkCheckState.Checked }
            && snapshot.PermissionRiskUnavailableChecks is not { Count: > 0 };
        var summary = sections.Count > 0 ? context.ExplainRisk(level)
            : status.Length > 0 && !checkedWithoutFindings ? string.Empty
            : level != AppPermissionRiskLevel.Safe ? "Для этой оценки пока нет подробного описания."
            : "Признаков повышенного риска не найдено.";

        return new(level, level switch
        {
            AppPermissionRiskLevel.Critical => "Критический риск",
            AppPermissionRiskLevel.Dangerous => "Повышенный риск",
            _ => findings.Count > 0 ? "Низкий риск" : string.Empty
        }, snapshot.PermissionRiskEvaluatedAtUtc is { } timestamp
            ? "Проверено " + TimeZoneInfo.ConvertTime(timestamp, zone ?? TimeZoneInfo.Local).ToString("dd.MM.yy HH:mm", CultureInfo.InvariantCulture)
            : string.Empty,
            summary, sections,
            status,
            snapshot.IsInternetBlocked ? "Для приложения включена блокировка интернета" : string.Empty)
        {
            AdditionalChecks = additionalChecks,
            SourceFindings = findings.ToArray(),
            MeaningIds = context.MeaningIds
        };
    }

    private static AppRiskReportViewModel Empty(string status) =>
        new(AppPermissionRiskLevel.Safe, string.Empty, string.Empty, string.Empty, [], status, string.Empty);

    private sealed class ReportContext
    {
        private readonly IReadOnlyList<AppPermissionRiskFinding> _findings;
        private readonly AppPrivacyReport? _privacy;
        private readonly Dictionary<string, AppPermissionRiskEvidence[]> _evidence;
        private readonly Dictionary<string, List<AppPermissionRiskFinding>> _sources = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Access> _access = new(StringComparer.Ordinal);
        private readonly List<(Topic Topic, string[] Ids, AppPermissionRiskLevel Level)> _topics;

        public IReadOnlyList<string> MeaningIds => _sources.Keys.Order(StringComparer.Ordinal).ToArray();

        public ReportContext(IReadOnlyList<AppPermissionRiskFinding> findings, AppPrivacyReport? privacy)
        {
            _privacy = privacy;
            _findings = findings;
            _evidence = findings.SelectMany(f => f.Evidence).GroupBy(e => e.SignalId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Distinct().ToArray(), StringComparer.Ordinal);
            foreach (var finding in findings)
            {
                if (!Rules.TryGetValue(finding.RuleId, out var rule)) continue;
                foreach (var id in GetMeanings(finding, rule))
                {
                    if (!_sources.TryGetValue(id, out var sources)) _sources[id] = sources = [];
                    sources.Add(finding);
                }
            }
            foreach (var id in _sources.Keys) _access[id] = Evaluate(Meanings[id]);
            RequireUnderlyingAccess("location-background", "location-fine", "location-coarse");
            RequireHealthDataAccess();
            RequireUnderlyingAccess("body-background", "body-sensors");
            var visible = Meanings.Keys.Where(_sources.ContainsKey)
                .Where(id => _access[id] != Access.Requested || privacy is null ||
                             !Meanings[id].Signals.Any(name => privacy.PotentialPermissions.Contains(Signal(name))))
                .Where(id => id != "accessibility" || !Available(id) ||
                             privacy?.Signals.Any(s => s is PrivacySignal.AccessibilityGestures or
                                 PrivacySignal.AccessibilityKeys or PrivacySignal.AccessibilityScreenshots or
                                 PrivacySignal.AccessibilityWindows) != true)
                .Where(id => id != "location-coarse" || !Available("location-fine") || !Available(id))
                .Where(id => id != "health-read" || !_access.TryGetValue("health-history", out var history) || history != _access[id]);
            _topics = visible.GroupBy(id => Meanings[id].Topic)
                .Select(g => (Topic: g.Key, Ids: g.ToArray(), Level: g.SelectMany(id => _sources[id]).Max(f => f.RuleLevel)))
                .OrderByDescending(g => g.Level).ThenBy(g => g.Topic).ToList();
        }

        private static IEnumerable<string> GetMeanings(AppPermissionRiskFinding finding, Rule rule)
        {
            foreach (var id in rule.Meanings) yield return id;
            if (!rule.Meanings.Contains("health-read")) yield break;
            // The engine's health-read prefix includes these conditions even offline.
            foreach (var (signal, id) in new[]
            {
                ("health.READ_HEALTH_DATA_IN_BACKGROUND", "health-background"),
                ("health.READ_HEALTH_DATA_HISTORY", "health-history")
            })
                if (!rule.Meanings.Contains(id) && finding.Evidence.Any(e => e.SignalId == Signal(signal))) yield return id;
        }

        public IReadOnlyList<AppRiskReportSectionViewModel> BuildSections(bool internetBlocked,
            out IReadOnlyList<string> additionalChecks)
        {
            var sections = new List<AppRiskReportSectionViewModel>();
            var privacy = AppRiskReportPrivacy.Build(_privacy, Available);
            additionalChecks = privacy.AdditionalChecks;
            var transfers = new List<string>();
            List<string>? transferSection = null;
            foreach (var (topic, ids, _) in _topics)
            {
                var sentences = new List<string>();
                var blockedLan = internetBlocked && ids.Any(id => (id is "lan-16" or "lan-17") && Available(id));
                var visible = blockedLan ? ids.Where(id => id is not ("lan-16" or "lan-17")) : ids;
                foreach (var group in visible.GroupBy(id => _access[id]))
                {
                    var actions = group.Where(id => group.Key != Access.Available ||
                                                    Meanings[id].ConfirmedText is null).ToArray();
                    if (actions.Length > 0) sentences.Add(RenderParagraph(group.Key, actions));
                    if (group.Key == Access.Available)
                        sentences.AddRange(group.Select(id => Meanings[id].ConfirmedText).OfType<string>());
                }
                if (blockedLan)
                    sentences.Add("После снятия блокировки интернета приложение сможет связываться с устройствами в той же сети.");
                if (privacy.Topics.Remove(topic, out var details)) sentences.AddRange(details);
                AddCombinationConsequences(topic, sentences);
                var count = transfers.Count;
                AddTransfers(ids, sentences, transfers, internetBlocked);
                if (transfers.Count > count) transferSection = count == 0 ? sentences : null;
                sections.Add(new(Title(topic, ids), sentences));
            }
            foreach (var (topic, details) in privacy.Topics)
                sections.Add(new(Title(topic, []), details));
            if (transfers.Count > 0)
            {
                if (transfers.Contains("содержимое SMS") && transfers.Remove("содержимое новых SMS"))
                    transfers[transfers.IndexOf("содержимое SMS")] = "сохранённые и новые SMS";
                var lead = internetBlocked ? "Если снять блокировку интернета, приложение сможет передавать "
                    : "Приложение может отправлять через интернет ";
                var items = transfers.Distinct(StringComparer.Ordinal).ToArray();
                var text = items.Length > 4 ? lead.TrimEnd() + "\n• " + string.Join("\n• ", items)
                    : lead + Join(items) + ".";
                if (!internetBlocked && items is ["записи с микрофона"])
                    text = "Записи можно отправлять через интернет.";
                if (transferSection is not null) transferSection.Add(text);
                else sections.Add(new("Передача данных", [text]));
            }
            var conditions = BuildConditions();
            if (conditions.Count > 0) sections.Add(new("Работа в фоне", conditions));
            if (_findings.Any(f => !Rules.ContainsKey(f.RuleId)))
                sections.Add(new("Другие возможности", ["Есть и другие признаки риска. Их описание пока недоступно."]));
            sections.AddRange(privacy.Sections);
            return sections;
        }

        private string RenderParagraph(Access state, string[] ids)
        {
            if (state == Access.Available && ids is ["inventory"])
                return "Приложению доступен список установленных программ в этом профиле.";
            var actions = CombineActions(ids);
            var lead = state switch
            {
                Access.Unknown => "Не удалось проверить, может ли приложение",
                Access.Requested => "Приложение запрашивает разрешение",
                Access.Foreground when actions.Count > 1 => "Только во время использования приложение может",
                _ => "Может"
            };
            var list = actions.Count > 2 || actions.Count == 2 &&
                actions.Any(text => text.Length > 60 || text.Contains(',') || text.Contains(" и ", StringComparison.Ordinal));
            var text = list
                ? (state == Access.Available ? "Разрешено" : lead) + "\n• " + string.Join("\n• ", actions)
                : lead + " " + Join(actions) + (state == Access.Foreground && actions.Count == 1
                    ? " только во время использования приложения." : ".");
            if (state is Access.Available or Access.Foreground)
                foreach (var consequence in ids.Select(id => Meanings[id].Consequence).Where(s => s.Length > 0).Distinct())
                    text += (list ? "\n" : " ") + consequence;
            return text;
        }

        // Only merge actions with the same access state. In particular, a granted
        // foreground permission must never imply a granted background permission.
        private List<string> CombineActions(string[] ids)
        {
            var remaining = ids.ToHashSet(StringComparer.Ordinal);
            var phrases = new List<string>();
            void Pair(string left, string right, string phrase)
            {
                if (!remaining.Contains(left) || !remaining.Contains(right)) return;
                remaining.Remove(left);
                remaining.Remove(right);
                phrases.Add(phrase);
            }
            Pair("microphone", "camera", "записывать звук с микрофона и снимать на камеру");
            Pair("location-fine", "location-background", "определять точное местоположение, даже когда приложение не открыто");
            Pair("location-coarse", "location-background", "определять приблизительное местоположение, даже когда приложение не открыто");
            Pair("call-read", "call-write", "читать журнал звонков, изменять и удалять записи в нём");
            Pair("contacts-read", "contacts-write", "читать, изменять и удалять контакты");
            Pair("calendar-read", "calendar-write", "читать, создавать, изменять и удалять события календаря");
            Pair("sms-read", "sms-receive", "читать сохранённые SMS и получать новые");
            Pair("photos", "videos", "просматривать фотографии и видеозаписи");
            Pair("inventory", "usage", "узнавать, какие приложения установлены в этом профиле и когда вы ими пользуетесь");
            Pair("ranging", "uwb", "точно измерять расстояние до устройств поблизости, в том числе с помощью UWB");
            Pair("body-sensors", "body-background", "получать показания датчиков здоровья, даже когда приложение не открыто");
            if (remaining.Contains("health-background") && GetHealthDataStates().All(state => state == Access.Available))
            {
                Pair("health-history", "health-background", "читать историю записей о здоровье, даже когда приложение не открыто");
                Pair("health-read", "health-background", "читать записи о здоровье, даже когда приложение не открыто");
            }
            phrases.AddRange(ids.Where(remaining.Contains).Select(Action));
            return phrases;
        }

        private string Action(string id)
        {
            if (id == "health-background" && _access[id] == Access.Available
                && GetHealthDataStates().Any(state => state != Access.Available))
                return "читать часть записей о здоровье, когда приложение не открыто";
            if (id == "selected-media" && Available("files-all"))
                return "читать выбранные вами фотографии и видео";
            if (id == "media-location")
            {
                if (_sources.ContainsKey("photos") && !_sources.ContainsKey("videos") && !_sources.ContainsKey("files-all") && !_sources.ContainsKey("files-legacy"))
                    return "узнавать место съёмки из доступных ему фотографий";
                if (_sources.ContainsKey("videos") && !_sources.ContainsKey("photos") && !_sources.ContainsKey("files-all") && !_sources.ContainsKey("files-legacy"))
                    return "узнавать место съёмки из доступных ему видео";
            }
            return Meanings[id].Action;
        }

        private void RequireUnderlyingAccess(string condition, params ReadOnlySpan<string> underlying)
        {
            if (!_access.ContainsKey(condition)) return;
            foreach (var id in underlying)
                if (_access.TryGetValue(id, out var state) && state == Access.Available) return;
            _access[condition] = Access.Requested;
        }

        private void RequireHealthDataAccess()
        {
            if (_access.ContainsKey("health-background") && !GetHealthDataStates().Contains(Access.Available))
                _access["health-background"] = Access.Requested;
            // History changes the date range; it does not require background access.
            if (_access.TryGetValue("health-history", out var history))
                _access["health-history"] = (Access)Math.Min((int)history,
                    (int)_access.GetValueOrDefault("health-read", Access.Requested));
        }

        private IEnumerable<Access> GetHealthDataStates() =>
            _sources.TryGetValue("health-read", out var sources)
                ? sources.SelectMany(f => f.Evidence).Select(e => e.SignalId)
                    .Where(s => s.StartsWith("android.permission.health.READ_", StringComparison.Ordinal)
                        && s is not "android.permission.health.READ_HEALTH_DATA_IN_BACKGROUND"
                            and not "android.permission.health.READ_HEALTH_DATA_HISTORY")
                    .Distinct(StringComparer.Ordinal).Select(s => EvaluateSignal(s))
                : [];

        private Access Evaluate(Meaning meaning)
        {
            var required = meaning.Signals.Select(Signal).ToArray();
            if (meaning.Prefix)
            {
                // Health background/history are conditions, not readable health data types.
                required = _sources[meaning.Id].SelectMany(f => f.Evidence).Select(e => e.SignalId)
                    .Where(s => required.Any(prefix => s.StartsWith(prefix, StringComparison.Ordinal)))
                    .Where(s => s is not "android.permission.health.READ_HEALTH_DATA_IN_BACKGROUND"
                        and not "android.permission.health.READ_HEALTH_DATA_HISTORY")
                    .Distinct(StringComparer.Ordinal).ToArray();
            }
            if (required.Length == 0) return Access.Requested;
            var states = required.Select(s => EvaluateSignal(s, meaning.DeclaredAvailable)).ToArray();
            if (states.Contains(Access.Requested)) return Access.Requested;
            if (states.Contains(Access.Unknown)) return Access.Unknown;
            return states.Contains(Access.Foreground) ? Access.Foreground : Access.Available;
        }

        private Access EvaluateSignal(string signal, bool declaredAvailable = false)
        {
            if (!_evidence.TryGetValue(signal, out var entries) || entries.Length == 0) return Access.Requested;
            if (entries.Any(e => e.State is AppPermissionRiskEvidenceState.Denied or AppPermissionRiskEvidenceState.Disabled))
                return Access.Requested;
            if (entries.Any(e => e.State == AppPermissionRiskEvidenceState.Unknown)) return Access.Unknown;
            if (entries.Any(e => e.State == AppPermissionRiskEvidenceState.Declared && !declaredAvailable)) return Access.Requested;
            return entries.Any(e => e.State == AppPermissionRiskEvidenceState.ForegroundOnly) ? Access.Foreground : Access.Available;
        }

        private bool Available(string id) => _access.TryGetValue(id, out var state) && state is Access.Foreground or Access.Available;

        public string ExplainRisk(AppPermissionRiskLevel level)
        {
            if (level == AppPermissionRiskLevel.Safe) return string.Empty;
            // A critical permission combination always outranks a static hint from the APK.
            if (level == AppPermissionRiskLevel.Dangerous && _privacy is { } report)
            {
                var signals = report.Signals;
                if (signals.Contains(PrivacySignal.RemoteCode))
                    return "Приложение может запускать код из интернета.";
                if (!Available("inventory"))
                {
                    if (signals.Contains(PrivacySignal.InventoryWithIdentifier))
                        return "Одна и та же функция может запросить список приложений и идентификатор.";
                    if (signals.Contains(PrivacySignal.VpnLookup))
                        return "Причина — поиск конкретного VPN-приложения.";
                }
            }

            var reasons = new List<string>(2);
            foreach (var (topic, ids, severity) in _topics)
            {
                if (level == AppPermissionRiskLevel.Critical && severity != level) continue;
                var active = ids.Where(id => Available(id) && _sources[id].Any(f => f.RuleLevel == severity)).ToArray();
                if (active.Length == 0) continue;
                reasons.Add(Reason(topic, active));
                if (reasons.Count == 2 || severity == level) break;
            }
            return reasons.Count == 0 ? string.Empty :
                (reasons.Count == 1 ? "Причина — " : "Причины — ") + Join(reasons.ToArray()) + ".";
        }

        private static string Reason(Topic topic, string[] active)
        {
            bool Has(string id) => active.Contains(id);
            return topic switch
            {
                Topic.Location when Has("location-background") => "доступ к местоположению в фоне",
                Topic.Location => "доступ к местоположению",
                Topic.Usage when Has("usage") && Has("inventory") => "доступ к списку приложений и истории их использования",
                Topic.Usage when Has("inventory") => "доступ к списку приложений",
                Topic.Usage => "доступ к истории использования приложений",
                Topic.Screen when Has("overlay") && Has("notifications") => "чтение уведомлений и показ окон поверх приложений",
                Topic.Screen when Has("overlay") && Has("accessibility") => "доступ к специальным возможностям и показ окон поверх приложений",
                Topic.Screen when Has("screen-capture") => "доступ к изображению экрана",
                Topic.Screen when Has("accessibility") => "доступ к специальным возможностям",
                Topic.Screen when Has("notifications") => "чтение уведомлений других приложений",
                Topic.Screen when Has("overlay") => "показ окон поверх приложений",
                Topic.Messages when Has("sms-read") => "доступ к сохранённым SMS",
                Topic.Messages when Has("sms-receive") => "доступ к новым SMS",
                Topic.Calls when Has("call-read") => "доступ к журналу звонков",
                Topic.Recording when Has("microphone") && Has("camera") => "доступ к микрофону и камере",
                Topic.Recording => Has("microphone") ? "доступ к микрофону" : "доступ к камере",
                Topic.Contacts when Has("contacts-read") => "доступ к контактам",
                Topic.Files when Has("files-all") => "широкий доступ к файлам",
                Topic.Device when Has("vpn") => "управление VPN-подключением",
                _ => "возможность " + Meanings[active[0]].Action
            };
        }

        private void AddCombinationConsequences(Topic topic, List<string> sentences)
        {
            if (topic == Topic.Contacts && Available("contacts-read") && Available("accounts") && Available("phone-number"))
                sentences.Add("Это позволяет связывать ваши контакты с аккаунтами и номером телефона.");
            if (topic != Topic.Screen) return;
            if (Available("overlay") && (Available("accessibility") || Available("notifications")))
                sentences.Add("Такие окна можно принять за окна другого приложения.");
        }

        private void AddTransfers(string[] ids, List<string> sentences, List<string> transfers, bool internetBlocked)
        {
            var transferIds = ids.Contains("health-history") && _sources.ContainsKey("health-read") ? ids.Append("health-read") : ids;
            var objects = transferIds.Where(Available).Where(id => Meanings[id].TransferObject is not null)
                .Where(id => _sources[id].Any(f => Rules[f.RuleId].Internet &&
                    f.Evidence.Any(e => e.SignalId == Signal("INTERNET"))) &&
                    EvaluateSignal(Signal("INTERNET"), true) == Access.Available)
                .Select(id => Meanings[id].TransferObject!).Distinct(StringComparer.Ordinal).ToArray();
            transfers.AddRange(objects);
            if (!ids.Contains("screen-capture") || !Available("screen-capture")) return;
            var channels = _sources["screen-capture"].Where(f => Rules[f.RuleId].ScreenChannels)
                .SelectMany(f => f.Evidence).Select(e => e.SignalId).ToHashSet(StringComparer.Ordinal);
            bool Has(string name, bool declared = false) => channels.Contains(Signal(name)) &&
                EvaluateSignal(Signal(name), declared) == Access.Available;
            var routes = new List<string>();
            if (Has("INTERNET", true)) transfers.Add("изображение экрана");
            if (Has("ACCESS_LOCAL_NETWORK"))
                routes.Add(internetBlocked ? "устройствам в той же сети после снятия блокировки интернета"
                    : "другим устройствам в той же сети");
            if (Has("BLUETOOTH_CONNECT")) routes.Add("подключённым устройствам Bluetooth");
            if (Has("NFC", true)) routes.Add("устройству рядом с телефоном по NFC");
            if (Has("SEND_SMS")) routes.Add("по SMS");
            if (routes.Count > 0)
                sentences.Add("Данные с экрана могут передаваться " + Join(routes) + ".");
            if (Has("MANAGE_EXTERNAL_STORAGE") || Has("WRITE_EXTERNAL_STORAGE"))
                sentences.Add("Изображение экрана можно сохранять в общих файлах на телефоне.");
            if (Has("SEND_SMS") && !Available("sms-send"))
                sentences.Add("За отправку SMS оператор может списать деньги.");
        }

        private IReadOnlyList<string> BuildConditions()
        {
            var result = new List<string>();
            AddCondition("RECEIVE_BOOT_COMPLETED", true,
                "Может запускаться после включения телефона.",
                "Просит разрешения запускаться после включения телефона.");
            AddCondition("REQUEST_IGNORE_BATTERY_OPTIMIZATIONS", false,
                "Для приложения отключена оптимизация расхода батареи.",
                "Просит не ограничивать работу в фоне для экономии батареи.");

            var actions = new List<string>();
            foreach (var (id, service, action) in new[]
            {
                ("microphone", "microphone", "запись звука"),
                ("camera", "camera", "съёмку на камеру"),
                ("location-fine", "location", "определение местоположения"),
                ("location-coarse", "location", "определение местоположения")
            })
            {
                if (!_sources.TryGetValue(id, out var sources)) continue;
                if (sources.Any(f => f.Evidence.Any(e => e.SignalId == "android.foregroundServiceType." + service &&
                    e.State is not AppPermissionRiskEvidenceState.Denied and not AppPermissionRiskEvidenceState.Disabled)))
                {
                    // A declared service type is a request, not proof of a running service.
                    if (!actions.Contains(action, StringComparer.Ordinal)) actions.Add(action);
                }
            }
            if (actions.Count > 0)
                result.Add("Приложение поддерживает " + Join(actions) + ", когда вы переходите в другие приложения.");
            else if (_sources.TryGetValue("usage", out var usage) && usage.Any(f => f.Evidence.Any(e =>
                    e.SignalId == Signal("FOREGROUND_SERVICE"))) && EvaluateSignal(Signal("FOREGROUND_SERVICE"), true) == Access.Available)
                result.Add("Может продолжать работу, когда вы переходите в другие приложения.");
            return result;

            void AddCondition(string permission, bool declaredAvailable, string confirmed, string requested)
            {
                var signal = Signal(permission);
                if (!_findings.Any(f => Rules.ContainsKey(f.RuleId) && f.Evidence.Any(e => e.SignalId == signal))) return;
                var text = EvaluateSignal(signal, declaredAvailable) == Access.Available ? confirmed : requested;
                result.Add(text);
            }
        }

        private string Title(Topic topic, string[] ids) => topic switch
        {
            Topic.Location => "Местоположение", Topic.Calls => "Звонки", Topic.Messages => "Сообщения",
            Topic.Contacts => ids.Contains("accounts") ? "Контакты и аккаунты" : "Контакты",
            Topic.Calendar => "Календарь",
            Topic.Recording => ids.Contains("microphone") && ids.Contains("camera") ? "Микрофон и камера"
                : ids.Contains("microphone") ? "Микрофон" : "Камера",
            Topic.Screen => "Экран и уведомления", Topic.Files => FileTitle(ids),
            Topic.Health => "Здоровье и активность",
            Topic.Usage => _privacy is { } report && (report.VpnTargetCount > 0 || report.Signals.Any(s =>
                s is PrivacySignal.VpnLookup or PrivacySignal.VpnTransport or PrivacySignal.QueriesVpnServices or
                    PrivacySignal.VpnServiceLookup or PrivacySignal.DeclaredVpnService))
                ? "Приложения и VPN" : "Другие приложения",
            Topic.Ads => _privacy?.Signals.Any(s => s is PrivacySignal.DeviceId or PrivacySignal.AndroidId) == true ? "Данные об устройстве"
                : _privacy?.Signals.Contains(PrivacySignal.Analytics) == true
                    ? ids.Length == 0 && !_privacy.Signals.Contains(PrivacySignal.AdvertisingId)
                        ? "Статистика использования" : "Аналитика и реклама"
                    : "Реклама",
            Topic.Nearby => "Устройства поблизости", _ => "Управление телефоном"
        };

        private static string FileTitle(string[] ids)
        {
            if (ids.Any(id => id is "files-all" or "files-legacy" or "files-write")) return "Файлы";
            if (ids.Contains("audio"))
            {
                var photos = ids.Contains("photos") || ids.Contains("selected-media");
                var videos = ids.Contains("videos") || ids.Contains("selected-media");
                return (photos, videos) switch
                {
                    (true, true) => "Фотографии, видео и аудио", (true, false) => "Фотографии и аудио",
                    (false, true) => "Видео и аудио", _ => "Аудиофайлы"
                };
            }
            if (ids.Contains("selected-media") || ids.Contains("photos") && ids.Contains("videos")) return "Фотографии и видео";
            return ids.Contains("photos") ? "Фотографии" : "Видеозаписи";
        }
    }

    private static string Signal(string name) => name.StartsWith("android.", StringComparison.Ordinal) ||
        name.StartsWith("com.", StringComparison.Ordinal) ? name : "android.permission." + name;

    private static string Join(IEnumerable<string> items)
    {
        var list = items.ToArray();
        return list.Length < 2 ? list.FirstOrDefault() ?? string.Empty
            : string.Join(", ", list[..^1]) + " и " + list[^1];
    }
}
