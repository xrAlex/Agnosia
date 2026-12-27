using Agnosia.Models;
using Agnosia.ViewModels;
using Xunit;
using static Agnosia.Unit.ViewModels.AppRiskReportBuilderTests;

namespace Agnosia.Unit.ViewModels;

public sealed class AppRiskReportPrivacyTests
{
    private static AppRiskReportViewModel Report(params PrivacySignal[] signals) =>
        AppRiskReportBuilder.Build(Snapshot() with
        {
            PrivacyReport = new() { Signals = signals, CodeState = ApkCheckState.Checked }
        }, true, false, false);

    [Fact]
    public void One_package_lookup_does_not_imply_a_list_or_guess_why_it_was_checked()
    {
        var lookup = Report(PrivacySignal.PackageLookup);
        Assert.Empty(lookup.Sections);
        Assert.Equal("Проверка, установлено ли конкретное приложение.", Assert.Single(lookup.AdditionalChecks));
        var list = Report(PrivacySignal.PackageLookup, PrivacySignal.PackageList);
        Assert.Equal("Может запросить у Android список установленных приложений.", Body(list));
        Assert.Empty(list.AdditionalChecks);
        var connection = Report(PrivacySignal.PackageLookup, PrivacySignal.VpnTransport);
        Assert.Equal("Может проверить, идёт ли соединение через VPN.",
            Assert.Single(Assert.Single(connection.Sections).Paragraphs));
        Assert.Single(connection.AdditionalChecks);
    }

    [Fact]
    public void Additional_code_checks_are_optional_and_do_not_imply_active_monitoring()
    {
        var report = Report(PrivacySignal.ClipboardRead, PrivacySignal.KeyboardLookup,
            PrivacySignal.AccessibilityLookup, PrivacySignal.DeveloperSettings, PrivacySignal.ProxyLookup,
            PrivacySignal.WifiIdentity, PrivacySignal.DeviceCharacteristics, PrivacySignal.ClipboardRead);
        Assert.Empty(report.Sections);
        Assert.True(report.HasAdditionalChecks);
        Assert.Equal(6, report.AdditionalChecks.Count);
        var text = string.Join(" ", report.AdditionalChecks);
        foreach (var item in new[] { "буфера обмена", "клавиатура", "специальных возможностей", "режим разработчика", "Wi-Fi", "прокси", "характеристик" })
            Assert.Contains(item, text);
        Assert.DoesNotContain("VPN", text);
        Assert.DoesNotContain("следит", text);
    }

    [Fact]
    public void Known_providers_are_listed_once_and_android_id_is_not_a_sim_identifier()
    {
        var report = Report(PrivacySignal.Analytics, PrivacySignal.Firebase, PrivacySignal.Firebase,
            PrivacySignal.AppsFlyer, PrivacySignal.Adjust, PrivacySignal.AppMetrica, PrivacySignal.MyTracker,
            PrivacySignal.Amplitude, PrivacySignal.Mixpanel, PrivacySignal.AndroidId);
        var text = Body(report);
        Assert.Contains("Firebase Analytics, AppsFlyer, Adjust, AppMetrica, MyTracker, Amplitude и Mixpanel", text);
        Assert.Contains("идентификатор Android", text);
        Assert.DoesNotContain("SIM", text);
        Assert.DoesNotContain("передаёт", text);
    }

    [Fact]
    public void Summary_uses_only_contributing_signals_and_prioritizes_critical_access()
    {
        var privacy = new AppPrivacyReport { Signals = [PrivacySignal.VpnLookup] };
        var snapshot = Snapshot() with { PrivacyReport = privacy, PermissionRiskLevel = AppPermissionRiskLevel.Dangerous };
        var direct = AppRiskReportBuilder.Build(snapshot, true, false, false);
        Assert.Contains("VPN", direct.Summary);
        var broad = Snapshot(Finding("SU-PROF-INVENTORY-01", "QUERY_ALL_PACKAGES")) with { PrivacyReport = privacy };
        Assert.DoesNotContain("VPN", AppRiskReportBuilder.Build(broad, true, false, false).Summary);
        var critical = Snapshot(Finding("CR-SMS-READ-01", "READ_SMS", "INTERNET")) with { PrivacyReport = privacy };
        Assert.Contains("SMS", AppRiskReportBuilder.Build(critical, true, false, false).Summary);
        var together = snapshot with { PrivacyReport = new() { Signals = [PrivacySignal.InventoryWithIdentifier,
            PrivacySignal.PackageList, PrivacySignal.AndroidId] } };
        Assert.Contains("список приложений", AppRiskReportBuilder.Build(together, true, false, false).Summary);
    }

