using Agnosia.Services;

namespace Agnosia.Android.Services;

internal sealed record HiddenAppUsageEvent(long Timestamp, int Type, string? PackageName, string? ClassName)
{
    public bool MatchesActivity(HiddenAppUsageEvent? other) =>
        other is not null && !string.IsNullOrEmpty(ClassName)
        && ClassName == other.ClassName && PackageName == other.PackageName;
}

// One instance per launch. Only the latest relevant events are retained, never usage history.
internal sealed class HiddenAppUsageObservationReducer(
    string packageName, DateTimeOffset startedAt, long? restoredShareStartedAt = null,
    bool hasSystemIntentResolver = false, Func<string, bool>? isSystemPackage = null,
    Func<string, string, bool>? isDocumentPicker = null)
{
    public const string IntentResolverPackage = "com.android.intentresolver";
    private const string PlayStorePackage = "com.android.vending";
    private const int DirectTransitionMilliseconds = 3000;
    private HiddenAppUsageEvent? _target;
    private ActivityWindow? _foreground;
    private ActivityWindow? _targetWindow;
    private readonly Dictionary<string, long> _activityStoppedAt = new(StringComparer.Ordinal);
    private long _targetPausedAt;
    private bool _foregroundIsSystemWindow;
    private string? _systemPickerPackage;
    private string? _delegatedOwner;
    private long? _delegationEndedAt;
    private bool _sawTarget;

    public long? ShareStartedAtUnixTimeMilliseconds { get; private set; } = restoredShareStartedAt;
    public long? FirstStopAfterPause { get; private set; }

    public bool HasTargetTransitionSince(DateTimeOffset time) =>
        _target is { } target && target.Timestamp >= time.ToUnixTimeMilliseconds();

    public SessionObservation Reduce(IEnumerable<HiddenAppUsageEvent>? events)
    {
        if (events is null) return new(false, null, false, null, _sawTarget, false);

        foreach (var item in events.OrderBy(item => item.Timestamp))
        {
            if (item.Timestamp < startedAt.ToUnixTimeMilliseconds()
                || !HiddenAppUsageEventPolicy.IsLifecycleTransition(item.Type)) continue;
            if (HiddenAppUsageEventPolicy.IsForeground(item.Type))
                ObserveResume(item);
            else
            {
                var window = item.PackageName == packageName ? _targetWindow : _foreground;
                var covered = window != _foreground && _foreground is { StoppedAt: null }
                    && item.Timestamp >= _foreground.Resume.Timestamp;
                if (window is not null && !window.TryApplyTransition(item, covered)) continue;
            }

            if (item.PackageName == packageName) ObserveTarget(item);
        }

        if (_target is null) return new(false, _foreground?.PackageName, false, null, _sawTarget, false);
        if (HiddenAppUsageEventPolicy.IsForeground(_target.Type))
            return new(true, packageName, false, null, true, false);

        // A late stop of the old Activity is not evidence that the new one disappeared,
        // even when a translucent window from another package has taken focus.
        if (_targetWindow?.Resume is { } resumed && !string.IsNullOrEmpty(resumed.ClassName)
            && resumed.ClassName != _target.ClassName
            && _activityStoppedAt.GetValueOrDefault(resumed.ClassName) < resumed.Timestamp)
            return new(_foreground?.PackageName == packageName, _foreground?.PackageName, false, null, true, false);

        var stopped = HiddenAppUsageEventPolicy.IsConfirmedInvisible(_target.Type);
        DateTimeOffset? inactiveSince = stopped ? DateTimeOffset.FromUnixTimeMilliseconds(_target.Timestamp) : null;
        // A pause may arrive in a later query than the system window it opened.
        if (_foregroundIsSystemWindow && _foreground is { } foreground && IsRecentTargetExit(foreground.Resume))
            _delegatedOwner ??= foreground.PackageName;
        if (_delegatedOwner is not null || IsTransientSystemPackage(_foreground?.PackageName))
        {
            if (_foreground?.StoppedAt is not { } endedAt)
                return _delegatedOwner is not null
                    ? new(false, _foreground?.PackageName, false, inactiveSince, _sawTarget, true)
                    : new(true, _foreground?.PackageName, false, null, _sawTarget, false);

            // Personal Home does not produce a RESUMED event in the work profile. Count
            // background time from the end of the delegated window, only if the source stopped.
            _delegationEndedAt = endedAt;
        }

        if (stopped && _delegationEndedAt is { } end && end > _target.Timestamp)
            inactiveSince = DateTimeOffset.FromUnixTimeMilliseconds(end);
        var lastActive = _delegationEndedAt ?? _targetWindow?.Resume.Timestamp;
        return new(false, _foreground?.PackageName, stopped, inactiveSince, _sawTarget, false,
            lastActive is { } timestamp ? DateTimeOffset.FromUnixTimeMilliseconds(timestamp) : null);
    }

    private void ObserveResume(HiddenAppUsageEvent item)
    {
        // A replay can include PAUSED and RESUMED with the same millisecond and class.
        // In that case the matching RESUMED must consume the replayed pause again.
        if (_foreground is { } previous && (item.Timestamp < previous.Resume.Timestamp
            || item == previous.Resume && previous.PausedAt != item.Timestamp)) return;

        ObserveShareTransition(item);
        // A stopped delegated window can be followed by an independent launch in
        // the same query. Do not reuse the source's old pause for that new visit.
        if (_delegatedOwner is not null && _foreground?.StoppedAt is { } ended)
            _delegationEndedAt = ended;
        _foregroundIsSystemWindow = item.PackageName != packageName && item.PackageName != PlayStorePackage
            && IsSystemDelegatedFlow(item.PackageName, item.ClassName);
        var owner = GetDelegatedOwner(item);
        if (item.PackageName == packageName)
            _delegationEndedAt = null;
        else if (owner is null && (_delegatedOwner is not null || IsTransientSystemPackage(_foreground?.PackageName))
                 && _foreground is { } last && (last.StoppedAt is not null || last.IsPaused))
            _delegationEndedAt = last.StoppedAt ?? item.Timestamp;
        _delegatedOwner = owner;
        _foreground = new ActivityWindow(item, _foreground is { IsPaused: true } && item.MatchesActivity(_foreground.Resume));
    }

    private string? GetDelegatedOwner(HiddenAppUsageEvent item)
    {
        var next = item.PackageName;
        if (next is null || next == packageName) return null;

        // Remember the original window across its own redirects and verified system
        // prompts (for example Play -> Google sign-in -> Play), never across Home.
        if (_delegatedOwner is not null && _foreground is { StoppedAt: null } last
            && (last.IsPaused || item.Timestamp == last.Resume.Timestamp)
            && (next == _delegatedOwner && (next == PlayStorePackage || next == _systemPickerPackage || _foregroundIsSystemWindow)
                || IsTransientSystemPackage(next) && isSystemPackage?.Invoke(next) == true))
            return _delegatedOwner;

        if (next == PlayStorePackage && _foreground is { IsPaused: true } source && source.PackageName == packageName
            && item.Timestamp - source.PausedAt is >= 0 and <= DirectTransitionMilliseconds
            && isSystemPackage?.Invoke(next) == true)
            return next;
        return _foregroundIsSystemWindow && IsRecentTargetExit(item) ? next : null;
    }

    private bool IsRecentTargetExit(HiddenAppUsageEvent item) =>
        _delegationEndedAt is null && _target is { } target
        && (HiddenAppUsageEventPolicy.CanStartDelegatedFlow(target.Type)
            && item.Timestamp - target.Timestamp is >= 0 and <= 15000
            || _targetPausedAt > 0 && _targetPausedAt >= (_targetWindow?.Resume.Timestamp ?? 0)
            && item.Timestamp - _targetPausedAt is >= 0 and <= 15000);

    private void ObserveTarget(HiddenAppUsageEvent item)
    {
        if (_target is null || item.Timestamp >= _target.Timestamp) _target = item;
        if (HiddenAppUsageEventPolicy.IsForeground(item.Type))
        {
            _sawTarget = true;
            var newer = _targetWindow is null || item.Timestamp > _targetWindow.Resume.Timestamp;
            if (newer) FirstStopAfterPause = null;
            // Overlapping queries can deliver the source's new RESUMED after its
            // picker is already in the foreground. A replay of the old visit cannot reopen it.
            if (newer && item.Timestamp > _delegationEndedAt) _delegationEndedAt = null;
            // A replay from before a dialog took focus must not replace the original
            // target window and lose its pending stop from the previous instance.
            if (_foreground?.Resume == item) _targetWindow = _foreground;
            else if (newer) _targetWindow = new ActivityWindow(item, false);
        }
        else if (HiddenAppUsageEventPolicy.IsPaused(item.Type) && item.Timestamp > _targetPausedAt)
        {
            _targetPausedAt = item.Timestamp;
            FirstStopAfterPause = null;
        }
        else if (HiddenAppUsageEventPolicy.IsConfirmedInvisible(item.Type))
        {
            // STOPPED can precede the chooser's RESUMED. Keep it separately so a later
            // DESTROYED in the same query does not extend an accepted share.
            if (_targetWindow?.Resume is { } source && item.ClassName == source.ClassName
                && _targetPausedAt >= source.Timestamp && item.Timestamp >= _targetPausedAt)
                FirstStopAfterPause ??= item.Timestamp;
            var activity = item.ClassName ?? string.Empty;
            _activityStoppedAt[activity] = Math.Max(_activityStoppedAt.GetValueOrDefault(activity), item.Timestamp);
            if (_activityStoppedAt.Count > 64)
                _activityStoppedAt.Remove(_activityStoppedAt.MinBy(pair => pair.Value).Key);
        }
    }

    private void ObserveShareTransition(HiddenAppUsageEvent item)
    {
        // QueryEvents overlaps previous batches and replays the session after process death.
        // Only a return to the source can end one share and allow the next one.
        if (item.PackageName == packageName && item.Timestamp > ShareStartedAtUnixTimeMilliseconds)
            ShareStartedAtUnixTimeMilliseconds = null;

        if (ShareStartedAtUnixTimeMilliseconds is null
            && _foreground?.PackageName == packageName && _targetPausedAt >= _foreground.Resume.Timestamp
            && item.Timestamp - _targetPausedAt is >= 0 and <= DirectTransitionMilliseconds
            && IsSystemChooser(item))
            ShareStartedAtUnixTimeMilliseconds = item.Timestamp;
    }

    private bool IsSystemChooser(HiddenAppUsageEvent item) =>
        item.PackageName == "android" && item.ClassName == "com.android.internal.app.ChooserActivity"
        || hasSystemIntentResolver && item.PackageName == IntentResolverPackage
        && item.ClassName is "com.android.intentresolver.ChooserActivity" or "com.android.intentresolver.ChooserActivityLauncher";

    private static bool IsTransientSystemPackage(string? packageName) => packageName is
        "com.google.android.permissioncontroller" or "com.android.permissioncontroller" or "com.google.android.gms";

    private bool IsSystemDelegatedFlow(string? packageName, string? className)
    {
        if (packageName is "com.android.settings" or "com.google.android.permissioncontroller"
            or "com.android.permissioncontroller" or "com.android.packageinstaller"
            or "com.google.android.documentsui" or "com.android.documentsui") return true;
        if (packageName is null || className is null) return false;
        if (isDocumentPicker?.Invoke(packageName, className) == true)
        {
            // Internal screens (e.g. Details) may continue a picker session, but only
            // a registered picker activity can start one for a vendor's file manager.
            _systemPickerPackage = packageName;
            return true;
        }
        return (className.Contains("AppNotificationSettingsActivity", StringComparison.Ordinal)
                || className.Contains("Permission", StringComparison.Ordinal)
                || className.Contains("PackageInstaller", StringComparison.Ordinal))
               && isSystemPackage?.Invoke(packageName) == true;
    }

    // UsageEvents exposes the Activity class, but not an ID for each instance. Keep the
    // target's state even while another package has focus, e.g. a translucent dialog.
    private sealed class ActivityWindow(HiddenAppUsageEvent resume, bool overlapsPrevious)
    {
        private HiddenAppUsageEvent? _previousExit;
        public HiddenAppUsageEvent Resume { get; } = resume;
        public string? PackageName => Resume.PackageName;
        public long? PausedAt { get; private set; }
        public long? StoppedAt { get; private set; }
        public bool IsPaused => PausedAt is not null && StoppedAt is null;

        public bool TryApplyTransition(HiddenAppUsageEvent item, bool covered)
        {
            if (item.Timestamp < Resume.Timestamp || !item.MatchesActivity(Resume)) return true;
            if (HiddenAppUsageEventPolicy.IsPaused(item.Type))
            {
                PausedAt = item.Timestamp;
                return true;
            }

            // A stops after B has resumed. If B immediately opens a dialog before A
            // stops, STOPPED and its follow-up DESTROYED still describe a single exit.
            if (overlapsPrevious && StoppedAt is null && (PausedAt is null || _previousExit == item
                || covered && IsOverlappingExit(item)))
            {
                _previousExit ??= item;
                return false;
            }
            StoppedAt ??= item.Timestamp;
            return true;
        }

        private bool IsOverlappingExit(HiddenAppUsageEvent item) =>
            _previousExit is { } previous
                ? item.Timestamp >= previous.Timestamp && HiddenAppUsageEventPolicy.IsDestroyAfterStop(previous.Type, item.Type)
                : item.Timestamp - Resume.Timestamp <= DirectTransitionMilliseconds;
    }
}
