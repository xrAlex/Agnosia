using Agnosia.Android.Api.Internal;
using Agnosia.Android.Files;
using Android.App.Admin;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Java.Lang;
using Exception = System.Exception;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Platform;

public static class AgnosiaUtilities
{
    private static readonly string[] ParentToManagedActions = AgnosiaActions.ParentToManagedCommandActions;
    private static readonly string[] ManagedToParentActions = AgnosiaActions.ManagedToParentCommandActions;
    private static readonly Lock CrossProfileFiltersSync = new();

    public static ComponentName GetAdminComponent(Context context, Type adminReceiverType)
    {
        return new ComponentName(context, Class.FromType(adminReceiverType));
    }

    public static bool IsProfileOwner(Context context)
    {
        return AndroidSystemApi.GetDevicePolicyManager(context) is { } manager
               && manager.IsProfileOwnerApp(context.PackageName);
    }

    public static void TransferIntentToProfile(Context context, Intent intent)
    {
        TransferIntentToProfileUnsigned(context, intent);
        if (AndroidCommandIntentMapper.TryFromAction(intent.Action, out _))
            AndroidCommandIntentMapper.PutOutgoingIdentity(intent);
        AuthenticationUtility.SignIntent(intent);
    }

    public static bool TryTransferToProfileAndStartActivity(
        Context context,
        Intent intent,
        string logTag,
        string errorMessage,
        out string? error)
    {
        try
        {
            TransferIntentToProfile(context, intent);
            context.StartActivity(intent);
            error = null;
            return true;
        }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
        {
            Log.Warn(logTag, $"{errorMessage} Details: {exception}");
            error = errorMessage;
            return false;
        }
    }

    private static void TransferIntentToProfileUnsigned(Context context, Intent intent)
    {
        if (!TryTransferIntentToProfileUnsigned(context, intent))
            throw new InvalidOperationException("Could not resolve the target-profile activity.");
    }

    private static bool TryTransferIntentToProfileUnsigned(Context context, Intent intent)
    {
        var target = ResolveProfileTargetActivity(context, intent);
        if (target?.ActivityInfo is null) return false;

        var packageName = target.ActivityInfo.PackageName;
        var activityName = target.ActivityInfo.Name;
        if (string.IsNullOrWhiteSpace(packageName) || string.IsNullOrWhiteSpace(activityName))
            throw new InvalidOperationException("Android returned incomplete target-profile activity data.");

        intent.SetComponent(new ComponentName(packageName, activityName));
        return true;
    }

    public static bool HasWorkProfileTarget(Context context)
    {
        var intent = new Intent(AgnosiaActions.ProfilePing);
        return TryTransferIntentToProfileUnsigned(context, intent);
    }

    public static bool HasAssociatedProfile(Context context)
    {
        return Dashboard.AndroidWorkProfileDiagnosticsReader.Read(context).ManagedProfileExists;
    }

    public static void MarkWorkProfileReady()
    {
        var storage = ServiceRegistry.GetRequiredService<LocalStorageManager>();
        storage.SetBoolean(StorageKeys.IsSettingUp, false);
        storage.SetBoolean(StorageKeys.HasSetup, true);
        storage.Remove(StorageKeys.SetupStartedAtUtc);
    }

    public static void MarkWorkProfileResetRequired()
    {
        var storage = ServiceRegistry.GetRequiredService<LocalStorageManager>();
        storage.SetBoolean(StorageKeys.IsSettingUp, false);
        storage.SetBoolean(StorageKeys.HasSetup, true);
        storage.Remove(StorageKeys.SetupStartedAtUtc);
    }