    [Fact]
    public void Update_mentions_only_material_changes_and_merges_repeated_vpn_notices()
    {
        var snapshot = Snapshot() with { PrivacyReport = new()
        {
            Signals = [PrivacySignal.NewIdentifiers, PrivacySignal.NewVpnLookup, PrivacySignal.NewVpnTargets,
                PrivacySignal.NewAnalytics, PrivacySignal.UnusualContacts],
            RemovedPermissions = ["android.permission.CAMERA"],
            PotentialPermissions = ["android.permission.READ_CONTACTS"],
            Category = PrivacyCategory.Calculator
        } };
        var report = AppRiskReportBuilder.Build(snapshot, true, false, false);
        Assert.Contains("Необычно для калькулятора — чтение контактов", Body(report));
        var changes = Assert.Single(report.Sections, s => s.Title == "После обновления");
        Assert.Single(changes.Paragraphs, p => p.Contains("VPN"));
        Assert.Contains(changes.Paragraphs, p => p.Contains("идентификатор"));
        Assert.Contains(changes.Paragraphs, p => p.Contains("аналитики"));
        Assert.Contains(changes.Paragraphs, p => p.Contains("камера"));
        Assert.DoesNotContain("android.permission", Body(report));
    }

    [Fact]
    public void A_vpn_search_and_a_connection_check_are_distinct_and_do_not_repeat_the_declaration()
    {
        var report = Report(PrivacySignal.VpnServiceLookup, PrivacySignal.QueriesVpnServices,
            PrivacySignal.VpnTransport);
        Assert.Equal("Может искать VPN-приложения и проверять, идёт ли соединение через VPN.",
            Assert.Single(Assert.Single(report.Sections).Paragraphs));
        var connection = Report(PrivacySignal.VpnTransport);
        Assert.Equal("Может проверить, идёт ли соединение через VPN.", Body(connection));
    }

    [Fact]
    public void Analytics_alone_does_not_imply_ads_and_a_loader_does_not_imply_a_download()
    {
        var analytics = Assert.Single(Report(PrivacySignal.Analytics).Sections);
        Assert.Equal("Статистика использования", analytics.Title);
        Assert.Equal("Может собирать данные о том, как вы пользуетесь приложением.",
            Assert.Single(analytics.Paragraphs));
        var modules = Body(Report(PrivacySignal.DynamicCode));
        Assert.Contains("Их источник неизвестен.", modules);
        Assert.DoesNotContain("скачивать", modules);
    }

    [Theory]
    [InlineData(1, "1 VPN-приложение")]
    [InlineData(3, "3 VPN-приложения")]
    [InlineData(11, "11 VPN-приложений")]
    [InlineData(21, "21 VPN-приложение")]
    public void Confirmed_visibility_replaces_the_same_manifest_count(int count, string expected)
    {
        var app = Snapshot() with { PrivacyReport = new() { VpnTargetCount = count, VisibleVpnCount = count } };
        var section = Assert.Single(AppRiskReportBuilder.Build(app, true, false, false).Sections);
        Assert.Equal($"В этом профиле может видеть {expected}.", Assert.Single(section.Paragraphs));
    }

    [Fact]
    public void A_successful_scan_without_findings_keeps_the_conclusion()
    {
        var snapshot = Snapshot() with
        {
            PrivacyReport = new()
            {
                ManifestState = ApkCheckState.Checked, CodeState = ApkCheckState.Checked,
                Coverage = new() { DexFiles = 2, DexRead = 2 }
            }
        };
        var report = AppRiskReportBuilder.Build(snapshot, true, false, false);
        Assert.Equal("Основной код проверен.", report.StatusText);
        Assert.Equal("Признаков повышенного риска не найдено.", report.Summary);
    }

    [Fact]
    public void Native_symbols_do_not_imply_execution_or_reduce_main_code_coverage()
    {
        var snapshot = Snapshot() with
        {
            PrivacyReport = new()
            {
                CodeState = ApkCheckState.Checked,
                Coverage = new() { DexFiles = 5, DexRead = 5, NativeFiles = 11, NativeInspected = 7,
                    NativePartial = 2, ImportsProcessExecution = true }
            }
        };
        var report = AppRiskReportBuilder.Build(snapshot, true, false, false);
        Assert.Equal("Основной код проверен.", report.StatusText);
        var section = Assert.Single(report.Sections);
        Assert.Equal("Встроенные библиотеки", section.Title);
        Assert.Contains("5 из 11", section.Paragraphs[0]);
        Assert.Contains("Неизвестно", section.Paragraphs[1]);
        Assert.Equal(AppPermissionRiskLevel.Safe, report.Level);
    }

