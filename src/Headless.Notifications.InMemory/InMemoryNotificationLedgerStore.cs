// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Fencing;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;

namespace Headless.Notifications.InMemory;

/// <summary>
/// Thread-safe in-process notification send-ledger store built on <see cref="RowLeaseRules"/> so its lease,
/// fencing, deduplication, sweep, and callback semantics match the relational store.
/// </summary>
internal sealed class InMemoryNotificationLedgerStore(TimeProvider timeProvider) : INotificationLedgerStore
{
    private const string _AbandonedLeaseKind = "AbandonedLease";
    private const string _AbandonedLeaseError = "Send lease expired before the attempt completed; outcome is unknown.";
    private const string _AbandonedPendingKind = "Abandoned";
    private const string _AbandonedPendingError =
        "Notification remained unsent past its abandonment deadline or expiration.";
    private const string _ExpiredBeforeSendKind = "Expired";
    private const string _ExpiredBeforeSendError = "Notification expired before delivery was attempted.";

    // As long as a relational provider waits for a row lock by default, in real time as it does.
    private static readonly TimeSpan _HoldTimeout = TimeSpan.FromSeconds(30);

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Entry> _byId = [];
    private readonly Dictionary<NotificationLedgerKey, Guid> _byNaturalKey = [];
    private readonly Dictionary<string, Guid> _byCallbackToken = [with(StringComparer.Ordinal)];
    private readonly Dictionary<
        (string TenantId, string Channel, string ProviderMessageId),
        Guid
    > _byProviderMessageId = [];
    private long _nextGeneration;

    public void ValidateEnlistment(IUnitOfWork unitOfWork)
    {
        Argument.IsNotNull(unitOfWork);

        if (unitOfWork.Resource is IRelationalUnitOfWorkResource)
        {
            throw new InvalidOperationException(
                "Headless.Notifications.InMemory cannot enlist in a unit of work backed by a database connection "
                    + "because its in-memory rows cannot commit atomically with that transaction. Use UsePostgreSql "
                    + "or UseSqlServer, or begin a resource-less unit of work."
            );
        }
    }

    public ValueTask<NotificationLedgerInsertResult> TryInsertAsync(
        NotificationLedgerInsertRequest entry,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(entry);
        cancellationToken.ThrowIfCancellationRequested();

        if (unitOfWork is not null)
        {
            ValidateEnlistment(unitOfWork);
        }

        lock (_gate)
        {
            if (_byNaturalKey.ContainsKey(entry.Key))
            {
                return ValueTask.FromResult(new NotificationLedgerInsertResult(Inserted: false, SendId: null));
            }

            var now = timeProvider.GetUtcNow();
            var stored = new Entry
            {
                Id = entry.Id,
                Key = entry.Key,
                NotificationType = entry.NotificationType,
                TemplateCode = entry.TemplateCode,
                Locale = entry.Locale,
                SendStatus = entry.SendStatus,
                DeliveryStatus = NotificationDeliveryStatus.None,
                DenialReason = entry.DenialReason,
                CallbackToken = entry.CallbackToken,
                SenderName = entry.SenderName,
                IsCritical = entry.IsCritical,
                CreatedAt = now,
                UpdatedAt = now,
                DueAt = entry.DueAt > now ? entry.DueAt.Value : now,
                ExpiresAt = entry.ExpiresAt,
                Reference = entry.Reference,
                Lease = new RowLeaseSnapshot(0, RowLeaseState.Idle, ExpiresAt: null, Holder: null, TakeoverCount: 0),
            };

            _byId[stored.Id] = stored;
            _byNaturalKey[stored.Key] = stored.Id;

            if (!string.IsNullOrWhiteSpace(stored.CallbackToken))
            {
                _byCallbackToken[stored.CallbackToken] = stored.Id;
            }

            if (unitOfWork is not null)
            {
                var insertedId = stored.Id;
                unitOfWork.OnFailed(_ =>
                {
                    _RemoveOnRollback(insertedId);

                    return ValueTask.CompletedTask;
                });
            }

            return ValueTask.FromResult(new NotificationLedgerInsertResult(Inserted: true, SendId: stored.Id));
        }
    }

