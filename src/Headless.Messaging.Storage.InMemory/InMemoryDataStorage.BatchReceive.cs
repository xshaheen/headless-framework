// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Checks;
using Headless.Fencing;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;

namespace Headless.Messaging.Storage.InMemory;

/// <summary>
/// The bulk received-row operations, with the guards and outcomes of the relational providers. Each call holds the
/// received-row lock, takes the rows' own locks one at a time in storage-id order, reads the clock once, and copies
/// what it wrote back onto the caller's messages.
/// </summary>
internal sealed partial class InMemoryDataStorage
{
    public ValueTask<IReadOnlyList<ReceivedRowResult>> LeaseReceivesAndReserveAttemptsAsync(
        IReadOnlyList<MediumMessage> messages,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(messages);
        Argument.IsPositive(leaseDuration);
        ReceivedRowBatches.RequireDistinct(messages, static message => message.StorageId, nameof(messages));

        var holder = nodeMembership.GetLeaseHolder();

        return _EachReceived(
            messages,
            (current, message, now) =>
            {
                if (MessageTerminalState.IsTerminal(current.StatusName, current.NextRetryAt))
                {
                    return ReceivedRowBatches.Refused(current.StorageId, ReceivedRowOutcome.Terminal);
                }

                if (_IsLive(current.Lease, now))
                {
                    return ReceivedRowBatches.Refused(current.StorageId, ReceivedRowOutcome.Held);
                }

                if (
                    current.Retries != message.Retries
                    || current.InlineAttempts != message.InlineAttempts
                    || !_TryGrantLease(current, now, leaseDuration, holder)
                )
                {
                    return ReceivedRowBatches.Refused(current.StorageId, ReceivedRowOutcome.Stale);
                }

                current.InlineAttempts = message.InlineAttempts + 1;
                message.InlineAttempts = current.InlineAttempts;
                message.Lease = current.Lease;
                _AllocateInboxFence(current, message, guidGenerator);

                return _Applied(current.StorageId, current.Lease);
            },
            cancellationToken
        );
    }

    public ValueTask<IReadOnlyList<ReceivedRowResult>> ReserveReceiveAttemptsAsync(
        IReadOnlyList<MediumMessage> messages,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(messages);
        ReceivedRowBatches.RequireDistinct(messages, static message => message.StorageId, nameof(messages));

        var leaseDuration = messagingOptions.Value.RetryPolicy.DispatchTimeout;

        return _EachReceived(
            messages,
            (current, message, now) =>
            {
                if (message.Lease.State != RowLeaseState.Active || current.Lease.Generation != message.Lease.Generation)
                {
                    return ReceivedRowBatches.Refused(current.StorageId, ReceivedRowOutcome.Stale);
                }

                if (MessageTerminalState.IsTerminal(current.StatusName, current.NextRetryAt))
                {
                    return ReceivedRowBatches.Refused(current.StorageId, ReceivedRowOutcome.Terminal);
                }

                if (
                    current.Retries != message.Retries
                    || current.InlineAttempts != message.InlineAttempts
                    || (current.InboxGeneration is not null && !_MatchesInboxFence(current, message.InboxAttemptFence))
                )
                {
                    return ReceivedRowBatches.Refused(current.StorageId, ReceivedRowOutcome.Stale);
                }

                var renewed = RowLeaseRules.Renew(current.Lease, message.Lease.Generation, now, leaseDuration);
                if (renewed.Status != LeaseRenewalStatus.Renewed)
                {
                    return ReceivedRowBatches.Refused(
                        current.StorageId,
                        renewed.Status == LeaseRenewalStatus.Settled
                            ? ReceivedRowOutcome.Terminal
                            : ReceivedRowOutcome.Stale
                    );
                }

                current.Lease = renewed.Next;
                current.InlineAttempts = message.InlineAttempts + 1;
                message.InlineAttempts = current.InlineAttempts;
                message.Lease = renewed.Next;

                return _Applied(current.StorageId, message.Lease);
            },
            cancellationToken,
            requireActiveLease: true
        );
    }

