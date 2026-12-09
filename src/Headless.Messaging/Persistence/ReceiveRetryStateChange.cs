// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Persistence;

/// <summary>
/// One row of <see cref="IDataStorage.ChangeReceiveRetryStatesAsync"/>: the state a received row moves to, fenced on
/// the lease its message holds and on the retry counters the caller read, as
/// <see cref="IDataStorage.ChangeReceiveRetryStateAsync"/> fences one row.
/// </summary>
[PublicAPI]
public sealed record ReceiveRetryStateChange
{
    /// <summary>
    /// Gets the row's message, carrying the lease generation and inbox attempt the caller holds. Its
    /// <see cref="MediumMessage.Retries"/>, <see cref="MediumMessage.InlineAttempts"/>,
    /// <see cref="MediumMessage.ExpiresAt"/>, <see cref="MediumMessage.ExceptionInfo"/>, and
    /// <see cref="MediumMessage.FailureFingerprint"/> are the values written.
    /// </summary>
    public required MediumMessage Message { get; init; }

    /// <summary>Gets the status to persist.</summary>
    public required StatusName State { get; init; }

    /// <summary>Gets whether the write also rewrites the persisted envelope. Defaults to <see cref="MessageContentWrite.Preserve"/>.</summary>
    public MessageContentWrite ContentWrite { get; init; } = MessageContentWrite.Preserve;

    /// <summary>
    /// Gets when retry pickup may take the row again, as a delay the store adds to its own clock, or
    /// <see langword="null"/> to clear the due time.
    /// </summary>
    public RetryDelay? RetryDelay { get; init; }

    /// <summary>
    /// Gets whether the caller's lease stays held after the write, as it does while an inline retry is still in flight.
    /// A terminal write settles the lease and a retry-schedule write releases it.
    /// </summary>
    public bool KeepLease { get; init; }

    /// <summary>Gets the retry counter the caller read; the write applies only while the row still holds it.</summary>
    public required int OriginalRetries { get; init; }

    /// <summary>Gets the inline-attempt counter the caller read; the write applies only while the row still holds it.</summary>
    public required int OriginalInlineAttempts { get; init; }

    /// <summary>
    /// Gets a value, unique to the write, that an inbox row records as its current attempt identity, so a later read can
    /// tell whether the transaction that carried the write committed; <see langword="null"/> to record none.
    /// </summary>
    /// <remarks>
    /// A failure write that keeps the lease for an immediate retry changes no counter or status the reservation did not
    /// already set, so nothing else on the row shows that it committed. When the write applies, the message's
    /// <see cref="MediumMessage.InboxAttemptFence"/> carries the new attempt identity, so later writes of the same
    /// attempt still pass the fence.
    /// </remarks>
    public Guid? SettleWitness { get; init; }
}