    [Fact]
    public void Progress_and_unresolved_calls_are_explained_without_claiming_encryption()
    {
        var data = new ApkCodeCoverage { DexRead = 6, DexFiles = 17, HasMore = true };
        var review = new AppPrivacyReport { CodeState = ApkCheckState.Partial, Coverage = data };
        var snapshot = Snapshot() with { PrivacyReport = review };
        Assert.Contains("6 из 17", AppRiskReportBuilder.Build(snapshot, true, true, false).StatusText);
        var finished = snapshot with
        {
            PrivacyReport = review with { Coverage = data with { HasMore = false, DexRead = 17,
                DexPartial = 1, Gaps = ApkCoverageGap.DynamicCall } }
        };
        var text = AppRiskReportBuilder.Build(finished, true, false, false).StatusText;
        Assert.Contains("выбирает во время работы", text);
        Assert.DoesNotContain("шифр", text);
    }

    [Fact]
    public void Declaring_a_vpn_target_is_not_a_permission_prompt_or_proof_of_installation()
    {
        var app = Snapshot() with { PrivacyReport = new() { VpnTargetCount = 1, VisibleVpnCount = null } };
        var section = Assert.Single(AppRiskReportBuilder.Build(app, true, false, false).Sections);
        Assert.Equal("Для поиска указано одно VPN-приложение.", Assert.Single(section.Paragraphs));
    }

    [Fact]
    public void Inventory_and_code_signals_share_one_section_without_repeating_the_permission()
    {
        var snapshot = Snapshot(Finding("SU-PROF-INVENTORY-01", "QUERY_ALL_PACKAGES")) with
        {
            PrivacyReport = new()
            {
                CodeState = ApkCheckState.Checked,
                ManifestState = ApkCheckState.Checked,
                Signals = [PrivacySignal.PackageList, PrivacySignal.PackageLookup, PrivacySignal.VpnTransport]
            }
        };
        var report = AppRiskReportBuilder.Build(snapshot, true, false, false);
        Assert.Equal("Причина — доступ к списку приложений.", report.Summary);
        var section = Assert.Single(report.Sections);
        Assert.Equal("Приложения и VPN", section.Title);
        Assert.Equal(["Приложению доступен список установленных программ в этом профиле.",
            "Может проверить, идёт ли соединение через VPN."], section.Paragraphs);
    }

    [Fact]
    public void Location_requests_merge_only_when_both_have_the_same_update_status()
    {
        const string precise = "android.permission.ACCESS_FINE_LOCATION";
        const string approximate = "android.permission.ACCESS_COARSE_LOCATION";
        var snapshot = Snapshot() with { PrivacyReport = new() { PotentialPermissions = [precise, approximate] } };
        Assert.Equal("Точное и приблизительное местоположение.",
            Body(AppRiskReportBuilder.Build(snapshot, true, false, false)));
        var update = snapshot with { PrivacyReport = snapshot.PrivacyReport! with { AddedPermissions = [precise] } };
        var text = Body(AppRiskReportBuilder.Build(update, true, false, false));
        Assert.Contains("точное местоположение (новый запрос)", text);
        Assert.DoesNotContain("приблизительное местоположение (новый запрос)", text);
    }

    [Fact]
    public void Game_with_one_declared_vpn_and_a_direct_lookup_explains_it_once()
    {
        var snapshot = Snapshot() with
        {
            PrivacyReport = new()
            {
                VpnTargetCount = 1,
                Category = PrivacyCategory.Game,
                Signals = [PrivacySignal.PackageLookup, PrivacySignal.VpnLookup, PrivacySignal.UnusualVpnLookup]
            }
        };
        var section = Assert.Single(AppRiskReportBuilder.Build(snapshot, true, false, false).Sections);
        Assert.Equal("Может проверить, установлено ли конкретное VPN-приложение. Для игры это необычно.",
            Assert.Single(section.Paragraphs));
    }

