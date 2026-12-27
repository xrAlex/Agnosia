namespace Agnosia.Android.Api.Commands;

public static class AgnosiaActions
{
    public const string CommandResult = "agnosia.action.COMMAND_RESULT";
    public const string ConnectCommandProvider = "agnosia.action.CONNECT_COMMAND_PROVIDER";
    public const string FinalizeProvision = "agnosia.action.FINALIZE_PROVISION";
    public const string ProfilePing = "agnosia.action.TRY_START_SERVICE";
    public const string QueryApps = "agnosia.action.QUERY_APPS";
    public const string QueryAppIcon = "agnosia.action.QUERY_APP_ICON";
    public const string QueryAppIcons = "agnosia.action.QUERY_APP_ICONS";
    public const string QueryLogs = "agnosia.action.QUERY_LOGS";
    public const string ClearLogs = "agnosia.action.CLEAR_LOGS";
    public const string QueryCrossProfilePackages = "agnosia.action.QUERY_CROSS_PROFILE_PACKAGES";
    public const string QueryPermissions = "agnosia.action.QUERY_PERMISSIONS";
    public const string QueryUsageStatsAccess = "agnosia.action.QUERY_USAGE_STATS_ACCESS";
    public const string RequestUsageStatsAccess = "agnosia.action.REQUEST_USAGE_STATS_ACCESS";
    public const string QueryPackageInstallAccess = "agnosia.action.QUERY_PACKAGE_INSTALL_ACCESS";
    public const string RequestPackageInstallAccess = "agnosia.action.REQUEST_PACKAGE_INSTALL_ACCESS";
    public const string ConfigureWorkKeyboard = "agnosia.action.CONFIGURE_WORK_KEYBOARD";
    public const string QueryAllFilesAccess = "agnosia.action.QUERY_ALL_FILES_ACCESS";
    public const string QueryPackageState = "agnosia.action.QUERY_PACKAGE_STATE";
    public const string QueryAppPermissions = "agnosia.action.QUERY_APP_PERMISSIONS";
    public const string QueryAppRisk = "agnosia.action.QUERY_APP_RISK";
    public const string RequestAllFilesAccess = "agnosia.action.REQUEST_ALL_FILES_ACCESS";
    public const string InstallPackage = "agnosia.action.INSTALL_PACKAGE";
    public const string UninstallPackage = "agnosia.action.UNINSTALL_PACKAGE";
    public const string FreezePackage = "agnosia.action.FREEZE_PACKAGE";
    public const string UnfreezePackage = "agnosia.action.UNFREEZE_PACKAGE";
    public const string RevokeRuntimePermissions = "agnosia.action.REVOKE_RUNTIME_PERMISSIONS";
    public const string SetLockdownEnabled = "agnosia.action.SET_LOCKDOWN_ENABLED";
    public const string SetLockdownInternetAccess = "agnosia.action.SET_LOCKDOWN_INTERNET_ACCESS";
    public const string UnfreezeAndLaunch = "agnosia.action.UNFREEZE_AND_LAUNCH";
    public const string PrepareHiddenShortcut = "agnosia.action.PREPARE_HIDDEN_SHORTCUT";
    public const string CreateHiddenShortcut = "agnosia.action.CREATE_HIDDEN_SHORTCUT";
    public const string LaunchHiddenAppShortcut = "agnosia.action.LAUNCH_HIDDEN_APP_SHORTCUT";
    public const string LaunchAppProxy = "agnosia.action.LAUNCH_APP_PROXY";
    public const string ShortcutPinned = "agnosia.action.SHORTCUT_PINNED";
    public const string SetCrossProfileInteraction = "agnosia.action.SET_CROSS_PROFILE_INTERACTION";
    public const string StartFileShuttleParentToWork = "agnosia.action.START_FILE_SHUTTLE_PARENT_TO_WORK";
    public const string StartFileShuttleWorkToParent = "agnosia.action.START_FILE_SHUTTLE_WORK_TO_PARENT";
    public const string SynchronizePreference = "agnosia.action.SYNCHRONIZE_PREFERENCE";
    public const string WorkAppFrozen = "agnosia.action.WORK_APP_FROZEN";
    public const string PackageInstallerCallback = "agnosia.action.PACKAGEINSTALLER_CALLBACK";

    public static readonly string[] ParentToManagedCommandActions =
    [
        ConnectCommandProvider,
        ProfilePing,
        QueryApps,
        QueryAppIcon,
        QueryAppIcons,
        QueryLogs,
        ClearLogs,
        QueryCrossProfilePackages,
        QueryPermissions,
        QueryUsageStatsAccess,
        RequestUsageStatsAccess,
        QueryPackageInstallAccess,
        RequestPackageInstallAccess,
        ConfigureWorkKeyboard,
        QueryAllFilesAccess,
        QueryPackageState,
        QueryAppPermissions,
        QueryAppRisk,
        RequestAllFilesAccess,
        InstallPackage,
        UninstallPackage,
        FreezePackage,
        UnfreezePackage,
        RevokeRuntimePermissions,
        SetLockdownEnabled,
        SetLockdownInternetAccess,
        UnfreezeAndLaunch,
        PrepareHiddenShortcut,
        CreateHiddenShortcut,
        LaunchAppProxy,
        SetCrossProfileInteraction,
        StartFileShuttleParentToWork,
        SynchronizePreference
    ];

    public static readonly string[] ManagedToParentCommandActions =
    [
        StartFileShuttleWorkToParent,
        FinalizeProvision
    ];

    public static readonly string[] TargetProfileActivityActions =
    [
        ConnectCommandProvider,
        FinalizeProvision,
        ProfilePing,
        QueryApps,
        QueryAppIcon,
        QueryAppIcons,
        QueryLogs,
        ClearLogs,
        QueryCrossProfilePackages,
        QueryPermissions,
        QueryUsageStatsAccess,
        RequestUsageStatsAccess,
        QueryPackageInstallAccess,
        RequestPackageInstallAccess,
        ConfigureWorkKeyboard,
        QueryAllFilesAccess,
        QueryPackageState,
        QueryAppPermissions,
        QueryAppRisk,
        RequestAllFilesAccess,
        InstallPackage,
        UninstallPackage,
        FreezePackage,
        UnfreezePackage,
        RevokeRuntimePermissions,
        SetLockdownEnabled,
        SetLockdownInternetAccess,
        PrepareHiddenShortcut,
        CreateHiddenShortcut,
        UnfreezeAndLaunch,
        LaunchAppProxy,
        SetCrossProfileInteraction,
        StartFileShuttleParentToWork,
        StartFileShuttleWorkToParent,
        SynchronizePreference,
        PackageInstallerCallback
    ];

    public static readonly string[] LocalOnlyTargetProfileActivityActions =
    [
        PackageInstallerCallback
    ];
}