    public ValueTask<IReadOnlyList<bool>> RenewPublishLeasesAsync(
        IReadOnlyList<MediumMessage> messages,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(messages);
        Argument.IsPositive(leaseDuration);
        ReceivedRowBatches.RequireDistinct(messages, static message => message.StorageId, nameof(messages));
        cancellationToken.ThrowIfCancellationRequested();

        if (messages.Count == 0)
        {
            return ValueTask.FromResult<IReadOnlyList<bool>>([]);
        }

        var now = timeProvider.GetUtcNow();
        var results = new bool[messages.Count];
        foreach (var i in ReceivedRowBatches.StorageIdOrder(messages, static message => message.StorageId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var message = messages[i];
            if (
                message.Lease.State != RowLeaseState.Active
                || !PublishedMessages.TryGetValue(message.StorageId, out var current)
            )
            {
                continue;
            }

            lock (current)
            {
                if (
                    !PublishedMessages.TryGetValue(message.StorageId, out var stored)
                    || !ReferenceEquals(stored, current)
                )
                {
                    continue;
                }

                var renewed = RowLeaseRules.Renew(current.Lease, message.Lease.Generation, now, leaseDuration);
                if (renewed.Status != LeaseRenewalStatus.Renewed)
                {
                    continue;
                }

                current.Lease = renewed.Next;
                message.Lease = message.Lease with { ExpiresAt = renewed.Next.ExpiresAt };
                results[i] = true;
            }
        }

        return ValueTask.FromResult<IReadOnlyList<bool>>(results);
    }

    public ValueTask<IReadOnlyList<ReceivedRowResult>> RenewReceiveLeasesAsync(
        IReadOnlyList<MediumMessage> messages,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(messages);
        Argument.IsPositive(leaseDuration);
        ReceivedRowBatches.RequireDistinct(messages, static message => message.StorageId, nameof(messages));

        return _EachReceived(
            messages,
            (current, message, now) =>
            {
                // Renewal judges the lease alone, as the one-row renewal does.
                var renewed = RowLeaseRules.Renew(current.Lease, message.Lease.Generation, now, leaseDuration);
                if (renewed.Status != LeaseRenewalStatus.Renewed)
                {
                    return ReceivedRowBatches.Refused(
                        current.StorageId,
                        renewed.Status == LeaseRenewalStatus.Settled
                            ? ReceivedRowOutcome.Terminal
                            : ReceivedRowOutcome.Stale
                    );
                }

                current.Lease = renewed.Next;
                message.Lease = message.Lease with { ExpiresAt = renewed.Next.ExpiresAt };

                return _Applied(current.StorageId, message.Lease);
            },
            cancellationToken,
            requireActiveLease: true
        );
    }

    public ValueTask<IReadOnlyList<ReceivedRowResult>> ChangeReceiveRetryStatesAsync(
        IReadOnlyList<ReceiveRetryStateChange> changes,
        DbTransaction? transaction,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(changes);
        ReceivedRowBatches.RequireDistinct(changes, static change => change.Message.StorageId, nameof(changes));
        cancellationToken.ThrowIfCancellationRequested();

        // The store holds no transactions, so each row is written on its own, under the same guards as one row.
        lock (_receivedUpsertLock)
        {
            var results = new ReceivedRowResult[changes.Count];
            foreach (var i in ReceivedRowBatches.StorageIdOrder(changes, static change => change.Message.StorageId))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var change = changes[i];
                var outcome = _ChangeReceiveState(
                    change.Message,
                    change.State,
                    change.ContentWrite,
                    change.RetryDelay,
                    change.KeepLease,
                    change.OriginalRetries,
                    change.OriginalInlineAttempts,
                    change.SettleWitness
                );

                results[i] =
                    outcome == ReceivedRowOutcome.Applied
                        ? _Applied(change.Message.StorageId, change.Message.Lease)
                        : ReceivedRowBatches.Refused(change.Message.StorageId, outcome);
            }

            return ValueTask.FromResult<IReadOnlyList<ReceivedRowResult>>(results);
        }
    }