    [Fact]
    public void New_unusual_sms_request_is_shown_once_as_not_granted()
    {
        var snapshot = Snapshot(new AppPermissionRiskFinding("SU-SMS-READ-01", AppPermissionRiskLevel.Dangerous,
            [new("android.permission.READ_SMS", AppPermissionRiskEvidenceState.Denied)])) with
        {
            PrivacyReport = new()
            {
                Category = PrivacyCategory.Game,
                Signals = [PrivacySignal.UnusualSms],
                AddedPermissions = ["android.permission.READ_SMS"],
                PotentialPermissions = ["android.permission.READ_SMS"]
            }
        };
        var section = Assert.Single(AppRiskReportBuilder.Build(snapshot, true, false, false).Sections);
        Assert.Equal("Доступ запрошен, но не выдан", section.Title);
        Assert.Equal("Необычно для игры — чтение SMS (новый запрос).", Assert.Single(section.Paragraphs));
    }

    [Fact]
    public void Failed_refresh_keeps_the_previous_coverage_warning()
    {
        var snapshot = Snapshot() with { PrivacyReport = new() { CodeState = ApkCheckState.Partial } };
        var report = AppRiskReportBuilder.Build(snapshot, true, false, true);
        Assert.Contains("предыдущей проверки", report.StatusText);
        Assert.Contains("часть кода", report.StatusText);
        Assert.Empty(report.Summary);
    }

