using System.Buffers.Binary;
using System.Text;
using Agnosia.Android.Permissions.Apk;
using Xunit;

namespace Agnosia.Unit.AndroidApi.Permissions;

public sealed class DexPrivacyReaderTests
{
    private static readonly HashSet<string> VpnPackages = new(StringComparer.Ordinal) { "com.example.vpn" };

    [Fact]
    public void Package_lookup_requires_an_invoke_with_the_vpn_argument()
    {
        var code = new ushort[] { 0x011a, 4, 0x206e, 1, 0x0010, 0x000e };
        var result = Read("Landroid/content/pm/PackageManager;", "getPackageInfo", code);
        Assert.Equal(DexSignals.PackageLookup | DexSignals.VpnLookup, result);

        code = [0x011a, 4, 0x000e];
        Assert.Equal(DexSignals.None, Read("Landroid/content/pm/PackageManager;", "getPackageInfo", code));
    }

    [Fact]
    public void Overwritten_or_unknown_arguments_do_not_confirm_a_vpn_lookup()
    {
        var code = new ushort[] { 0x011a, 4, 0x0112, 0x206e, 1, 0x0010, 0x000e };
        Assert.Equal(DexSignals.PackageLookup, Read("Landroid/content/pm/PackageManager;", "getPackageInfo", code));
    }

    [Theory]
    [InlineData("getPackageUid")]
    [InlineData("getInstallSourceInfo")]
    [InlineData("getInstallerPackageName")]
    [InlineData("getLeanbackLaunchIntentForPackage")]
    [InlineData("getLaunchIntentSenderForPackage")]
    public void Package_queries_recognize_known_vpn_names(string method)
    {
        var dex = Build("Landroid/content/pm/PackageManager;", method, [0x011a, 4, 0x206e, 1, 0x0010, 0x000e]);
        var matches = new HashSet<string>(StringComparer.Ordinal);
        Assert.Equal(DexSignals.PackageLookup | DexSignals.VpnLookup,
            DexPrivacyReader.Read(dex, VpnPackages, TestContext.Current.CancellationToken, matchedVpnPackages: matches));
        Assert.Equal(["com.example.vpn"], matches);
    }

    [Fact]
    public void Own_package_is_not_a_third_party_lookup()
    {
        var dex = Build("Landroid/content/pm/PackageManager;", "getPackageInfo", [0x011a, 4, 0x206e, 1, 0x0010, 0x000e]);
        Assert.Equal(DexSignals.None,
            DexPrivacyReader.Read(dex, VpnPackages, TestContext.Current.CancellationToken, "com.example.vpn"));
    }

