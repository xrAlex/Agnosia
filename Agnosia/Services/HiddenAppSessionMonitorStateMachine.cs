namespace Agnosia.Services;

internal sealed class HiddenAppSessionMonitorStateMachine
{
    internal const string ScreenNonInteractiveReason = "screen_non_interactive";

    private readonly DateTimeOffset _startedAt;
    private readonly TimeSpan _initialLaunchGracePeriod;
    private readonly TimeSpan _postLaunchTransientUiGracePeriod;
    private readonly TimeSpan _userBackgroundHideDelay;
    private readonly TimeSpan _initialFastPollingWindow;
    private readonly TimeSpan _fastPollInterval;
    private readonly TimeSpan _steadyPollInterval;
    private readonly TimeSpan _idlePollInterval;

    private DateTimeOffset _lastForegroundAt;
    private DateTimeOffset? _inactiveSince;
    private HiddenAppSessionMonitorPhase _phase = HiddenAppSessionMonitorPhase.WaitingForTargetForeground;
    private bool _hasSeenTarget;
    private bool _launchObservationWarningRaised;

    public HiddenAppSessionMonitorStateMachine(
        DateTimeOffset startedAt,
        TimeSpan initialLaunchGracePeriod,
        TimeSpan postLaunchTransientUiGracePeriod,
        TimeSpan userBackgroundHideDelay,
        TimeSpan initialFastPollingWindow,
        TimeSpan fastPollInterval,
        TimeSpan steadyPollInterval,
        TimeSpan idlePollInterval)
    {
        _startedAt = startedAt;
        _lastForegroundAt = startedAt;
        _initialLaunchGracePeriod = initialLaunchGracePeriod;
        _postLaunchTransientUiGracePeriod = postLaunchTransientUiGracePeriod;
        _userBackgroundHideDelay = userBackgroundHideDelay;
        _initialFastPollingWindow = initialFastPollingWindow;
        _fastPollInterval = fastPollInterval;
        _steadyPollInterval = steadyPollInterval;
        _idlePollInterval = idlePollInterval;
    }

    public HiddenAppSessionTransition MoveNext(
        DateTimeOffset now,
        bool deviceInteractive,
        SessionObservation observation,
        TimeSpan shareDelayRemaining = default)
    {
        if (!deviceInteractive)
        {
            _phase = HiddenAppSessionMonitorPhase.Completed;
            return Complete(
                HiddenAppSessionCompletionKind.Immediate,
                ScreenNonInteractiveReason,
                "device_non_interactive",
                observation,
                now);
        }

        var targetForegroundFirstSeen = observation.SawTargetForeground && !_hasSeenTarget;
        if (observation.SawTargetForeground)
            _hasSeenTarget = true;

        if (observation.IsSystemDelegatedFlow)
            return MoveToTargetForegroundOrDelegated(
                observation,
                now,
                targetForegroundFirstSeen,
                "system_delegated_flow");

        if (observation.IsForeground)
            return MoveToTargetForegroundOrDelegated(
                observation,
                now,
                targetForegroundFirstSeen,
                "target_foreground");

        if (shareDelayRemaining > TimeSpan.Zero)
        {
            // At expiry the monitor supplies the first confirmed stop of this share.
            // A return and a new pause between polls must not inherit an earlier timer.
            var previous = ResetInactiveCandidate();
            _phase = HiddenAppSessionMonitorPhase.Sharing;
            return KeepAlive(observation, now, targetForegroundFirstSeen, previous, "share_grace_period") with
            {
                PollDelay = shareDelayRemaining < _steadyPollInterval ? shareDelayRemaining : _steadyPollInterval
            };
        }

        if (observation.ConfirmedInactive
            && observation.InactiveSince is { } confirmedAt && confirmedAt >= _startedAt && confirmedAt <= now)
        {
            // A whole return and exit can fit between two polls. A late DESTROYED
            // without intervening activity must not restart the original delay.
            if (_inactiveSince is null || observation.LastActiveAt > _inactiveSince && observation.LastActiveAt <= confirmedAt)
                _inactiveSince = confirmedAt;
            _phase = HiddenAppSessionMonitorPhase.InactiveCandidate;
            var inactiveFor = now - _inactiveSince.Value;
            if (inactiveFor < _userBackgroundHideDelay)
                return KeepAlive(
                    observation,
                    now,
                    targetForegroundFirstSeen,
                    null,
                    "confirmed_inactivity_delay_pending");
            
            _phase = HiddenAppSessionMonitorPhase.Completed;
            
            return Complete(
                HiddenAppSessionCompletionKind.ConfirmedInvisible,
                "user_backgrounded_or_closed",
                "confirmed_inactivity_delay_elapsed",
                observation,
                now,
                targetForegroundFirstSeen);
        }

        if (!_hasSeenTarget)
        {
            ResetInactiveCandidate();
            _phase = HiddenAppSessionMonitorPhase.WaitingForTargetForeground;
            var shouldRaiseLaunchWarning = !_launchObservationWarningRaised
                                           && now - _startedAt >= _initialLaunchGracePeriod;
            if (shouldRaiseLaunchWarning)
                _launchObservationWarningRaised = true;

            return KeepAlive(
                observation,
                now,
                targetForegroundFirstSeen,
                null,
                "waiting_for_target_foreground",
                shouldRaiseLaunchWarning);
        }

        var resetInactiveSince = ResetInactiveCandidate();
        _phase = HiddenAppSessionMonitorPhase.TargetForegroundOrDelegated;
        var shouldRaiseTransientWarning = now - _lastForegroundAt >= _postLaunchTransientUiGracePeriod;
        if (shouldRaiseTransientWarning)
            _lastForegroundAt = now;

        return KeepAlive(
            observation,
            now,
            targetForegroundFirstSeen,
            resetInactiveSince,
            "inactivity_not_confirmed",
            false,
            shouldRaiseTransientWarning);
    }

