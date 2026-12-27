namespace Agnosia.Models;

public enum ApkCheckState
{
    NotChecked,
    Checked,
    Partial,
    Unavailable,
    Protected,
    LimitReached
}

public enum PrivacySignal
{
    LegacyInventory,
    QueriesVpnServices,
    PackageList,
    PackageLookup,
    VpnLookup,
    VpnTransport,
    DynamicCode,
    RemoteCode,
    Analytics,
    AdvertisingId,
    WebBridge,
    UsageHistory,
    DeviceId,
    AccessibilityWindows,
    AccessibilityGestures,
    AccessibilityScreenshots,
    AccessibilityKeys,
    UnusualSms,
    UnusualBackgroundLocation,
    UnusualVpnLookup,
    NewVpnTargets,
    NewCodeLoading,
    NewPackageInventory,
    VpnServiceLookup,
    DeclaredVpnService,
    DeclaredScreenCapture,
    DeclaredAssistantScreenAccess,
    UnusualCallLog,
    ClipboardRead,
    KeyboardLookup,
    AccessibilityLookup,
    DeveloperSettings,
    ProxyLookup,
    WifiIdentity,
    DeviceCharacteristics,
    AndroidId,
    Firebase,
    AppsFlyer,
    Adjust,
    AppMetrica,
    MyTracker,
    Amplitude,
    Mixpanel,
    UnusualContacts,
    NewAnalytics,
    NewVpnLookup,
    NewIdentifiers,
    InventoryWithIdentifier,
    NetworkChecks,
    DeviceProfile
}

public enum PrivacyCategory { Unknown, Game, Maps, News, Audio, Video, Image, Calculator }

[Flags]
public enum ApkCoverageGap
{
    None = 0,
    ArchiveLimit = 1,
    CodeLimit = 2,
    Timeout = 4,
    ReadError = 8,
    UnsupportedDex = 16,
    IncompleteDex = 32,
    DynamicCall = 64,
    Encrypted = 128
}

/// <summary>Counts refer to files, not methods or confirmed behaviour. Partial files are included in DexRead.</summary>
public sealed record ApkCodeCoverage
{
    public int DexFiles { get; init; }
    public int DexRead { get; init; }
    public int DexPartial { get; init; }
    public int NativeFiles { get; init; }
    public int NativeInspected { get; init; }
    public int NativePartial { get; init; }
    public bool HasJavaBindings { get; init; }
    public bool ImportsLibraryLoader { get; init; }
    public bool ImportsProcessExecution { get; init; }
    public ApkCoverageGap Gaps { get; init; }
    public bool HasMore { get; init; }
    public int CompletedSlices { get; init; }
}

// Compact, profile-local evidence. Never send the target package list or raw APK strings.
public sealed record AppPrivacyReport
{
    public string InstallationId { get; init; } = string.Empty;
    public bool RetryRecommended { get; init; }
    public bool CheckingInProfile { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool NeedsCodeCheck => CodeState == ApkCheckState.NotChecked || RetryRecommended || Coverage?.HasMore == true;
    public PrivacyCategory Category { get; init; }
    public ApkCheckState ManifestState { get; init; }
    public ApkCheckState CodeState { get; init; }
    public ApkCodeCoverage? Coverage { get; init; }
    public int VpnTargetCount { get; init; }
    public int? VisibleVpnCount { get; init; }
    public PrivacySignal[] Signals { get; init; } = [];
    public string[] PotentialPermissions { get; init; } = [];
    public string[] AddedPermissions { get; init; } = [];
    public string[] RemovedPermissions { get; init; } = [];
}
