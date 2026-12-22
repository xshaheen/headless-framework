// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Outcome of sending a typed signal to a durable workflow wait through
/// <see cref="IJobScheduler.SignalAsync{T}(JobSignalKey{T},string,T,CancellationToken)"/>.
/// </summary>
[PublicAPI]
public enum JobSignalOutcome
{
    /// <summary>
    /// An armed wait consumed the payload, settled <see cref="JobStatus.Succeeded"/>, and released its successors in
    /// the same transaction. The sender should acknowledge.
    /// </summary>
    Delivered = 0,

    /// <summary>
    /// No armed wait could consume the payload yet. It is held either for a reserved wait whose parent has not
    /// finished (or whose workflow is still retryable) or as an unmatched early reply for a workflow not enqueued yet.
    /// An identical redelivery returns <see cref="Stored"/> again. The sender should acknowledge.
    /// </summary>
    Stored = 1,

    /// <summary>
    /// The key was already consumed by an identical payload (same schema version and uncompressed UTF-8 JSON digest).
    /// This is a safe redelivery and the sender should acknowledge.
    /// </summary>
    AlreadyDelivered = 2,

    /// <summary>
    /// The wait timed out, was cancelled or pruned, or its workflow ended without it, so the key is closed. The sender
    /// should acknowledge and log or compensate on its side.
    /// </summary>
    Closed = 3,

    /// <summary>
    /// The key already holds a different payload or the owning wait declared a different schema version. Do not retry;
    /// treat as a poison message.
    /// </summary>
    Conflict = 4,
}
