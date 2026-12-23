// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Logging;

namespace Headless.Coordination;

internal static partial class LoggerExtensions
{
    // EventId 1 was the generated-node-id warning; host-name discovery now lives in Headless.Core, which logs it.

    [LoggerMessage(
        EventId = 2,
        EventName = "MembershipEventDropped",
        Level = LogLevel.Warning,
        Message = "Dropped coordination membership event {EventType} for {Identity} because a subscriber is lagging."
    )]
    internal static partial void MembershipEventDropped(this ILogger logger, string eventType, NodeIdentity identity);

    [LoggerMessage(
        EventId = 3,
        EventName = "LocalMembershipLost",
        Level = LogLevel.Critical,
        Message = "Local coordination membership identity {Identity} was rejected by the store and is now lost."
    )]
    internal static partial void LocalMembershipLost(this ILogger logger, NodeIdentity identity);

    [LoggerMessage(
        EventId = 4,
        EventName = "StopApplicationFailed",
        Level = LogLevel.Error,
        Message = "Failed to stop the host after local coordination membership identity {Identity} was lost."
    )]
    internal static partial void StopApplicationFailed(this ILogger logger, Exception exception, NodeIdentity identity);

    [LoggerMessage(
        EventId = 5,
        EventName = "LivenessReadFailed",
        Level = LogLevel.Error,
        Message = "Coordination heartbeat tick failed while reading authoritative liveness; no stale membership events were emitted."
    )]
    internal static partial void LivenessReadFailed(this ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 6,
        EventName = "MembershipRegistrationRetry",
        Level = LogLevel.Warning,
        Message = "Coordination membership registration attempt {Attempt}/{MaxAttempts} failed; retrying with backoff."
    )]
    internal static partial void MembershipRegistrationRetry(
        this ILogger logger,
        Exception exception,
        int attempt,
        int maxAttempts
    );

    [LoggerMessage(
        EventId = 7,
        EventName = "LeaveOnShutdownTimedOut",
        Level = LogLevel.Warning,
        Message = "Coordination graceful leave timed out during host shutdown; the store will reclaim the membership after the dead threshold."
    )]
    internal static partial void LeaveOnShutdownTimedOut(this ILogger logger);

    [LoggerMessage(
        EventId = 8,
        EventName = "LeaveOnShutdownFailed",
        Level = LogLevel.Error,
        Message = "Coordination graceful leave failed during host shutdown; the store will reclaim the membership after the dead threshold."
    )]
    internal static partial void LeaveOnShutdownFailed(this ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 9,
        EventName = "MembershipRegistrationFailed",
        Level = LogLevel.Error,
        Message = "Coordination membership registration failed after {MaxAttempts} attempts; stopping the membership loop without stopping the host."
    )]
    internal static partial void MembershipRegistrationFailed(
        this ILogger logger,
        Exception exception,
        int maxAttempts
    );

    [LoggerMessage(
        EventId = 10,
        EventName = "HeartbeatFailed",
        Level = LogLevel.Error,
        Message = "Coordination heartbeat for {Identity} failed with {Remaining} of fence budget left; the node self-fences {FenceBudget} after its last confirmed store write."
    )]
    internal static partial void HeartbeatFailed(
        this ILogger logger,
        Exception exception,
        NodeIdentity identity,
        TimeSpan remaining,
        TimeSpan fenceBudget
    );

    [LoggerMessage(
        EventId = 11,
        EventName = "SelfFenceFailed",
        Level = LogLevel.Error,
        Message = "Coordination self-fence for {Identity} failed while signalling local membership loss."
    )]
    internal static partial void SelfFenceFailed(this ILogger logger, Exception exception, NodeIdentity identity);

    [LoggerMessage(
        EventId = 12,
        EventName = "DrainWaitCutShort",
        Level = LogLevel.Warning,
        Message = "Coordination stopped waiting for drain participants because the host stop deadline arrived; the node leaves membership while work may still be settling."
    )]
    internal static partial void DrainWaitCutShort(this ILogger logger);

    [LoggerMessage(
        EventId = 13,
        EventName = "DrainParticipantFailed",
        Level = LogLevel.Error,
        Message = "Coordination drain participant {Participant} failed during host shutdown; the node stops waiting for it."
    )]
    internal static partial void DrainParticipantFailed(this ILogger logger, Exception exception, string participant);

    [LoggerMessage(
        EventId = 14,
        EventName = "DeadNodeReconcileIntervalClamped",
        Level = LogLevel.Warning,
        Message = "DeadNodeReconcileInterval {Configured} exceeds half the coordination Dead-visibility window "
            + "(DeadRetentionWindow {DeadRetentionWindow}); clamped to {Effective} so a dead owner whose NodeLeft "
            + "event was missed is still observed before its snapshot entry is pruned."
    )]
    internal static partial void DeadNodeReconcileIntervalClamped(
        this ILogger logger,
        TimeSpan configured,
        TimeSpan effective,
        TimeSpan deadRetentionWindow
    );

    [LoggerMessage(
        EventId = 15,
        EventName = "MembershipRegistrationRefusedAfterLoss",
        Level = LogLevel.Critical,
        Message = "Coordination membership registration was refused because local membership was lost; restart the process to register a new incarnation."
    )]
    internal static partial void MembershipRegistrationRefusedAfterLoss(this ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 16,
        EventName = "ClusterDutyTakenOver",
        Level = LogLevel.Warning,
        Message = "Taking over cluster duty {Duty} at rank {Rank}: the freshest published progress above this host is {FreshestAge} old, so the hosts ranked above this one have stalled."
    )]
    internal static partial void ClusterDutyTakenOver(this ILogger logger, string duty, int rank, TimeSpan freshestAge);

    [LoggerMessage(
        EventId = 17,
        EventName = "ClusterDutyHandedBack",
        Level = LogLevel.Information,
        Message = "Stopped taking over cluster duty {Duty} at rank {Rank}: a higher-ranked host published progress {FreshestAge} ago."
    )]
    internal static partial void ClusterDutyHandedBack(
        this ILogger logger,
        string duty,
        int rank,
        TimeSpan freshestAge
    );

    [LoggerMessage(
        EventId = 18,
        EventName = "ClusterDutySkipped",
        Level = LogLevel.Debug,
        Message = "Skipped cluster duty {Duty}: a host ranked above this one (rank {Rank}) holds it."
    )]
    internal static partial void ClusterDutySkipped(this ILogger logger, string duty, int rank);

    [LoggerMessage(
        EventId = 19,
        EventName = "ClusterDutyNotCandidate",
        Level = LogLevel.Debug,
        Message = "Skipped cluster duty {Duty}: this host is not yet a live candidate for it in the latest liveness snapshot."
    )]
    internal static partial void ClusterDutyNotCandidate(this ILogger logger, string duty);

    [LoggerMessage(
        EventId = 20,
        EventName = "MembershipLostCallbackFailed",
        Level = LogLevel.Error,
        Message = "A callback registered on the membership-lost token of {Identity} failed; the token is cancelled and the loss is handled as configured."
    )]
    internal static partial void MembershipLostCallbackFailed(
        this ILogger logger,
        Exception exception,
        NodeIdentity identity
    );

    [LoggerMessage(
        EventId = 21,
        EventName = "MembershipRejoined",
        Level = LogLevel.Warning,
        Message = "Coordination membership rejoined as {Identity}; the lost incarnation stays dead and its work is reclaimed."
    )]
    internal static partial void MembershipRejoined(this ILogger logger, NodeIdentity identity);

    [LoggerMessage(
        EventId = 22,
        EventName = "MembershipRejoinFailed",
        Level = LogLevel.Warning,
        Message = "Coordination membership could not rejoin; retrying in {Delay}."
    )]
    internal static partial void MembershipRejoinFailed(this ILogger logger, Exception exception, TimeSpan delay);

    [LoggerMessage(
        EventId = 23,
        EventName = "MembershipRejoinBlocked",
        Level = LogLevel.Error,
        Message = "Coordination membership cannot rejoin because another process holds this node id; give each process its own node id. Checking again in {Delay}."
    )]
    internal static partial void MembershipRejoinBlocked(this ILogger logger, TimeSpan delay);
}
