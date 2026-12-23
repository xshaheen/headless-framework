// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;

namespace Headless.Jobs.Provider;

internal sealed partial class JobsInMemoryPersistenceProvider<TTimeJob, TCronJob>
    where TTimeJob : TimeJobEntity<TTimeJob>, new()
    where TCronJob : CronJobEntity, new()
{
    // Guarded by _keyedOperations so signal key transitions, wait arming, wait claims, delivery, timeout, cancel,
    // pruning, and deletion observe one atomic snapshot. Secondary indexes keep cap checks, workflow completion,
    // cancellation, deletion, and expiry sweeps proportional to affected/due entries instead of scanning the full map.
    private readonly Dictionary<SignalKeyId, JobSignalKeyEntity> _signalKeys = [];
    private readonly Dictionary<Guid, HashSet<SignalKeyId>> _signalKeysByWorkflow = [];
    private readonly Dictionary<Guid, SignalKeyId> _signalKeyByOwner = [];
    private readonly Dictionary<(string ScopeKey, string SignalName), HashSet<SignalKeyId>> _unmatchedKeysByScope = [];
    private readonly SortedSet<ExpiryEntry> _unmatchedExpiryIndex = [];
    private readonly SortedSet<ExpiryEntry> _tombstoneExpiryIndex = [];

    private readonly record struct ExpiryEntry(DateTimeOffset ExpiresAt, SignalKeyId KeyId) : IComparable<ExpiryEntry>
    {
        public int CompareTo(ExpiryEntry other)
        {
            var cmp = ExpiresAt.CompareTo(other.ExpiresAt);
            return cmp != 0 ? cmp : KeyId.CompareTo(other.KeyId);
        }
    }

    private void _IndexOwnedSignalKeyLocked(SignalKeyId keyId, Guid workflowId, Guid ownerJobId)
    {
        if (!_signalKeysByWorkflow.TryGetValue(workflowId, out var set))
        {
            set = [];
            _signalKeysByWorkflow[workflowId] = set;
        }

        set.Add(keyId);
        _signalKeyByOwner[ownerJobId] = keyId;
    }

    private void _IndexUnmatchedSignalKeyLocked(SignalKeyId keyId, DateTimeOffset expiresAt)
    {
        var bucketKey = (keyId.ScopeKey, keyId.SignalName);
        if (!_unmatchedKeysByScope.TryGetValue(bucketKey, out var set))
        {
            set = [];
            _unmatchedKeysByScope[bucketKey] = set;
        }

        set.Add(keyId);
        _unmatchedExpiryIndex.Add(new ExpiryEntry(expiresAt, keyId));
    }

    private void _UnindexUnmatchedSignalKeyLocked(SignalKeyId keyId, DateTimeOffset? previousExpiresAt)
    {
        var bucketKey = (keyId.ScopeKey, keyId.SignalName);
        if (_unmatchedKeysByScope.TryGetValue(bucketKey, out var set))
        {
            set.Remove(keyId);
            if (set.Count == 0)
            {
                _unmatchedKeysByScope.Remove(bucketKey);
            }
        }

        if (previousExpiresAt is { } exp)
        {
            _unmatchedExpiryIndex.Remove(new ExpiryEntry(exp, keyId));
        }
    }

    private void _IndexTombstoneExpiryLocked(SignalKeyId keyId, DateTimeOffset expiresAt) =>
        _tombstoneExpiryIndex.Add(new ExpiryEntry(expiresAt, keyId));

    private void _UnindexTombstoneExpiryLocked(SignalKeyId keyId, DateTimeOffset? previousExpiresAt)
    {
        if (previousExpiresAt is { } exp)
        {
            _tombstoneExpiryIndex.Remove(new ExpiryEntry(exp, keyId));
        }
    }

    private readonly record struct SignalKeyId(string ScopeKey, string SignalName, string Occurrence)
        : IComparable<SignalKeyId>
    {
        public bool Equals(SignalKeyId other) =>
            string.Equals(ScopeKey, other.ScopeKey, StringComparison.Ordinal)
            && string.Equals(SignalName, other.SignalName, StringComparison.Ordinal)
            && string.Equals(Occurrence, other.Occurrence, StringComparison.Ordinal);

        public override int GetHashCode() =>
            HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(ScopeKey),
                StringComparer.Ordinal.GetHashCode(SignalName),
                StringComparer.Ordinal.GetHashCode(Occurrence)
            );

        public int CompareTo(SignalKeyId other)
        {
            var cmp = string.CompareOrdinal(ScopeKey, other.ScopeKey);
            if (cmp != 0)
            {
                return cmp;
            }

            cmp = string.CompareOrdinal(SignalName, other.SignalName);
            return cmp != 0 ? cmp : string.CompareOrdinal(Occurrence, other.Occurrence);
        }
    }

    private static SignalKeyId _SignalKeyOf(string? tenantId, string signalName, string occurrence) =>
        new(JobContract.CanonicalScopeKey(tenantId), signalName, occurrence);

    public Task<JobSignalSendResult> SendWorkflowSignalAsync(
        JobSignalSendRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(request);
        if (request.TenantId is not null)
        {
            JobContract.ValidateName(request.TenantId);
            Argument.HasMaxLength(request.TenantId, JobsTenancyOptions.TenantIdMaxLength);
        }

        var signalName = JobContract.ValidateName(request.SignalName);
        var version = JobContract.ValidateVersion(request.Version);
        var occurrence = JobContract.ValidateName(request.Occurrence);
        Argument.IsNotNullOrWhiteSpace(request.PayloadDigest);
        Argument.IsNotNull(request.Payload);
        JobContract.ValidateWaitTimeout(request.EarlyReplyLifetime, nameof(request.EarlyReplyLifetime));
        Argument.IsPositive(request.MaxUnmatchedReplies);
        cancellationToken.ThrowIfCancellationRequested();

        var keyId = _SignalKeyOf(request.TenantId, signalName, occurrence);

        lock (_keyedOperations)
        {
            var now = _timeProvider.GetUtcNow();
            ExpiredUnmatchedSignalReply? replacedExpired = null;

            if (_signalKeys.TryGetValue(keyId, out var existing))
            {
                switch (existing.State)
                {
                    case JobSignalKeyState.Unmatched:
                        if (existing.EarlyReplyExpiresAt is { } expiresAt && expiresAt > now)
                        {
                            var samePayload =
                                string.Equals(existing.PayloadVersion, version, StringComparison.Ordinal)
                                && string.Equals(
                                    existing.PayloadDigest,
                                    request.PayloadDigest,
                                    StringComparison.Ordinal
                                );

                            return Task.FromResult(
                                new JobSignalSendResult
                                {
                                    Outcome = samePayload ? JobSignalOutcome.Stored : JobSignalOutcome.Conflict,
                                }
                            );
                        }

                        // Expired unmatched reply not yet swept: replace after checking the bound below.
                        replacedExpired = new ExpiredUnmatchedSignalReply
                        {
                            SignalName = existing.SignalName,
                            Occurrence = existing.Occurrence,
                            TenantId = existing.TenantId,
                            Version = existing.PayloadVersion,
                            ReceivedAt = existing.ReceivedAt,
                        };
                        break;

                    case JobSignalKeyState.Consumed:
                        var matchesConsumed =
                            string.Equals(existing.PayloadVersion, version, StringComparison.Ordinal)
                            && string.Equals(existing.PayloadDigest, request.PayloadDigest, StringComparison.Ordinal);

                        return Task.FromResult(
                            new JobSignalSendResult
                            {
                                Outcome = matchesConsumed
                                    ? JobSignalOutcome.AlreadyDelivered
                                    : JobSignalOutcome.Conflict,
                            }
                        );

                    case JobSignalKeyState.Closed:
                        return Task.FromResult(new JobSignalSendResult { Outcome = JobSignalOutcome.Closed });

                    case JobSignalKeyState.Reserved:
                        // If the owning workflow's deadline has elapsed on the store clock, refuse to hold a signal
                        // and close the key instead so a post-deadline signal cannot be stored or delivered.
                        if (
                            existing.WorkflowId is { } reservedWfId
                            && _IsWorkflowDeadlineExpiredLocked(reservedWfId, now)
                        )
                        {
                            var expiredChanged = new List<Guid>();
                            if (
                                existing.OwnerJobId is { } expiredWaitId
                                && _timeJobs.TryGetValue(expiredWaitId, out var expiredWait)
                                && !ChainRunConditionRules.IsTerminal(expiredWait.Status)
                            )
                            {
                                var cancelled = _CloneTicker(expiredWait);
                                cancelled.Status = JobStatus.Cancelled;
                                cancelled.CancelRequested = true;
                                cancelled.CancelRequestedAt = expiredWait.CancelRequestedAt ?? now;
                                cancelled.ExecutedAt = now;
                                cancelled.Lease = _Revoked(expiredWait.Lease);
                                cancelled.UpdatedAt = now;
                                cancelled.ChangedAt = _NextChangeMarker();
                                if (_TryUpdateTimeJob(expiredWait.Id, cancelled, expiredWait))
                                {
                                    _SyncReconcileCandidate(cancelled);
                                    expiredChanged.Add(expiredWait.Id);
                                    foreach (var childId in _GetChildrenIds(expiredWait.Id))
                                    {
                                        _SkipRejectedBranch(
                                            childId,
                                            now,
                                            ChainRunConditionRules.ParentCancelledSkipReason,
                                            ChainRunConditionRules.ParentCancelledCascadeSkipReason,
                                            closeSignalKeys: true
                                        );
                                    }
                                }
                            }

                            _CloseSignalKeyLocked(existing, now);
                            _BringFutureWorkflowCompletionForward(reservedWfId, now);
                            _ReleaseReadyWorkflowCompletion(reservedWfId, now);

                            return Task.FromResult(
                                new JobSignalSendResult
                                {
                                    Outcome = JobSignalOutcome.Closed,
                                    EarliestWakeUtc = now.UtcDateTime,
                                    ChangedJobIds = expiredChanged,
                                }
                            );
                        }

                        // Stranded wait whose matching parent is already terminal: arbitrate against the immutable
                        // parent-derived deadline so a signal arriving past timeout cannot be held and later delivered.
                        if (
                            existing.OwnerJobId is { } reservedOwnerId
                            && _timeJobs.TryGetValue(reservedOwnerId, out var reservedWait)
                            && reservedWait.Status == JobStatus.Idle
                            && reservedWait.ExecutionTime is null
                            && reservedWait.ParentId is { } reservedParentId
                            && reservedWait.WaitTimeoutTicks is { } reservedTimeoutTicks
                            && _timeJobs.TryGetValue(reservedParentId, out var reservedParent)
                            && ChainRunConditionRules.IsTerminal(reservedParent.Status)
                            && ChainRunConditionRules.ParentTerminalMatches(
                                reservedWait.RunCondition,
                                reservedParent.Status,
                                reservedParent.SelectedDecisionPath,
                                reservedWait.DecisionPath
                            )
                        )
                        {
                            var parentTerminalAt = reservedParent.ExecutedAt ?? now;
                            var strandedDueUtc = JobContract.SafeAddUtc(
                                parentTerminalAt.UtcDateTime,
                                TimeSpan.FromTicks(reservedTimeoutTicks)
                            );
                            if (now.UtcDateTime >= strandedDueUtc)
                            {
                                var strandedChanged = new List<Guid>();
                                var strandedWake = _TimeoutArmedWaitLocked(
                                    reservedWait,
                                    existing,
                                    now,
                                    strandedChanged,
                                    settledLease: null,
                                    armAt: parentTerminalAt
                                );
                                return Task.FromResult(
                                    new JobSignalSendResult
                                    {
                                        Outcome = JobSignalOutcome.Closed,
                                        EarliestWakeUtc = strandedWake,
                                        ChangedJobIds = strandedChanged,
                                    }
                                );
                            }
                        }

                        if (!string.Equals(existing.ExpectedVersion, version, StringComparison.Ordinal))
                        {
                            return Task.FromResult(new JobSignalSendResult { Outcome = JobSignalOutcome.Conflict });
                        }

                        if (existing.PayloadDigest is not null)
                        {
                            var matchesHeld =
                                string.Equals(existing.PayloadVersion, version, StringComparison.Ordinal)
                                && string.Equals(
                                    existing.PayloadDigest,
                                    request.PayloadDigest,
                                    StringComparison.Ordinal
                                );

                            return Task.FromResult(
                                new JobSignalSendResult
                                {
                                    Outcome = matchesHeld ? JobSignalOutcome.Stored : JobSignalOutcome.Conflict,
                                }
                            );
                        }

                        existing.PayloadVersion = version;
                        existing.PayloadDigest = request.PayloadDigest;
                        existing.PendingPayload = [.. request.Payload];
                        existing.ReceivedAt = now;
                        existing.EarlyReplyExpiresAt = null;

                        return Task.FromResult(new JobSignalSendResult { Outcome = JobSignalOutcome.Stored });

                    case JobSignalKeyState.Armed:
                        return Task.FromResult(
                            _SendToArmedWaitLocked(existing, version, request.PayloadDigest, request.Payload, now)
                        );
                }
            }

            // No existing key (or replacing an expired unmatched reply): enforce per-(scope, signalName) bound first.
            var activeUnmatchedCount = 0;
            if (_unmatchedKeysByScope.TryGetValue((keyId.ScopeKey, signalName), out var unmatchedBucket))
            {
                foreach (var bucketKeyId in unmatchedBucket)
                {
                    if (
                        _signalKeys.TryGetValue(bucketKeyId, out var entry)
                        && entry.State == JobSignalKeyState.Unmatched
                        && entry.OwnerJobId is null
                        && entry.EarlyReplyExpiresAt is { } exp
                        && exp > now
                    )
                    {
                        activeUnmatchedCount++;
                    }
                }
            }

            if (activeUnmatchedCount >= request.MaxUnmatchedReplies)
            {
                throw new InvalidOperationException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Unmatched early replies for signal '{signalName}' in scope '{keyId.ScopeKey}' reached the configured limit of {request.MaxUnmatchedReplies}."
                    )
                );
            }

            if (existing is not null)
            {
                _UnindexUnmatchedSignalKeyLocked(keyId, existing.EarlyReplyExpiresAt);
            }

            var newExpiresAt = JobContract.SafeAddOffset(now, request.EarlyReplyLifetime);
            _signalKeys[keyId] = new JobSignalKeyEntity
            {
                ScopeKey = keyId.ScopeKey,
                SignalName = signalName,
                Occurrence = occurrence,
                TenantId = request.TenantId,
                OwnerJobId = null,
                WorkflowId = null,
                ExpectedVersion = null,
                State = JobSignalKeyState.Unmatched,
                PayloadVersion = version,
                PayloadDigest = request.PayloadDigest,
                PendingPayload = [.. request.Payload],
                ReceivedAt = now,
                EarlyReplyExpiresAt = newExpiresAt,
            };
            _IndexUnmatchedSignalKeyLocked(keyId, newExpiresAt);

            return Task.FromResult(
                new JobSignalSendResult { Outcome = JobSignalOutcome.Stored, ReplacedExpiredReply = replacedExpired }
            );
        }
    }

    // Handles signal delivery/timeout/cancel for an Armed wait under _keyedOperations, retrying on any concurrent
    // non-signal CAS mutation (such as CancelRequested) so key state, payloads, and children are never published unless
    // the wait row transition actually succeeded.
    private JobSignalSendResult _SendToArmedWaitLocked(
        JobSignalKeyEntity existing,
        string version,
        string payloadDigest,
        byte[] payload,
        DateTimeOffset now
    )
    {
        while (true)
        {
            if (existing.OwnerJobId is not { } ownerId || !_timeJobs.TryGetValue(ownerId, out var waitJob))
            {
                _CloseSignalKeyLocked(existing, now);
                return new JobSignalSendResult { Outcome = JobSignalOutcome.Closed };
            }

            var workflowExpired =
                waitJob.WorkflowId is { } armedWfId && _IsWorkflowDeadlineExpiredLocked(armedWfId, now);

            if (waitJob.CancelRequested || workflowExpired)
            {
                var cancelChanged = new List<Guid>();
                if (!ChainRunConditionRules.IsTerminal(waitJob.Status))
                {
                    var cancelled = _CloneTicker(waitJob);
                    cancelled.Status = JobStatus.Cancelled;
                    cancelled.CancelRequested = true;
                    cancelled.CancelRequestedAt = waitJob.CancelRequestedAt ?? now;
                    cancelled.ExecutedAt = now;
                    cancelled.Lease = _Revoked(waitJob.Lease);
                    cancelled.UpdatedAt = now;
                    cancelled.ChangedAt = _NextChangeMarker();
                    if (!_TryUpdateTimeJob(waitJob.Id, cancelled, waitJob))
                    {
                        continue;
                    }

                    _SyncReconcileCandidate(cancelled);
                    cancelChanged.Add(waitJob.Id);

                    foreach (var childId in _GetChildrenIds(waitJob.Id))
                    {
                        _SkipRejectedBranch(
                            childId,
                            now,
                            ChainRunConditionRules.ParentCancelledSkipReason,
                            ChainRunConditionRules.ParentCancelledCascadeSkipReason,
                            closeSignalKeys: true
                        );
                    }
                }

                _CloseSignalKeyLocked(existing, now);

                if (waitJob.WorkflowId is { } cancelWfId)
                {
                    _BringFutureWorkflowCompletionForward(cancelWfId, now);
                    _ReleaseReadyWorkflowCompletion(cancelWfId, now);
                }

                return new JobSignalSendResult
                {
                    Outcome = JobSignalOutcome.Closed,
                    EarliestWakeUtc = now.UtcDateTime,
                    ChangedJobIds = cancelChanged,
                };
            }

            // Store-clock expiry check against the immutable wait deadline wins even when the timeout
            // sweep has not run yet or a retry backoff shifted ExecutionTime.
            if (
                JobContract.AuthoritativeWaitDeadlineUtc(
                    waitJob.WaitArmedAt,
                    waitJob.WaitTimeoutTicks,
                    waitJob.ExecutionTime
                )
                    is { } due
                && now.UtcDateTime >= due
            )
            {
                var changed = new List<Guid>();
                if (
                    !_TryTimeoutArmedWaitLocked(
                        waitJob,
                        existing,
                        now,
                        changed,
                        settledLease: null,
                        armAt: null,
                        out var wake
                    )
                )
                {
                    continue;
                }

                return new JobSignalSendResult
                {
                    Outcome = JobSignalOutcome.Closed,
                    EarliestWakeUtc = wake,
                    ChangedJobIds = changed,
                };
            }

            if (!string.Equals(existing.ExpectedVersion, version, StringComparison.Ordinal))
            {
                return new JobSignalSendResult { Outcome = JobSignalOutcome.Conflict };
            }

            var deliveredChanged = new List<Guid>();
            var discarded = new List<DiscardedWaitEarlyReply>();
            if (
                !_TryConsumeWaitSignalLocked(
                    waitJob,
                    existing,
                    version,
                    payloadDigest,
                    payload,
                    armAt: null,
                    now,
                    deliveredChanged,
                    discarded,
                    out var deliveredWake
                )
            )
            {
                continue;
            }

            return new JobSignalSendResult
            {
                Outcome = JobSignalOutcome.Delivered,
                EarliestWakeUtc = deliveredWake,
                ChangedJobIds = deliveredChanged,
                DiscardedVersionMismatches = discarded,
            };
        }
    }

    public Task<WorkflowWaitTimeoutResult> TimeoutWorkflowWaitAsync(
        FencedRow<Guid> waitRow,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(waitRow);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_keyedOperations)
        {
            while (true)
            {
                var now = _timeProvider.GetUtcNow();

                if (!_timeJobs.TryGetValue(waitRow.Key, out var waitJob))
                {
                    return Task.FromResult(WorkflowWaitTimeoutResult.Lost);
                }

                if (!_IsCurrentRun(waitJob.Status, waitJob.Lease, waitRow.Generation, now))
                {
                    return Task.FromResult(
                        ChainRunConditionRules.IsTerminal(waitJob.Status)
                            ? WorkflowWaitTimeoutResult.AlreadySettled
                            : WorkflowWaitTimeoutResult.Lost
                    );
                }

                if (
                    waitJob.SignalName is not { } signalName
                    || waitJob.SignalOccurrence is not { } occurrence
                    || !_signalKeys.TryGetValue(_SignalKeyOf(waitJob.TenantId, signalName, occurrence), out var keyRow)
                    || keyRow.OwnerJobId != waitJob.Id
                )
                {
                    return Task.FromResult(WorkflowWaitTimeoutResult.AlreadySettled);
                }

                var waitWorkflowExpired =
                    waitJob.WorkflowId is { } timeoutWfId && _IsWorkflowDeadlineExpiredLocked(timeoutWfId, now);

                if (waitJob.CancelRequested || waitWorkflowExpired)
                {
                    var settled = RowLeaseRules.Settle(waitJob.Lease, waitRow.Generation, now);
                    if (!settled.Wrote)
                    {
                        return Task.FromResult(WorkflowWaitTimeoutResult.Lost);
                    }

                    var cancelled = _CloneTicker(waitJob);
                    cancelled.Status = JobStatus.Cancelled;
                    cancelled.CancelRequested = true;
                    cancelled.CancelRequestedAt = waitJob.CancelRequestedAt ?? now;
                    cancelled.ExecutedAt = now;
                    cancelled.Lease = settled.Next;
                    cancelled.UpdatedAt = now;
                    cancelled.ChangedAt = _NextChangeMarker();
                    if (!_TryUpdateTimeJob(waitJob.Id, cancelled, waitJob))
                    {
                        continue;
                    }

                    _SyncReconcileCandidate(cancelled);
                    _CloseSignalKeyLocked(keyRow, now);
                    foreach (var childId in _GetChildrenIds(waitJob.Id))
                    {
                        _SkipRejectedBranch(
                            childId,
                            now,
                            ChainRunConditionRules.ParentCancelledSkipReason,
                            ChainRunConditionRules.ParentCancelledCascadeSkipReason,
                            closeSignalKeys: true
                        );
                    }

                    if (waitJob.WorkflowId is { } cancelWorkflowId)
                    {
                        _BringFutureWorkflowCompletionForward(cancelWorkflowId, now);
                        _ReleaseReadyWorkflowCompletion(cancelWorkflowId, now);
                    }

                    return Task.FromResult(
                        new WorkflowWaitTimeoutResult
                        {
                            Outcome = WorkflowWaitTimeoutOutcome.Cancelled,
                            EarliestWakeUtc = now.UtcDateTime,
                        }
                    );
                }

                if (keyRow.State is JobSignalKeyState.Consumed or JobSignalKeyState.Closed)
                {
                    return Task.FromResult(WorkflowWaitTimeoutResult.AlreadySettled);
                }

                if (keyRow.State == JobSignalKeyState.Reserved)
                {
                    // Never act on a Reserved key: hand the row back unarmed.
                    var released = RowLeaseRules.Release(waitJob.Lease, waitRow.Generation, now);
                    if (!released.Wrote)
                    {
                        return Task.FromResult(WorkflowWaitTimeoutResult.Lost);
                    }

                    var unarmed = _CloneTicker(waitJob);
                    unarmed.Status = JobStatus.Idle;
                    unarmed.ExecutionTime = null;
                    unarmed.Lease = released.Next;
                    unarmed.UpdatedAt = now;
                    unarmed.ChangedAt = _NextChangeMarker();
                    if (!_TryUpdateTimeJob(waitJob.Id, unarmed, waitJob))
                    {
                        continue;
                    }

                    _SyncReconcileCandidate(unarmed);
                    return Task.FromResult(
                        new WorkflowWaitTimeoutResult { Outcome = WorkflowWaitTimeoutOutcome.Waiting }
                    );
                }

                if (
                    JobContract.AuthoritativeWaitDeadlineUtc(
                        waitJob.WaitArmedAt,
                        waitJob.WaitTimeoutTicks,
                        waitJob.ExecutionTime
                    )
                        is { } due
                    && now.UtcDateTime < due
                )
                {
                    var released = RowLeaseRules.Release(waitJob.Lease, waitRow.Generation, now);
                    if (!released.Wrote)
                    {
                        return Task.FromResult(WorkflowWaitTimeoutResult.Lost);
                    }

                    var waiting = _CloneTicker(waitJob);
                    waiting.Status = JobStatus.Idle;
                    waiting.Lease = released.Next;
                    waiting.UpdatedAt = now;
                    waiting.ChangedAt = _NextChangeMarker();
                    if (!_TryUpdateTimeJob(waitJob.Id, waiting, waitJob))
                    {
                        continue;
                    }

                    _SyncReconcileCandidate(waiting);
                    return Task.FromResult(
                        new WorkflowWaitTimeoutResult { Outcome = WorkflowWaitTimeoutOutcome.Waiting, NextDueUtc = due }
                    );
                }

                var settleLease = RowLeaseRules.Settle(waitJob.Lease, waitRow.Generation, now);
                if (!settleLease.Wrote)
                {
                    return Task.FromResult(WorkflowWaitTimeoutResult.Lost);
                }

                var changed = new List<Guid>();
                if (
                    !_TryTimeoutArmedWaitLocked(
                        waitJob,
                        keyRow,
                        now,
                        changed,
                        settleLease.Next,
                        armAt: null,
                        out var earliestWake
                    )
                )
                {
                    continue;
                }

                _CloseAttempt(
                    _timeJobAttempts,
                    waitJob.Id,
                    waitJob.Lease.Holder,
                    new JobAttemptEnd
                    {
                        Outcome = JobAttemptOutcome.Failed,
                        EndedAt = now.UtcDateTime,
                        FailureFingerprint = JobFailureFingerprints.WaitTimedOut,
                    },
                    insertWhenMissing: true
                );

                return Task.FromResult(
                    new WorkflowWaitTimeoutResult
                    {
                        Outcome = WorkflowWaitTimeoutOutcome.TimedOut,
                        EarliestWakeUtc = earliestWake,
                    }
                );
            }
        }
    }

    public Task<JobStoredSignalValue> ReadWorkflowSignalAsync(
        Guid workflowId,
        Guid readerJobId,
        string? callerTenantId,
        bool rejectCrossTenant,
        string signalName,
        CancellationToken cancellationToken = default
    )
    {
        JobContract.ValidateName(signalName);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_keyedOperations)
        {
            if (
                !_timeJobs.TryGetValue(readerJobId, out var reader)
                || reader.WorkflowId != workflowId
                || !JobContract.IsWorkflowTenantAllowed(reader.TenantId, callerTenantId, rejectCrossTenant)
            )
            {
                return Task.FromResult(JobStoredSignalValue.Missing);
            }

            // Walk the ancestor chain to find the one wait with this signal name. An undo job anchors at the forward
            // step it compensates so it can read signals on that step's ancestor chain.
            var anchor = reader;
            if (reader.CompensationForStepId is { } compStepId)
            {
                if (
                    !_timeJobs.TryGetValue(compStepId, out var compensatedStep)
                    || compensatedStep.WorkflowId != workflowId
                )
                {
                    return Task.FromResult(JobStoredSignalValue.Missing);
                }

                anchor = compensatedStep;
            }

            var currentParentId = anchor.ParentId;
            for (var hop = 0; hop < JobValueLimits.MaxPredecessorWalkHops && currentParentId is { } parentId; hop++)
            {
                if (!_timeJobs.TryGetValue(parentId, out var ancestor) || ancestor.WorkflowId != workflowId)
                {
                    return Task.FromResult(JobStoredSignalValue.Missing);
                }

                if (
                    JobContract.IsWorkflowWaitFunction(ancestor.Function)
                    && string.Equals(ancestor.SignalName, signalName, StringComparison.Ordinal)
                )
                {
                    var key = new JobValueKey(JobValueOwnerKind.TimeJob, ancestor.Id, JobValueKind.Signal, signalName);
                    if (!_jobValues.TryGetValue(key, out var stored))
                    {
                        return Task.FromResult(new JobStoredSignalValue { Authorized = true });
                    }

                    return Task.FromResult(
                        new JobStoredSignalValue
                        {
                            Authorized = true,
                            Version = stored.Version,
                            Payload = [.. stored.Payload],
                            SavedAt = stored.SavedAt,
                        }
                    );
                }

                currentParentId = ancestor.ParentId;
            }

            return Task.FromResult(JobStoredSignalValue.Missing);
        }
    }

    public Task<JobSignalSweepResult> SweepExpiredSignalKeysAsync(
        int maxBatchSize,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(maxBatchSize);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_keyedOperations)
        {
            var now = _timeProvider.GetUtcNow();
            var expiredUnmatchedEntries = new List<ExpiryEntry>();
            var expiredUnmatchedMeta = new List<ExpiredUnmatchedSignalReply>();
            var expiredTombstoneEntries = new List<ExpiryEntry>();

            // Consume only the due prefix of the ordered expiry indexes so live owned keys and future entries are
            // never scanned under _keyedOperations.
            foreach (var entry in _unmatchedExpiryIndex)
            {
                if (entry.ExpiresAt > now || expiredUnmatchedMeta.Count >= maxBatchSize)
                {
                    break;
                }

                expiredUnmatchedEntries.Add(entry);
                if (
                    _signalKeys.TryGetValue(entry.KeyId, out var row)
                    && row.OwnerJobId is null
                    && row.State == JobSignalKeyState.Unmatched
                    && row.EarlyReplyExpiresAt == entry.ExpiresAt
                )
                {
                    expiredUnmatchedMeta.Add(
                        new ExpiredUnmatchedSignalReply
                        {
                            SignalName = row.SignalName,
                            Occurrence = row.Occurrence,
                            TenantId = row.TenantId,
                            Version = row.PayloadVersion,
                            ReceivedAt = row.ReceivedAt,
                        }
                    );
                }
            }

            foreach (var entry in expiredUnmatchedEntries)
            {
                _unmatchedExpiryIndex.Remove(entry);
                if (
                    _signalKeys.TryGetValue(entry.KeyId, out var row)
                    && row.OwnerJobId is null
                    && row.State == JobSignalKeyState.Unmatched
                    && row.EarlyReplyExpiresAt == entry.ExpiresAt
                )
                {
                    _signalKeys.Remove(entry.KeyId);
                    _UnindexUnmatchedSignalKeyLocked(entry.KeyId, previousExpiresAt: null);
                }
            }

            var deletedTombstones = 0;
            foreach (var entry in _tombstoneExpiryIndex)
            {
                if (entry.ExpiresAt > now || deletedTombstones >= maxBatchSize)
                {
                    break;
                }

                expiredTombstoneEntries.Add(entry);
                if (
                    _signalKeys.TryGetValue(entry.KeyId, out var row)
                    && row.OwnerJobId is null
                    && row.State is JobSignalKeyState.Consumed or JobSignalKeyState.Closed
                    && row.TombstoneExpiresAt == entry.ExpiresAt
                )
                {
                    deletedTombstones++;
                }
            }

            foreach (var entry in expiredTombstoneEntries)
            {
                _tombstoneExpiryIndex.Remove(entry);
                if (
                    _signalKeys.TryGetValue(entry.KeyId, out var row)
                    && row.OwnerJobId is null
                    && row.State is JobSignalKeyState.Consumed or JobSignalKeyState.Closed
                    && row.TombstoneExpiresAt == entry.ExpiresAt
                )
                {
                    _signalKeys.Remove(entry.KeyId);
                }
            }

            return Task.FromResult(
                new JobSignalSweepResult
                {
                    ExpiredUnmatchedReplies = expiredUnmatchedMeta,
                    DeletedTombstones = deletedTombstones,
                }
            );
        }
    }

    public Task<IReadOnlyList<JobUnmatchedSignalReply>> GetUnmatchedSignalRepliesAsync(
        int limit,
        JobUnmatchedSignalCursor? after,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(limit);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_keyedOperations)
        {
            var now = _timeProvider.GetUtcNow();
            var candidates = new List<JobSignalKeyEntity>();

            foreach (var bucket in _unmatchedKeysByScope.Values)
            {
                foreach (var keyId in bucket)
                {
                    if (
                        !_signalKeys.TryGetValue(keyId, out var row)
                        || row.State != JobSignalKeyState.Unmatched
                        || row.OwnerJobId is not null
                        || row.EarlyReplyExpiresAt is not { } exp
                        || exp <= now
                    )
                    {
                        continue;
                    }

                    if (after is { } cursor && !_IsStrictlyAfterCursor(row, cursor))
                    {
                        continue;
                    }

                    candidates.Add(row);
                }
            }

            IReadOnlyList<JobUnmatchedSignalReply> items =
            [
                .. candidates
                    .OrderByDescending(static x => x.ReceivedAt ?? DateTimeOffset.MinValue)
                    .ThenBy(static x => x.ScopeKey, StringComparer.Ordinal)
                    .ThenBy(static x => x.SignalName, StringComparer.Ordinal)
                    .ThenBy(static x => x.Occurrence, StringComparer.Ordinal)
                    .Take(limit)
                    .Select(static x => new JobUnmatchedSignalReply
                    {
                        SignalName = x.SignalName,
                        Occurrence = x.Occurrence,
                        Version = x.PayloadVersion ?? JobContract.InitialVersion,
                        TenantId = x.TenantId,
                        ReceivedAt = x.ReceivedAt ?? DateTimeOffset.MinValue,
                        ExpiresAt = x.EarlyReplyExpiresAt!.Value,
                    }),
            ];

            return Task.FromResult(items);
        }
    }

    private static bool _IsStrictlyAfterCursor(JobSignalKeyEntity row, JobUnmatchedSignalCursor cursor)
    {
        var receivedAt = row.ReceivedAt ?? DateTimeOffset.MinValue;
        var cmp = receivedAt.CompareTo(cursor.ReceivedAt);
        if (cmp != 0)
        {
            return cmp < 0; // ReceivedAt DESC
        }

        cmp = string.CompareOrdinal(row.ScopeKey, cursor.ScopeKey);
        if (cmp != 0)
        {
            return cmp > 0;
        }

        cmp = string.CompareOrdinal(row.SignalName, cursor.SignalName);
        if (cmp != 0)
        {
            return cmp > 0;
        }

        return string.CompareOrdinal(row.Occurrence, cursor.Occurrence) > 0;
    }

    // Validates workflow wait invariants and reserves all signal keys atomically under _keyedOperations.
    // Returns any expired unmatched early replies replaced during reservation so the manager can report expiry.
    private List<ExpiredUnmatchedSignalReply> _ValidateAndReserveWorkflowSignalsLocked(
        Guid workflowId,
        TTimeJob root,
        List<TTimeJob> flattened,
        DateTimeOffset now
    )
    {
        var validatedWaits = ChainRunConditionRules.CollectAndValidateWorkflowWaits(root, flattened);
        if (validatedWaits.Count == 0)
        {
            return [];
        }

        var waits = new List<(SignalKeyId KeyId, TTimeJob Wait)>(validatedWaits.Count);
        foreach (var node in validatedWaits)
        {
            waits.Add((_SignalKeyOf(node.TenantId, node.SignalName!, node.SignalOccurrence!), node));
        }

        waits.Sort(static (a, b) => a.KeyId.CompareTo(b.KeyId));

        foreach (var (keyId, wait) in waits)
        {
            if (_signalKeys.TryGetValue(keyId, out var existing) && existing.State != JobSignalKeyState.Unmatched)
            {
                throw new InvalidOperationException(
                    $"Signal key '{wait.SignalName}' occurrence '{wait.SignalOccurrence}' is already reserved or used in scope '{keyId.ScopeKey}'."
                );
            }
        }

        var expiredReplaced = new List<ExpiredUnmatchedSignalReply>();

        foreach (var (keyId, wait) in waits)
        {
            if (_signalKeys.TryGetValue(keyId, out var existing) && existing.State == JobSignalKeyState.Unmatched)
            {
                var prevExpiresAt = existing.EarlyReplyExpiresAt;
                _UnindexUnmatchedSignalKeyLocked(keyId, prevExpiresAt);

                if (prevExpiresAt is { } exp && exp > now)
                {
                    existing.State = JobSignalKeyState.Reserved;
                    existing.OwnerJobId = wait.Id;
                    existing.WorkflowId = workflowId;
                    existing.ExpectedVersion = wait.SignalVersion;
                    existing.EarlyReplyExpiresAt = null;
                }
                else
                {
                    expiredReplaced.Add(
                        new ExpiredUnmatchedSignalReply
                        {
                            SignalName = existing.SignalName,
                            Occurrence = existing.Occurrence,
                            TenantId = existing.TenantId,
                            Version = existing.PayloadVersion,
                            ReceivedAt = existing.ReceivedAt,
                        }
                    );
                    _signalKeys[keyId] = new JobSignalKeyEntity
                    {
                        ScopeKey = keyId.ScopeKey,
                        SignalName = wait.SignalName!,
                        Occurrence = wait.SignalOccurrence!,
                        TenantId = wait.TenantId,
                        OwnerJobId = wait.Id,
                        WorkflowId = workflowId,
                        ExpectedVersion = wait.SignalVersion,
                        State = JobSignalKeyState.Reserved,
                    };
                }
            }
            else
            {
                _signalKeys[keyId] = new JobSignalKeyEntity
                {
                    ScopeKey = keyId.ScopeKey,
                    SignalName = wait.SignalName!,
                    Occurrence = wait.SignalOccurrence!,
                    TenantId = wait.TenantId,
                    OwnerJobId = wait.Id,
                    WorkflowId = workflowId,
                    ExpectedVersion = wait.SignalVersion,
                    State = JobSignalKeyState.Reserved,
                };
            }

            _IndexOwnedSignalKeyLocked(keyId, workflowId, wait.Id);
        }

        return expiredReplaced;
    }

    // Must be called under _keyedOperations right after a parent settles Succeeded or DueDone.
    private DateTime? _ArmMatchingChildWaitsLocked(
        Guid parentId,
        TTimeJob parent,
        DateTimeOffset now,
        List<Guid>? changedIds = null,
        List<DiscardedWaitEarlyReply>? discarded = null
    )
    {
        DateTime? earliestWake = null;
        var parentTerminalAt = parent.ExecutedAt ?? now;

        foreach (var childId in _GetChildrenIds(parentId))
        {
            if (
                !_timeJobs.TryGetValue(childId, out var child)
                || !JobContract.IsWorkflowWaitFunction(child.Function)
                || child.Status != JobStatus.Idle
                || child.ExecutionTime is not null
            )
            {
                continue;
            }

            if (
                !ChainRunConditionRules.ParentTerminalMatches(
                    child.RunCondition,
                    parent.Status,
                    parent.SelectedDecisionPath,
                    child.DecisionPath
                )
            )
            {
                continue;
            }

            var wake = _ArmWaitLocked(child.Id, parentTerminalAt, now, changedIds, discarded);
            if (wake is { } candidate && (earliestWake is null || candidate < earliestWake))
            {
                earliestWake = candidate;
            }
        }

        return earliestWake;
    }

    private DateTime? _ArmWaitLocked(
        Guid waitJobId,
        DateTimeOffset parentTerminalAt,
        DateTimeOffset now,
        List<Guid>? changedIds = null,
        List<DiscardedWaitEarlyReply>? discarded = null
    )
    {
        while (true)
        {
            if (
                !_timeJobs.TryGetValue(waitJobId, out var waitJob)
                || !JobContract.IsWorkflowWaitFunction(waitJob.Function)
                || waitJob.Status != JobStatus.Idle
                || waitJob.ExecutionTime is not null
                || waitJob.SignalName is not { } signalName
                || waitJob.SignalOccurrence is not { } occurrence
                || waitJob.WaitTimeoutTicks is not { } timeoutTicks
            )
            {
                return null;
            }

            var keyId = _SignalKeyOf(waitJob.TenantId, signalName, occurrence);
            if (
                !_signalKeys.TryGetValue(keyId, out var keyRow)
                || keyRow.OwnerJobId != waitJob.Id
                || keyRow.State != JobSignalKeyState.Reserved
            )
            {
                return null;
            }

            if (waitJob.WorkflowId is { } armWfId && _IsWorkflowDeadlineExpiredLocked(armWfId, now))
            {
                var cancelled = _CloneTicker(waitJob);
                cancelled.Status = JobStatus.Cancelled;
                cancelled.CancelRequested = true;
                cancelled.CancelRequestedAt = waitJob.CancelRequestedAt ?? now;
                cancelled.ExecutedAt = now;
                cancelled.Lease = _Revoked(waitJob.Lease);
                cancelled.UpdatedAt = now;
                cancelled.ChangedAt = _NextChangeMarker();
                if (!_TryUpdateTimeJob(waitJob.Id, cancelled, waitJob))
                {
                    continue;
                }

                _SyncReconcileCandidate(cancelled);
                changedIds?.Add(waitJob.Id);
                foreach (var childId in _GetChildrenIds(waitJob.Id))
                {
                    _SkipRejectedBranch(
                        childId,
                        now,
                        ChainRunConditionRules.ParentCancelledSkipReason,
                        ChainRunConditionRules.ParentCancelledCascadeSkipReason,
                        closeSignalKeys: true
                    );
                }

                _CloseSignalKeyLocked(keyRow, now);
                _BringFutureWorkflowCompletionForward(armWfId, now);
                _ReleaseReadyWorkflowCompletion(armWfId, now);
                return now.UtcDateTime;
            }

            var dueUtc = JobContract.SafeAddUtc(parentTerminalAt.UtcDateTime, TimeSpan.FromTicks(timeoutTicks));

            if (keyRow.PayloadDigest is not null && keyRow.PendingPayload is not null)
            {
                var receivedAtUtc = (keyRow.ReceivedAt ?? now).UtcDateTime;
                if (receivedAtUtc >= dueUtc)
                {
                    // Held reply arrived after the wait's logical deadline during delayed recovery: time out instead
                    // of delivering a late reply.
                    if (
                        !_TryTimeoutArmedWaitLocked(
                            waitJob,
                            keyRow,
                            now,
                            changedIds,
                            settledLease: null,
                            armAt: parentTerminalAt,
                            out var timedOutWake
                        )
                    )
                    {
                        continue;
                    }

                    return timedOutWake;
                }

                if (string.Equals(keyRow.PayloadVersion, waitJob.SignalVersion, StringComparison.Ordinal))
                {
                    if (
                        !_TryConsumeWaitSignalLocked(
                            waitJob,
                            keyRow,
                            keyRow.PayloadVersion!,
                            keyRow.PayloadDigest,
                            keyRow.PendingPayload,
                            armAt: parentTerminalAt,
                            now,
                            changedIds,
                            discarded,
                            out var consumedWake
                        )
                    )
                    {
                        continue;
                    }

                    return consumedWake;
                }

                // Version mismatch on an early reply attached before arming: discard and keep wait armed (or time out
                // if the deadline already passed during delayed recovery).
                discarded?.Add(
                    new DiscardedWaitEarlyReply
                    {
                        WorkflowId = waitJob.WorkflowId ?? Guid.Empty,
                        WaitJobId = waitJob.Id,
                        SignalName = signalName,
                        Occurrence = occurrence,
                        ExpectedVersion = waitJob.SignalVersion!,
                        ActualVersion = keyRow.PayloadVersion ?? string.Empty,
                    }
                );
                keyRow.PayloadVersion = null;
                keyRow.PayloadDigest = null;
                keyRow.PendingPayload = null;
                keyRow.ReceivedAt = null;
            }

            if (now.UtcDateTime >= dueUtc)
            {
                if (
                    !_TryTimeoutArmedWaitLocked(
                        waitJob,
                        keyRow,
                        now,
                        changedIds,
                        settledLease: null,
                        armAt: parentTerminalAt,
                        out var expiredWake
                    )
                )
                {
                    continue;
                }

                return expiredWake;
            }

            var armed = _CloneTicker(waitJob);
            armed.WaitArmedAt = parentTerminalAt;
            armed.ExecutionTime = dueUtc;
            armed.Lease = _Revoked(waitJob.Lease);
            armed.UpdatedAt = now;
            armed.ChangedAt = _NextChangeMarker();
            if (!_TryUpdateTimeJob(waitJob.Id, armed, waitJob))
            {
                continue;
            }

            keyRow.State = JobSignalKeyState.Armed;
            _SyncReconcileCandidate(armed);
            changedIds?.Add(waitJob.Id);

            return dueUtc;
        }
    }

    private bool _TryConsumeWaitSignalLocked(
        TTimeJob waitJob,
        JobSignalKeyEntity keyRow,
        string version,
        string digest,
        byte[] payload,
        DateTimeOffset? armAt,
        DateTimeOffset now,
        List<Guid>? changedIds,
        List<DiscardedWaitEarlyReply>? discarded,
        out DateTime? earliestWake
    )
    {
        var succeeded = _CloneTicker(waitJob);
        succeeded.Status = JobStatus.Succeeded;
        succeeded.WaitArmedAt ??= armAt ?? now;
        succeeded.ExecutedAt = now;
        succeeded.Lease = _Revoked(waitJob.Lease);
        succeeded.UpdatedAt = now;
        succeeded.ChangedAt = _NextChangeMarker();
        if (!_TryUpdateTimeJob(waitJob.Id, succeeded, waitJob))
        {
            earliestWake = null;
            return false;
        }

        // Only publish signal value, key state, and downstream transitions after the wait row CAS succeeds.
        var valueKey = new JobValueKey(JobValueOwnerKind.TimeJob, waitJob.Id, JobValueKind.Signal, waitJob.SignalName!);
        _SetJobValueLocked(
            valueKey,
            new JobValueEntity
            {
                OwnerKind = JobValueOwnerKind.TimeJob,
                OwnerId = waitJob.Id,
                ValueKind = JobValueKind.Signal,
                Name = waitJob.SignalName!,
                Version = version,
                Payload = [.. payload],
                SavedAt = now,
            }
        );

        keyRow.State = JobSignalKeyState.Consumed;
        keyRow.PayloadVersion = version;
        keyRow.PayloadDigest = digest;
        keyRow.PendingPayload = null;
        keyRow.ReceivedAt ??= now;
        keyRow.ClosedAt = now;
        keyRow.EarlyReplyExpiresAt = null;

        _SyncReconcileCandidate(succeeded);
        changedIds?.Add(waitJob.Id);

        earliestWake = null;
        var hasReleasedRunnable = false;
        var onSuccessChildren = new List<TTimeJob>();

        // Skip OnFailure (Catch) subtrees BEFORE arming OnSuccess waits so a chained wait that immediately consumes
        // an early reply sees all non-runnable Catch branches already terminal when evaluating workflow completion.
        foreach (var childId in _GetChildrenIds(waitJob.Id))
        {
            if (!_timeJobs.TryGetValue(childId, out var child) || child.Status != JobStatus.Idle)
            {
                continue;
            }

            if (child.RunCondition == RunCondition.OnFailure)
            {
                _SkipRejectedBranch(
                    child.Id,
                    now,
                    ChainRunConditionRules.WaitBranchNotTakenReason,
                    ChainRunConditionRules.WaitBranchNotTakenReason,
                    closeSignalKeys: true
                );
            }
            else if (child.RunCondition == RunCondition.OnSuccess)
            {
                onSuccessChildren.Add(child);
            }
        }

        foreach (var child in onSuccessChildren)
        {
            if (JobContract.IsWorkflowWaitFunction(child.Function))
            {
                var wake = _ArmWaitLocked(child.Id, now, now, changedIds, discarded);
                if (wake is { } candidate && (earliestWake is null || candidate < earliestWake))
                {
                    earliestWake = candidate;
                }

                // If the chained wait consumed an early reply immediately and left no runnable child of its own,
                // keep hasReleasedRunnable false so ready workflow completion is released below.
                if (!_timeJobs.TryGetValue(child.Id, out var afterArm) || afterArm.Status != JobStatus.Succeeded)
                {
                    hasReleasedRunnable = true;
                }
            }
            else
            {
                var released = _ReleaseWaitSuccessorLocked(child, now, changedIds);
                if (released is { } candidate && (earliestWake is null || candidate < earliestWake))
                {
                    earliestWake = candidate;
                }

                hasReleasedRunnable = true;
            }
        }

        if (!hasReleasedRunnable && waitJob.WorkflowId is { } workflowId)
        {
            _ReleaseReadyWorkflowCompletion(workflowId, now);
            if (earliestWake is null || now.UtcDateTime < earliestWake)
            {
                earliestWake = now.UtcDateTime;
            }
        }

        return true;
    }

    private DateTime? _TimeoutArmedWaitLocked(
        TTimeJob waitJob,
        JobSignalKeyEntity keyRow,
        DateTimeOffset now,
        List<Guid>? changedIds,
        RowLeaseSnapshot? settledLease = null,
        DateTimeOffset? armAt = null
    )
    {
        while (true)
        {
            if (!_timeJobs.TryGetValue(waitJob.Id, out var current))
            {
                return null;
            }

            if (_TryTimeoutArmedWaitLocked(current, keyRow, now, changedIds, settledLease, armAt, out var wake))
            {
                return wake;
            }
        }
    }

    private bool _TryTimeoutArmedWaitLocked(
        TTimeJob waitJob,
        JobSignalKeyEntity keyRow,
        DateTimeOffset now,
        List<Guid>? changedIds,
        RowLeaseSnapshot? settledLease,
        DateTimeOffset? armAt,
        out DateTime? earliestWake
    )
    {
        var failed = _CloneTicker(waitJob);
        failed.Status = JobStatus.Failed;
        failed.WaitArmedAt ??= armAt;
        failed.FailureFingerprint = JobFailureFingerprints.WaitTimedOut;
        failed.ExceptionMessage =
            $"Workflow wait timed out waiting for signal '{waitJob.SignalName}' (occurrence '{waitJob.SignalOccurrence}').";
        failed.ExecutedAt = now;
        failed.Lease = settledLease ?? _Revoked(waitJob.Lease);
        failed.UpdatedAt = now;
        failed.ChangedAt = _NextChangeMarker();
        if (!_TryUpdateTimeJob(waitJob.Id, failed, waitJob))
        {
            earliestWake = null;
            return false;
        }

        // Only close key and settle child branches after the wait row CAS succeeds.
        _CloseSignalKeyLocked(keyRow, now);
        _SyncReconcileCandidate(failed);
        changedIds?.Add(waitJob.Id);

        earliestWake = null;
        var hasReleasedCatch = false;

        foreach (var childId in _GetChildrenIds(waitJob.Id))
        {
            if (!_timeJobs.TryGetValue(childId, out var child) || child.Status != JobStatus.Idle)
            {
                continue;
            }

            if (child.RunCondition == RunCondition.OnFailure)
            {
                var released = _ReleaseWaitSuccessorLocked(child, now, changedIds);
                if (released is { } candidate && (earliestWake is null || candidate < earliestWake))
                {
                    earliestWake = candidate;
                }

                hasReleasedCatch = true;
            }
            else if (child.RunCondition is RunCondition.OnSuccess or RunCondition.OnDecision)
            {
                _SkipRejectedBranch(
                    child.Id,
                    now,
                    ChainRunConditionRules.WaitBranchNotTakenReason,
                    ChainRunConditionRules.WaitBranchNotTakenReason,
                    closeSignalKeys: true
                );
            }
        }

        if (!hasReleasedCatch && waitJob.WorkflowId is { } workflowId)
        {
            _ReleaseReadyWorkflowCompletion(workflowId, now);
            if (earliestWake is null || now.UtcDateTime < earliestWake)
            {
                earliestWake = now.UtcDateTime;
            }
        }

        return true;
    }

    private DateTime? _ReleaseWaitSuccessorLocked(TTimeJob child, DateTimeOffset now, List<Guid>? changedIds)
    {
        // A join stays gated on its branches; only stamp due time now on non-join successors (or branches).
        var targetDue = child.ExecutionTime is { } existing && existing > now.UtcDateTime ? existing : now.UtcDateTime;

        var released = _CloneTicker(child);
        released.ExecutionTime = targetDue;
        if (
            released.WorkflowId is not null
            && !JobContract.IsReservedWorkflowFunction(released.Function)
            && released.JoinPolicy is null
        )
        {
            released.EligibleAt = _ComputeEligibleAt(released, now);
        }

        released.Lease = _Revoked(child.Lease);
        released.UpdatedAt = now;
        released.ChangedAt = _NextChangeMarker();
        if (_TryUpdateTimeJob(child.Id, released, child))
        {
            _SyncReconcileCandidate(released);
            changedIds?.Add(child.Id);
            return targetDue;
        }

        return null;
    }

    private static void _CloseSignalKeyLocked(JobSignalKeyEntity keyRow, DateTimeOffset now)
    {
        if (keyRow.State is JobSignalKeyState.Reserved or JobSignalKeyState.Armed)
        {
            keyRow.State = JobSignalKeyState.Closed;
            keyRow.ClosedAt = now;
            keyRow.PendingPayload = null;
            keyRow.EarlyReplyExpiresAt = null;
        }
    }

    // Closes signal keys owned by the given wait job IDs. Must be called under _keyedOperations.
    private void _CloseSignalKeysForJobsLocked(IEnumerable<Guid> jobIds, DateTimeOffset now)
    {
        foreach (var jobId in jobIds)
        {
            if (_signalKeyByOwner.TryGetValue(jobId, out var keyId) && _signalKeys.TryGetValue(keyId, out var row))
            {
                _CloseSignalKeyLocked(row, now);
            }
        }
    }

    // Closes remaining Reserved/Armed keys of a workflow finalizing in a non-retryable status (Succeeded or Cancelled).
    private void _CloseWorkflowOpenSignalKeysLocked(Guid workflowId, DateTimeOffset now)
    {
        if (!_signalKeysByWorkflow.TryGetValue(workflowId, out var keyIds))
        {
            return;
        }

        foreach (var keyId in keyIds)
        {
            if (_signalKeys.TryGetValue(keyId, out var row))
            {
                _CloseSignalKeyLocked(row, now);
            }
        }
    }

    // Detaches all signal keys belonging to deleted workflows: payloads are gone, Reserved/Armed keys become Closed,
    // and tombstones remain for SignalTombstoneRetention counted from the later of closing and workflow deletion.
    private void _DetachSignalKeysForDeletedWorkflowsLocked(HashSet<Guid> workflowIds, DateTimeOffset now)
    {
        foreach (var wfId in workflowIds)
        {
            if (!_signalKeysByWorkflow.Remove(wfId, out var keyIds))
            {
                continue;
            }

            foreach (var keyId in keyIds)
            {
                if (!_signalKeys.TryGetValue(keyId, out var row))
                {
                    continue;
                }

                if (row.OwnerJobId is { } ownerId)
                {
                    _signalKeyByOwner.Remove(ownerId);
                }

                _UnindexTombstoneExpiryLocked(keyId, row.TombstoneExpiresAt);
                _CloseSignalKeyLocked(row, now);
                row.OwnerJobId = null;
                row.WorkflowId = null;
                row.WorkflowDeletedAt = now;
                var anchor = row.ClosedAt is { } closed && closed > now ? closed : now;
                var tombstoneExpiresAt = JobContract.SafeAddOffset(anchor, _signalTombstoneRetention);
                row.TombstoneExpiresAt = tombstoneExpiresAt;
                _IndexTombstoneExpiryLocked(keyId, tombstoneExpiresAt);
            }
        }
    }

    // Walks from a skipped row up to the first non-Skipped ancestor to distinguish closing prune causes (cancelled
    // ancestor, already-succeeded ancestor pruning an unselected path or untaken Catch branch, timed-out wait) from a
    // failed non-wait parent (which keeps wait keys Reserved for future workflow retry).
    private bool _ShouldCloseSignalKeysForSkippedRow(Guid jobId, string? reason)
    {
        if (
            string.Equals(reason, ChainRunConditionRules.WaitBranchNotTakenReason, StringComparison.Ordinal)
            || string.Equals(reason, ChainRunConditionRules.ParentCancelledSkipReason, StringComparison.Ordinal)
            || string.Equals(reason, ChainRunConditionRules.ParentCancelledCascadeSkipReason, StringComparison.Ordinal)
            || string.Equals(reason, ChainRunConditionRules.CancelledAncestorSkippedReason, StringComparison.Ordinal)
        )
        {
            return true;
        }

        if (!_timeJobs.TryGetValue(jobId, out var current))
        {
            return false;
        }

        for (var hop = 0; hop < JobValueLimits.MaxPredecessorWalkHops; hop++)
        {
            if (current.ParentId is not { } parentId || !_timeJobs.TryGetValue(parentId, out var parent))
            {
                return ChainRunConditionRules.IsClosingSkipReason(current.SkippedReason);
            }

            if (parent.Status != JobStatus.Skipped)
            {
                return ChainRunConditionRules.ShouldCloseWaitSignalForNonSkippedAncestor(
                    parent.Status,
                    parent.Function
                );
            }

            current = parent;
        }

        return false;
    }

    private void _LogDiscardedEarlyReplies(List<DiscardedWaitEarlyReply>? discarded)
    {
        if (discarded is null || discarded.Count == 0 || _logger is null)
        {
            return;
        }

        foreach (var entry in discarded)
        {
            JobsSignalLog.EarlyReplyVersionMismatchDiscarded(
                _logger,
                entry.WorkflowId,
                entry.WaitJobId,
                entry.SignalName,
                entry.ExpectedVersion,
                entry.ActualVersion
            );
        }
    }
}
