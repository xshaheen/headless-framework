// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Checks;

namespace Headless.Messaging.Persistence;

public interface IDataStorage
{
    /// <summary>Returns the monitoring API for this storage provider, used by the dashboard and operator tooling.</summary>
    IMonitoringApi GetMonitoringApi();

    /// <summary>Returns the audited, provider-neutral inbox administration API.</summary>
    IInboxOperationsApi GetInboxOperationsApi();

    /// <summary>Returns the audited, provider-neutral scheduled delivery administration API.</summary>
    IScheduledDeliveryOperationsApi GetScheduledDeliveryOperationsApi() =>
        throw new NotSupportedException(
            $"Messaging storage provider '{GetType().FullName}' does not support scheduled-delivery operations."
        );

    /// <summary>Returns the audited, provider-neutral published-row administration API: re-send and delete.</summary>
    IPublishedOperationsApi GetPublishedOperationsApi() =>
        throw new NotSupportedException(
            $"Messaging storage provider '{GetType().FullName}' does not support published-message operations."
        );

    /// <summary>Reads one provider-clock snapshot with the current history retention settings.</summary>
    /// <remarks>Use database time for SQL providers and the injected clock for InMemory. Reuse this snapshot throughout a collector invocation.</remarks>
    ValueTask<InboxHistoryRetentionCutoffs> GetInboxHistoryRetentionCutoffsAsync(
        CancellationToken cancellationToken = default
    );

    /// <summary>Deletes at most <paramref name="batchSize"/> expired audits without creating new history.</summary>
    /// <remarks>Creation timestamps equal to a cutoff are expired. Deletion removes evidence but does not release generation holds.</remarks>
    ValueTask<int> DeleteExpiredInboxAuditsAsync(
        InboxHistoryRetentionCutoffs cutoffs,
        int batchSize,
        CancellationToken cancellationToken = default
    );

