// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Logging;

namespace Headless.Notifications.Internal;

/// <summary>Structured log events for notification dispatch; never logs recipient addresses, tokens, or payloads.</summary>
internal static partial class NotificationsLoggerExtensions
{
    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Debug,
        Message = "Skipping notification send {SendId} on channel {Channel}; ledger row is already terminal ({SendStatus})."
    )]
    public static partial void LogSendSkippedTerminal(
        this ILogger logger,
        Guid sendId,
        string channel,
        NotificationSendStatus sendStatus
    );

    [LoggerMessage(
        EventId = 2,
        Level = LogLevel.Debug,
        Message = "Skipping notification send {SendId} on channel {Channel}; another worker holds a live lease."
    )]
    public static partial void LogSendSkippedHeld(this ILogger logger, Guid sendId, string channel);

    [LoggerMessage(
        EventId = 3,
        Level = LogLevel.Warning,
        Message = "Skipping notification send {SendId} on channel {Channel}; an earlier attempt's lease expired and awaits sweep settlement."
    )]
    public static partial void LogSendSkippedExpiredLease(this ILogger logger, Guid sendId, string channel);

    [LoggerMessage(
        EventId = 4,
        Level = LogLevel.Information,
        Message = "Notification send {SendId} on channel {Channel} expired before delivery and was marked Failed."
    )]
    public static partial void LogSendExpiredBeforeDelivery(this ILogger logger, Guid sendId, string channel);

    [LoggerMessage(
        EventId = 5,
        Level = LogLevel.Warning,
        Message = "Notification send {SendId} was not found in the send ledger."
    )]
    public static partial void LogSendRowNotFound(this ILogger logger, Guid sendId);

    [LoggerMessage(
        EventId = 6,
        Level = LogLevel.Error,
        Message = "Failed to prepare notification send {SendId} on channel {Channel} for template {TemplateCode}; nothing was sent."
    )]
    public static partial void LogPreparationFailed(
        this ILogger logger,
        Exception exception,
        Guid sendId,
        string channel,
        string templateCode
    );

    [LoggerMessage(
        EventId = 7,
        Level = LogLevel.Warning,
        Message = "Notification send {SendId} on channel {Channel} ended with an ambiguous outcome ({FailureKind}); marking Unknown without retry."
    )]
    public static partial void LogSendAmbiguousOutcome(
        this ILogger logger,
        Exception exception,
        Guid sendId,
        string channel,
        string failureKind
    );

    [LoggerMessage(
        EventId = 8,
        Level = LogLevel.Warning,
        Message = "Outcome write for notification send {SendId} on channel {Channel} was refused by lease fence ({Reason})."
    )]
    public static partial void LogOutcomeWriteRefused(this ILogger logger, Guid sendId, string channel, string reason);

    [LoggerMessage(
        EventId = 9,
        Level = LogLevel.Information,
        Message = "Notification abandonment sweep ended {ExpiredLeasesMarkedUnknown} expired lease(s) as Unknown and {AbandonedPendingMarkedFailed} abandoned pending/retrying row(s) as Failed."
    )]
    public static partial void LogSweepEndedRows(
        this ILogger logger,
        int expiredLeasesMarkedUnknown,
        int abandonedPendingMarkedFailed
    );

    [LoggerMessage(
        EventId = 10,
        Level = LogLevel.Warning,
        Message = "Delivery-status callback rejected: no verifier registered for provider {Provider} on channel {Channel}."
    )]
    public static partial void LogCallbackUnknownProvider(this ILogger logger, string provider, string channel);

    [LoggerMessage(
        EventId = 11,
        Level = LogLevel.Warning,
        Message = "Delivery-status callback from provider {Provider} on channel {Channel} was rejected ({Outcome})."
    )]
    public static partial void LogCallbackRejected(
        this ILogger logger,
        string provider,
        string channel,
        NotificationCallbackOutcome outcome
    );

    [LoggerMessage(
        EventId = 12,
        Level = LogLevel.Warning,
        Message = "Notification send observer {ObserverType} failed during {Milestone}; continuing after committed ledger write."
    )]
    public static partial void LogObserverFailed(
        this ILogger logger,
        Exception exception,
        string observerType,
        string milestone
    );

    [LoggerMessage(
        EventId = 13,
        Level = LogLevel.Warning,
        Message = "Writing the outcome of notification send {SendId} on channel {Channel} failed; trying again in {Delay}."
    )]
    public static partial void LogOutcomeWriteRetrying(
        this ILogger logger,
        Exception exception,
        Guid sendId,
        string channel,
        TimeSpan delay
    );

    [LoggerMessage(
        EventId = 14,
        Level = LogLevel.Warning,
        Message = "Failed to remove unclaimed pending ledger row for notification send {SendId} on channel {Channel} after autonomous enqueue failure."
    )]
    public static partial void LogAutonomousEnqueueCompensationFailed(
        this ILogger logger,
        Exception exception,
        Guid sendId,
        string channel
    );

    [LoggerMessage(
        EventId = 15,
        Level = LogLevel.Warning,
        Message = "Queueing the {FailureKind} failure of notification send {SendId} on channel {Channel} for the delivery-failure handler failed; the sweep tries again."
    )]
    public static partial void LogFailureEnqueueFailed(
        this ILogger logger,
        Exception exception,
        NotificationDeliveryFailureKind failureKind,
        Guid sendId,
        string channel
    );

    [LoggerMessage(
        EventId = 16,
        Level = LogLevel.Information,
        Message = "The notification sweep queued {Count} delivery failure(s) that an earlier process had recorded but not queued."
    )]
    public static partial void LogPendingFailuresQueued(this ILogger logger, int count);

    [LoggerMessage(
        EventId = 17,
        Level = LogLevel.Debug,
        Message = "Notification send {SendId} on channel {Channel} is not due; it was queued again for {DueAt}."
    )]
    public static partial void LogSendQueuedForDueTime(
        this ILogger logger,
        Guid sendId,
        string channel,
        DateTimeOffset dueAt
    );

    [LoggerMessage(
        EventId = 18,
        Level = LogLevel.Information,
        Message = "The channel policy postponed notification send {SendId} on channel {Channel} until {DueAt}."
    )]
    public static partial void LogSendPostponed(this ILogger logger, Guid sendId, string channel, DateTimeOffset dueAt);

    [LoggerMessage(
        EventId = 19,
        Level = LogLevel.Information,
        Message = "Notification send {SendId} on channel {Channel} ended as cancelled: the attempt that held it gave it back unsent."
    )]
    public static partial void LogHeldSendCancelled(this ILogger logger, Guid sendId, string channel);
}