    public ValueTask<bool> TryDeleteUnclaimedPendingAsync(Guid sendId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (
                !_byId.TryGetValue(sendId, out var entry)
                || entry.SendStatus != NotificationSendStatus.Pending
                || entry.Lease.State != RowLeaseState.Idle
                || entry.AttemptCount != 0
            )
            {
                return ValueTask.FromResult(false);
            }

            _byId.Remove(sendId);
            _byNaturalKey.Remove(entry.Key);

            if (!string.IsNullOrWhiteSpace(entry.CallbackToken))
            {
                _byCallbackToken.Remove(entry.CallbackToken);
            }

            if (!string.IsNullOrWhiteSpace(entry.ProviderMessageId))
            {
                _byProviderMessageId.Remove((entry.Key.TenantId, entry.Key.Channel, entry.ProviderMessageId));
            }

            return ValueTask.FromResult(true);
        }
    }

    public ValueTask<NotificationClaimResult> ClaimForSendAsync(
        Guid sendId,
        TimeSpan leaseDuration,
        string holder,
        CancellationToken cancellationToken
    )
    {
        Argument.IsPositive(leaseDuration);
        Argument.IsNotNullOrWhiteSpace(holder);
        Argument.HasMaxLength(holder, FencingFieldLimits.HolderMaxLength);
        Argument.IsPortableKey(holder);
        cancellationToken.ThrowIfCancellationRequested();

        return _WhenFreeAsync(sendId, () => _Claim(sendId, leaseDuration, holder), cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="action"/> under the gate once no unit of work holds the send, as a relational provider
    /// waits for the row's lock.
    /// </summary>
    private async ValueTask<T> _WhenFreeAsync<T>(Guid sendId, Func<T> action, CancellationToken cancellationToken)
    {
        while (true)
        {
            UnitHold hold;

            lock (_gate)
            {
                if (_byId.GetValueOrDefault(sendId)?.Hold is not { } current)
                {
                    return action();
                }

                hold = current;
            }

            await hold.Ended.WaitAsync(_HoldTimeout, TimeProvider.System, cancellationToken).ConfigureAwait(false);
        }
    }

    private NotificationClaimResult _Claim(Guid sendId, TimeSpan leaseDuration, string holder)
    {
        if (!_byId.TryGetValue(sendId, out var entry))
        {
            return new NotificationClaimResult { Status = NotificationClaimStatus.NotFound };
        }

        if (NotificationDeliveryStatusRules.IsTerminalSendStatus(entry.SendStatus))
        {
            return new NotificationClaimResult
            {
                Status = NotificationClaimStatus.AlreadyTerminal,
                SendId = sendId,
                CurrentSendStatus = entry.SendStatus,
                Key = entry.Key,
            };
        }

        var now = timeProvider.GetUtcNow();

        // Refuse any already-active lease even when the same holder retries concurrently so two workers in the
        // same process never run the same send at once.
        if (entry.Lease.State == RowLeaseState.Active)
        {
            var isLive = entry.Lease.ExpiresAt is { } leaseExpiry && leaseExpiry > now;

            return new NotificationClaimResult
            {
                Status = isLive ? NotificationClaimStatus.Held : NotificationClaimStatus.ExpiredLease,
                SendId = sendId,
                CurrentSendStatus = entry.SendStatus,
                Key = entry.Key,
            };
        }

        if (entry.ExpiresAt is { } expiry && expiry <= now && entry.Lease.State != RowLeaseState.Active)
        {
            entry.SendStatus = NotificationSendStatus.Failed;
            entry.FailureKind = _ExpiredBeforeSendKind;
            entry.FailureError = _ExpiredBeforeSendError;
            entry.FailureCode = null;
            entry.UpdatedAt = now;

            return new NotificationClaimResult
            {
                Status = NotificationClaimStatus.ExpiredBeforeSend,
                SendId = sendId,
                AttemptCount = entry.AttemptCount,
                CurrentSendStatus = NotificationSendStatus.Failed,
                Key = entry.Key,
                Send = entry.ToClaimedSend(),
            };
        }

        // A Retrying send is due since its last attempt, and its delivery waited out the back-off already.
        if (
            entry.SendStatus == NotificationSendStatus.Pending
            && NotificationSendSchedule.IsTooEarly(entry.DueAt - now)
        )
        {
            return new NotificationClaimResult
            {
                Status = NotificationClaimStatus.NotDue,
                SendId = sendId,
                CurrentSendStatus = entry.SendStatus,
                DueIn = entry.DueAt - now,
                Key = entry.Key,
            };
        }

        var nextGeneration = ++_nextGeneration;
        var transition = RowLeaseRules.Grant(
            entry.Lease,
            now,
            leaseDuration,
            new LeaseGrantOptions { Holder = holder, Takeover = LeaseTakeover.AfterSweep },
            nextGeneration
        );

        if (transition.Status == LeaseGrantStatus.Held)
        {
            return new NotificationClaimResult
            {
                Status = NotificationClaimStatus.Held,
                SendId = sendId,
                CurrentSendStatus = entry.SendStatus,
                Key = entry.Key,
            };
        }

        if (transition.Status == LeaseGrantStatus.Expired)
        {
            return new NotificationClaimResult
            {
                Status = NotificationClaimStatus.ExpiredLease,
                SendId = sendId,
                CurrentSendStatus = entry.SendStatus,
                Key = entry.Key,
            };
        }

        entry.Lease = transition.Next;
        entry.AttemptCount++;
        entry.UpdatedAt = now;

        return new NotificationClaimResult
        {
            Status = NotificationClaimStatus.Claimed,
            SendId = sendId,
            LeaseGeneration = entry.Lease.Generation,
            AttemptCount = entry.AttemptCount,
            CurrentSendStatus = entry.SendStatus,
            SinceDue = now - entry.DueAt,
            ExpiresIn = entry.ExpiresAt - now,
            Key = entry.Key,
            Send = entry.ToClaimedSend(),
        };
    }

    public ValueTask<NotificationOutcomeWriteResult> CompleteSendAsync(
        Guid sendId,
        long leaseGeneration,
        NotificationChannelSendResult result,
        bool canRetry,
        NotificationFailureMark? failure,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(result);
        cancellationToken.ThrowIfCancellationRequested();

        return _WhenFreeAsync(
            sendId,
            () => _Complete(sendId, leaseGeneration, result, canRetry, failure),
            cancellationToken
        );
    }

    public ValueTask<NotificationOutcomeWriteResult> PostponeSendAsync(
        Guid sendId,
        long leaseGeneration,
        DateTimeOffset dueAt,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        return _WhenFreeAsync(sendId, () => _Postpone(sendId, leaseGeneration, dueAt), cancellationToken);
    }

    public async ValueTask<NotificationCancelResult> CancelAsync(
        string tenantId,
        NotificationReference reference,
        IUnitOfWork? unitOfWork,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(tenantId);
        Argument.IsNotNull(reference);
        cancellationToken.ThrowIfCancellationRequested();

        if (unitOfWork is not null)
        {
            ValidateEnlistment(unitOfWork);
        }

        while (true)
        {
            UnitHold hold;

            lock (_gate)
            {
                List<Entry> waiting =
                [
                    .. _byId.Values.Where(e =>
                        e.SendStatus is NotificationSendStatus.Pending or NotificationSendStatus.Retrying
                        && e.Reference == reference
                        && string.Equals(e.Key.TenantId, tenantId, StringComparison.Ordinal)
                    ),
                ];
                // Another unit's uncommitted cancellation shows as a final status, so look at every held send of the
                // reference: that unit may still roll back.
                var other = _byId
                    .Values.Where(e =>
                        e.Hold is { } h
                        && !ReferenceEquals(h.UnitOfWork, unitOfWork)
                        && e.Reference == reference
                        && string.Equals(e.Key.TenantId, tenantId, StringComparison.Ordinal)
                    )
                    .Select(static e => e.Hold)
                    .FirstOrDefault();

                if (other is null)
                {
                    return _Cancel(waiting, unitOfWork);
                }

                hold = other;
            }

            await hold.Ended.WaitAsync(_HoldTimeout, TimeProvider.System, cancellationToken).ConfigureAwait(false);
        }
    }

    private NotificationCancelResult _Cancel(List<Entry> waiting, IUnitOfWork? unitOfWork)
    {
        if (waiting.Count == 0)
        {
            return new NotificationCancelResult { CancelledCount = 0, InFlightCount = 0 };
        }

        if (unitOfWork is not null)
        {
            _HoldUntilUnitEnds(waiting, unitOfWork);
        }

        var now = timeProvider.GetUtcNow();
        var inFlight = 0;

        foreach (var entry in waiting)
        {
            entry.UpdatedAt = now;

            if (entry.Lease.State == RowLeaseState.Active)
            {
                entry.CancelRequested = true;
                inFlight++;
                continue;
            }

            entry.SendStatus = NotificationSendStatus.Cancelled;

            if (entry.Lease.Generation > 0)
            {
                entry.Lease = entry.Lease with { State = RowLeaseState.Settled, TakeoverCount = 0 };
            }
        }

        return new NotificationCancelResult { CancelledCount = waiting.Count - inFlight, InFlightCount = inFlight };
    }

    /// <summary>
    /// Keeps the entries from every other caller until the unit ends, as a transaction's row locks do, and puts them
    /// back as they were when it fails.
    /// </summary>
    private void _HoldUntilUnitEnds(List<Entry> entries, IUnitOfWork unitOfWork)
    {
        // An entry this unit already holds goes back to what it was before the unit's first cancellation.
        var held = entries.Where(static e => e.Hold is null).ToList();

        if (held.Count == 0)
        {
            return;
        }

        var before = held.ConvertAll(static e => (Entry: e, e.SendStatus, e.Lease, e.CancelRequested, e.UpdatedAt));
        var hold = new UnitHold(unitOfWork, release);
        unitOfWork.GetOrAdd(static _ => new UnitHolds()).Add(hold);

        foreach (var entry in held)
        {
            entry.Hold = hold;
        }

        return;

        void release(bool restore)
        {
            lock (_gate)
            {
                foreach (var (entry, sendStatus, lease, cancelRequested, updatedAt) in before)
                {
                    entry.Hold = null;

                    if (restore)
                    {
                        entry.SendStatus = sendStatus;
                        entry.Lease = lease;
                        entry.CancelRequested = cancelRequested;
                        entry.UpdatedAt = updatedAt;
                    }
                }
            }
        }
    }

    private NotificationOutcomeWriteResult _Postpone(Guid sendId, long leaseGeneration, DateTimeOffset dueAt)
    {
        if (!_byId.TryGetValue(sendId, out var entry))
        {
            return new NotificationOutcomeWriteResult(Applied: false, RefusalReason: "NotFound");
        }

        var now = timeProvider.GetUtcNow();
        var transition = RowLeaseRules.Release(entry.Lease, leaseGeneration, now);

        if (transition.Status != LeaseSettlementStatus.Released)
        {
            return new NotificationOutcomeWriteResult(Applied: false, RefusalReason: transition.Status.ToString());
        }

        if (transition.Wrote)
        {
            entry.Lease = transition.Next;
            entry.SendStatus = entry.CancelRequested
                ? NotificationSendStatus.Cancelled
                : NotificationSendStatus.Pending;
            entry.DueAt = dueAt;
            entry.AttemptCount--;
            entry.UpdatedAt = now;
        }

        return new NotificationOutcomeWriteResult(
            Applied: true,
            Cancelled: entry.SendStatus == NotificationSendStatus.Cancelled
        );
    }

    private NotificationOutcomeWriteResult _Complete(
        Guid sendId,
        long leaseGeneration,
        NotificationChannelSendResult result,
        bool canRetry,
        NotificationFailureMark? failure
    )
    {
        var targetStatus = result.Outcome switch
        {
            NotificationChannelSendOutcome.Sent => NotificationSendStatus.Sent,
            NotificationChannelSendOutcome.Retrying when canRetry => NotificationSendStatus.Retrying,
            NotificationChannelSendOutcome.Retrying => NotificationSendStatus.Failed,
            NotificationChannelSendOutcome.Failed => NotificationSendStatus.Failed,
            NotificationChannelSendOutcome.Denied => NotificationSendStatus.Denied,
            _ => NotificationSendStatus.Unknown,
        };

        var isRelease = targetStatus == NotificationSendStatus.Retrying;

        if (!_byId.TryGetValue(sendId, out var entry))
        {
            return new NotificationOutcomeWriteResult(Applied: false, RefusalReason: "NotFound");
        }

        var now = timeProvider.GetUtcNow();
        var transition = isRelease
            ? RowLeaseRules.Release(entry.Lease, leaseGeneration, now)
            : RowLeaseRules.Settle(entry.Lease, leaseGeneration, now);

        var expected = isRelease ? LeaseSettlementStatus.Released : LeaseSettlementStatus.Settled;

        if (transition.Status != expected)
        {
            return new NotificationOutcomeWriteResult(Applied: false, RefusalReason: transition.Status.ToString());
        }

        if (transition.Wrote)
        {
            string? truncatedProviderId = null;
            var shouldBindProviderId = false;

            if (targetStatus == NotificationSendStatus.Sent)
            {
                truncatedProviderId = NotificationRequestResolver.Truncate(
                    result.ProviderMessageId,
                    NotificationFieldLimits.ProviderMessageIdMaxLength
                );

                if (entry.ProviderMessageId is null && truncatedProviderId is not null)
                {
                    var providerKey = (entry.Key.TenantId, entry.Key.Channel, truncatedProviderId);

                    if (
                        _byProviderMessageId.TryGetValue(providerKey, out var existingSendId)
                        && existingSendId != entry.Id
                    )
                    {
                        throw new InvalidOperationException(
                            $"ProviderMessageId '{truncatedProviderId}' on channel '{entry.Key.Channel}' is already bound to another notification send."
                        );
                    }

                    shouldBindProviderId = true;
                }
            }

            entry.Lease = transition.Next;
            entry.SendStatus = isRelease && entry.CancelRequested ? NotificationSendStatus.Cancelled : targetStatus;
            entry.UpdatedAt = now;

            if (isRelease)
            {
                entry.DueAt = now;
            }

            if (targetStatus == NotificationSendStatus.Sent)
            {
                if (shouldBindProviderId)
                {
                    entry.ProviderMessageId = truncatedProviderId;
                    _byProviderMessageId[(entry.Key.TenantId, entry.Key.Channel, truncatedProviderId!)] = entry.Id;
                }

                entry.SentAt = now;
                entry.FailureKind = null;
                entry.FailureError = null;
                entry.FailureCode = null;
            }
            else
            {
                entry.FailureKind = NotificationRequestResolver.Truncate(
                    result.FailureKind,
                    NotificationFieldLimits.FailureKindMaxLength
                );
                entry.FailureError = NotificationRequestResolver.Truncate(
                    result.FailureError,
                    NotificationFieldLimits.FailureErrorMaxLength
                );
                entry.FailureCode = result.FailureCode;
                entry.DenialReason = NotificationRequestResolver.Truncate(
                    result.DenialReason,
                    NotificationFieldLimits.DenialReasonMaxLength
                );
            }

            _ = entry.TryRaise(failure);
        }

        return new NotificationOutcomeWriteResult(
            Applied: true,
            Cancelled: isRelease && entry.SendStatus == NotificationSendStatus.Cancelled
        );
    }

    public ValueTask<NotificationCallbackWriteResult> ApplyCallbackEventAsync(
        string channel,
        NotificationCallbackEvent callbackEvent,
        NotificationFailureMark? failure,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(channel);
        Argument.IsNotNull(callbackEvent);
        cancellationToken.ThrowIfCancellationRequested();

        var hasToken = !string.IsNullOrWhiteSpace(callbackEvent.CallbackToken);
        var providerMessageId = NotificationRequestResolver.Truncate(
            callbackEvent.ProviderMessageId,
            NotificationFieldLimits.ProviderMessageIdMaxLength
        );
        var tenantId = callbackEvent.TenantId ?? string.Empty;
        var notFound = new NotificationCallbackWriteResult(
            new NotificationCallbackItemResult { Outcome = NotificationCallbackOutcome.NotFound }
        );

        lock (_gate)
        {
            Guid sendId;

            if (hasToken)
            {
                if (!_byCallbackToken.TryGetValue(callbackEvent.CallbackToken!, out sendId))
                {
                    return ValueTask.FromResult(notFound);
                }

                var matched = _byId[sendId];

                if (
                    !string.Equals(matched.Key.Channel, channel, StringComparison.Ordinal)
                    || (
                        callbackEvent.TenantId is not null
                        && !string.Equals(matched.Key.TenantId, tenantId, StringComparison.Ordinal)
                    )
                )
                {
                    return ValueTask.FromResult(notFound);
                }
            }
            else if (
                providerMessageId is null
                || !_byProviderMessageId.TryGetValue((tenantId, channel, providerMessageId), out sendId)
            )
            {
                return ValueTask.FromResult(notFound);
            }

            var entry = _byId[sendId];
            var now = timeProvider.GetUtcNow();
            var previousStatus = entry.DeliveryStatus;
            var canAdvance = NotificationDeliveryStatusRules.CanAdvance(previousStatus, callbackEvent.DeliveryStatus);
            var shouldBindProviderId = entry.ProviderMessageId is null && providerMessageId is not null;

            if (shouldBindProviderId)
            {
                var providerKey = (entry.Key.TenantId, entry.Key.Channel, providerMessageId!);

                if (_byProviderMessageId.TryGetValue(providerKey, out var existingSendId) && existingSendId != entry.Id)
                {
                    throw new InvalidOperationException(
                        $"ProviderMessageId '{providerMessageId}' on channel '{entry.Key.Channel}' is already bound to another notification send."
                    );
                }

                entry.ProviderMessageId = providerMessageId;
                _byProviderMessageId[providerKey] = entry.Id;
            }

            var raisesFailure = entry.TryRaise(failure);

            if (canAdvance || (raisesFailure && callbackEvent.DeliveryStatus == previousStatus))
            {
                entry.DeliveryFailureCode = callbackEvent.FailureCode;
            }

            if (canAdvance || shouldBindProviderId || raisesFailure)
            {
                if (canAdvance)
                {
                    entry.DeliveryStatus = callbackEvent.DeliveryStatus;
                }

                if (
                    canAdvance
                    && callbackEvent.DeliveryStatus == NotificationDeliveryStatus.Delivered
                    && entry.DeliveredAt is null
                )
                {
                    entry.DeliveredAt = callbackEvent.OccurredAt ?? now;
                }

                entry.LastCallbackAt = now;
                entry.UpdatedAt = now;
            }

            return ValueTask.FromResult(
                new NotificationCallbackWriteResult(
                    new NotificationCallbackItemResult
                    {
                        SendId = entry.Id,
                        Outcome = canAdvance
                            ? NotificationCallbackOutcome.Applied
                            : NotificationCallbackOutcome.AlreadyAtOrBeyond,
                        PreviousStatus = previousStatus,
                        CurrentStatus = entry.DeliveryStatus,
                        Key = entry.Key,
                        DeliveryFailureCode = entry.DeliveryFailureCode,
                        Reference = entry.Reference,
                    },
                    raisesFailure
                )
            );
        }
    }

    public ValueTask<IReadOnlyList<NotificationPendingFailures>> ListPendingFailuresAsync(
        TimeSpan olderThan,
        int batchSize,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var cutoff = timeProvider.GetUtcNow() - olderThan;

            return ValueTask.FromResult<IReadOnlyList<NotificationPendingFailures>>([
                .. _byId
                    .Values.Where(e => e.PendingFailures > 0 && e.UpdatedAt <= cutoff)
                    .OrderBy(static e => e.UpdatedAt)
                    .ThenBy(static e => e.Id)
                    .Take(batchSize)
                    .Select(static e => e.ToPendingFailures()),
            ]);
        }
    }

    public ValueTask ClearPendingFailureAsync(
        Guid sendId,
        NotificationDeliveryFailureKind kind,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_byId.TryGetValue(sendId, out var entry))
            {
                entry.PendingFailures &= ~(int)kind;
            }
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask<NotificationSweepResult> SweepAbandonedAsync(
        TimeSpan abandonmentTimeout,
        int batchSize,
        CancellationToken cancellationToken
    )
    {
        Argument.IsPositive(abandonmentTimeout);
        Argument.IsPositive(batchSize);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = timeProvider.GetUtcNow();
            var cutoff = now - abandonmentTimeout;
            var expiredLeasesMarkedUnknown = 0;
            var abandonedPendingMarkedFailed = 0;

            foreach (var entry in _byId.Values)
            {
                if (expiredLeasesMarkedUnknown >= batchSize)
                {
                    break;
                }

                if (
                    entry.SendStatus is not (NotificationSendStatus.Pending or NotificationSendStatus.Retrying)
                    || entry.Hold is not null
                )
                {
                    continue;
                }

                var abandoned = RowLeaseRules.AbandonIfExpired(entry.Lease, now);

                if (abandoned.Wrote)
                {
                    entry.Lease = abandoned.Next;
                    entry.SendStatus = NotificationSendStatus.Unknown;
                    entry.FailureKind = _AbandonedLeaseKind;
                    entry.FailureError = _AbandonedLeaseError;
                    entry.FailureCode = null;
                    entry.UpdatedAt = now;
                    expiredLeasesMarkedUnknown++;
                }
            }

            foreach (var entry in _byId.Values.OrderBy(static e => e.DueAt).ThenBy(static e => e.Id))
            {
                if (abandonedPendingMarkedFailed >= batchSize)
                {
                    break;
                }

                if (
                    entry.SendStatus is not (NotificationSendStatus.Pending or NotificationSendStatus.Retrying)
                    || entry.Lease.State == RowLeaseState.Active
                    || entry.Hold is not null
                    || entry.DueAt > now
                )
                {
                    continue;
                }

                var pastAbandonment = entry.DueAt <= cutoff;
                var pastExpiry = entry.ExpiresAt is { } expiry && expiry <= now;

                if (!pastAbandonment && !pastExpiry)
                {
                    continue;
                }

                entry.SendStatus = NotificationSendStatus.Failed;

                if (entry.Lease.Generation > 0)
                {
                    entry.Lease = entry.Lease with { State = RowLeaseState.Settled, TakeoverCount = 0 };
                }

                entry.FailureKind = _AbandonedPendingKind;
                entry.FailureError = _AbandonedPendingError;
                entry.FailureCode = null;
                entry.UpdatedAt = now;
                abandonedPendingMarkedFailed++;
            }

            return ValueTask.FromResult(
                new NotificationSweepResult
                {
                    ExpiredLeasesMarkedUnknown = expiredLeasesMarkedUnknown,
                    AbandonedPendingMarkedFailed = abandonedPendingMarkedFailed,
                }
            );
        }
    }

    public ValueTask<int> PurgeTerminalAsync(
        TimeSpan retentionWindow,
        int batchSize,
        CancellationToken cancellationToken
    )
    {
        Argument.IsPositive(retentionWindow);
        Argument.IsPositive(batchSize);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var cutoff = timeProvider.GetUtcNow() - retentionWindow;
            var toDelete = _byId
                .Values.Where(e =>
                    NotificationDeliveryStatusRules.IsTerminalSendStatus(e.SendStatus)
                    && e.Lease.State != RowLeaseState.Active
                    && e.Hold is null
                    && e.UpdatedAt <= cutoff
                )
                .OrderBy(static e => e.UpdatedAt)
                .ThenBy(static e => e.Id)
                .Take(batchSize)
                .ToList();

            foreach (var entry in toDelete)
            {
                _byId.Remove(entry.Id);
                _byNaturalKey.Remove(entry.Key);

                if (!string.IsNullOrWhiteSpace(entry.CallbackToken))
                {
                    _byCallbackToken.Remove(entry.CallbackToken);
                }

                if (!string.IsNullOrWhiteSpace(entry.ProviderMessageId))
                {
                    _byProviderMessageId.Remove((entry.Key.TenantId, entry.Key.Channel, entry.ProviderMessageId));
                }
            }

            return ValueTask.FromResult(toDelete.Count);
        }
    }

    public ValueTask<NotificationSendRecord?> GetByIdAsync(Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return ValueTask.FromResult(_byId.TryGetValue(id, out var entry) ? entry.ToRecord() : null);
        }
    }

    public ValueTask<NotificationSendRecord?> GetByKeyAsync(
        NotificationLedgerKey key,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return ValueTask.FromResult(
                _byNaturalKey.TryGetValue(key, out var id) && _byId.TryGetValue(id, out var entry)
                    ? entry.ToRecord()
                    : null
            );
        }
    }

    public ValueTask<NotificationLedgerPage> ListAsync(
        NotificationLedgerQuery query,
        NotificationLedgerPosition? after,
        int pageSize,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var filtered = _Filter(query)
                .OrderByDescending(static e => e.CreatedAt)
                .ThenByDescending(static e => e.Id)
                .AsEnumerable();

            if (after is not null)
            {
                filtered = filtered.Where(e =>
                    e.CreatedAt < after.CreatedAt || (e.CreatedAt == after.CreatedAt && e.Id.CompareTo(after.Id) < 0)
                );
            }

            var page = filtered.Take(pageSize + 1).Select(static e => e.ToRecord()).ToList();
            var hasMore = page.Count > pageSize;

            if (hasMore)
            {
                page.RemoveAt(page.Count - 1);
            }

            NotificationLedgerPosition? next = null;

            if (hasMore && page.Count > 0)
            {
                var last = page[^1];
                next = new NotificationLedgerPosition { CreatedAt = last.CreatedAt, Id = last.Id };
            }

            return ValueTask.FromResult(new NotificationLedgerPage { Items = page, Next = next });
        }
    }

    public ValueTask<NotificationLedgerCounts> CountAsync(
        NotificationLedgerQuery query,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var counts = new Dictionary<NotificationSendStatus, int>();

            foreach (var entry in _Filter(query))
            {
                counts.TryGetValue(entry.SendStatus, out var current);
                counts[entry.SendStatus] = current + 1;
            }

            static NotificationLedgerCount countFor(
                Dictionary<NotificationSendStatus, int> map,
                NotificationSendStatus status
            )
            {
                map.TryGetValue(status, out var count);

                return count > NotificationLedgerCount.DefaultCap
                    ? new(NotificationLedgerCount.DefaultCap, Capped: true)
                    : new(count, Capped: false);
            }

            return ValueTask.FromResult(
                new NotificationLedgerCounts
                {
                    Pending = countFor(counts, NotificationSendStatus.Pending),
                    Sent = countFor(counts, NotificationSendStatus.Sent),
                    Retrying = countFor(counts, NotificationSendStatus.Retrying),
                    Failed = countFor(counts, NotificationSendStatus.Failed),
                    Unknown = countFor(counts, NotificationSendStatus.Unknown),
                    Denied = countFor(counts, NotificationSendStatus.Denied),
                    Cancelled = countFor(counts, NotificationSendStatus.Cancelled),
                }
            );
        }
    }

    /// <summary>Clears all rows; intended for test harness resets.</summary>
    internal void Clear()
    {
        lock (_gate)
        {
            _byId.Clear();
            _byNaturalKey.Clear();
            _byCallbackToken.Clear();
            _byProviderMessageId.Clear();
        }
    }

    private void _RemoveOnRollback(Guid id)
    {
        lock (_gate)
        {
            if (!_byId.Remove(id, out var entry))
            {
                return;
            }

            _byNaturalKey.Remove(entry.Key);

            if (!string.IsNullOrWhiteSpace(entry.CallbackToken))
            {
                _byCallbackToken.Remove(entry.CallbackToken);
            }

            if (!string.IsNullOrWhiteSpace(entry.ProviderMessageId))
            {
                _byProviderMessageId.Remove((entry.Key.TenantId, entry.Key.Channel, entry.ProviderMessageId));
            }
        }
    }

    private IEnumerable<Entry> _Filter(NotificationLedgerQuery query)
    {
        foreach (var entry in _byId.Values)
        {
            if (
                !query.Tenant.IncludeAll
                && !string.Equals(entry.Key.TenantId, query.Tenant.TenantId ?? string.Empty, StringComparison.Ordinal)
            )
            {
                continue;
            }

            if (query.EventId is not null && !string.Equals(entry.Key.EventId, query.EventId, StringComparison.Ordinal))
            {
                continue;
            }

            if (
                query.NotificationType is not null
                && !string.Equals(entry.NotificationType, query.NotificationType, StringComparison.Ordinal)
            )
            {
                continue;
            }

            if (query.Channel is not null && !string.Equals(entry.Key.Channel, query.Channel, StringComparison.Ordinal))
            {
                continue;
            }

            if (
                query.RecipientKind is not null
                && !string.Equals(entry.Key.RecipientKind, query.RecipientKind, StringComparison.Ordinal)
            )
            {
                continue;
            }

            if (
                query.RecipientId is not null
                && !string.Equals(entry.Key.RecipientId, query.RecipientId, StringComparison.Ordinal)
            )
            {
                continue;
            }

            if (query.Reference is not null && entry.Reference != query.Reference)
            {
                continue;
            }

            if (entry.CreatedAt < query.CreatedFrom || entry.CreatedAt >= query.CreatedBefore)
            {
                continue;
            }

            if (query.Locale is not null && !string.Equals(entry.Locale, query.Locale, StringComparison.Ordinal))
            {
                continue;
            }

            if (query.SendStatus is { } sendStatus && entry.SendStatus != sendStatus)
            {
                continue;
            }

            if (query.DeliveryStatus is { } deliveryStatus && entry.DeliveryStatus != deliveryStatus)
            {
                continue;
            }

            yield return entry;
        }
    }

    /// <summary>A unit of work that wrote an entry and has not ended.</summary>
    private sealed class UnitHold(IUnitOfWork unitOfWork, Action<bool> release)
    {
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IUnitOfWork UnitOfWork { get; } = unitOfWork;

        public Task Ended => _ended.Task;

        public void End(bool restore)
        {
            release(restore);
            _ended.TrySetResult();
        }
    }

    /// <summary>
    /// One unit's holds. They end before any callback of the unit runs, as a transaction's locks do, so a callback that
    /// claims or cancels one of the sends never waits for its own unit.
    /// </summary>
    private sealed class UnitHolds : IUnitOfWorkCommitApply, IUnitOfWorkFailureCleanup
    {
        private readonly Lock _gate = new();
        private readonly List<UnitHold> _holds = [];
        private bool _ended;

        public void Add(UnitHold hold)
        {
            lock (_gate)
            {
                if (_ended)
                {
                    throw new InvalidOperationException("The unit of work ended before the sends were cancelled.");
                }

                _holds.Add(hold);
            }
        }

        void IUnitOfWorkCommitApply.ApplyBeforeCompletionDrain() => _End(restore: false);

        void IUnitOfWorkFailureCleanup.ReleaseBeforeFailureDrain() => _End(restore: true);

        private void _End(bool restore)
        {
            lock (_gate)
            {
                _ended = true;
            }

            foreach (var hold in _holds)
            {
                hold.End(restore);
            }
        }
    }

    private sealed class Entry
    {
        public required Guid Id { get; init; }
        public required NotificationLedgerKey Key { get; init; }
        public required string NotificationType { get; init; }
        public required string TemplateCode { get; init; }
        public string? Locale { get; init; }
        public required NotificationSendStatus SendStatus { get; set; }
        public required NotificationDeliveryStatus DeliveryStatus { get; set; }
        public string? DenialReason { get; set; }
        public string? ProviderMessageId { get; set; }
        public string? CallbackToken { get; init; }
        public string? SenderName { get; init; }
        public required bool IsCritical { get; init; }
        public string? FailureKind { get; set; }
        public string? FailureError { get; set; }
        public string? FailureCode { get; set; }
        public string? DeliveryFailureCode { get; set; }
        public NotificationReference? Reference { get; init; }
        public int AttemptCount { get; set; }
        public required DateTimeOffset CreatedAt { get; init; }
        public required DateTimeOffset UpdatedAt { get; set; }
        public DateTimeOffset? SentAt { get; set; }
        public DateTimeOffset? DeliveredAt { get; set; }
        public DateTimeOffset? LastCallbackAt { get; set; }
        public required DateTimeOffset DueAt { get; set; }
        public DateTimeOffset? ExpiresAt { get; init; }
        public bool CancelRequested { get; set; }

        /// <summary>The unit whose cancellation of this entry is not committed yet.</summary>
        public UnitHold? Hold { get; set; }
        public required RowLeaseSnapshot Lease { get; set; }
        public int RaisedFailures { get; set; }
        public int PendingFailures { get; set; }
        public DateTimeOffset FailureOccurredAt { get; set; }

        /// <summary>Raises the failure, unless the send raised that kind before.</summary>
        public bool TryRaise(NotificationFailureMark? failure)
        {
            if (failure is not { } mark || (RaisedFailures & (int)mark.Kind) != 0)
            {
                return false;
            }

            if (PendingFailures == 0 || mark.OccurredAt < FailureOccurredAt)
            {
                FailureOccurredAt = mark.OccurredAt;
            }

            RaisedFailures |= (int)mark.Kind;
            PendingFailures |= (int)mark.Kind;

            return true;
        }

        public NotificationPendingFailures ToPendingFailures() =>
            new()
            {
                SendId = Id,
                Key = Key,
                Reference = Reference,
                Kinds = PendingFailures,
                OccurredAt = FailureOccurredAt,
                DeliveryStatus = DeliveryStatus,
                FailureCode = FailureCode,
                DeliveryFailureCode = DeliveryFailureCode,
            };

        public NotificationClaimedSend ToClaimedSend() =>
            new()
            {
                Key = Key,
                NotificationType = NotificationType,
                TemplateCode = TemplateCode,
                Locale = Locale,
                CallbackToken = CallbackToken,
                SenderName = SenderName,
                IsCritical = IsCritical,
                ExpiresAt = ExpiresAt,
                Reference = Reference,
            };

        public NotificationSendRecord ToRecord() =>
            new()
            {
                Id = Id,
                TenantId = Key.TenantId,
                EventId = Key.EventId,
                NotificationType = NotificationType,
                TemplateCode = TemplateCode,
                Channel = Key.Channel,
                RecipientKind = Key.RecipientKind,
                RecipientId = Key.RecipientId,
                Locale = Locale,
                SendStatus = SendStatus,
                DeliveryStatus = DeliveryStatus,
                DenialReason = DenialReason,
                ProviderMessageId = ProviderMessageId,
                CallbackToken = CallbackToken,
                SenderName = SenderName,
                IsCritical = IsCritical,
                FailureKind = FailureKind,
                FailureError = FailureError,
                FailureCode = FailureCode,
                DeliveryFailureCode = DeliveryFailureCode,
                Reference = Reference,
                AttemptCount = AttemptCount,
                CreatedAt = CreatedAt,
                UpdatedAt = UpdatedAt,
                SentAt = SentAt,
                DeliveredAt = DeliveredAt,
                LastCallbackAt = LastCallbackAt,
                DueAt = DueAt,
                ExpiresAt = ExpiresAt,
                LeaseGeneration = Lease.Generation,
                LeaseState = Lease.State,
                LeaseExpiresAt = Lease.ExpiresAt,
                LeaseHolder = Lease.Holder,
                LeaseTakeoverCount = Lease.TakeoverCount,
            };
    }
}
