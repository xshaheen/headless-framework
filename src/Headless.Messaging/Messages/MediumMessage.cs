// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Messaging.Persistence;
using Headless.Messaging.Retry;

namespace Headless.Messaging;

/// <summary>
/// Storage-level envelope for a persisted outbox/inbox message row: pairs the original
/// <see cref="Message"/> with its serialized content and the durable dispatch/retry bookkeeping
/// columns (retries, lease, scheduling) that the storage providers and retry processors maintain.
/// </summary>
/// <remarks>
/// Not sealed: storage providers may extend it with backend-specific row state
/// (e.g., the in-memory provider's message row adds name/consumer identity/status columns).
/// </remarks>
public class MediumMessage
{
    public required Guid StorageId { get; set; }

    public required Message Origin { get; set; }

    public required string Content { get; set; }

    /// <summary>The optional affinity key from the authoritative persisted envelope.</summary>
    public string? RoutingAffinityKey =>
        Origin.Headers.TryGetValue(Headers.RoutingAffinityKey, out var key) ? key : null;

    /// <summary>
    /// The key a sequential consumer orders this received row under: a fixed-size hash of
    /// <see cref="RoutingAffinityKey"/>, written at admission only when the consumer is sequential and the message has
    /// a key, and <see langword="null"/> otherwise. A storage provider persists it with the admitted row and clears it in
    /// the same write that makes the row terminal, so a finished row never blocks a later one of its key. The exception
    /// is a row that <see cref="ParksKey"/> and fails for good: it keeps its key until an operator acts.
    /// </summary>
    public string? SequenceKey { get; set; }

    /// <summary>
    /// Whether this received inbox row keeps its <see cref="SequenceKey"/> when it fails for good, which parks the later
    /// messages of the key. Written at admission from the consumer's <see cref="KeyFailure"/>, and persisted because a
    /// storage provider ends an unreadable row without knowing its consumer.
    /// </summary>
    public bool ParksKey { get; set; }

    /// <summary>
    /// Whether the write that ends this received row releases its <see cref="SequenceKey"/> even though the row
    /// <see cref="ParksKey"/>. Set for a request whose caller gave up before it ran: nobody waits for its answer, so there
    /// is nothing for an operator to replay. A request whose earlier attempt may have run its handler does not set it. It belongs to the attempt in progress and is never persisted.
    /// </summary>
    public bool ReleasesKey { get; set; }

    public required MessageLane Lane { get; set; }

    /// <summary>
    /// The named transport, registered with <c>setup.AddTransport(name)</c>, that sends this published row, or
    /// <see langword="null"/> for the default transport. Stored with the row, so the relay sends it through the broker it
    /// was published through. Always <see langword="null"/> on a received row: its consumer identity names the transport.
    /// </summary>
    public string? TransportName { get; set; }

