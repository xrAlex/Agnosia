using Agnosia.Android.Commands.Handlers;
using Android.Content;

namespace Agnosia.Android.Services;

public sealed partial class HiddenAppSessionMonitorService
{
    // The caller holds the package operation gate for the entire operation.
    internal static FreezeIsolatedAppsResult FreezeWidgetSessionsUnderGate(Context context)
    {
        if (!TryLoadPersistedState(out var state)) return new(0, 0, []);

        var now = DateTimeOffset.UtcNow;
        state = UpdatePersistedState(current => current.PrepareForWidgetFreeze(now));
        // Temporary policy visibility is owned by its recovery path, not an open
        // isolated app. Leave its pending retry intact.
        var packages = state.PendingHides
            .Where(pending => pending.Reason != HiddenAppSessionStoreState.TemporaryPolicyVisibilityReason)
            .GroupBy(pending => pending.Session.PackageName, StringComparer.Ordinal)
            .ToArray();
        var failed = 0;
        var outcomes = new List<WidgetFreezeOutcome>();
        ComponentName? admin = null;
        try
        {
            RequestPendingWidgetNotifications(context, state.PendingParentNotifications);
            foreach (var package in packages)
            {
                var outcome = TryHidePackage(context, package.First(), ref admin);
                if (outcome == HiddenAppHideAttemptResult.Failed) failed++;
                if (outcome != HiddenAppHideAttemptResult.NoHideRequired)
                    outcomes.Add(new WidgetFreezeOutcome(package.Key,
                        package.MaxBy(item => item.Session.StartedAtUnixTimeMilliseconds)!.Session.ParentCallbackLaunchId,
                        outcome == HiddenAppHideAttemptResult.ConfirmedHidden));
                var ids = package.Select(pending => pending.Session.SessionId).ToArray();
                var completedAt = DateTimeOffset.UtcNow;
                state = UpdatePersistedState(current =>
                {
                    foreach (var id in ids)
                        current = outcome == HiddenAppHideAttemptResult.Failed
                            ? current.RecordHideFailure(id, completedAt)
                            : current.ConfirmHidden(id, completedAt);
                    return current;
                });
                foreach (var item in package)
                    Widgets.WidgetHideResultReceiver.OnHideAttempt(context, item, outcome);
                if (outcome != HiddenAppHideAttemptResult.Failed)
                    RequestPendingWidgetNotifications(context, state.PendingParentNotifications
                        .Where(pending => ids.Contains(pending.Session.SessionId)));
            }
        }
        finally
        {
            // Reload the service's in-memory state even when every hide succeeded.
            // Its retry loop and the active monitor may still hold the old snapshot.
            if (packages.Length > 0)
                EnsurePendingHideRetryRunning(context);
        }

        return new(packages.Length, failed, outcomes.ToArray());
    }

    private static void RequestPendingWidgetNotifications(Context context,
        IEnumerable<HiddenAppPendingParentNotificationState> notifications)
    {
        foreach (var pending in notifications)
            if (pending.Session.ParentCallbackLaunchId is { Length: > 0 } launchId)
                WorkVpnRecoveryAlarm.RequestImmediateDelivery(context, pending.Session.PackageName, launchId);
    }
}