    /// <summary>Deletes at most <paramref name="batchSize"/> expired receipts with no remaining audit references. Replay survives until physical deletion.</summary>
    /// <remarks>Serialize deletion with operation replay and recheck age and references. After deletion, the same operation ID can be evaluated against current state as a new request.</remarks>
    ValueTask<int> DeleteExpiredInboxReceiptsAsync(
        InboxHistoryRetentionCutoffs cutoffs,
        int batchSize,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Atomically converges a complete received envelope on its logical inbox key before transport settlement.
    /// Only <see cref="InboxAdmissionDisposition.Winner"/> may be dispatched by the caller.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The key is the tenant, message id, lane, <paramref name="name"/>, <paramref name="contractVersion"/>,
    /// <paramref name="consumerIdentity"/>, and <paramref name="generation"/>. Exactly one call for a key, concurrent
    /// calls included, stores a row and returns <see cref="InboxAdmissionDisposition.Winner"/>. Every other call writes
    /// nothing and returns the stored row with a duplicate disposition. The caller settles the delivery when this method
    /// returns, so the row must be durable by then.
    /// </para>
    /// <para>
    /// A non-empty <see cref="MediumMessage.Content"/> is the envelope the caller already serialized for
    /// <see cref="MediumMessage.Origin"/> and is stored as it is; an empty one is serialized from the origin.
    /// </para>
    /// </remarks>
    ValueTask<InboxAdmissionResult> AdmitReceivedMessageAsync(
        string name,
        string consumerIdentity,
        string contractVersion,
        MediumMessage message,
        long generation = 0,
        TimeSpan? inboxRetention = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Admits a group of deliveries of one consumer in one store call, each as
    /// <see cref="AdmitReceivedMessageAsync"/> would at generation zero, and reports each delivery's own outcome.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The call commits every new row together and returns only after that commit, because the caller settles every
    /// delivery of the group when it returns. A call that throws has stored nothing, unless its commit failed after it
    /// reached the store; a repeated call then reports those rows as duplicates.
    /// </para>
    /// <para>
    /// Results come back in the order of <paramref name="messages"/>. When the group carries one key more than once,
    /// the first copy is admitted and every later copy reports the duplicate disposition of the first copy's row:
    /// <see cref="InboxAdmissionDisposition.InFlightDuplicate"/> when the group stored it. Two groups that share keys may be admitted at once in any order, so an implementation
    /// that locks per key must take its locks in one order.
    /// </para>
    /// <para>
    /// The number of round trips must not grow with the group: an implementation that loops over the single admission
    /// gives a batch consumer no gain. The framework sends at most 255 messages in one call. An empty group returns an
    /// empty list without reaching the store or checking the other arguments.
    /// </para>
    /// </remarks>
    /// <param name="name">The message name every delivery of the group was received under.</param>
    /// <param name="consumerIdentity">The consumer that admits the group.</param>
    /// <param name="contractVersion">The contract version every delivery of the group carries.</param>
    /// <param name="messages">The deliveries. None may carry a <see cref="MediumMessage.SequenceKey"/>.</param>
    /// <param name="inboxRetention">How long the rows are kept once they end; the default when it is <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the call before its commit.</param>
    /// <returns>One result per message, in the order given.</returns>
    /// <exception cref="ArgumentException">
    /// A message is invalid or carries a sequence key. Nothing was stored.
    /// </exception>
    ValueTask<IReadOnlyList<InboxAdmissionResult>> AdmitReceivedMessagesAsync(
        string name,
        string consumerIdentity,
        string contractVersion,
        IReadOnlyList<MediumMessage> messages,
        TimeSpan? inboxRetention,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Reports whether an inbox generation of this message was already admitted for the consumer, whatever its contract
    /// version, so a redelivery that fails before admission can be recognized as a duplicate of work that already ran
    /// rather than stored as poison.
    /// </summary>
    /// <param name="tenantId">The tenant the delivery names, or <see langword="null"/> for none.</param>
    /// <param name="messageId">The message id, matched exactly, trailing whitespace included.</param>
    /// <param name="messageName">
    /// The message name, matched exactly. Admission keys a generation on it, and a producer may reuse one explicit id
    /// across message names, so another name under the same id is a different message, not a redelivery.
    /// </param>
    /// <param name="consumerIdentity">The identity of the consumer the message was delivered to, matched exactly.</param>
    /// <param name="lane">The lane the message was delivered on.</param>
    /// <param name="cancellationToken">A token to cancel the lookup.</param>
    /// <returns>
    /// <see langword="true"/> when an inbox row for this tenant, message id, message name, consumer identity, and lane
    /// exists. A
    /// provider without an inbox admits nothing and answers <see langword="false"/>.
    /// </returns>
    ValueTask<bool> IsInboxMessageAdmittedAsync(
        string? tenantId,
        string messageId,
        string messageName,
        string consumerIdentity,
        MessageLane lane,
        CancellationToken cancellationToken = default
    );

    /// <summary>Defers a missing registration by the configured orphan probe interval and releases ownership atomically under the complete attempt fence. Does not consume failure retries.</summary>
    ValueTask<bool> DeferReceivedInboxOrphanAsync(MediumMessage message, CancellationToken cancellationToken = default);

    /// <summary>
    /// Puts back a claimed row without an inbox record whose subscription the calling host does not run, so the row waits
    /// for a host that does. It ends the claim, keeps the row's status and spends no retry.
    /// </summary>
    /// <remarks>
    /// Decide and write in one atomic step on the store's clock, and only while the message's lease generation is still
    /// the row's and the row is not terminal. On success, copy the ended lease and the due time onto
    /// <paramref name="message"/>. A refusal writes nothing, and the caller then ends the row as failed.
    /// </remarks>
    /// <param name="message">The claimed message.</param>
    /// <param name="missingSubscriptionTimeout">
    /// How long the row may wait. The write is refused when the row has been due for longer than this.
    /// </param>
    /// <param name="delay">
    /// <see langword="null"/> keeps the due time, for a host that no longer runs the row's identity and so does not claim
    /// the row again. A value makes the row due that long after the store's clock, for a host that still runs the identity
    /// but not for this message, and would otherwise claim the row on every poll. Moving the due time restarts the wait it
    /// measures, so with a value the write is also refused when the row was stored longer ago than
    /// <paramref name="missingSubscriptionTimeout"/>.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when the row waits again; <see langword="false"/> when its time is up, its lease is lost, it
    /// is terminal, or it has an inbox record.
    /// </returns>
    ValueTask<bool> DeferReceivedMissingSubscriptionAsync(
        MediumMessage message,
        TimeSpan missingSubscriptionTimeout,
        TimeSpan? delay,
        CancellationToken cancellationToken = default
    );

    /// <summary>Confirms routability under the complete live attempt fence and clears orphan state. Returns true even when already routable; false forbids dispatch.</summary>
    ValueTask<bool> ConfirmReceivedInboxRoutableAsync(
        MediumMessage message,
        CancellationToken cancellationToken = default
    );

    /// <summary>Claims due known orphans using a separate capped batch per lane, minting fresh attempts in the existing generation.</summary>
    /// <param name="lane">The lane whose orphans to claim.</param>
    /// <param name="consumerIdentities">
    /// The consumer identities the calling host consumes, or <see langword="null"/> to claim rows of every identity.
    /// Applied inside the claim, before the batch limit, so a row outside the set is never leased; an empty set
    /// claims nothing.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    ValueTask<IEnumerable<MediumMessage>> GetReceivedInboxOrphansOfNeedRetryAsync(
        MessageLane lane,
        IReadOnlyCollection<string>? consumerIdentities,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Hands the specified published message rows back to the <c>Delayed</c> state and clears their lease, but only
    /// while each row still carries the lease its message recorded.
    /// </summary>
    /// <remarks>
    /// A copy whose <see cref="MediumMessage.Lease"/> is active releases only that exact lease generation, judged live
    /// by the store's clock; an unleased copy resets only a row no attempt holds. A row another node has leased since,
    /// an unknown row, and a terminal row are left unchanged.
    /// </remarks>
    /// <param name="messages">The messages to hand back, each carrying the lease identity it holds.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    ValueTask ChangePublishStateToDelayedAsync(
        IReadOnlyCollection<MediumMessage> messages,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Updates the status of a published message in storage.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Failure record:</b> the write also stores the message's <see cref="MediumMessage.ExceptionInfo"/> and
    /// <see cref="MediumMessage.FailureFingerprint"/>, as they are on the message, in the same guarded statement as
    /// the state, exactly as <see cref="ChangeReceiveStateAsync"/> does for a received row. A write the terminal guard
    /// refuses stores neither. The send path sets both on every failure write, the retry writes included; a
    /// third-party provider must persist both on this method, on <see cref="ChangePublishRetryStateAsync"/>, and on
    /// the received counterparts, and never derive the fingerprint itself.
    /// </para>
    /// </remarks>
    /// <param name="message">The message whose state is changing.</param>
    /// <param name="state">The new status to persist.</param>
    /// <param name="contentWrite">
    /// Whether the transition also rewrites the persisted envelope. Defaults to
    /// <see cref="MessageContentWrite.Preserve"/> because a status transition does not change the envelope;
    /// pass <see cref="MessageContentWrite.Refresh"/> only after mutating <see cref="MediumMessage.Origin"/>.
    /// </param>
    /// <param name="transaction">Optional ambient relational transaction.</param>
    /// <param name="retryDelay">
    /// When the retry processor should re-dispatch this message, as a delay the STORE adds to its own clock, the same
    /// clock retry pickup compares against. Pass <see langword="null"/> to clear the persisted due time. Only
    /// retry-transition paths pass a value.
    /// </param>
    /// <param name="keepLease">
    /// Whether the caller's lease (<see cref="MediumMessage.Lease"/>) stays held after the write, as it does while an
    /// inline retry is still in flight. Pass <see langword="false"/> on terminal and retry-schedule writes: a terminal
    /// write settles the lease and a retry-schedule write releases it, so the row becomes pickup-eligible again. A
    /// fenced write (one that passes the original counters) applies only while the caller still holds that lease
    /// generation. The pre-attempt lease itself is taken via the Lease* methods, which let the STORE derive the deadline.
    /// </param>
    /// <param name="originalRetries">
    /// Optimistic-concurrency token. When supplied, storage applies <c>AND Retries = @OriginalRetries</c>
    /// to the conditional update so a concurrent replica's advance cannot be silently overwritten.
    /// Pass <see langword="null"/> on non-retry transitions where counter-race protection is unneeded.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when the row was updated; <see langword="false"/> when the row was already in a terminal state
    /// (<see cref="StatusName.Failed"/> or <see cref="StatusName.Succeeded"/> with no scheduled retry),
    /// the row was not found, or the optimistic <paramref name="originalRetries"/> predicate did not match.
    /// </returns>
    ValueTask<bool> ChangePublishStateAsync(
        MediumMessage message,
        StatusName state,
        MessageContentWrite contentWrite = MessageContentWrite.Preserve,
        DbTransaction? transaction = null,
        RetryDelay? retryDelay = null,
        bool keepLease = false,
        int? originalRetries = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>Updates published retry state with optimistic checks for both durable retry counters.</summary>
    /// <remarks>
    /// Stores <see cref="MediumMessage.ExceptionInfo"/> and <see cref="MediumMessage.FailureFingerprint"/> with the
    /// state, as <see cref="ChangePublishStateAsync"/> does.
    /// </remarks>
    /// <param name="contentWrite">
    /// Whether the transition also rewrites the persisted envelope. See <see cref="MessageContentWrite"/>.
    /// </param>
    ValueTask<bool> ChangePublishRetryStateAsync(
        MediumMessage message,
        StatusName state,
        MessageContentWrite contentWrite,
        RetryDelay? retryDelay,
        bool keepLease,
        int originalRetries,
        int originalInlineAttempts,
        CancellationToken cancellationToken = default
    );

    /// <summary>Atomically reserves the next published delivery attempt under the active lease.</summary>
    /// <remarks>
    /// The reservation also slides the lease forward: the store renews the lease deadline to its own clock plus
    /// <c>RetryPolicy.DispatchTimeout</c> in the same transaction, so a row reserved late in a claimed batch still holds
    /// a full lease when its attempt starts. It applies only while the caller's lease generation
    /// (<see cref="MediumMessage.Lease"/>) is still the row's and that lease is live by the store's clock. On success
    /// the caller's <see cref="MediumMessage.Lease"/> carries the new deadline; the generation every later fenced write
    /// uses does not change.
    /// </remarks>
    ValueTask<bool> ReservePublishAttemptAsync(
        MediumMessage message,
        int originalInlineAttempts,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Slides the active lease on a published message forward while its attempt runs, so a send that outlasts
    /// <c>RetryPolicy.DispatchTimeout</c> keeps its row and is not dispatched a second time by another node.
    /// </summary>
    /// <remarks>
    /// Applies only while the caller's lease generation is still the row's and that lease is live by the store's
    /// clock; the store stamps the new deadline from that same clock. On success the caller's
    /// <see cref="MediumMessage.Lease"/> carries the new deadline. The default throws
    /// <see cref="NotSupportedException"/>; the core then keeps the lease it reserved for the attempt.
    /// </remarks>
    /// <param name="message">The message whose lease the caller holds.</param>
    /// <param name="leaseDuration">How long the renewed lease lasts from the store's clock.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when the lease was renewed; <see langword="false"/> when the caller no longer holds it
    /// (it expired, another node took it, or the row reached a terminal state). The caller must stop the attempt and
    /// write no state on <see langword="false"/>.
    /// </returns>
    /// <exception cref="NotSupportedException">The storage provider does not support lease renewal.</exception>
    ValueTask<bool> RenewPublishLeaseAsync(
        MediumMessage message,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken
    ) =>
        throw new NotSupportedException(
            $"Messaging storage provider '{GetType().FullName}' does not support lease renewal."
        );

    /// <summary>
    /// Slides the active leases on many published messages forward while their claims wait or run: the batch
    /// counterpart of <see cref="RenewPublishLeaseAsync"/>, committed on its own.
    /// </summary>
    /// <remarks>
    /// Each row renews only while the lease generation its message holds is still the row's and still live by the
    /// store's clock, and the store stamps the new deadline from that clock. On a renewal the message's
    /// <see cref="MediumMessage.Lease"/> carries the new deadline.
    /// </remarks>
    /// <param name="messages">The rows whose leases the caller holds, each once.</param>
    /// <param name="leaseDuration">How long each renewed lease lasts from the store's clock. Must be positive.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>One flag per message, in the order given: <see langword="true"/> when that row's lease was renewed.</returns>
    /// <exception cref="ArgumentException">Two messages share a storage id.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="leaseDuration"/> is not positive.</exception>
    /// <exception cref="NotSupportedException">The storage provider does not support lease renewal.</exception>
    async ValueTask<IReadOnlyList<bool>> RenewPublishLeasesAsync(
        IReadOnlyList<MediumMessage> messages,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(messages);
        Argument.IsPositive(leaseDuration);
        ReceivedRowBatches.RequireDistinct(messages, static message => message.StorageId, nameof(messages));

        if (messages.Count == 0)
        {
            return [];
        }

        var results = new bool[messages.Count];
        for (var i = 0; i < messages.Count; i++)
        {
            results[i] = await RenewPublishLeaseAsync(messages[i], leaseDuration, cancellationToken)
                .ConfigureAwait(false);
        }

        return results;
    }

    /// <summary>
    /// Writes a pre-attempt lease on a published message, granting the row's lease to this node so
    /// the persisted retry processor excludes it while a dispatch attempt is active.
    /// </summary>
    /// <param name="message">The message to lease. On success the caller's <see cref="MediumMessage.Lease"/> carries the granted lease.</param>
    /// <param name="leaseDuration">
    /// How long the lease should last. The STORE derives the absolute deadline from its own clock, so a lease
    /// written by one node and evaluated by another cannot be skewed by either node's wall clock. A negative
    /// duration yields a deadline already in the store's past (an expired lease).
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when the lease was written; <see langword="false"/> when the row was already in a terminal
    /// state (<see cref="StatusName.Failed"/> or <see cref="StatusName.Succeeded"/> with no scheduled
    /// retry) or the row was not found. Callers must stop the attempt path on <see langword="false"/>.
    /// </returns>
    ValueTask<bool> LeasePublishAsync(
        MediumMessage message,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Atomically acquires the dispatch lease AND durably reserves the next inline delivery attempt
    /// in a single statement — the fresh-dispatch fast path that replaces a
    /// <see cref="LeasePublishAsync"/> + <see cref="ReservePublishAttemptAsync"/> pair with one
    /// round trip. Succeeds only when the row is non-terminal, unleased or lease-expired, and both
    /// durable counters still match the caller's view (<c>Retries</c> and
    /// <paramref name="originalInlineAttempts"/>).
    /// </summary>
    /// <param name="message">
    /// The message to lease. The caller pre-increments <c>InlineAttempts</c> (the reservation value
    /// written on success) and rolls it back when this method returns <see langword="false"/>. On
    /// success the caller's <see cref="MediumMessage.Lease"/> carries the granted lease.
    /// </param>
    /// <param name="leaseDuration">
    /// How long the lease should last. The STORE derives the absolute deadline from its own clock, so a lease
    /// written by one node and evaluated by another cannot be skewed by either node's wall clock. A negative
    /// duration yields a deadline already in the store's past (an expired lease).
    /// </param>
    /// <param name="originalInlineAttempts">Optimistic-concurrency token for <c>InlineAttempts</c>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when the lease and reservation were written; <see langword="false"/> when the row is
    /// terminal, actively leased by another owner, counter state moved, or the row was not found.
    /// Callers must stop the attempt path on <see langword="false"/>.
    /// </returns>
    ValueTask<bool> LeasePublishAndReserveAttemptAsync(
        MediumMessage message,
        TimeSpan leaseDuration,
        int originalInlineAttempts,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Updates the status of a received message in storage.
    /// </summary>
    /// <param name="message">The message whose state is changing.</param>
    /// <param name="state">The new status to persist.</param>
    /// <param name="contentWrite">
    /// Whether the transition also rewrites the persisted envelope. Defaults to
    /// <see cref="MessageContentWrite.Preserve"/> because a status transition does not change the envelope;
    /// pass <see cref="MessageContentWrite.Refresh"/> only after mutating <see cref="MediumMessage.Origin"/>.
    /// </param>
    /// <param name="retryDelay">
    /// When the retry processor should re-dispatch this message, as a delay the STORE adds to its own clock, the same
    /// clock retry pickup compares against. Pass <see langword="null"/> to clear the persisted due time. Only
    /// retry-transition paths pass a value.
    /// </param>
    /// <param name="keepLease">
    /// Whether the caller's lease (<see cref="MediumMessage.Lease"/>) stays held after the write, as it does while an
    /// inline retry is still in flight. Pass <see langword="false"/> on terminal and retry-schedule writes: a terminal
    /// write settles the lease and a retry-schedule write releases it, so the row becomes pickup-eligible again. A
    /// fenced write (one that passes the original counters) applies only while the caller still holds that lease
    /// generation. The pre-attempt lease itself is taken via the Lease* methods, which let the STORE derive the deadline.
    /// </param>
    /// <param name="originalRetries">
    /// Optimistic-concurrency token. When supplied, storage applies <c>AND Retries = @OriginalRetries</c>
    /// to the conditional update so a concurrent replica's advance cannot be silently overwritten.
    /// Pass <see langword="null"/> on non-retry transitions where counter-race protection is unneeded.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when the row was updated; <see langword="false"/> when the row was already in a terminal state
    /// (<see cref="StatusName.Failed"/> or <see cref="StatusName.Succeeded"/> with no scheduled retry),
    /// the row was not found, or the optimistic <paramref name="originalRetries"/> predicate did not match.
    /// </returns>
    ValueTask<bool> ChangeReceiveStateAsync(
        MediumMessage message,
        StatusName state,
        MessageContentWrite contentWrite = MessageContentWrite.Preserve,
        RetryDelay? retryDelay = null,
        bool keepLease = false,
        int? originalRetries = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>Updates received retry state with optimistic checks for both durable retry counters.</summary>
    /// <param name="contentWrite">
    /// Whether the transition also rewrites the persisted envelope. See <see cref="MessageContentWrite"/>.
    /// </param>
    ValueTask<bool> ChangeReceiveRetryStateAsync(
        MediumMessage message,
        StatusName state,
        MessageContentWrite contentWrite,
        RetryDelay? retryDelay,
        bool keepLease,
        int originalRetries,
        int originalInlineAttempts,
        CancellationToken cancellationToken = default
    );

    /// <summary>Atomically reserves the next received delivery attempt under the active lease.</summary>
    /// <remarks>
    /// The reservation also slides the lease forward: the store renews the lease deadline to its own clock plus
    /// <c>RetryPolicy.DispatchTimeout</c> in the same transaction, so a row reserved late in a claimed batch still holds
    /// a full lease when its attempt starts. It applies only while the caller's lease generation
    /// (<see cref="MediumMessage.Lease"/>) is still the row's and that lease is live by the store's clock. On success
    /// the caller's <see cref="MediumMessage.Lease"/> carries the new deadline; the generation every later fenced write
    /// uses does not change.
    /// </remarks>
    ValueTask<bool> ReserveReceiveAttemptAsync(
        MediumMessage message,
        int originalInlineAttempts,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Slides the active lease on a received message forward while its handler runs, so a handler that outlasts
    /// <c>RetryPolicy.DispatchTimeout</c> keeps its row and does not run a second time on another node.
    /// </summary>
    /// <remarks>
    /// Same contract as <see cref="RenewPublishLeaseAsync"/>. The lease generation fences the renewal on its own: a
    /// renewal does not start a new inbox attempt, so the inbox attempt fence is neither checked nor changed.
    /// </remarks>
    /// <param name="message">The message whose lease the caller holds.</param>
    /// <param name="leaseDuration">How long the renewed lease lasts from the store's clock.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when the lease was renewed; <see langword="false"/> when the caller no longer holds it.
    /// </returns>
    /// <exception cref="NotSupportedException">The storage provider does not support lease renewal.</exception>
    ValueTask<bool> RenewReceiveLeaseAsync(
        MediumMessage message,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken
    ) =>
        throw new NotSupportedException(
            $"Messaging storage provider '{GetType().FullName}' does not support lease renewal."
        );

    /// <summary>
    /// Puts off retry pickup of a received message whose first dispatch this node still holds in memory, so no node
    /// picks the row up while it waits its turn. The row's due time becomes the STORE's clock plus
    /// <paramref name="delay"/>; nothing else about the row changes.
    /// </summary>
    /// <remarks>
    /// The write applies only to a row no attempt has touched since the caller read it: not terminal, not held by a
    /// live lease, and with the retry counters <paramref name="message"/> carries. It takes no lease, so the dispatch
    /// that follows starts the row as it starts any fresh one, and a node that stops calling it (a crash, a shutdown)
    /// leaves the row to retry pickup once the last delay runs out.
    /// </remarks>
    /// <param name="message">The waiting message, as the caller holds it.</param>
    /// <param name="delay">How long from the store's current time until retry pickup may take the row.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when the due time moved; <see langword="false"/> when the row is terminal, missing,
    /// leased, or was attempted since the caller read it.
    /// </returns>
    /// <exception cref="NotSupportedException">The storage provider cannot defer a waiting dispatch.</exception>
    ValueTask<bool> DeferReceivedDispatchAsync(
        MediumMessage message,
        TimeSpan delay,
        CancellationToken cancellationToken
    ) =>
        throw new NotSupportedException(
            $"Messaging storage provider '{GetType().FullName}' does not support deferring a waiting dispatch."
        );

    /// <summary>
    /// Reports whether an earlier unfinished received row of the same consumer identity and
    /// <see cref="MediumMessage.SequenceKey"/> stands before <paramref name="message"/>, so a sequential consumer runs
    /// the row only once every earlier row of its key has finished, on whichever node it ran.
    /// </summary>
    /// <remarks>
    /// "Earlier" is admission order, which the store records per row. "Unfinished" is any row that is not terminal:
    /// queued, running, or failed with a retry still due. A row that failed for good and <see cref="MediumMessage.ParksKey"/>
    /// blocks too, reported as <see cref="SequenceBlock.IsParked"/>. The lookup is keyed by the row's
    /// <see cref="MediumMessage.StorageId"/> and reads the key the store wrote at admission, so a row admitted
    /// without a key, or one whose key a terminal write cleared, is never blocked. The store computes
    /// <see cref="SequenceBlock.Wait"/> on its own clock so replica clock skew cannot shift the hold. The default
    /// returns <see langword="null"/>, which keeps a provider that does not implement it at per-node ordering.
    /// </remarks>
    /// <param name="message">The row about to run.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="null"/> when nothing stands before the row; otherwise the earliest blocker, with how long until
    /// it is next due on the store's clock.
    /// </returns>
    ValueTask<SequenceBlock?> GetSequenceBlockAsync(MediumMessage message, CancellationToken cancellationToken) =>
        ValueTask.FromResult<SequenceBlock?>(null);

    /// <summary>
    /// Gets whether this provider can park a sequential consumer's key: keep the key of an inbox row admitted with
    /// <see cref="MediumMessage.ParksKey"/> when it fails for good, and release it only through
    /// <see cref="IInboxOperationsApi"/>.
    /// </summary>
    /// <remarks>
    /// The default is <see langword="false"/>, and startup then refuses a consumer tuned with
    /// <see cref="KeyFailure.Park"/>, so a provider that does not implement parking can never release a key silently.
    /// </remarks>
    bool SupportsKeyParking => false;

    /// <summary>
    /// Puts a received row off for <paramref name="recheck"/> when its key is parked, so retry pickup stops claiming a
    /// row that cannot run until an operator acts.
    /// </summary>
    /// <remarks>
    /// The store decides under the same lock a release of the key takes: when the key was released meanwhile, the row
    /// keeps the due time it has, and a release that comes later makes every waiting row of the key due again. So a row
    /// is never put off past its release. A leased or terminal row is left alone.
    /// </remarks>
    /// <param name="message">The waiting row, keyed by its <see cref="MediumMessage.StorageId"/>.</param>
    /// <param name="recheck">How long from the store's current time until retry pickup may take the row again.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when the row was put off; <see langword="false"/> when its key is not parked, or the row is
    /// leased, terminal, or missing.
    /// </returns>
    /// <exception cref="NotSupportedException">The storage provider cannot park a key.</exception>
    ValueTask<bool> ParkReceivedMessageAsync(
        MediumMessage message,
        TimeSpan recheck,
        CancellationToken cancellationToken
    ) =>
        throw new NotSupportedException(
            $"Messaging storage provider '{GetType().FullName}' does not support parking a sequential consumer's key."
        );

    /// <summary>
    /// Writes a pre-attempt lease on a received message, granting the row's lease to this node so
    /// the persisted retry processor excludes it while a consume attempt is active.
    /// </summary>
    /// <param name="message">The message to lease. On success the caller's <see cref="MediumMessage.Lease"/> carries the granted lease.</param>
    /// <param name="leaseDuration">
    /// How long the lease should last. The STORE derives the absolute deadline from its own clock, so a lease
    /// written by one node and evaluated by another cannot be skewed by either node's wall clock. A negative
    /// duration yields a deadline already in the store's past (an expired lease).
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when the lease was written; <see langword="false"/> when the row was already in a terminal
    /// state (<see cref="StatusName.Failed"/> or <see cref="StatusName.Succeeded"/> with no scheduled
    /// retry) or the row was not found. Callers must stop the attempt path on <see langword="false"/>.
    /// </returns>
    ValueTask<bool> LeaseReceiveAsync(
        MediumMessage message,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Atomically acquires the consume lease AND durably reserves the next inline delivery attempt
    /// in a single statement — the fresh-dispatch fast path that replaces a
    /// <see cref="LeaseReceiveAsync"/> + <see cref="ReserveReceiveAttemptAsync"/> pair with one
    /// round trip. Same contract as <see cref="LeasePublishAndReserveAttemptAsync"/>.
    /// </summary>
    ValueTask<bool> LeaseReceiveAndReserveAttemptAsync(
        MediumMessage message,
        TimeSpan leaseDuration,
        int originalInlineAttempts,
        CancellationToken cancellationToken = default
    );

    #region Bulk received-row operations

    /// <summary>
    /// Takes the consume lease of many received rows and reserves each row's next inline attempt, in one write that
    /// commits on its own: the batch counterpart of <see cref="LeaseReceiveAndReserveAttemptAsync"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A row is granted only while it is not terminal, no live lease holds it, and it still holds the
    /// <see cref="MediumMessage.Retries"/> and <see cref="MediumMessage.InlineAttempts"/> its message carries. The store
    /// stamps every granted lease from one reading of its own clock, and a granted inbox row starts a new inbox attempt.
    /// Rows are judged on their own: one refusal does not stop the others.
    /// </para>
    /// <para>
    /// On a grant the store moves the message's <see cref="MediumMessage.InlineAttempts"/> to the reserved value and sets
    /// its <see cref="MediumMessage.Lease"/> and, for an inbox row, its <see cref="MediumMessage.InboxAttemptFence"/>. A
    /// refused message is left as it was. Do not call it inside a transaction that runs a handler: the lease must commit
    /// before the handler starts.
    /// </para>
    /// </remarks>
    /// <param name="messages">The rows to lease, each once.</param>
    /// <param name="leaseDuration">How long each lease lasts from the store's clock. Must be positive.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>One result per message, in the order given; an applied result carries the granted lease.</returns>
    /// <exception cref="ArgumentException">Two messages share a storage id.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="leaseDuration"/> is not positive.</exception>
    ValueTask<IReadOnlyList<ReceivedRowResult>> LeaseReceivesAndReserveAttemptsAsync(
        IReadOnlyList<MediumMessage> messages,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Reserves the next inline attempt of many already-leased received rows and renews each row's active lease, in
    /// one transaction: the batch counterpart of <see cref="ReserveReceiveAttemptAsync"/>.
    /// </summary>
    /// <remarks>
    /// Each row applies only while the lease generation and inbox attempt its message carries are still the row's,
    /// that lease is live by the store's clock, the row is non-terminal, and both durable retry counters match the
    /// message. On an applied row the store increments <see cref="MediumMessage.InlineAttempts"/> and updates
    /// <see cref="MediumMessage.Lease"/> to the renewed deadline; a refused message is left untouched.
    /// </remarks>
    /// <param name="messages">The leased rows to reserve, each once.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>One result per message, in the order given; an applied result carries the renewed lease.</returns>
    /// <exception cref="ArgumentException">Two messages share a storage id.</exception>
    ValueTask<IReadOnlyList<ReceivedRowResult>> ReserveReceiveAttemptsAsync(
        IReadOnlyList<MediumMessage> messages,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Slides the leases of many received rows forward while their handler runs: the batch counterpart of
    /// <see cref="RenewReceiveLeaseAsync"/>, committed on its own.
    /// </summary>
    /// <remarks>
    /// Each row renews only while the lease generation its message holds is still the row's and still live by the
    /// store's clock, and the store stamps the new deadline from that clock. On a renewal the message's
    /// <see cref="MediumMessage.Lease"/> carries the new deadline. A refused row means its attempt lost the row: stop it
    /// and write nothing more for it.
    /// </remarks>
    /// <param name="messages">The rows whose leases the caller holds, each once.</param>
    /// <param name="leaseDuration">How long each renewed lease lasts from the store's clock. Must be positive.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>One result per message, in the order given; an applied result carries the renewed lease.</returns>
    /// <exception cref="ArgumentException">Two messages share a storage id.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="leaseDuration"/> is not positive.</exception>
    ValueTask<IReadOnlyList<ReceivedRowResult>> RenewReceiveLeasesAsync(
        IReadOnlyList<MediumMessage> messages,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Writes the retry or failed state of many received rows, each fenced on its own lease and retry counters: the
    /// batch counterpart of <see cref="ChangeReceiveRetryStateAsync"/>.
    /// </summary>
    /// <remarks>
    /// Each row records its own <see cref="MediumMessage.Retries"/>, due time, status, failure text, and fingerprint. A
    /// row already <see cref="StatusName.Succeeded"/>, or <see cref="StatusName.Failed"/> with no retry due, is never
    /// rewritten. With <paramref name="transaction"/> every write joins it and lands or rolls back with it; without one
    /// the rows are written in one transaction of the store's own. A store with no transactions writes each row on its
    /// own. On an applied write the message's <see cref="MediumMessage.Lease"/> carries the lease the write left.
    /// </remarks>
    /// <param name="changes">The rows and the state each moves to, each row once.</param>
    /// <param name="transaction">The relational transaction to join, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>One result per change, in the order given.</returns>
    /// <exception cref="ArgumentException">Two changes name the same storage id.</exception>
    ValueTask<IReadOnlyList<ReceivedRowResult>> ChangeReceiveRetryStatesAsync(
        IReadOnlyList<ReceiveRetryStateChange> changes,
        DbTransaction? transaction,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Puts off retry pickup of many received rows whose first dispatch this node still holds in memory: the batch
    /// counterpart of <see cref="DeferReceivedDispatchAsync"/>, committed on its own.
    /// </summary>
    /// <remarks>
    /// Each row's due time becomes the store's clock plus <paramref name="delay"/>, from one reading of that clock, and
    /// only for a row no attempt has touched since the caller read it: not terminal, not held by a live lease, and still
    /// holding the retry counters its message carries. A delay of zero makes the row due now. Nothing else about a row
    /// changes, and no lease is taken.
    /// </remarks>
    /// <param name="messages">The waiting rows, as the caller holds them, each once.</param>
    /// <param name="delay">How long from the store's current time until retry pickup may take each row.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>One result per message, in the order given.</returns>
    /// <exception cref="ArgumentException">Two messages share a storage id.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="delay"/> is negative.</exception>
    ValueTask<IReadOnlyList<ReceivedRowResult>> DeferReceivedDispatchesAsync(
        IReadOnlyList<MediumMessage> messages,
        TimeSpan delay,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Ends the leases of many received rows whose attempt stopped before it wrote an outcome, and makes each released
    /// row due for retry pickup at once, committed on its own.
    /// </summary>
    /// <remarks>
    /// Each row is released only while the lease generation and inbox attempt its message carries are still the row's,
    /// so a release never ends a lease another node took since; a terminal row is left alone. The released row's due
    /// time becomes the store's clock. The messages are left as they were.
    /// </remarks>
    /// <param name="messages">The rows whose leases the caller holds, each once.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>One result per message, in the order given.</returns>
    /// <exception cref="ArgumentException">Two messages share a storage id.</exception>
    ValueTask<IReadOnlyList<ReceivedRowResult>> ReleaseReceiveLeasesAsync(
        IReadOnlyList<MediumMessage> messages,
        CancellationToken cancellationToken
    );

    #endregion

    /// <summary>
    /// Persists an outbound message envelope to the published table and returns the stored row with its assigned <c>StorageId</c>.
    /// </summary>
    /// <param name="name">The message name (topic or queue name) resolved at publish time.</param>
    /// <param name="message">The message envelope to persist. A non-empty <see cref="MediumMessage.Content"/> is the envelope the caller already serialized for <see cref="MediumMessage.Origin"/> and is stored as it is; an empty one is serialized from the origin.</param>
    /// <param name="transaction">
    /// Optional ambient relational transaction. When supplied, the insert participates in the caller's transaction.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The stored envelope with <c>StorageId</c> populated by the storage provider.</returns>
    ValueTask<MediumMessage> StoreMessageAsync(
        string name,
        MediumMessage message,
        DbTransaction? transaction = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Persists a delayed outbound message with its not-before state in the same write as the envelope.
    /// </summary>
    /// <remarks>
    /// Implementations must commit the row's schedule atomically. Dispatch after this write is acceleration;
    /// durable delayed-message pickup remains the recovery authority when the process stops before enqueueing it.
    /// </remarks>
    ValueTask<MediumMessage> StoreScheduledMessageAsync(
        string name,
        MediumMessage message,
        DateTimeOffset publishAt,
        DbTransaction? transaction = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Persists an outbound <see cref="Message"/> to the published table, wrapping it in a
    /// <c>MediumMessage</c> envelope before delegating to the primary overload.
    /// </summary>
    /// <param name="name">The message name (topic or queue name) resolved at publish time.</param>
    /// <param name="content">The raw message to wrap and persist.</param>
    /// <param name="transaction">
    /// Optional ambient transaction. When supplied, the insert participates in the caller's transaction.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The stored envelope with <c>StorageId</c> populated by the storage provider.</returns>
    ValueTask<MediumMessage> StoreMessageAsync(
        string name,
        Message content,
        DbTransaction? transaction = null,
        CancellationToken cancellationToken = default
    )
    {
        return StoreMessageAsync(
            name,
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = content,
                Content = string.Empty,
                Lane = MessageLane.Bus,
            },
            transaction,
            cancellationToken
        );
    }

    /// <summary>
    /// Stores a failed received message envelope in the received table so operators can inspect
    /// and replay messages that caused unhandled exceptions.
    /// </summary>
    /// <remarks>
    /// The row stores <see cref="MediumMessage.FailureFingerprint"/> beside <paramref name="exceptionInfo"/>, or
    /// <see cref="MessagingFailureFingerprints.Poison"/> when the message carries none: a row stored here failed before
    /// any consumer ran. Read the existing row and write it under one lock or in one transaction, so the outcome
    /// describes the row the write met: a redelivery of a message that succeeded must never be reported as
    /// <see cref="ReceivedExceptionStoreOutcome.AlreadyFailed"/>, because the core dead-letters it on that answer.
    /// </remarks>
    /// <param name="name">The message name (topic or queue name) as received from the broker.</param>
    /// <param name="consumerIdentity">The identity of the consumer the message was delivered to; received rows are unique per message ID and consumer identity.</param>
    /// <param name="message">The failed received message envelope, including serialized content and delivery intent.</param>
    /// <param name="exceptionInfo">Optional serialized exception details to persist alongside the failed row.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether the row was stored, already recorded the message as failed, or was refused.</returns>
    ValueTask<ReceivedExceptionStoreOutcome> StoreReceivedExceptionMessageAsync(
        string name,
        string consumerIdentity,
        MediumMessage message,
        string? exceptionInfo = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Stores a failed received message using raw serialized content when no <c>MediumMessage</c> envelope is available.
    /// The row stores the <see cref="MessagingFailureFingerprints.Poison"/> fingerprint.
    /// </summary>
    /// <param name="name">The message name (topic or queue name) as received from the broker.</param>
    /// <param name="consumerIdentity">The identity of the consumer the message was delivered to; received rows are unique per message ID and consumer identity.</param>
    /// <param name="content">The raw serialized message body.</param>
    /// <param name="exceptionInfo">Optional serialized exception details to persist alongside the failed row.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether the row was stored, already recorded the message as failed, or was refused.</returns>
    ValueTask<ReceivedExceptionStoreOutcome> StoreReceivedExceptionMessageAsync(
        string name,
        string consumerIdentity,
        string content,
        string? exceptionInfo = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Persists an inbound message envelope to the received table and returns the stored row with its assigned <c>StorageId</c>.
    /// </summary>
    /// <param name="name">The message name (topic or queue name) as received from the broker.</param>
    /// <param name="consumerIdentity">The identity of the consumer the message was delivered to; received rows are unique per message ID and consumer identity.</param>
    /// <param name="message">The received message envelope to persist. A non-empty <see cref="MediumMessage.Content"/> is the envelope the caller already serialized for <see cref="MediumMessage.Origin"/> and is stored as it is; an empty one is serialized from the origin.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The stored envelope with <c>StorageId</c> populated by the storage provider. A redelivery of a stored message
    /// returns the stored row's <c>StorageId</c>, <c>Retries</c>, and <c>InlineAttempts</c>, so its attempt reservation
    /// matches the row. It rewrites only a row that is neither terminal, leased, nor waiting for a later
    /// <c>NextRetryAt</c>, gives it a new dispatch grace, and keeps its status and failure history. Any other
    /// redelivery writes nothing and returns an unstored envelope with a fresh <c>StorageId</c>, which no lease can take.
    /// </returns>
    ValueTask<MediumMessage> StoreReceivedMessageAsync(
        string name,
        string consumerIdentity,
        MediumMessage message,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Persists an inbound <see cref="Message"/> to the received table, wrapping it in a
    /// <c>MediumMessage</c> envelope before delegating to the primary overload.
    /// </summary>
    /// <param name="name">The message name (topic or queue name) as received from the broker.</param>
    /// <param name="consumerIdentity">The identity of the consumer the message was delivered to; received rows are unique per message ID and consumer identity.</param>
    /// <param name="content">The raw message to wrap and persist.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The stored envelope with <c>StorageId</c> populated by the storage provider.</returns>
    ValueTask<MediumMessage> StoreReceivedMessageAsync(
        string name,
        string consumerIdentity,
        Message content,
        CancellationToken cancellationToken = default
    )
    {
        return StoreReceivedMessageAsync(
            name,
            consumerIdentity,
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = content,
                Content = string.Empty,
                Lane = MessageLane.Bus,
            },
            cancellationToken
        );
    }

    /// <summary>
    /// Deletes expired message rows from the specified table in bounded batches.
    /// </summary>
    /// <param name="table">The physical table name to clean (use <c>IStorageTableNames.GetPublishedTableName()</c> or <c>GetReceivedTableName()</c>).</param>
    /// <param name="timeout">Rows whose <c>ExpiresAt</c> is earlier than this UTC timestamp are eligible for deletion.</param>
    /// <param name="batchCount">Maximum number of rows to delete in a single statement (default 1000).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of rows deleted.</returns>
    ValueTask<int> DeleteExpiresAsync(
        string table,
        DateTimeOffset timeout,
        int batchCount = 1000,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Returns published messages due for retry, filtered by <c>NextRetryAt &lt;= now()</c> on the store's clock,
    /// the clock that turned each retry's <see cref="RetryDelay"/> into its due time.
    /// No lookback window is applied.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Atomic claim-and-return:</b> returned rows are already leased — the same statement that
    /// selects them grants each row's lease until <c>now + RetryPolicyOptions.DispatchTimeout</c>. Relational
    /// providers use their database clock for the due-time comparison, the lease-expiry comparison, and stamping.
    /// In-memory providers use their injected <see cref="TimeProvider"/> for all three.
    /// Callers do NOT need to invoke <see cref="LeasePublishAsync"/> immediately after pickup; the
    /// pickup itself is the claim. This prevents two replicas from picking up the same row between
    /// a SELECT commit and a follow-up lease write (the prior two-step design double-dispatched).
    /// </para>
    /// <para>
    /// Replicas with a stale view will skip these rows because the lease is now in the future.
    /// The dispatch path will still call <see cref="LeasePublishAsync"/> to refresh the lease per
    /// attempt; that lease overwrites the pickup-grant value with a fresh
    /// <c>now + DispatchTimeout</c>.
    /// </para>
    /// </remarks>
    ValueTask<IEnumerable<MediumMessage>> GetPublishedMessagesOfNeedRetryAsync(
        MessageLane lane,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Accelerates retry visibility for published rows leased by dead node-incarnation owners.
    /// </summary>
    /// <remarks>
    /// The caller does not pass an owner again once this returns, so a normal return means that none of
    /// <paramref name="deadOwners"/> holds a live lease in the table any more. Wait for a row another transaction
    /// holds, or throw, which makes the caller repeat the call.
    /// </remarks>
    /// <param name="deadOwners">
    /// Serialized dead node-incarnation owners whose still-leased rows should be reclaimed. An empty
    /// collection is a no-op and returns <c>0</c>.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of rows reclaimed.</returns>
    ValueTask<int> ReclaimDeadPublishedOwnersAsync(
        IReadOnlyCollection<string> deadOwners,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Streams delayed published messages to <paramref name="scheduleTask"/> for re-scheduling onto
    /// the publish path.
    /// </summary>
    /// <param name="scheduleTask">
    /// Callback invoked with the active transaction handle and the matching delayed messages. The
    /// transaction handle is non-null when a transactional provider is in use (PostgreSQL, SQL Server)
    /// and <see langword="null"/> for non-transactional providers (InMemory). Callers MUST null-check
    /// before casting.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    ValueTask ScheduleMessagesOfDelayedAsync(
        Func<DbTransaction?, IEnumerable<MediumMessage>, ValueTask> scheduleTask,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Returns received messages due for retry, filtered by <c>NextRetryAt &lt;= now()</c> on the store's clock,
    /// the clock that turned each retry's <see cref="RetryDelay"/> into its due time.
    /// No lookback window is applied.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Atomic claim-and-return:</b> returned rows are already leased — the same statement that
    /// selects them grants each row's lease until <c>now + RetryPolicyOptions.DispatchTimeout</c>. Relational
    /// providers use their database clock for the due-time comparison, the lease-expiry comparison, and stamping.
    /// In-memory providers use their injected <see cref="TimeProvider"/> for all three.
    /// Callers do NOT need to invoke <see cref="LeaseReceiveAsync"/> immediately after pickup; the
    /// pickup itself is the claim. This prevents two replicas from picking up the same row between
    /// a SELECT commit and a follow-up lease write (the prior two-step design double-dispatched).
    /// </para>
    /// <para>
    /// Replicas with a stale view will skip these rows because the lease is now in the future.
    /// The consume path will still call <see cref="LeaseReceiveAsync"/> to refresh the lease per
    /// attempt; that lease overwrites the pickup-grant value with a fresh
    /// <c>now + DispatchTimeout</c>.
    /// </para>
    /// <para>
    /// <b>Filter:</b> the calling host passes the identities it runs, so it does not lease a row that only another host
    /// can run. <see cref="ReceivedRetryFilter"/> states the rule for each kind of row. Apply it inside the claim, before
    /// the batch limit, so that a row it leaves out is neither leased nor counted, and measure how long a row has been due
    /// on the store's clock.
    /// </para>
    /// </remarks>
    /// <param name="lane">The lane whose due rows to claim.</param>
    /// <param name="filter">
    /// The rows the calling host may claim, or <see langword="null"/> to claim every due row.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    ValueTask<IEnumerable<MediumMessage>> GetReceivedMessagesOfNeedRetryAsync(
        MessageLane lane,
        ReceivedRetryFilter? filter,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Accelerates retry visibility for received rows leased by dead node-incarnation owners.
    /// </summary>
    /// <remarks>
    /// The caller does not pass an owner again once this returns, so a normal return means that none of
    /// <paramref name="deadOwners"/> holds a live lease in the table any more. Wait for a row another transaction
    /// holds, or throw, which makes the caller repeat the call.
    /// </remarks>
    /// <param name="deadOwners">
    /// Serialized dead node-incarnation owners whose still-leased rows should be reclaimed. An empty
    /// collection is a no-op and returns <c>0</c>.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of rows reclaimed.</returns>
    ValueTask<int> ReclaimDeadReceivedOwnersAsync(
        IReadOnlyCollection<string> deadOwners,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Deletes a single received message row by its storage id.
    /// </summary>
    /// <param name="id">The internal storage row identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of rows deleted (0 or 1).</returns>
    ValueTask<int> DeleteReceivedMessageAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes multiple received message rows by their storage ids in a single operation.
    /// </summary>
    /// <param name="ids">The internal storage row identifiers to delete.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of rows deleted.</returns>
    ValueTask<int> DeleteReceivedMessagesAsync(IReadOnlyList<Guid> ids, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a single published message row by its storage id.
    /// </summary>
    /// <param name="id">The internal storage row identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of rows deleted (0 or 1).</returns>
    ValueTask<int> DeletePublishedMessageAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes multiple published message rows by their storage ids in a single operation.
    /// </summary>
    /// <param name="ids">The internal storage row identifiers to delete.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of rows deleted.</returns>
    ValueTask<int> DeletePublishedMessagesAsync(IReadOnlyList<Guid> ids, CancellationToken cancellationToken = default);

    /// <summary>
    /// Requeues published message rows that failed for good, so the retry processor sends each one again with a fresh
    /// retry budget.
    /// </summary>
    /// <remarks>
    /// Only a row that is <see cref="StatusName.Failed"/> with no <c>NextRetryAt</c> is requeued: its retry counters
    /// reset to zero, its lease and retention expiry clear, and its <c>NextRetryAt</c> becomes the store's clock, so the
    /// next retry pickup claims it. A succeeded row, a row still waiting for a retry, and a row that does not exist are
    /// left unchanged. Each row is decided on its own, so a concurrent writer of one row does not affect the others.
    /// </remarks>
    /// <param name="ids">The internal storage row identifiers to requeue.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The identifiers of the rows that were requeued.</returns>
    ValueTask<IReadOnlyList<Guid>> RequeuePublishedMessagesAsync(
        IReadOnlyList<Guid> ids,
        CancellationToken cancellationToken = default
    );

    #region Change reads

    /// <summary>Returns the latest change marker across the published and received rows.</summary>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>The latest marker, or <see langword="null"/> when the store holds no row.</returns>
    /// <remarks>
    /// One of the two reads <see cref="GetMessageChangesAsync"/> is built on. Every write that changes a row's visible
    /// state stamps its marker from the store's clock in the same statement; lease and lock writes that change only
    /// ownership or lock time leave it alone.
    /// </remarks>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    ValueTask<DateTimeOffset?> GetLatestMessageChangeMarkerAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns at most <paramref name="maxCount"/> rows of one table whose change marker lies after
    /// <paramref name="after"/> and at or before <paramref name="through"/>, ordered by marker and then identifier,
    /// starting after <paramref name="resumeAfter"/>.
    /// </summary>
    /// <param name="kind">The table to read.</param>
    /// <param name="after">Exclusive lower bound of the marker.</param>
    /// <param name="through">Inclusive upper bound of the marker.</param>
    /// <param name="resumeAfter">
    /// The keyset position of the last row an earlier call returned, exclusive, or <see langword="null"/> to start at
    /// <paramref name="after"/>.
    /// </param>
    /// <param name="maxCount">The most rows to return.</param>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>The rows, in <c>(ChangedAt, Id)</c> order as the store orders identifiers.</returns>
    /// <remarks>
    /// One of the two reads <see cref="GetMessageChangesAsync"/> is built on, backed by an index on
    /// <c>(ChangedAt, Id)</c>. The read never waits on a row another transaction is writing.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is not positive.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    ValueTask<IReadOnlyList<MessageChange>> ReadChangedMessagesAsync(
        MessageChangeKind kind,
        DateTimeOffset after,
        DateTimeOffset through,
        MessageChangePosition? resumeAfter,
        int maxCount,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Returns a cursor at the store's latest change marker, so reads from it return the rows changed from now on.
    /// </summary>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>The cursor to pass to the first <see cref="GetMessageChangesAsync"/>.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    async ValueTask<MessageChangeCursor> GetMessageChangeStartCursorAsync(CancellationToken cancellationToken = default)
    {
        return MessageChangeCursor.StartAt(
            await GetLatestMessageChangeMarkerAsync(cancellationToken).ConfigureAwait(false)
        );
    }

    /// <summary>
    /// Returns at most <paramref name="pageSize"/> published and received rows changed since <paramref name="cursor"/>,
    /// and the cursor to read from next.
    /// </summary>
    /// <param name="cursor">A cursor <see cref="GetMessageChangeStartCursorAsync"/> or an earlier read returned.</param>
    /// <param name="overlapWindow">
    /// How far before the end of one pass the next pass starts. Make it longer than the longest time between stamping a
    /// row and committing it: for an outbox write enlisted in an application transaction, the longest such transaction.
    /// <see cref="MessageChangeCursor.DefaultOverlapWindow"/> is the usual value.
    /// </param>
    /// <param name="pageSize">The most rows to return.</param>
    /// <param name="cancellationToken">Token that aborts the query.</param>
    /// <returns>The changed rows and the next cursor.</returns>
    /// <remarks>
    /// <para>
    /// Reads run in passes (see <see cref="MessageChangeCursor"/>). A read pages forward through the current pass; when
    /// the pass is exhausted it starts the next one at the store's latest marker, and when the exhausted pass returned
    /// nothing it reads the first page of the next pass in the same call. A row can be returned by more than one read,
    /// once per state change and again while its marker lies inside an overlap window;
    /// <see cref="MessageChange.Version"/> tells the repeats apart.
    /// </para>
    /// <para>
    /// A row whose transaction commits later than the overlap window after its marker was stamped is not returned by a
    /// change read; it shows on the next read of the row itself.
    /// </para>
    /// <para>
    /// Default interface method built on <see cref="GetLatestMessageChangeMarkerAsync"/> and
    /// <see cref="ReadChangedMessagesAsync"/>.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="cursor"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="pageSize"/> is not positive, or <paramref name="overlapWindow"/> is negative.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was signalled.</exception>
    async ValueTask<MessageChangePage> GetMessageChangesAsync(
        MessageChangeCursor cursor,
        TimeSpan overlapWindow,
        int pageSize,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(cursor);
        Argument.IsPositive(pageSize);
        Argument.IsPositiveOrZero(overlapWindow);

        var (changes, next, passComplete) = await _ReadChangePassPageAsync(cursor, pageSize, cancellationToken)
            .ConfigureAwait(false);

        if (!passComplete)
        {
            return new MessageChangePage { Changes = changes, Cursor = next };
        }

        var latest = await GetLatestMessageChangeMarkerAsync(cancellationToken).ConfigureAwait(false);
        var nextPass = cursor.NextPass(latest, overlapWindow);

        if (changes.Count != 0)
        {
            return new MessageChangePage { Changes = changes, Cursor = nextPass };
        }

        (changes, next, _) = await _ReadChangePassPageAsync(nextPass, pageSize, cancellationToken)
            .ConfigureAwait(false);

        return new MessageChangePage { Changes = changes, Cursor = next };
    }

    private async ValueTask<(
        IReadOnlyList<MessageChange> Changes,
        MessageChangeCursor Next,
        bool PassComplete
    )> _ReadChangePassPageAsync(MessageChangeCursor cursor, int pageSize, CancellationToken cancellationToken)
    {
        var read = new List<MessageChange>();
        var exhausted = true;

        MessageChangeKind[] kinds = [MessageChangeKind.Published, MessageChangeKind.Received];

        foreach (var kind in kinds)
        {
            var rows = await ReadChangedMessagesAsync(
                    kind,
                    cursor.PassAfter,
                    cursor.PassThrough,
                    cursor.PositionOf(kind),
                    pageSize,
                    cancellationToken
                )
                .ConfigureAwait(false);

            exhausted &= rows.Count < pageSize;
            read.AddRange(rows);
        }

        // OrderBy is stable, so each table's rows keep the store's (ChangedAt, Id) order and the page takes a prefix
        // of each table: the table's position can move to the last row taken from it.
        var page = read.OrderBy(static change => change.ChangedAt).Take(pageSize).ToArray();
        var next = cursor;

        foreach (var change in page)
        {
            next = next.WithPosition(change.Kind, new MessageChangePosition(change.ChangedAt, change.Id));
        }

        return (page, next, exhausted && read.Count <= pageSize);
    }

    #endregion
}

/// <summary>
/// Optional storage capability that atomically claims delayed published messages for local scheduling.
/// </summary>
/// <remarks>
/// <para>
/// Implementations must select no more than the configured scheduler batch size, transition each
/// winner to <see cref="StatusName.Queued"/>, and stamp an ownership lease from the same authoritative
/// store clock used to test lease expiry. For a future schedule, the lease must extend from the later
/// of that clock or the message expiration time so it remains valid until the first dispatch attempt.
/// The returned messages must carry the committed row lease in <see cref="MediumMessage.Lease"/>.
/// </para>
/// <para>
/// Providers that do not implement this capability continue through
/// <see cref="IDataStorage.ScheduleMessagesOfDelayedAsync"/>. Callers must not enqueue returned messages
/// until this method completes because completion is the commit boundary.
/// </para>
/// </remarks>
public interface IDelayedMessageClaimStorage
{
    /// <summary>Atomically claims and transitions a bounded batch of delayed messages.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Committed claim winners in deterministic schedule order.</returns>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is cancelled before the durable claim commits.
    /// </exception>
    ValueTask<IReadOnlyList<MediumMessage>> ClaimDelayedMessagesAsync(CancellationToken cancellationToken = default);
}
