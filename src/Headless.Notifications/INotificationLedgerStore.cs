// Copyright (c) Mahmoud Shaheen. All rights reserved.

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
    /// lease and increments <c>AttemptCount</c> before the provider call begins.
    /// </summary>
    ValueTask<NotificationClaimResult> ClaimForSendAsync(
        Guid sendId,
        TimeSpan leaseDuration,
        string holder,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Records a fenced send outcome (<c>Sent</c>, <c>Retrying</c>, <c>Failed</c>, <c>Unknown</c>, or <c>Denied</c>) for
    /// <paramref name="leaseGeneration"/>.
    /// </summary>
    ValueTask<NotificationOutcomeWriteResult> CompleteSendAsync(
        Guid sendId,
        long leaseGeneration,
        NotificationChannelSendResult result,
        bool canRetry,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Correlates a verified callback event by callback token or <c>(tenant, channel, provider_message_id)</c>,
    /// binds <c>provider_message_id</c> idempotently when absent, and moves <c>delivery_status</c> strictly forward.
    /// <c>delivery_failure_code</c> describes that status, so it changes only with it.
    /// </summary>
    ValueTask<NotificationCallbackItemResult> ApplyCallbackEventAsync(
        string channel,
        NotificationCallbackEvent callbackEvent,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Runs one bounded sweep pass: abandons expired active leases as <c>Unknown</c>, and marks abandoned unclaimed
    /// or expired <c>Pending</c>/<c>Retrying</c> rows as <c>Failed</c>.
    /// </summary>
    ValueTask<NotificationSweepResult> SweepAbandonedAsync(
        TimeSpan abandonmentTimeout,
        int batchSize,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Deletes up to <paramref name="batchSize"/> terminal (<c>Sent</c>, <c>Failed</c>, <c>Unknown</c>, <c>Denied</c>),
    /// non-leased rows whose <c>UpdatedAt</c> is older than <paramref name="retentionWindow"/> on the store clock.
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
    /// How long ago the send was dispatched, by the store's own clock; set when <see cref="Status"/> is
    /// <see cref="NotificationClaimStatus.Claimed"/>.
    /// </summary>
    public TimeSpan SinceDispatch { get; init; }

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

    public NotificationReference? Reference { get; init; }
}

/// <summary>Outcome of writing a fenced send completion back to the ledger.</summary>
internal readonly record struct NotificationOutcomeWriteResult(bool Applied, string? RefusalReason = null);
