// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Internal;

internal static class MessagingOperationEvaluator
{
    public static InboxOperationOutcome Evaluate(
        MessagingOperationType operationType,
        StatusName expectedStatus,
        InboxOperationState? state
    )
    {
        if (state is not { } row)
        {
            return InboxOperationOutcome.NotFound;
        }

        if (row.Status != expectedStatus)
        {
            return InboxOperationOutcome.StateConflict;
        }

        // Nothing will ever finish an orphaned row that stands in for a parked key, so Discard may end it.
        var allowsUnclaimedOrphan =
            row.IsOrphaned
            && !row.HasLiveClaim
            && (
                operationType
                    is MessagingOperationType.Hold
                        or MessagingOperationType.ReleaseHold
                        or MessagingOperationType.Purge
                || (operationType is MessagingOperationType.Discard && row.GuardsParkedKey)
            );
        if (
            row.HasLiveClaim
            || (
                !allowsUnclaimedOrphan
                && (row.Status is not (StatusName.Succeeded or StatusName.Failed) || row.HasNextRetry)
            )
        )
        {
            return InboxOperationOutcome.Active;
        }

        return operationType switch
        {
            MessagingOperationType.Hold when row.IsHeld => InboxOperationOutcome.StateConflict,
            MessagingOperationType.ReleaseHold when !row.IsHeld => InboxOperationOutcome.StateConflict,
            MessagingOperationType.ForceReprocess when !row.IsCurrentGeneration || row.Generation == long.MaxValue =>
                InboxOperationOutcome.StateConflict,
            MessagingOperationType.Purge when row.GuardsParkedKey => InboxOperationOutcome.KeyParked,
            MessagingOperationType.Purge when row.IsHeld => InboxOperationOutcome.Held,
            MessagingOperationType.Discard when !row.GuardsParkedKey => InboxOperationOutcome.StateConflict,
            _ => InboxOperationOutcome.Applied,
        };
    }

    public static InboxOperationOutcome Evaluate(
        MessagingOperationType operationType,
        DateTimeOffset expectedDueAt,
        ScheduledDeliveryOperationState? state
    )
    {
        if (state is not { } row)
        {
            return InboxOperationOutcome.NotFound;
        }

        if (
            !string.Equals(row.StoredVersion, MessagingKeys.StoredVersion, StringComparison.Ordinal)
            || row.Status is not (StatusName.Delayed or StatusName.Queued)
            || row.Retries > 0
            || row.NextRetryAt is not null
            || row.DueAt is null
        )
        {
            return InboxOperationOutcome.NotFound;
        }

        if (row.DueAt.Value != expectedDueAt)
        {
            return InboxOperationOutcome.StateConflict;
        }

        if (row.InlineAttempts > 0)
        {
            return InboxOperationOutcome.Active;
        }

        return operationType switch
        {
            MessagingOperationType.Revoke => InboxOperationOutcome.Applied,
            MessagingOperationType.DispatchNow => row.HasLiveLease
                ? InboxOperationOutcome.Active
                : InboxOperationOutcome.Applied,
            _ => InboxOperationOutcome.StateConflict,
        };
    }

    /// <summary>
    /// Decides a published-row re-send or delete: a stale marker is a conflict, a row still waiting for a send or a
    /// retry is active, and only a failure can be re-sent.
    /// </summary>
    public static InboxOperationOutcome EvaluatePublished(
        MessagingOperationType operationType,
        DateTimeOffset? expectedChangedAt,
        PublishedOperationState? state
    )
    {
        if (state is not { } row)
        {
            return InboxOperationOutcome.NotFound;
        }

        if (expectedChangedAt is { } expected && expected != row.ChangedAt)
        {
            return InboxOperationOutcome.StateConflict;
        }

        if (row.HasLiveLease || row.HasNextRetry || row.Status is not (StatusName.Succeeded or StatusName.Failed))
        {
            return InboxOperationOutcome.Active;
        }

        return operationType switch
        {
            MessagingOperationType.Resend when row.Status != StatusName.Failed => InboxOperationOutcome.StateConflict,
            MessagingOperationType.Resend or MessagingOperationType.Purge => InboxOperationOutcome.Applied,
            _ => InboxOperationOutcome.StateConflict,
        };
    }
}

internal readonly record struct InboxOperationState(
    StatusName Status,
    bool HasNextRetry,
    bool IsHeld,
    bool IsCurrentGeneration,
    long Generation,
    bool IsOrphaned = false,
    bool HasLiveClaim = false,
    bool GuardsParkedKey = false
);

internal readonly record struct ScheduledDeliveryOperationState(
    StatusName Status,
    int InlineAttempts,
    int Retries,
    DateTimeOffset? NextRetryAt,
    bool HasLiveLease,
    string StoredVersion,
    DateTimeOffset? DueAt
);

internal readonly record struct PublishedOperationState(
    StatusName Status,
    bool HasNextRetry,
    bool HasLiveLease,
    DateTimeOffset ChangedAt
);