    [Fact]
    public void Immutable_literal_survives_an_unrelated_invoke()
    {
        // A call to the same method with an unknown argument precedes the known lookup.
        var dex = Build("Landroid/content/pm/PackageManager;", "getPackageInfo",
            [0x011a, 4, 0x106e, 1, 0, 0x206e, 1, 0x0010, 0x000e]);
        Assert.Equal(DexSignals.PackageLookup | DexSignals.VpnLookup,
            DexPrivacyReader.Read(dex, VpnPackages, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Vpn_capability_requires_the_not_vpn_constant()
    {
        ushort[] code = [0x0113, 15, 0x206e, 1, 0x0010, 0x000e];
        Assert.Equal(DexSignals.VpnTransport, Read("Landroid/net/NetworkCapabilities;", "hasCapability", code));
        code[1] = 14;
        Assert.Equal(DexSignals.None, Read("Landroid/net/NetworkCapabilities;", "hasCapability", code));
    }

    [Fact]
    public void Vpn_service_query_requires_the_exact_intent_action()
    {
        var dex = BuildFlowFixture(false, vpnIntent: true);
        Assert.Equal(DexSignals.VpnServiceLookup,
            DexPrivacyReader.Read(dex, VpnPackages, TestContext.Current.CancellationToken));
        var text = Encoding.ASCII.GetBytes("android.net.VpnService");
        var offset = dex.AsSpan().IndexOf(text);
        Assert.True(offset >= 0);
        dex[offset] = (byte)'x';
        Assert.Equal(DexSignals.None, DexPrivacyReader.Read(dex, VpnPackages, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Budget_cancellation_keeps_evidence_but_caller_cancellation_propagates()
    {
        using var budget = new CancellationTokenSource();
        var matches = new CancelOnAddSet(budget);
        var code = new List<ushort> { 0x011a, 4, 0x206e, 1, 0x0010 };
        code.AddRange(Enumerable.Repeat((ushort)0, 2048));
        code.Add(0x000e);
        var dex = Build("Landroid/content/pm/PackageManager;", "getPackageInfo", code.ToArray());
        var result = DexPrivacyReader.Read(dex, VpnPackages, budget.Token, caller: TestContext.Current.CancellationToken,
            matchedVpnPackages: matches);
        Assert.Equal(DexSignals.PackageLookup | DexSignals.VpnLookup | DexSignals.Partial | DexSignals.IncompleteDex, result);
        Assert.Throws<OperationCanceledException>(() =>
            DexPrivacyReader.Read(dex, VpnPackages, budget.Token, caller: budget.Token));
    }

    private sealed class CancelOnAddSet(CancellationTokenSource source) : HashSet<string>, ISet<string>
    {
        bool ISet<string>.Add(string item)
        {
            var added = Add(item);
            source.Cancel();
            return added;
        }
    }

    [Fact]
    public void Branch_target_does_not_inherit_a_constant_from_another_path()
    {
        var code = new ushort[] { 0x0038, 4, 0x011a, 4, 0x206e, 1, 0x0010, 0x000e };
        Assert.Equal(DexSignals.PackageLookup, Read("Landroid/content/pm/PackageManager;", "getPackageInfo", code));
    }

    [Fact]
    public void Branch_into_an_instruction_is_partial()
    {
        var code = new ushort[] { 0x0038, 3, 0x011a, 4, 0x206e, 1, 0x0010, 0x000e };
        Assert.Equal(DexSignals.PackageLookup | DexSignals.Partial | DexSignals.IncompleteDex,
            Read("Landroid/content/pm/PackageManager;", "getPackageInfo", code));
    }

    [Fact]
    public void Try_blocks_preserve_direct_arguments_but_handlers_do_not_inherit_them()
    {
        var code = new ushort[] { 0x011a, 4, 0x206e, 1, 0x0010, 0x000e };
        var owner = "Landroid/content/pm/PackageManager;";
        var dex = Build(owner, "getPackageInfo", code, handlerTarget: 5);
        Assert.Equal(DexSignals.PackageLookup | DexSignals.VpnLookup,
            DexPrivacyReader.Read(dex, VpnPackages, TestContext.Current.CancellationToken));

        dex = Build(owner, "getPackageInfo", code, handlerTarget: 2);
        Assert.Equal(DexSignals.PackageLookup,
            DexPrivacyReader.Read(dex, VpnPackages, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Code_loading_alone_does_not_confirm_a_remote_source()
    {
        var result = Read("Ldalvik/system/DexClassLoader;", "<init>", [0x1070, 1, 0, 0x000e]);
        Assert.Equal(DexSignals.DynamicCode, result);
        Assert.False(result.HasFlag(DexSignals.RemoteCode));
        Assert.False(result.HasFlag(DexSignals.Protected));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Remote_code_requires_a_connected_source_and_loader(bool replaceBuffer, bool expected)
    {
        var dex = BuildFlowFixture(replaceBuffer);
        var result = DexPrivacyReader.Read(dex, VpnPackages, TestContext.Current.CancellationToken);
        Assert.Equal(expected, result.HasFlag(DexSignals.RemoteCode));
    }

    [Fact]
    public void Invalid_handler_targets_keep_findings_partial()
    {
        var code = new ushort[] { 0x011a, 4, 0x206e, 1, 0x0010, 0x000e };
        var dex = Build("Landroid/content/pm/PackageManager;", "getPackageInfo", code, handlerTarget: 127);
        var result = DexPrivacyReader.Read(dex, VpnPackages, TestContext.Current.CancellationToken);
        Assert.Equal(DexSignals.PackageLookup | DexSignals.Partial | DexSignals.IncompleteDex, result);
    }

    [Fact]
    public void Vpn_transport_requires_the_vpn_constant()
    {
        var code = new ushort[] { 0x4112, 0x206e, 1, 0x0010, 0x000e };
        Assert.Equal(DexSignals.VpnTransport, Read("Landroid/net/NetworkCapabilities;", "hasTransport", code));
        code[0] = 0x1112;
        Assert.Equal(DexSignals.None, Read("Landroid/net/NetworkCapabilities;", "hasTransport", code));
    }

    [Fact]
    public void Range_invocations_and_code_loading_are_recognized()
    {
        var code = new ushort[] { 0x011a, 4, 0x0274, 1, 0, 0x000e };
        Assert.Equal(DexSignals.PackageLookup | DexSignals.VpnLookup,
            Read("Landroid/content/pm/PackageManager;", "getApplicationInfo", code));
        Assert.Equal(DexSignals.DynamicCode,
            Read("Ldalvik/system/DexClassLoader;", "<init>", [0x1070, 1, 0, 0x000e]));
    }

    [Theory]
    [InlineData("Landroid/content/pm/PackageManager;", "getInstalledPackages", (int)DexSignals.PackageList)]
    [InlineData("Landroid/app/usage/UsageStatsManager;", "queryUsageStats", (int)DexSignals.UsageHistory)]
    [InlineData("Landroid/telephony/TelephonyManager;", "getImei", (int)DexSignals.DeviceId)]
    [InlineData("Landroid/webkit/WebView;", "addJavascriptInterface", (int)DexSignals.WebBridge)]
    [InlineData("Lcom/google/firebase/analytics/FirebaseAnalytics;", "logEvent", (int)(DexSignals.Analytics | DexSignals.Firebase))]
    [InlineData("Lcom/google/android/gms/ads/identifier/AdvertisingIdClient;", "getAdvertisingIdInfo", (int)DexSignals.AdvertisingId)]
    public void Recognized_invocations_are_reported_without_claiming_execution(string owner, string name, int expected)
    {
        var invoke = owner == "Lcom/google/android/gms/ads/identifier/AdvertisingIdClient;" ? (ushort)0x1071 : (ushort)0x106e;
        Assert.Equal((DexSignals)expected, Read(owner, name, [invoke, 1, 0, 0x000e]));
        Assert.Equal(DexSignals.None, Read(owner, name, [0x000e]));
    }

    [Fact]
    public void Incorrect_invoke_kind_does_not_confirm_a_framework_operation()
    {
        Assert.Equal(DexSignals.None,
            Read("Landroid/content/pm/PackageManager;", "getInstalledPackages", [0x1071, 1, 0, 0x000e]));
    }

    [Fact]
    public void Static_secure_settings_lookup_checks_the_second_argument()
    {
        var code = new ushort[] { 0x011a, 4, 0x021a, 5, 0x2071, 1, 0x0021, 0x000e };
        Assert.Equal(DexSignals.AndroidId, Read("Landroid/provider/Settings$Secure;", "getString", code));
    }

    [Theory]
    [InlineData("Landroid/content/ClipboardManager;", "getPrimaryClip", (long)DexSignals.ClipboardRead)]
    [InlineData("Landroid/content/ClipboardManager;", "getText", (long)DexSignals.ClipboardRead)]
    [InlineData("Landroid/content/ClipboardManager;", "hasPrimaryClip", (long)DexSignals.None)]
    [InlineData("Landroid/content/ClipboardManager;", "setPrimaryClip", (long)DexSignals.None)]
    [InlineData("Landroid/view/inputmethod/InputMethodManager;", "getCurrentInputMethodInfo", (long)DexSignals.KeyboardLookup)]
    [InlineData("Landroid/view/inputmethod/InputMethodManager;", "getCurrentInputMethodSubtype", (long)DexSignals.None)]
    [InlineData("Landroid/view/accessibility/AccessibilityManager;", "getEnabledAccessibilityServiceList", (long)DexSignals.AccessibilityLookup)]
    [InlineData("Landroid/view/accessibility/AccessibilityManager;", "getInstalledAccessibilityServiceList", (long)DexSignals.None)]
    [InlineData("Landroid/view/accessibility/AccessibilityManager;", "getAccessibilityServiceList", (long)DexSignals.None)]
    [InlineData("Landroid/net/wifi/WifiInfo;", "getSSID", (long)DexSignals.WifiIdentity)]
    [InlineData("Landroid/net/wifi/WifiInfo;", "getRssi", (long)DexSignals.None)]
    [InlineData("Landroid/net/wifi/WifiInfo;", "getMacAddress", (long)DexSignals.None)]
    [InlineData("Landroid/net/ConnectivityManager;", "getDefaultProxy", (long)DexSignals.ProxyLookup)]
    [InlineData("Landroid/net/LinkProperties;", "getHttpProxy", (long)DexSignals.ProxyLookup)]
    [InlineData("Landroid/net/wifi/WifiManager;", "getConnectionInfo", (long)DexSignals.None)]
    public void Additional_framework_reads_require_a_matching_call(string owner, string method, long expected)
    {
        Assert.Equal((DexSignals)expected, Read(owner, method, [0x106e, 1, 0, 0x000e]));
        Assert.Equal(DexSignals.None, Read(owner, method, [0x000e]));
    }

    [Theory]
    [InlineData("Lcom/google/firebase/analytics/FirebaseAnalytics;", "logEvent", false, (long)DexSignals.Firebase)]
    [InlineData("Lcom/appsflyer/AppsFlyerLib;", "logEvent", false, (long)DexSignals.AppsFlyer)]
    [InlineData("Lcom/adjust/sdk/Adjust;", "trackEvent", true, (long)DexSignals.Adjust)]
    [InlineData("Lcom/adjust/sdk/Adjust;", "initSdk", true, (long)DexSignals.Adjust)]
    [InlineData("Lcom/yandex/metrica/YandexMetrica;", "reportEvent", true, (long)DexSignals.AppMetrica)]
    [InlineData("Lio/appmetrica/analytics/AppMetrica;", "reportEvent", true, (long)DexSignals.AppMetrica)]
    [InlineData("Lcom/amplitude/android/Amplitude;", "track", false, (long)DexSignals.Amplitude)]
    [InlineData("Lcom/amplitude/api/AmplitudeClient;", "logEvent", false, (long)DexSignals.Amplitude)]
    [InlineData("Lcom/mixpanel/android/mpmetrics/MixpanelAPI;", "track", false, (long)DexSignals.Mixpanel)]
    [InlineData("Lcom/my/tracker/MyTracker;", "trackLoginEvent", true, (long)DexSignals.MyTracker)]
    [InlineData("Lcom/my/tracker/MyTracker;", "initTracker", true, (long)DexSignals.MyTracker)]
    public void Analytics_integration_requires_a_provider_call(string owner, string method, bool isStatic, long provider)
    {
        ushort invoke = isStatic ? (ushort)0x1071 : (ushort)0x106e;
        Assert.Equal((DexSignals)provider | DexSignals.Analytics, Read(owner, method, [invoke, 1, 0, 0x000e]));
        Assert.Equal(DexSignals.None, Read(owner, method, [0x000e]));
        Assert.Equal(DexSignals.None, Read(owner, "unrelated", [invoke, 1, 0, 0x000e]));
    }

    [Fact]
    public void Analytics_calls_inside_the_provider_do_not_establish_app_integration()
    {
        var dex = Build("Lcom/google/firebase/analytics/FirebaseAnalytics;", "logEvent",
            [0x106e, 1, 0, 0x000e], callerType: "Lcom/google/firebase/analytics/InternalReporter;");
        Assert.Equal(DexSignals.None, DexPrivacyReader.Read(dex, VpnPackages, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Obtaining_a_sdk_or_proxy_selector_does_not_establish_a_read()
    {
        Assert.Equal(DexSignals.None, Read("Lcom/google/firebase/analytics/FirebaseAnalytics;", "getInstance",
            [0x1071, 1, 0, 0x000e]));
        Assert.Equal(DexSignals.None, Read("Ljava/net/ProxySelector;", "getDefault",
            [0x0071, 1, 0, 0x000e]));
        Assert.Equal(DexSignals.None, Read("Lcom/amplitude/api/Amplitude;", "logEvent",
            [0x106e, 1, 0, 0x000e]));
    }

    [Fact]
    public void Routine_launch_and_installer_queries_only_report_known_vpn_targets()
    {
        foreach (var name in new[] { "getLaunchIntentForPackage", "getInstallSourceInfo", "getInstallerPackageName" })
        {
            ushort[] code = [0x206e, 1, 0x0010, 0x000e];
            Assert.Equal(DexSignals.None, Read("Landroid/content/pm/PackageManager;", name, code));
            code = [0x011a, 4, 0x206e, 1, 0x0010, 0x000e];
            Assert.Equal(DexSignals.PackageLookup | DexSignals.VpnLookup,
                Read("Landroid/content/pm/PackageManager;", name, code));
        }
    }

    [Theory]
    [InlineData("Secure", "getString", "default_input_method", (long)DexSignals.KeyboardLookup)]
    [InlineData("Secure", "getString", "enabled_accessibility_services", (long)DexSignals.AccessibilityLookup)]
    [InlineData("Global", "getInt", "development_settings_enabled", (long)DexSignals.DeveloperSettings)]
    [InlineData("Global", "getString", "http_proxy", (long)DexSignals.ProxyLookup)]
    [InlineData("Global", "getInt", "adb_enabled", (long)DexSignals.None)]
    [InlineData("Global", "getString", "default_input_method", (long)DexSignals.None)]
    [InlineData("Secure", "getString", "http_proxy", (long)DexSignals.None)]
    [InlineData("Secure", "getInt", "development_settings_enabled", (long)DexSignals.None)]
    [InlineData("Global", "getString", "development_settings_enabled", (long)DexSignals.None)]
    [InlineData("Global", "getInt", "unrelated_setting", (long)DexSignals.None)]
    public void Settings_reads_require_the_exact_owner_method_and_key(string owner, string method, string key, long expected)
    {
        ushort[] code = [0x021a, 5, 0x2071, 1, 0x0021, 0x000e];
        var dex = Build("Landroid/provider/Settings$" + owner + ";", method, code, extraString: key);
        Assert.Equal((DexSignals)expected, DexPrivacyReader.Read(dex, VpnPackages, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Device_characteristics_require_two_distinct_build_fields()
    {
        byte[] Fixture(ushort secondField)
        {
            var dex = Build("Landroid/os/Build;", "MODEL", [0x0062, 0, 0x0162, secondField, 0x000e],
                extraString: "MANUFACTURER");
            var fieldOffset = (dex.Length + 3) & ~3;
            Array.Resize(ref dex, fieldOffset + 16);
            BinaryPrimitives.WriteUInt32LittleEndian(dex.AsSpan(32), (uint)dex.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(dex.AsSpan(80), 2);
            BinaryPrimitives.WriteUInt32LittleEndian(dex.AsSpan(84), (uint)fieldOffset);
            BinaryPrimitives.WriteUInt16LittleEndian(dex.AsSpan(fieldOffset), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(dex.AsSpan(fieldOffset + 2), 2);
            BinaryPrimitives.WriteUInt32LittleEndian(dex.AsSpan(fieldOffset + 4), 2);
            BinaryPrimitives.WriteUInt16LittleEndian(dex.AsSpan(fieldOffset + 8), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(dex.AsSpan(fieldOffset + 10), 2);
            BinaryPrimitives.WriteUInt32LittleEndian(dex.AsSpan(fieldOffset + 12), 5);
            return dex;
        }
        Assert.Equal(DexSignals.None, DexPrivacyReader.Read(Fixture(0), VpnPackages, TestContext.Current.CancellationToken));
        Assert.Equal(DexSignals.DeviceCharacteristics,
            DexPrivacyReader.Read(Fixture(1), VpnPackages, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Known_package_lookup_requires_a_literal_external_non_vpn_package()
    {
        var dex = Build("Landroid/content/pm/PackageManager;", "getPackageInfo",
            [0x011a, 4, 0x206e, 1, 0x0010, 0x000e]);
        Assert.Equal(DexSignals.PackageLookup | DexSignals.KnownPackageLookup,
            DexPrivacyReader.Read(dex, new HashSet<string>(), TestContext.Current.CancellationToken));
        Assert.Equal(DexSignals.PackageLookup | DexSignals.VpnLookup,
            DexPrivacyReader.Read(dex, VpnPackages, TestContext.Current.CancellationToken));
        Assert.Equal(DexSignals.None,
            DexPrivacyReader.Read(dex, new HashSet<string>(), TestContext.Current.CancellationToken, "com.example.vpn"));
        dex = Build("Landroid/content/pm/PackageManager;", "getPackageInfo",
            [0x011a, 5, 0x206e, 1, 0x0010, 0x000e]);
        Assert.Equal(DexSignals.PackageLookup,
            DexPrivacyReader.Read(dex, VpnPackages, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Combined_signals_do_not_cross_method_boundaries()
    {
        (string Owner, string Name)[] targets =
        [
            ("Landroid/content/pm/PackageManager;", "getInstalledPackages"),
            ("Landroid/telephony/TelephonyManager;", "getImei"),
            ("Landroid/net/wifi/WifiInfo;", "getSSID"),
            ("Landroid/net/NetworkCapabilities;", "hasTransport")
        ];
        ushort[] inventory = [0x106e, 0, 0, 0x000e];
        ushort[] identifier = [0x106e, 1, 0, 0x000e];
        ushort[] wifi = [0x106e, 2, 0, 0x000e];
        ushort[] vpn = [0x4112, 0x206e, 3, 0x0010, 0x000e];
        var separate = ReadMethodsFixture(targets, [inventory, identifier, wifi, vpn]);
        Assert.Equal(DexSignals.PackageList | DexSignals.DeviceId | DexSignals.WifiIdentity | DexSignals.VpnTransport,
            DexPrivacyReader.Read(separate, VpnPackages, TestContext.Current.CancellationToken));
        var combined = ReadMethodsFixture(targets,
            [[0x106e, 0, 0, 0x106e, 1, 0, 0x000e],
             [0x106e, 2, 0, 0x4112, 0x206e, 3, 0x0010, 0x000e]]);
        Assert.Equal(DexSignals.PackageList | DexSignals.DeviceId | DexSignals.WifiIdentity | DexSignals.VpnTransport |
                     DexSignals.InventoryWithIdentifier | DexSignals.NetworkChecks,
            DexPrivacyReader.Read(combined, VpnPackages, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Device_profile_requires_identifier_and_two_distinct_fields_in_one_method()
    {
        (string Owner, string Name)[] targets = [("Landroid/telephony/TelephonyManager;", "getImei")];
        ushort[] fields = [0x0062, 0, 0x0162, 1];
        var separate = ReadMethodsFixture(targets, [[.. fields, 0x000e], [0x106e, 0, 0, 0x000e]]);
        Assert.Equal(DexSignals.DeviceCharacteristics | DexSignals.DeviceId,
            DexPrivacyReader.Read(separate, VpnPackages, TestContext.Current.CancellationToken));
        var combined = ReadMethodsFixture(targets, [[.. fields, 0x106e, 0, 0, 0x000e]]);
        Assert.Equal(DexSignals.DeviceCharacteristics | DexSignals.DeviceId | DexSignals.DeviceProfile,
            DexPrivacyReader.Read(combined, VpnPackages, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Invalid_or_unsupported_data_is_partial_and_cancellation_propagates()
    {
        Assert.Equal(DexSignals.Partial | DexSignals.IncompleteDex, DexPrivacyReader.Read([], VpnPackages, TestContext.Current.CancellationToken));
        var dex = Build("Landroid/content/pm/PackageManager;", "getInstalledPackages", [0x000e]);
        dex[6] = (byte)'1';
        Assert.Equal(DexSignals.Partial | DexSignals.UnsupportedDex, DexPrivacyReader.Read(dex, VpnPackages, TestContext.Current.CancellationToken));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => DexPrivacyReader.Read(dex, VpnPackages, cancellation.Token));
    }

    [Fact]
    public void Malformed_code_is_reported_as_partial()
    {
        Assert.Equal(DexSignals.Partial | DexSignals.IncompleteDex, Read("Landroid/content/pm/PackageManager;", "getInstalledPackages", [0x006e]));
        var dex = Build("Landroid/content/pm/PackageManager;", "getInstalledPackages", [0x000e]);
        BinaryPrimitives.WriteUInt32LittleEndian(dex.AsSpan(100, 4), uint.MaxValue);
        Assert.Equal(DexSignals.Partial | DexSignals.IncompleteDex, DexPrivacyReader.Read(dex, VpnPackages, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Reused_buffer_is_limited_to_the_valid_length()
    {
        var dex = Build("Landroid/content/pm/PackageManager;", "getInstalledPackages", [0x106e, 1, 0, 0x000e]);
        var padded = new byte[dex.Length + 4096];
        dex.CopyTo(padded, 0);
        Assert.Equal(DexSignals.PackageList,
            DexPrivacyReader.Read(padded, dex.Length, VpnPackages, TestContext.Current.CancellationToken));
        Assert.Equal(DexSignals.Partial | DexSignals.IncompleteDex,
            DexPrivacyReader.Read(padded, dex.Length - 1, VpnPackages, TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            DexPrivacyReader.Read(padded, padded.Length + 1, VpnPackages, TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            DexPrivacyReader.Read(padded, -1, VpnPackages, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Switch_targets_do_not_inherit_facts_from_the_fall_through_path(bool targetIsInvoke)
    {
        // The payload starts at code unit 10; the switch is at code unit 2.
        var code = new ushort[] { 0x011a, 4, 0x002b, 8, 0, 0x206e, 1, 0x0010, 0x000e, 0,
            0x0100, 1, 0, 0, (ushort)(targetIsInvoke ? 3 : 6), 0 };
        var result = Read("Landroid/content/pm/PackageManager;", "getPackageInfo", code);
        Assert.Equal(DexSignals.PackageLookup | (targetIsInvoke ? DexSignals.None : DexSignals.VpnLookup), result);
    }

    [Fact]
    public void Switch_payload_is_not_an_executable_branch_target()
    {
        var code = new ushort[] { 0x002b, 4, 0, 0x0128, 0x0100, 0, 0, 0 };
        Assert.Equal(DexSignals.Partial | DexSignals.IncompleteDex,
            Read("Landroid/content/pm/PackageManager;", "getPackageInfo", code));
    }

    [Fact]
    public void Polymorphic_calls_resolve_only_known_method_handles()
    {
        var dex = DynamicFixture(false, [0x00fe, 0, 0x20fa, 0, 0x0010, 0, 0x000e]);
        Assert.Equal(DexSignals.PackageList, DexPrivacyReader.Read(dex, VpnPackages, TestContext.Current.CancellationToken));
        dex = DynamicFixture(false, [0x10fa, 0, 0, 0, 0x000e]);
        Assert.Equal(DexSignals.Partial | DexSignals.UnresolvedDynamicCall,
            DexPrivacyReader.Read(dex, VpnPackages, TestContext.Current.CancellationToken));
        dex = DynamicFixture(false, [0x00fe, 7, 0x20fa, 0, 0x0010, 0, 0x000e]);
        Assert.Equal(DexSignals.Partial | DexSignals.IncompleteDex,
            DexPrivacyReader.Read(dex, VpnPackages, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Custom_calls_resolve_lambda_implementation_handles()
    {
        var dex = DynamicFixture(true, [0x00fc, 0, 0, 0x000e]);
        Assert.Equal(DexSignals.PackageList, DexPrivacyReader.Read(dex, VpnPackages, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Lambda_reference_and_real_call_do_not_establish_a_combined_signal()
    {
        (string Owner, string Name)[] targets =
        [
            ("Landroid/content/pm/PackageManager;", "getInstalledPackages"),
            ("Landroid/telephony/TelephonyManager;", "getImei"),
            ("Ljava/lang/invoke/LambdaMetafactory;", "metafactory")
        ];
        var original = ReadMethodsFixture(targets, [[0x00fc, 0, 0, 0x106e, 1, 0, 0x000e]]);
        using var buffer = new MemoryStream();
        buffer.Write(original);
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        while ((buffer.Position & 3) != 0) writer.Write((byte)0);
        var handles = (uint)buffer.Position;
        writer.Write((ushort)4); writer.Write((ushort)0); writer.Write((ushort)2); writer.Write((ushort)0);
        writer.Write((ushort)5); writer.Write((ushort)0); writer.Write((ushort)0); writer.Write((ushort)0);
        var encoded = (uint)buffer.Position;
        writer.Write(new byte[] { 6, 0x16, 0, 0x17, 0, 0x15, 0, 0x15, 0, 0x16, 1, 0x15, 0 });
        while ((buffer.Position & 3) != 0) writer.Write((byte)0);
        var site = (uint)buffer.Position;
        writer.Write(encoded);
        var map = (uint)buffer.Position;
        writer.Write(2u);
        writer.Write((ushort)7); writer.Write((ushort)0); writer.Write(1u); writer.Write(site);
        writer.Write((ushort)8); writer.Write((ushort)0); writer.Write(2u); writer.Write(handles);
        var length = (uint)buffer.Length;
        buffer.Position = 52; writer.Write(map);
        buffer.Position = 32; writer.Write(length);
        Assert.Equal(DexSignals.PackageList | DexSignals.DeviceId,
            DexPrivacyReader.Read(buffer.ToArray(), VpnPackages, TestContext.Current.CancellationToken));
    }

    private static byte[] DynamicFixture(bool custom, ushort[] code)
    {
        var original = Build("Landroid/content/pm/PackageManager;", "getInstalledPackages", code);
        using var buffer = new MemoryStream();
        buffer.Write(original);
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        void U32(int offset, uint value)
        {
            buffer.Position = offset;
            writer.Write(value);
        }
        buffer.Position = buffer.Length;
        var descriptor = custom ? "Ljava/lang/invoke/LambdaMetafactory;" : "Ljava/lang/invoke/MethodHandle;";
        var descriptorOffset = (uint)buffer.Position;
        writer.Write((byte)descriptor.Length);
        writer.Write(Encoding.ASCII.GetBytes(descriptor));
        writer.Write((byte)0);
        var name = custom ? "metafactory" : "invokeExact";
        var nameOffset = (uint)buffer.Position;
        writer.Write((byte)name.Length);
        writer.Write(Encoding.ASCII.GetBytes(name));
        writer.Write((byte)0);
        U32(112, descriptorOffset);
        U32(112 + 3 * 4, nameOffset);
        buffer.Position = buffer.Length;
        while ((buffer.Position & 3) != 0) writer.Write((byte)0);
        var handles = (uint)buffer.Position;
        writer.Write((ushort)(custom ? 4 : 5)); writer.Write((ushort)0);
        writer.Write((ushort)(custom ? 0 : 1)); writer.Write((ushort)0);
        writer.Write((ushort)5); writer.Write((ushort)0); writer.Write((ushort)1); writer.Write((ushort)0);
        uint sites = 0;
        if (custom)
        {
            var encoded = (uint)buffer.Position;
            writer.Write(new byte[] { 6, 0x16, 0, 0x17, 3, 0x15, 0, 0x15, 0, 0x16, 1, 0x15, 0 });
            while ((buffer.Position & 3) != 0) writer.Write((byte)0);
            sites = (uint)buffer.Position;
            writer.Write(encoded);
        }
        var map = (uint)buffer.Position;
        writer.Write(custom ? 2u : 1u);
        if (custom)
        {
            writer.Write((ushort)7); writer.Write((ushort)0); writer.Write(1u); writer.Write(sites);
        }
        writer.Write((ushort)8); writer.Write((ushort)0); writer.Write(2u); writer.Write(handles);
        U32(52, map);
        U32(32, (uint)buffer.Length);
        return buffer.ToArray();
    }

    [Fact]
    public void Inspection_progress_is_independent_of_suspicious_signals()
    {
        var dex = Build("Landroid/content/pm/PackageManager;", "getInstalledPackages", [0x000e]);
        Assert.Equal(DexSignals.None,
            DexPrivacyReader.Read(dex, dex.Length, VpnPackages, TestContext.Current.CancellationToken, out var inspected));
        Assert.True(inspected);

        dex = Build("Landroid/content/pm/PackageManager;", "getInstalledPackages", [0x0000, 0x006e]);
        Assert.Equal(DexSignals.Partial | DexSignals.IncompleteDex,
            DexPrivacyReader.Read(dex, dex.Length, VpnPackages, TestContext.Current.CancellationToken, out inspected));
        Assert.True(inspected);

        dex = Build("Landroid/content/pm/PackageManager;", "getInstalledPackages", [0x006e]);
        Assert.Equal(DexSignals.Partial | DexSignals.IncompleteDex,
            DexPrivacyReader.Read(dex, dex.Length, VpnPackages, TestContext.Current.CancellationToken, out inspected));
        Assert.False(inspected);

        dex[6] = (byte)'1';
        Assert.Equal(DexSignals.Partial | DexSignals.UnsupportedDex,
            DexPrivacyReader.Read(dex, dex.Length, VpnPackages, TestContext.Current.CancellationToken, out inspected));
        Assert.False(inspected);
    }

    [Fact]
    public void Empty_dex_is_inspected_and_malformed_tables_are_not()
    {
        var dex = Build("Landroid/content/pm/PackageManager;", "getInstalledPackages", [0x000e]);
        BinaryPrimitives.WriteUInt32LittleEndian(dex.AsSpan(96, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(dex.AsSpan(100, 4), 0);
        Assert.Equal(DexSignals.None,
            DexPrivacyReader.Read(dex, dex.Length, VpnPackages, TestContext.Current.CancellationToken, out var inspected));
        Assert.True(inspected);

        BinaryPrimitives.WriteUInt32LittleEndian(dex.AsSpan(96, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(dex.AsSpan(100, 4), uint.MaxValue);
        Assert.Equal(DexSignals.Partial | DexSignals.IncompleteDex,
            DexPrivacyReader.Read(dex, dex.Length, VpnPackages, TestContext.Current.CancellationToken, out inspected));
        Assert.False(inspected);
    }

    [Fact]
    public void Malformed_suffix_preserves_evidence_from_readable_instructions()
    {
        var dex = Build("Landroid/content/pm/PackageManager;", "getInstalledPackages", [0x106e, 1, 0, 0x006e]);
        Assert.Equal(DexSignals.PackageList | DexSignals.Partial | DexSignals.IncompleteDex,
            DexPrivacyReader.Read(dex, dex.Length, VpnPackages, TestContext.Current.CancellationToken, out var inspected));
        Assert.True(inspected);
    }

    private static DexSignals Read(string owner, string name, ushort[] code) =>
        DexPrivacyReader.Read(Build(owner, name, code), VpnPackages, TestContext.Current.CancellationToken);

    // Each body is a separate method. Invoke operands refer to the supplied targets.
    private static byte[] ReadMethodsFixture((string Owner, string Name)[] targets, ushort[][] bodies)
    {
        string[] types = ["Ltest/Caller;", "V", "Landroid/os/Build;", .. targets.Select(t => t.Owner).Distinct()];
        string[] strings = [.. types, .. targets.Select(t => t.Name), .. bodies.Select((_, i) => "caller" + i),
            "MODEL", "MANUFACTURER"];
        const int stringsOffset = 112;
        var typesOffset = stringsOffset + strings.Length * 4;
        var protoOffset = typesOffset + types.Length * 4;
        var fieldsOffset = protoOffset + 12;
        var methodsOffset = fieldsOffset + 16;
        var classOffset = methodsOffset + (targets.Length + bodies.Length) * 8;
        var dataOffset = classOffset + 32;
        var codeOffsets = new int[bodies.Length];
        var end = (dataOffset + 128 + 3) & ~3;
        for (var i = 0; i < bodies.Length; i++)
        {
            codeOffsets[i] = end;
            end = (end + 16 + bodies[i].Length * 2 + 3) & ~3;
        }
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        buffer.SetLength(end);
        void At(int offset) => buffer.Position = offset;
        void U32(int offset, uint value) { At(offset); writer.Write(value); }
        void Uleb(uint value)
        {
            do
            {
                var next = (byte)(value & 0x7f);
                value >>= 7;
                writer.Write(value == 0 ? next : (byte)(next | 0x80));
            } while (value != 0);
        }
        At(0);
        writer.Write(Encoding.ASCII.GetBytes("dex\n039\0"));
        U32(36, 112); U32(40, 0x12345678);
        U32(56, (uint)strings.Length); U32(60, stringsOffset);
        U32(64, (uint)types.Length); U32(68, (uint)typesOffset);
        U32(72, 1); U32(76, (uint)protoOffset);
        U32(80, 2); U32(84, (uint)fieldsOffset);
        U32(88, (uint)(targets.Length + bodies.Length)); U32(92, (uint)methodsOffset);
        U32(96, 1); U32(100, (uint)classOffset);
        for (var i = 0; i < types.Length; i++) U32(typesOffset + i * 4, (uint)i);
        U32(protoOffset, 1); U32(protoOffset + 4, 1);
        At(fieldsOffset);
        for (var i = 0; i < 2; i++)
        {
            writer.Write((ushort)2); writer.Write((ushort)1); writer.Write((uint)(strings.Length - 2 + i));
        }
        At(methodsOffset);
        for (var i = 0; i < targets.Length + bodies.Length; i++)
        {
            var owner = i < targets.Length ? Array.IndexOf(types, targets[i].Owner) : 0;
            writer.Write((ushort)owner); writer.Write((ushort)0); writer.Write((uint)(types.Length + i));
        }
        U32(classOffset + 4, 1); U32(classOffset + 8, uint.MaxValue);
        U32(classOffset + 16, uint.MaxValue); U32(classOffset + 24, (uint)dataOffset);
        At(dataOffset);
        Uleb(0); Uleb(0); Uleb((uint)bodies.Length); Uleb(0);
        for (var i = 0; i < bodies.Length; i++)
        {
            Uleb((uint)(i == 0 ? targets.Length : 1)); Uleb(9); Uleb((uint)codeOffsets[i]);
        }
        for (var i = 0; i < bodies.Length; i++)
        {
            At(codeOffsets[i]);
            writer.Write((ushort)4); writer.Write((ushort)0); writer.Write((ushort)3); writer.Write((ushort)0);
            writer.Write(0u); writer.Write((uint)bodies[i].Length);
            foreach (var unit in bodies[i]) writer.Write(unit);
        }
        for (var i = 0; i < strings.Length; i++)
        {
            var offset = (uint)buffer.Length;
            At((int)offset); Uleb((uint)strings[i].Length);
            writer.Write(Encoding.ASCII.GetBytes(strings[i])); writer.Write((byte)0);
            U32(stringsOffset + i * 4, offset);
        }
        U32(32, (uint)buffer.Length);
        return buffer.ToArray();
    }

    // Synthetic DEX tables for parser tests only. The reserved .invalid name cannot resolve.
    private static byte[] BuildFlowFixture(bool replaceBuffer, bool vpnIntent = false)
    {
        string[] types = ["Ltest/Fixture;", "V", "Ljava/net/URL;", "Ljava/lang/String;",
            "Ljava/io/InputStream;", "[B", "Ljava/nio/ByteBuffer;", "Ljava/lang/ClassLoader;",
            "Ldalvik/system/InMemoryDexClassLoader;", "Landroid/content/Intent;", "Landroid/content/pm/PackageManager;"];
        string[] names = ["caller", "<init>", vpnIntent ? "queryIntentServices" : "openStream", "readAllBytes", "wrap"];
        string[] strings = [.. types, .. names, vpnIntent ? "android.net.VpnService" : "https://fixture.invalid/"];
        var stringIds = 112;
        var typeIds = stringIds + strings.Length * 4;
        var protos = typeIds + types.Length * 4;
        var methods = protos + 6 * 12;
        var classes = methods + 6 * 8;
        var classData = classes + 32;
        var codeOffset = classData + 16;
        var code = new List<ushort>
        {
            0x0022, 2,                       // URL allocation
            0x011a, (ushort)(strings.Length - 1),
            0x2070, 1, 0x0010,                // URL constructor reference
            0x106e, 2, 0, 0x000c,             // stream result
            0x106e, 3, 0, 0x000c,             // byte-array result
            0x1071, 4, 0, 0x000c,             // buffer result
        };
        if (replaceBuffer) code.Add(0x0012);  // Replace the tracked value.
        code.AddRange([0x0122, 8, 0x3070, 5, 0x0201, 0x000e]);
        if (vpnIntent)
        {
            code.Clear();
            code.AddRange([0x0022, 9, 0x011a, (ushort)(strings.Length - 1), 0x2070, 1, 0x0010,
                0x206e, 2, 0x0001, 0x000e]);
        }

        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        buffer.SetLength(codeOffset + 16 + code.Count * 2);
        void At(int offset) => buffer.Position = offset;
        void U32(int offset, uint value) { At(offset); writer.Write(value); }
        At(0);
        writer.Write(Encoding.ASCII.GetBytes("dex\n039\0"));
        U32(36, 112);
        U32(40, 0x12345678);
        U32(56, (uint)strings.Length);
        U32(60, (uint)stringIds);
        U32(64, (uint)types.Length);
        U32(68, (uint)typeIds);
        U32(72, 6);
        U32(76, (uint)protos);
        U32(88, 6);
        U32(92, (uint)methods);
        U32(96, 1);
        U32(100, (uint)classes);
        for (var i = 0; i < types.Length; i++) U32(typeIds + i * 4, (uint)i);
        (int Return, ushort[] Parameters)[] signatures =
        [
            (1, []), (1, [3]), (4, []), (5, []), (6, [5]), (1, [6, 7])
        ];
        for (var i = 0; i < signatures.Length; i++)
        {
            var signature = signatures[i];
            var listOffset = 0;
            if (signature.Parameters.Length > 0)
            {
                listOffset = ((int)buffer.Length + 3) & ~3;
                At(listOffset);
                writer.Write((uint)signature.Parameters.Length);
                foreach (var parameter in signature.Parameters) writer.Write(parameter);
            }
            U32(protos + i * 12 + 4, (uint)signature.Return);
            U32(protos + i * 12 + 8, (uint)listOffset);
        }
        int[] owners = vpnIntent ? [0, 9, 10, 4, 6, 8] : [0, 2, 2, 4, 6, 8];
        int[] methodNames = [types.Length, types.Length + 1, types.Length + 2,
            types.Length + 3, types.Length + 4, types.Length + 1];
        if (vpnIntent) methodNames[2] = types.Length + 2;
        for (var i = 0; i < owners.Length; i++)
        {
            At(methods + i * 8);
            writer.Write((ushort)owners[i]);
            writer.Write((ushort)i);
            writer.Write((uint)methodNames[i]);
        }
        U32(classes + 24, (uint)classData);
        At(classData);
        writer.Write(new byte[] { 0, 0, 1, 0, 0, 1,
            (byte)((codeOffset & 0x7f) | 0x80), (byte)(codeOffset >> 7) });
        At(codeOffset);
        writer.Write((ushort)4);
        writer.Write((ushort)0);
        writer.Write((ushort)3);
        writer.Write((ushort)0);
        writer.Write(0u);
        writer.Write((uint)code.Count);
        foreach (var unit in code) writer.Write(unit);
        for (var i = 0; i < strings.Length; i++)
        {
            var offset = (int)buffer.Length;
            At(offset);
            writer.Write((byte)strings[i].Length);
            writer.Write(Encoding.ASCII.GetBytes(strings[i]));
            writer.Write((byte)0);
            U32(stringIds + i * 4, (uint)offset);
        }
        U32(32, (uint)buffer.Length);
        return buffer.ToArray();
    }

    internal static byte[] Build(string owner, string name, ushort[] code, byte? handlerTarget = null,
        string extraString = "android_id", string callerType = "Ltest/Caller;")
    {
        string[] strings = [callerType, owner, name, "caller", "com.example.vpn", extraString, "V"];
        const int stringsOffset = 112;
        const int typesOffset = stringsOffset + 7 * 4;
        const int protoOffset = typesOffset + 3 * 4;
        const int methodsOffset = protoOffset + 12;
        const int classOffset = methodsOffset + 2 * 8;
        const int dataOffset = classOffset + 32;
        const int codeOffset = dataOffset + 16;
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        buffer.SetLength(codeOffset + 16 + code.Length * 2);
        void At(int offset) => buffer.Position = offset;
        void U32(int offset, uint value)
        {
            At(offset);
            writer.Write(value);
        }
        At(0);
        writer.Write(Encoding.ASCII.GetBytes("dex\n039\0"));
        U32(36, 112);
        U32(40, 0x12345678);
        U32(56, (uint)strings.Length);
        U32(60, stringsOffset);
        U32(64, 3);
        U32(68, typesOffset);
        U32(72, 1);
        U32(76, protoOffset);
        U32(88, 2);
        U32(92, methodsOffset);
        U32(96, 1);
        U32(100, classOffset);
        U32(typesOffset, 0);
        U32(typesOffset + 4, 1);
        U32(typesOffset + 8, 6);
        U32(protoOffset, 6);
        U32(protoOffset + 4, 2);
        At(methodsOffset);
        writer.Write((ushort)0);
        writer.Write((ushort)0);
        writer.Write(3u);
        writer.Write((ushort)1);
        writer.Write((ushort)0);
        writer.Write(2u);
        U32(classOffset + 4, 1);
        U32(classOffset + 8, uint.MaxValue);
        U32(classOffset + 16, uint.MaxValue);
        U32(classOffset + 24, dataOffset);
        At(dataOffset);
        writer.Write(new byte[] { 0, 0, 1, 0, 0, 1, (byte)((codeOffset & 0x7f) | 0x80), (byte)(codeOffset >> 7) });
        At(codeOffset);
        writer.Write((ushort)4);
        writer.Write((ushort)0);
        writer.Write((ushort)3);
        writer.Write((ushort)(handlerTarget is null ? 0 : 1));
        writer.Write(0u);
        writer.Write((uint)code.Length);
        foreach (var unit in code) writer.Write(unit);
        if (handlerTarget is { } target)
        {
            if ((code.Length & 1) != 0) writer.Write((ushort)0);
            writer.Write(0u);
            writer.Write((ushort)code.Length);
            writer.Write((ushort)1);
            writer.Write(new byte[] { 1, 0, target });
        }
        for (var index = 0; index < strings.Length; index++)
        {
            var offset = (int)buffer.Length;
            At(offset);
            writer.Write((byte)strings[index].Length);
            writer.Write(Encoding.ASCII.GetBytes(strings[index]));
            writer.Write((byte)0);
            U32(stringsOffset + index * 4, (uint)offset);
        }
        U32(32, (uint)buffer.Length);
        return buffer.ToArray();
    }
}