    public static void MarkWorkProfileSetupStarted()
    {
        var storage = ServiceRegistry.GetRequiredService<LocalStorageManager>();
        ServiceRegistry.GetRequiredService<SettingsManager>().QueueSettingsForNewProfile(storage);
        storage.SetBoolean(StorageKeys.IsSettingUp, true);
        storage.SetBoolean(StorageKeys.HasSetup, false);
        storage.SetLong(StorageKeys.SetupStartedAtUtc, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        ClearManagedProfileTracking(storage);
    }

    public static void MarkManagedProfileProvisioned(Context context, Intent? intent)
    {
        var storage = ServiceRegistry.GetRequiredService<LocalStorageManager>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        storage.SetBoolean(StorageKeys.IsSettingUp, true);
        storage.SetBoolean(StorageKeys.HasSetup, false);
        if (storage.GetLong(StorageKeys.SetupStartedAtUtc) <= 0) storage.SetLong(StorageKeys.SetupStartedAtUtc, now);

        storage.SetLong(StorageKeys.ManagedProfileProvisionedAtUtc, now);

        var managedProfileUser = AndroidProvisioningApi.GetManagedProfileUserHandle(intent);
        if (managedProfileUser is null) return;

        storage.SetString(StorageKeys.ManagedProfileUserHandle, managedProfileUser.ToString());
        var userSerial = AndroidSystemApi.GetUserManager(context)?.GetSerialNumberForUser(managedProfileUser) ?? -1;
        if (userSerial >= 0)
            storage.SetLong(StorageKeys.ManagedProfileUserSerial, userSerial);
        else
            storage.Remove(StorageKeys.ManagedProfileUserSerial);
    }

    public static void ClearWorkProfileConfiguredState()
    {
        var storage = ServiceRegistry.GetRequiredService<LocalStorageManager>();
        storage.SetBoolean(StorageKeys.IsSettingUp, false);
        storage.SetBoolean(StorageKeys.HasSetup, false);
        storage.SetBoolean(StorageKeys.OnboardingCompleted, false);
        storage.Remove(StorageKeys.SetupStartedAtUtc);
        storage.Remove(StorageKeys.DirectProfileProvisioning);
        ClearManagedProfileTracking(storage);
        AuthenticationUtility.Reset();
    }

    internal static bool HasPendingDirectProfileSetup()
    {
        var value = ServiceRegistry.GetRequiredService<LocalStorageManager>().GetString(StorageKeys.DirectProfileProvisioning);
        return DirectProfileProvisioningState.BlocksReadiness(value);
    }

    private static void ClearManagedProfileTracking(LocalStorageManager storage)
    {
        storage.Remove(StorageKeys.ManagedProfileProvisionedAtUtc);
        storage.Remove(StorageKeys.ManagedProfileUserHandle);
        storage.Remove(StorageKeys.ManagedProfileUserSerial);
    }

    private static void DisableLauncherActivity(Context context, string launcherActivityName)
    {
        var packageName = context.PackageName;
        if (context.PackageManager is not { } packageManager
            || string.IsNullOrWhiteSpace(packageName)
            || string.IsNullOrWhiteSpace(launcherActivityName))
            return;

        var component = new ComponentName(packageName, launcherActivityName);
        if (packageManager.GetComponentEnabledSetting(component) == ComponentEnabledState.Disabled) return;

        packageManager.SetComponentEnabledSetting(
            component,
            ComponentEnabledState.Disabled,
            ComponentEnableOption.DontKillApp);
    }

    public static void EnforceWorkProfilePolicies(Context context, Type adminReceiverType, string launcherActivityName,
        bool enableProfile = false)
    {
        DisableLauncherActivity(context, launcherActivityName);
        ApplyCrossProfileFileShuttleComponentState(context);
        EnsureCrossProfileCommandActionsRegistered();

        var manager = AndroidSystemApi.GetDevicePolicyManager(context)
                      ?? throw new InvalidOperationException("Android не предоставил управление политиками рабочего профиля.");

        var admin = GetAdminComponent(context, adminReceiverType);
        if (enableProfile) manager.SetProfileEnabled(admin);

        // Android only clears filters as a group. Serialize refreshes and always restore
        // the command routes before adding the optional, one-way sharing route.
        lock (CrossProfileFiltersSync)
        {
            manager.ClearCrossProfileIntentFilters(admin);
            foreach (var action in ParentToManagedActions) AddParentToManagedCrossProfileIntent(manager, admin, action);
            foreach (var action in ManagedToParentActions) AddManagedToParentCrossProfileIntent(manager, admin, action);
            if (ServiceRegistry.GetRequiredService<LocalStorageManager>().GetBoolean(StorageKeys.AllowSharingToPersonalProfile))
            {
                using var share = new IntentFilter(Intent.ActionSend);
                share.AddAction(Intent.ActionSendMultiple);
                share.AddCategory(Intent.CategoryDefault);
                share.AddDataType("*/*");
                manager.AddCrossProfileIntentFilter(admin, share, DevicePolicyManagerFlags.ParentCanAccessManaged);
            }
        }

        AndroidPolicyApi.ApplyCrossProfileContactsPolicy(manager, admin, true);
        TryEnsureRequiredCrossProfilePackages(manager, admin, nameof(AgnosiaUtilities));
    }

    public static void ApplyCrossProfileFileShuttleComponentState(Context context)
    {
        if (context.PackageManager is not { } packageManager
            || string.IsNullOrWhiteSpace(context.PackageName))
            return;

        var component = new ComponentName(
            context.PackageName,
            AndroidCommandContract.FileShuttleDocumentsProviderComponent);
        var enabled = ServiceRegistry.GetRequiredService<LocalStorageManager>().GetBoolean(StorageKeys.CrossProfileFileShuttleEnabled);
        if (!enabled)
        {
            AgnosiaFileShuttleClientBroker.Disconnect();
            AgnosiaFileShuttleService.Stop(context);
        }
        var state = enabled
            ? ComponentEnabledState.Enabled
            : ComponentEnabledState.Disabled;

        if (packageManager.GetComponentEnabledSetting(component) == state) return;

        packageManager.SetComponentEnabledSetting(
            component,
            state,
            ComponentEnableOption.DontKillApp);
    }

    public static void EnforceUserRestrictions(Context context, Type adminReceiverType)
    {
        if (AndroidSystemApi.GetDevicePolicyManager(context) is not { } manager) return;

        var admin = GetAdminComponent(context, adminReceiverType);
        manager.ClearUserRestriction(admin, UserManager.DisallowInstallApps);
        manager.ClearUserRestriction(admin, UserManager.DisallowInstallUnknownSources);
        manager.ClearUserRestriction(admin, UserManager.DisallowUninstallApps);
        AndroidPolicyApi.DisableParentProfileAppLinking(manager, admin);
    }

    private static void AddCrossProfileIntent(DevicePolicyManager manager, ComponentName admin, string action,
        DevicePolicyManagerFlags flag)
    {
        var filter = new IntentFilter(action);
        filter.AddCategory(Intent.CategoryDefault);
        manager.AddCrossProfileIntentFilter(admin, filter, flag);
    }

    private static void AddParentToManagedCrossProfileIntent(DevicePolicyManager manager, ComponentName admin,
        string action)
    {
        AddCrossProfileIntent(manager, admin, action, DevicePolicyManagerFlags.ManagedCanAccessParent);
    }

    private static void AddManagedToParentCrossProfileIntent(DevicePolicyManager manager, ComponentName admin,
        string action)
    {
        AddCrossProfileIntent(manager, admin, action, DevicePolicyManagerFlags.ParentCanAccessManaged);
    }

    private static void TryEnsureRequiredCrossProfilePackages(DevicePolicyManager manager,
        ComponentName admin,
        string logTag)
    {
        try
        {
            var current = manager.GetCrossProfilePackages(admin).ToArray();
            var required = AndroidPackageAccessPolicy.ApplyRequiredCrossProfilePackages(current);
            if (current.Length == required.Length
                && current.ToHashSet(StringComparer.Ordinal).SetEquals(required))
                return;

            manager.SetCrossProfilePackages(admin, required);
        }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
        {
            Log.Warn(logTag, $"Failed to enforce required cross-profile package policy: {exception}");
        }
    }

    private static void EnsureCrossProfileCommandActionsRegistered()
    {
        var duplicateActions = ParentToManagedActions
            .Concat(ManagedToParentActions)
            .CountBy(static action => action, StringComparer.Ordinal)
            .Where(static pair => pair.Value > 1)
            .Select(static pair => pair.Key)
            .ToArray();
        if (duplicateActions.Length > 0)
            throw new InvalidOperationException(
                "Duplicate cross-profile command action registration: " + string.Join(", ", duplicateActions));

        EnsureActionsRegistered(
            AgnosiaActions.ParentToManagedCommandActions,
            ParentToManagedActions,
            "parent-to-managed");
        EnsureActionsRegistered(
            AgnosiaActions.ManagedToParentCommandActions,
            ManagedToParentActions,
            "managed-to-parent");
        EnsureTargetProfileActivityActionsRegistered();
    }

    private static void EnsureActionsRegistered(
        IEnumerable<string> declaredActions,
        IEnumerable<string> registeredActions,
        string direction)
    {
        var registered = registeredActions.ToHashSet(StringComparer.Ordinal);
        var missingActions = declaredActions
            .Where(action => !registered.Contains(action))
            .ToArray();
        if (missingActions.Length == 0) return;

        throw new InvalidOperationException(
            $"Missing {direction} cross-profile command action registration: {string.Join(", ", missingActions)}");
    }

    private static void EnsureTargetProfileActivityActionsRegistered()
    {
        var crossProfileActions = ParentToManagedActions
            .Concat(ManagedToParentActions)
            .ToHashSet(StringComparer.Ordinal);
        var localOnlyActions = AgnosiaActions.LocalOnlyTargetProfileActivityActions.ToHashSet(StringComparer.Ordinal);
        var missingActions = AgnosiaActions.TargetProfileActivityActions
            .Where(action => !localOnlyActions.Contains(action))
            .Where(action => !crossProfileActions.Contains(action))
            .ToArray();
        if (missingActions.Length == 0) return;

        throw new InvalidOperationException(
            "Target-profile activity command actions are missing cross-profile filters: " +
            string.Join(", ", missingActions));
    }

    private static ResolveInfo? ResolveProfileTargetActivity(Context context, Intent intent)
    {
        var flags = AndroidSystemApi.GetQueryIntentActivityFlags();
        var activities = context.PackageManager?.QueryIntentActivities(intent, flags);
        if (activities is null) return null;

        foreach (var activity in activities)
            if (AndroidSystemApi.IsCrossProfileIntentForwarder(activity)) return activity;

        return null;
    }
}