    public ValueTask<IReadOnlyList<ReceivedRowResult>> DeferReceivedDispatchesAsync(
        IReadOnlyList<MediumMessage> messages,
        TimeSpan delay,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(messages);
        Argument.IsPositiveOrZero(delay);
        ReceivedRowBatches.RequireDistinct(messages, static message => message.StorageId, nameof(messages));

        return _EachReceived(
            messages,
            (current, message, now) =>
            {
                if (MessageTerminalState.IsTerminal(current.StatusName, current.NextRetryAt))
                {
                    return ReceivedRowBatches.Refused(current.StorageId, ReceivedRowOutcome.Terminal);
                }

                if (_IsLive(current.Lease, now))
                {
                    return ReceivedRowBatches.Refused(current.StorageId, ReceivedRowOutcome.Held);
                }

                if (current.Retries != message.Retries || current.InlineAttempts != message.InlineAttempts)
                {
                    return ReceivedRowBatches.Refused(current.StorageId, ReceivedRowOutcome.Stale);
                }

                current.NextRetryAt = now.SafeAdd(delay);
                _StampChange(current);

                return _Applied(current.StorageId, lease: null);
            },
            cancellationToken
        );
    }

    public ValueTask<IReadOnlyList<ReceivedRowResult>> ReleaseReceiveLeasesAsync(
        IReadOnlyList<MediumMessage> messages,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(messages);
        ReceivedRowBatches.RequireDistinct(messages, static message => message.StorageId, nameof(messages));

        return _EachReceived(
            messages,
            (current, message, now) =>
            {
                if (message.Lease.State != RowLeaseState.Active || current.Lease.Generation != message.Lease.Generation)
                {
                    return ReceivedRowBatches.Refused(current.StorageId, ReceivedRowOutcome.Stale);
                }

                if (MessageTerminalState.IsTerminal(current.StatusName, current.NextRetryAt))
                {
                    return ReceivedRowBatches.Refused(current.StorageId, ReceivedRowOutcome.Terminal);
                }

                var identity = new MessageLeaseIdentity(
                    message.StorageId,
                    message.Lease.Generation,
                    message.Lane,
                    message.InboxAttemptFence
                );
                if (!_TryReleaseLease(current, identity, now))
                {
                    return ReceivedRowBatches.Refused(current.StorageId, ReceivedRowOutcome.Stale);
                }

                // The released row is due at once, so retry pickup takes it now.
                current.NextRetryAt = now;
                _StampChange(current);

                return _Applied(current.StorageId, lease: null);
            },
            cancellationToken,
            requireActiveLease: true
        );
    }

    /// <summary>
    /// Runs <paramref name="write"/> on each received row the batch names, in storage-id order, under the received-row
    /// lock and the row's own lock, with one clock reading for the whole batch.
    /// </summary>
    private ValueTask<IReadOnlyList<ReceivedRowResult>> _EachReceived(
        IReadOnlyList<MediumMessage> messages,
        Func<MemoryMessage, MediumMessage, DateTimeOffset, ReceivedRowResult> write,
        CancellationToken cancellationToken,
        bool requireActiveLease = false
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_receivedUpsertLock)
        {
            var now = timeProvider.GetUtcNow();
            var results = new ReceivedRowResult[messages.Count];
            foreach (var i in ReceivedRowBatches.StorageIdOrder(messages, static message => message.StorageId))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var message = messages[i];
                if (requireActiveLease && message.Lease.State != RowLeaseState.Active)
                {
                    results[i] = ReceivedRowBatches.Refused(message.StorageId, ReceivedRowOutcome.Stale);
                    continue;
                }

                if (!ReceivedMessages.TryGetValue(message.StorageId, out var current))
                {
                    results[i] = ReceivedRowBatches.Refused(message.StorageId, ReceivedRowOutcome.NotFound);
                    continue;
                }

                lock (current)
                {
                    results[i] = write(current, message, now);
                }
            }

            return ValueTask.FromResult<IReadOnlyList<ReceivedRowResult>>(results);
        }
    }

    private static bool _IsLive(RowLeaseSnapshot lease, DateTimeOffset now)
    {
        return lease.State == RowLeaseState.Active && lease.ExpiresAt > now;
    }

    private static ReceivedRowResult _Applied(Guid storageId, RowLeaseSnapshot? lease)
    {
        return new ReceivedRowResult
        {
            StorageId = storageId,
            Outcome = ReceivedRowOutcome.Applied,
            Lease = lease,
        };
    }
}