    private HiddenAppSessionTransition MoveToTargetForegroundOrDelegated(
        SessionObservation observation,
        DateTimeOffset now,
        bool targetForegroundFirstSeen,
        string reason)
    {
        var previousInactiveSince = ResetInactiveCandidate();
        _hasSeenTarget = true;
        _phase = HiddenAppSessionMonitorPhase.TargetForegroundOrDelegated;
        _lastForegroundAt = now;
        return KeepAlive(
            observation,
            now,
            targetForegroundFirstSeen,
            previousInactiveSince,
            reason);
    }

    private DateTimeOffset? ResetInactiveCandidate()
    {
        var previousInactiveSince = _inactiveSince;
        _inactiveSince = null;
        return previousInactiveSince;
    }

    private HiddenAppSessionTransition KeepAlive(
        SessionObservation observation,
        DateTimeOffset now,
        bool targetForegroundFirstSeen,
        DateTimeOffset? resetInactiveSince,
        string reason,
        bool shouldRaiseLaunchObservationWarning = false,
        bool shouldRaiseTransientUiWarning = false)
    {
        return new HiddenAppSessionTransition(
            HiddenAppSessionTransitionAction.KeepAlive,
            _phase,
            null,
            HiddenAppSessionCompletionKind.None,
            reason,
            targetForegroundFirstSeen,
            resetInactiveSince,
            shouldRaiseLaunchObservationWarning,
            shouldRaiseTransientUiWarning,
            _inactiveSince,
            _inactiveSince is null ? null : now - _inactiveSince.Value,
            GetNextPollDelay(now, observation));
    }

    private HiddenAppSessionTransition Complete(
        HiddenAppSessionCompletionKind completionKind,
        string completionReason,
        string decisionReason,
        SessionObservation observation,
        DateTimeOffset now,
        bool targetForegroundFirstSeen = false)
    {
        return new HiddenAppSessionTransition(
            HiddenAppSessionTransitionAction.Complete,
            _phase,
            completionReason,
            completionKind,
            decisionReason,
            targetForegroundFirstSeen,
            null,
            false,
            false,
            _inactiveSince,
            _inactiveSince is null ? null : now - _inactiveSince.Value,
            GetNextPollDelay(now, observation));
    }

    private TimeSpan GetNextPollDelay(DateTimeOffset now, SessionObservation observation)
    {
        if (_inactiveSince is not null
            || !_hasSeenTarget && now - _startedAt <= _initialFastPollingWindow)
        {
            return _fastPollInterval;
        }

        if (observation.IsSystemDelegatedFlow || observation.IsForeground)
            return _steadyPollInterval;

        return _hasSeenTarget ? _steadyPollInterval : _idlePollInterval;
    }
}

internal enum HiddenAppSessionTransitionAction
{
    KeepAlive,
    Complete
}

internal enum HiddenAppSessionMonitorPhase
{
    WaitingForTargetForeground,
    TargetForegroundOrDelegated,
    Sharing,
    InactiveCandidate,
    Completed
}

internal enum HiddenAppSessionCompletionKind
{
    None,
    Immediate,
    ConfirmedInvisible
}

internal sealed record HiddenAppSessionTransition(
    HiddenAppSessionTransitionAction Action,
    HiddenAppSessionMonitorPhase Phase,
    string? CompletionReason,
    HiddenAppSessionCompletionKind CompletionKind,
    string DecisionReason,
    bool TargetForegroundFirstSeen,
    DateTimeOffset? ResetInactiveSince,
    bool ShouldRaiseLaunchObservationWarning,
    bool ShouldRaiseTransientUiWarning,
    DateTimeOffset? InactiveSince,
    TimeSpan? InactiveFor,
    TimeSpan PollDelay);

internal sealed record SessionObservation(
    bool IsForeground,
    string? TopPackage,
    bool ConfirmedInactive,
    DateTimeOffset? InactiveSince,
    bool SawTargetForeground,
    bool IsSystemDelegatedFlow,
    DateTimeOffset? LastActiveAt = null);