    [Fact]
    public void Blocked_network_keeps_only_conditional_internet_and_independent_local_channels()
    {
        var snapshot = Snapshot(Finding("CR-CALL-LOG-01", "READ_CALL_LOG", "INTERNET"),
            Finding("CR-SCR-01", "android.observed.MediaProjection", "INTERNET", "BLUETOOTH_CONNECT", "ACCESS_LOCAL_NETWORK"),
            Finding("SU-LAN-17-01", "ACCESS_LOCAL_NETWORK")) with
        {
            IsInternetBlocked = true
        };
        var report = AppRiskReportBuilder.Build(snapshot, true, false, false);
        Assert.Contains("блокировка интернета", report.ProtectionText);
        var transfer = Assert.Single(report.Sections, section => section.Title == "Передача данных");
        Assert.Equal("Если снять блокировку интернета, приложение сможет передавать сведения о звонках и изображение экрана.",
            Assert.Single(transfer.Paragraphs));
        Assert.Contains("устройствам Bluetooth", Body(report));
        Assert.Contains("в той же сети после снятия блокировки интернета", Body(report));
        Assert.Contains("После снятия блокировки интернета приложение сможет связываться", Body(report));
        Assert.DoesNotContain("через интернет", Body(report), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Camera_and_microphone_only_merge_for_equivalent_access()
    {
        var camera = Finding("SU-CAM-01", "CAMERA");
        var microphone = Finding("SU-MIC-01", "RECORD_AUDIO");
        Assert.Equal("Может записывать звук с микрофона и снимать на камеру.", Body(Build(camera, microphone)));
        var mixed = Build(camera, microphone with
        {
            Evidence = [new("android.permission.RECORD_AUDIO", AppPermissionRiskEvidenceState.ForegroundOnly)]
        });
        Assert.Contains("записывать звук через микрофон только во время использования приложения.", Body(mixed));
        Assert.Contains("Может снимать фото и видео на камеру.", Body(mixed));
    }

    [Fact]
    public void Service_declarations_never_claim_an_active_session()
    {
        var snapshot = Snapshot() with
        {
            PrivacyReport = new()
            {
                Signals = [PrivacySignal.DeclaredVpnService, PrivacySignal.DeclaredScreenCapture,
                    PrivacySignal.DeclaredAssistantScreenAccess, PrivacySignal.DeviceId]
            }
        };
        var body = Body(AppRiskReportBuilder.Build(snapshot, true, false, false));
        Assert.Contains("может работать как VPN", body);
        Assert.Contains("предусмотрена запись или трансляция экрана", body);
        Assert.DoesNotContain("сейчас записывает", body);
        Assert.Contains("Android не подтвердил доступ", body);
        Assert.Contains("Может запросить у Android идентификатор телефона или SIM-карты.", body);
        Assert.DoesNotContain("при следующем запуске", body);
        Assert.DoesNotContain("получало изображение экрана", body);
        Assert.DoesNotContain("управлять сетевым подключением", body);
    }

    [Fact]
    public void System_app_report_is_empty_even_with_cached_evidence()
    {
        var snapshot = Snapshot(Finding("SU-CAM-01", "CAMERA")) with
        {
            IsSystem = true,
            PrivacyReport = new() { Signals = [PrivacySignal.DynamicCode] }
        };
        var report = Agnosia.ViewModels.AppRiskReportBuilder.Build(snapshot, true, false, false);
        Assert.Empty(report.Sections);
        Assert.Empty(report.LevelText);
    }

    [Fact]
    public void Partial_code_preserves_permission_and_manifest_findings()
    {
        var snapshot = Snapshot(Finding("SU-CAM-01", "CAMERA")) with
        {
            PermissionRiskUnavailableChecks = ["android.permission.TEST"],
            PrivacyReport = new AppPrivacyReport
            {
                ManifestState = ApkCheckState.Checked,
                CodeState = ApkCheckState.Partial,
                VpnTargetCount = 6,
                VisibleVpnCount = 1,
                PotentialPermissions = ["android.permission.READ_CONTACTS"]
            }
        };
        var report = Agnosia.ViewModels.AppRiskReportBuilder.Build(snapshot, true, false, false);
        var text = VisibleText(report);
        Assert.Contains("камер", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("6 VPN-приложений", text);
        Assert.Contains("В этом профиле может видеть", text);
        Assert.Contains("чтение контактов", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(report.Sections, section => section.Title == "Доступ запрошен, но не выдан");
        Assert.Equal("Не удалось проверить некоторые разрешения и часть кода.", report.StatusText);
        Assert.Contains("камер", report.Summary);
        Assert.DoesNotContain("контакт", report.Summary);
        Assert.DoesNotContain("android.permission", text);
        Assert.DoesNotContain("TEST", text);
    }

    [Fact]
    public void Declared_service_does_not_imply_window_or_gesture_access()
    {
        var report = Build(Finding("SU-UI-ACC-01", "BIND_ACCESSIBILITY_SERVICE"));
        var text = VisibleText(report);
        Assert.Contains("службу специальных возможностей", text);
        Assert.DoesNotContain("читать содержимое экрана", text);
        Assert.DoesNotContain("имитировать нажатия", text);
    }

    [Fact]
    public void Enabled_service_capabilities_are_reported_independently()
    {
        var snapshot = Snapshot() with
        {
            PrivacyReport = new AppPrivacyReport
            {
                ManifestState = ApkCheckState.Checked,
                CodeState = ApkCheckState.Checked,
                Signals = [PrivacySignal.AccessibilityGestures]
            }
        };
        var text = VisibleText(Agnosia.ViewModels.AppRiskReportBuilder.Build(snapshot, true, false, false));
        Assert.Contains("может имитировать нажатия и прокрутку", text);
        Assert.DoesNotContain("читать содержимое окон", text);
        Assert.DoesNotContain("Признаков повышенного риска не найдено", text);
    }

    [Fact]
    public void Apk_signals_are_visible_without_permission_findings()
    {
        var snapshot = Snapshot() with
        {
            PrivacyReport = new AppPrivacyReport
            {
                ManifestState = ApkCheckState.Checked,
                CodeState = ApkCheckState.Checked,
                Signals = [PrivacySignal.LegacyInventory, PrivacySignal.QueriesVpnServices],
                VisibleVpnCount = 0
            }
        };
        var report = Agnosia.ViewModels.AppRiskReportBuilder.Build(snapshot, true, false, false);
        var text = VisibleText(report);
        Assert.Contains("список программ в этом профиле", text);
        Assert.Contains("предусмотрен поиск VPN-сервисов", text);
        Assert.DoesNotContain("В этом профиле может видеть", text);
        Assert.DoesNotContain("Признаков повышенного риска не найдено", text);
    }

    [Fact]
    public void Code_and_update_findings_use_evidence_specific_wording()
    {
        var snapshot = Snapshot() with
        {
            PrivacyReport = new AppPrivacyReport
            {
                ManifestState = ApkCheckState.Checked,
                CodeState = ApkCheckState.Protected,
                Signals = [PrivacySignal.VpnLookup, PrivacySignal.RemoteCode, PrivacySignal.NewCodeLoading],
                AddedPermissions = ["android.permission.RECORD_AUDIO", "unrecognized.permission"]
            }
        };
        var text = VisibleText(Agnosia.ViewModels.AppRiskReportBuilder.Build(snapshot, true, false, false));
        Assert.Contains("проверить, установлено ли конкретное VPN-приложение", text);
        Assert.Contains("скачивать и запускать дополнительный код", text);
        Assert.Contains("После обновления приложение может скачивать", text);
        Assert.Contains("микрофон", text);
        Assert.Contains("помечена как зашифрованная", text);
        Assert.DoesNotContain("unrecognized.permission", text);
    }
}