    public DateTimeOffset Added { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>
    /// Gets or sets the UTC timestamp at which the persisted retry processor should re-dispatch
    /// this message. <see langword="null"/> means no scheduled retry.
    /// </summary>
    /// <remarks>
    /// A <see cref="DateTimeOffset"/>, so the instant is unforgeable: unlike <c>DateTime</c>, it cannot arrive
    /// with an ambiguous kind that a provider or serializer silently reinterprets.
    /// </remarks>
    public DateTimeOffset? NextRetryAt { get; set; }

    /// <summary>
    /// Gets or sets the row's lease as storage last read or wrote it: the generation an attempt holds, its state, and its
    /// expiry by the database clock. A row that holds a lease is <see cref="RowLeaseState.Active" />; the
    /// <see langword="default" /> is a row never leased.
    /// </summary>
    public RowLeaseSnapshot Lease { get; set; }

    public int Retries { get; set; }

    /// <summary>
    /// Gets or sets the row's stored status as the monitoring API read it. <see langword="null"/> when the row was not
    /// read through the monitoring API, which is the only reader that loads it.
    /// </summary>
    public StatusName? StatusName { get; set; }

    /// <summary>
    /// Gets or sets the number of delivery attempts durably reserved in the current inline burst.
    /// The reservation is written before invoking user code or a transport so crash recovery cannot
    /// grant a fresh inline budget. It resets to zero when <see cref="Retries"/> advances.
    /// </summary>
    public int InlineAttempts { get; set; }

    /// <summary>
    /// Gets or sets how many transactional inbox attempts of this received row failed before the handler ran (opening
    /// the connection, beginning the transaction, or the delivery-coordination check). Such a failure reschedules the
    /// row without spending <see cref="Retries"/> or <see cref="InlineAttempts"/>; this count bounds those reschedules
    /// against <c>RetryPolicyOptions.MaxPreEntryFailures</c>. A storage provider persists it with the received row's
    /// state and returns it with every received row it hands to dispatch; a provider that drops it lets a fault that
    /// never clears reschedule forever.
    /// </summary>
    public int PreEntryFailures { get; set; }

    /// <summary>The durable logical inbox key when this is a received inbox row.</summary>
    public InboxKey? InboxKey { get; set; }

    /// <summary>The immutable generation identity allocated at admission.</summary>
    public InboxGeneration? InboxGeneration { get; set; }

    /// <summary>The exact active attempt fence, populated only after a successful reservation.</summary>
    public InboxAttemptFence? InboxAttemptFence { get; set; }

    /// <summary>Whether persisted recovery currently has no matching stable consumer registration.</summary>
    public bool IsInboxOrphaned { get; set; }

    private int _probeReleased;

    /// <summary>
    /// The circuit epoch assigned to the dispatch admission that owns a HalfOpen probe release.
    /// This is in-memory handoff state only; storage providers must not persist it.
    /// </summary>
    public long ProbeEpoch
    {
        get;
        set
        {
            field = value;
            Volatile.Write(ref _probeReleased, 0);
        }
    }

    /// <summary>
    /// Records that the leaf executor already released this delivery's half-open probe so outer dispatch/batcher
    /// guards do not emit a second release on the same HalfOpen epoch.
    /// </summary>
    internal void MarkProbeReleased()
    {
        Volatile.Write(ref _probeReleased, 1);
    }

    /// <summary>
    /// Claims the single half-open probe release for this delivery, returning <see langword="true"/> at most once
    /// per assigned positive <see cref="ProbeEpoch"/>. Prevents a second release on the same HalfOpen epoch from
    /// freeing another delivery's probe after the first release already opened the slot.
    /// </summary>
    internal bool TryClaimProbeRelease(out long epoch)
    {
        epoch = ProbeEpoch;
        return epoch > 0 && Interlocked.Exchange(ref _probeReleased, 1) == 0;
    }

    /// <summary>
    /// The additional outbox storage that holds this published row, or <see langword="null" /> for a row of the
    /// primary storage. In-memory handoff state only: core stamps it where it writes or picks up a row from an
    /// additional outbox, so every later state change reaches that row's own database.
    /// </summary>
    internal IDataStorage? OutboxStorage { get; set; }

    /// <summary>
    /// The lease this row's insert takes, or took, for the row's first attempt. Set on the envelope by a caller that
    /// dispatches the row itself, and carried by the message a storage returns only when its insert took the lease.
    /// Cleared once the lease is renewed to its full length. In-memory handoff state only.
    /// </summary>
    internal FirstAttemptLease? FirstAttemptLease { get; set; }

    /// <summary>
    /// Whether <see cref="Origin"/> was changed after it was last written to storage. A state transition that
    /// follows must rewrite the stored envelope; one that does not can leave it alone. In-memory state only.
    /// </summary>
    internal bool HasUnpersistedOriginChanges { get; set; }

    /// <summary>
    /// The transport message serialized at publish for the envelope it names, so the send that follows reuses the
    /// payload bytes the stored row was built from instead of serializing the same object again. In-memory handoff
    /// state only; a row read back from storage has none.
    /// </summary>
    internal (Message Origin, TransportMessage Transport)? PreparedTransport { get; set; }

    /// <summary>
    /// Completed when the broker accepts the current send, before the row is marked as sent, so the dispatcher can start
    /// the next send while that write runs. <see langword="null"/> when nobody waits for it. In-memory state only.
    /// </summary>
    internal TaskCompletionSource? BrokerAccepted { get; set; }

    public string? ExceptionInfo { get; set; }

    /// <summary>
    /// The versioned fingerprint of the failure in <see cref="ExceptionInfo"/>, which groups failures by cause; see
    /// <see cref="MessagingFailureFingerprints"/>. Set by the failure paths before the state write, which stores it in
    /// the same statement; <see langword="null"/> on a row that has not failed.
    /// </summary>
    public string? FailureFingerprint { get; set; }

    /// <summary>
    /// Names <paramref name="exception"/> in the headers of a received row whose attempt failed, on a new
    /// <see cref="Origin"/>. The failed attempt's context reads the old headers in place, and code it left running can
    /// still hold them, so they must not change.
    /// </summary>
    internal void RecordReceiveFailure(Exception exception)
    {
        Origin = new Message(new Dictionary<string, string?>(Origin.Headers, StringComparer.Ordinal), Origin.Value);
        Origin.AddOrUpdateException(exception);
        HasUnpersistedOriginChanges = true;
    }
}
