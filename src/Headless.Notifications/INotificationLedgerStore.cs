// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;
using Headless.UnitOfWork;

namespace Headless.Notifications;

/// <summary>Storage contract implemented by InMemory and Relational notification ledger stores.</summary>
internal interface INotificationLedgerStore
{
    /// <summary>Validates that <paramref name="unitOfWork"/> can host an enlisted ledger insert.</summary>
    void ValidateEnlistment(IUnitOfWork unitOfWork);

    /// <summary>
    /// Atomically inserts a new row if no row exists for <see cref="NotificationLedgerInsertRequest.Key"/>.
    /// Runs inside <paramref name="unitOfWork"/> when non-null, or in its own transaction when null.
    /// </summary>
    ValueTask<NotificationLedgerInsertResult> TryInsertAsync(
        NotificationLedgerInsertRequest entry,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Compensates a failed autonomous enqueue by removing the row only when it is still <c>Pending</c>,
    /// unleased (<c>Idle</c>), and has zero attempts. Returns <see langword="true"/> when the row was deleted.
    /// </summary>
    ValueTask<bool> TryDeleteUnclaimedPendingAsync(Guid sendId, CancellationToken cancellationToken);

    /// <summary>
    /// Claims a <c>Pending</c> or <c>Retrying</c> row with a <c>FencedRows</c> (<c>LeaseTakeover.AfterSweep</c>)
    /// lease and increments <c>AttemptCount</c> before the provider call begins. A <c>Pending</c> row that is not due
    /// is left as it is (<see cref="NotificationClaimStatus.NotDue"/>).
    /// </summary>
    ValueTask<NotificationClaimResult> ClaimForSendAsync(
        Guid sendId,
        TimeSpan leaseDuration,
        string holder,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Records a fenced send outcome (<c>Sent</c>, <c>Retrying</c>, <c>Failed</c>, <c>Unknown</c>, or <c>Denied</c>) for
    /// <paramref name="leaseGeneration"/>, and raises <paramref name="failure"/> in the same write. A release for a
    /// retry ends as <c>Cancelled</c> when the send's cancellation was asked for while it was held.
    /// </summary>
    ValueTask<NotificationOutcomeWriteResult> CompleteSendAsync(
        Guid sendId,
        long leaseGeneration,
        NotificationChannelSendResult result,
        bool canRetry,
        NotificationFailureMark? failure,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Gives the lease of <paramref name="leaseGeneration"/> back before the provider call and lets the send go out at
    /// <paramref name="dueAt"/>: the row becomes <c>Pending</c> and the attempt does not count. A send whose
    /// cancellation was asked for while it was held becomes <c>Cancelled</c> instead.
    /// </summary>
    ValueTask<NotificationOutcomeWriteResult> PostponeSendAsync(
        Guid sendId,
        long leaseGeneration,
        DateTimeOffset dueAt,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Cancels every waiting send of <paramref name="reference"/> in <paramref name="tenantId"/>. A send that an
    /// attempt holds keeps its status and records the request, which the attempt reads when it gives the send back
    /// unsent. Runs inside <paramref name="unitOfWork"/> when non-null, or in its own transaction when null.
    /// </summary>
    ValueTask<NotificationCancelResult> CancelAsync(
        string tenantId,
        NotificationReference reference,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Correlates a verified callback event by callback token or <c>(tenant, channel, provider_message_id)</c>,
    /// binds <c>provider_message_id</c> idempotently when absent, and moves <c>delivery_status</c> strictly forward.
    /// <c>delivery_failure_code</c> describes that status, so it changes only with it, or when a hard bounce follows a
    /// soft one. Raises <paramref name="failure"/> in the same write, also when the status does not move.
    /// </summary>
    ValueTask<NotificationCallbackWriteResult> ApplyCallbackEventAsync(
        string channel,
        NotificationCallbackEvent callbackEvent,
        NotificationFailureMark? failure,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Lists up to <paramref name="batchSize"/> sends, oldest first, with a raised failure that is still to be queued
    /// and that no write touched for <paramref name="olderThan"/>.
    /// </summary>
    ValueTask<IReadOnlyList<NotificationPendingFailures>> ListPendingFailuresAsync(
        TimeSpan olderThan,
        int batchSize,
        CancellationToken cancellationToken
    );

    /// <summary>Records that the failure was queued. Other kinds that still wait stay as they are.</summary>
    ValueTask ClearPendingFailureAsync(
        Guid sendId,
        NotificationDeliveryFailureKind kind,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Runs one bounded sweep pass: abandons expired active leases as <c>Unknown</c>, and marks unclaimed
    /// <c>Pending</c>/<c>Retrying</c> rows as <c>Failed</c> once they expired or stayed due for
    /// <paramref name="abandonmentTimeout"/>. A row that is not due yet is never touched.
    /// </summary>
    ValueTask<NotificationSweepResult> SweepAbandonedAsync(
        TimeSpan abandonmentTimeout,
        int batchSize,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Deletes up to <paramref name="batchSize"/> terminal (<c>Sent</c>, <c>Failed</c>, <c>Unknown</c>, <c>Denied</c>,
    /// <c>Cancelled</c>), non-leased rows whose <c>UpdatedAt</c> is older than <paramref name="retentionWindow"/> on
    /// the store clock.
    /// </summary>
    ValueTask<int> PurgeTerminalAsync(TimeSpan retentionWindow, int batchSize, CancellationToken cancellationToken);

    ValueTask<NotificationSendRecord?> GetByIdAsync(Guid id, CancellationToken cancellationToken);

    ValueTask<NotificationSendRecord?> GetByKeyAsync(NotificationLedgerKey key, CancellationToken cancellationToken);

    ValueTask<NotificationLedgerPage> ListAsync(
        NotificationLedgerQuery query,
        NotificationLedgerPosition? after,
        int pageSize,
        CancellationToken cancellationToken
    );

    ValueTask<NotificationLedgerCounts> CountAsync(NotificationLedgerQuery query, CancellationToken cancellationToken);
}

/// <summary>Input for inserting a new send-ledger row under the natural unique constraint.</summary>
internal sealed record NotificationLedgerInsertRequest
{
    public required Guid Id { get; init; }

    public required NotificationLedgerKey Key { get; init; }

    public required string NotificationType { get; init; }

    public required string TemplateCode { get; init; }

    public string? Locale { get; init; }

    public string? SenderName { get; init; }

    public required bool IsCritical { get; init; }

    public required NotificationSendStatus SendStatus { get; init; }

    public string? DenialReason { get; init; }

    public string? CallbackToken { get; init; }

    /// <summary>When the send may go out, or <see langword="null"/> for now by the store's own clock.</summary>
    public DateTimeOffset? DueAt { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }

    public NotificationReference? Reference { get; init; }
}

/// <summary>Outcome of attempting to insert a new send-ledger row.</summary>
internal readonly record struct NotificationLedgerInsertResult(bool Inserted, Guid? SendId);

/// <summary>Classification of a send-claim attempt.</summary>
internal enum NotificationClaimStatus
{
    Claimed = 1,
    AlreadyTerminal = 2,
    Held = 3,
    ExpiredLease = 4,
    ExpiredBeforeSend = 5,
    NotFound = 6,
    NotDue = 7,
}

/// <summary>Outcome of attempting to claim a ledger row for a provider send.</summary>
internal sealed record NotificationClaimResult
{
    public required NotificationClaimStatus Status { get; init; }

    public Guid SendId { get; init; }

    public long LeaseGeneration { get; init; }

    public int AttemptCount { get; init; }

    public NotificationSendStatus CurrentSendStatus { get; init; }

    /// <summary>
    /// How long ago the send became due, by the store's own clock; set when <see cref="Status"/> is
    /// <see cref="NotificationClaimStatus.Claimed"/>.
    /// </summary>
    public TimeSpan SinceDue { get; init; }

    /// <summary>
    /// How long until the send is due, by the store's own clock; set when <see cref="Status"/> is
    /// <see cref="NotificationClaimStatus.NotDue"/>.
    /// </summary>
    public TimeSpan DueIn { get; init; }

    /// <summary>
    /// How long the send has left before it expires, by the store's own clock, or <see langword="null"/> when it never
    /// does; set when <see cref="Status"/> is <see cref="NotificationClaimStatus.Claimed"/>.
    /// </summary>
    public TimeSpan? ExpiresIn { get; init; }

    public NotificationLedgerKey? Key { get; init; }

    /// <summary>
    /// The row, set when <see cref="Status"/> is <see cref="NotificationClaimStatus.Claimed"/> or
    /// <see cref="NotificationClaimStatus.ExpiredBeforeSend"/>, the two that end in an observed attempt.
    /// </summary>
    public NotificationClaimedSend? Send { get; init; }
}

/// <summary>What a claimed send needs from its ledger row.</summary>
internal sealed record NotificationClaimedSend
{
    public required NotificationLedgerKey Key { get; init; }

    public required string NotificationType { get; init; }

    public required string TemplateCode { get; init; }

    public string? Locale { get; init; }

    public string? CallbackToken { get; init; }

    public string? SenderName { get; init; }

    public required bool IsCritical { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }

    public NotificationReference? Reference { get; init; }
}

/// <summary>Outcome of writing a fenced send completion back to the ledger.</summary>
/// <param name="Applied">Whether the lease still held, so the write landed.</param>
/// <param name="RefusalReason">Why the write was refused.</param>
/// <param name="Cancelled">
/// <see langword="true"/> when the attempt gave the send back unsent and a cancellation asked for meanwhile ended it.
/// </param>
internal readonly record struct NotificationOutcomeWriteResult(
    bool Applied,
    string? RefusalReason = null,
    bool Cancelled = false
);

/// <summary>Outcome of applying one callback event.</summary>
/// <param name="Item">What the caller and the observers see.</param>
/// <param name="FailureRaised">
/// <see langword="true"/> when the event's failure kind was new for the send, so it is still to be queued.
/// </param>
internal readonly record struct NotificationCallbackWriteResult(
    NotificationCallbackItemResult Item,
    bool FailureRaised = false
);

/// <summary>
/// A failure to raise on a ledger row for the application's handler. A kind the row already raised is ignored.
/// </summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct NotificationFailureMark(
    NotificationDeliveryFailureKind Kind,
    DateTimeOffset OccurredAt
);

/// <summary>A send whose raised failures were not all queued.</summary>
internal sealed record NotificationPendingFailures
{
    public required Guid SendId { get; init; }

    public required NotificationLedgerKey Key { get; init; }

    public NotificationReference? Reference { get; init; }

    /// <summary>The bits of every <see cref="NotificationDeliveryFailureKind"/> still to be queued.</summary>
    public required int Kinds { get; init; }

    /// <summary>When the earliest of the waiting kinds occurred.</summary>
    public required DateTimeOffset OccurredAt { get; init; }

    public required NotificationDeliveryStatus DeliveryStatus { get; init; }

    public string? FailureCode { get; init; }

    public string? DeliveryFailureCode { get; init; }
}
