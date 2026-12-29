// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using Headless.Checks;
using Headless.Fencing;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;

namespace Headless.Idempotency.InMemory;

/// <summary>
/// The in-memory record store: one process-local table of records, one exclusive lock per record key, and one
/// store-wide generation counter. Each record's lease moves through <see cref="RowLeaseRules" />, the same transitions
/// the relational providers run in SQL, so both answer a verb the same way. Every verb that decides takes its key's lock and only then reads the injected
/// <see cref="TimeProvider" />, so a decision is never made on a clock read from before a lock wait. Inside one unit
/// the reading never runs backwards, so the instants one admission writes across its insert and its grant agree even
/// when the wall clock steps back between them.
/// </summary>
/// <remarks>
/// <para>
/// The injected clock is the authority here, the single-process counterpart of the relational providers' database
/// clock. State lives in this singleton and disappears with the process, so it coordinates the callers of one process
/// only.
/// </para>
/// <para>
/// Every enlisted verb runs on a unit that carries no relational resource: the unit itself is the commit boundary. The
/// record's lock is held until the unit ends, the unit's writes reach the table only when it completes, and a rollback
/// or an abandoned unit drops them. A unit whose work commits in a database is refused, because records in this
/// process cannot commit or roll back with that transaction.
/// </para>
/// </remarks>
internal sealed class InMemoryIdempotencyRecordStore(
    InMemoryIdempotencyStorage storage,
    IUnitOfWorkFactory unitOfWorkFactory,
    TimeProvider timeProvider
) : IIdempotencyRecordStore
{
    // No holder: an admission is granted only to a record no live attempt holds, so no retried grant needs matching.
    private static readonly LeaseGrantOptions _AdmitOptions = new();

    // Tracks keys locked and staged inside each active unit so ReplaceResultsByTagAsync observes writes made earlier
    // in the same unit and never unlocks a key the unit already locked (such as a FenceAsync lock).
    private readonly ConditionalWeakTable<IUnitOfWork, UnitTrackedKeys> _unitTrackedKeys = [];

    private InMemoryRowTable<IdempotencyRecordKey, InMemoryIdempotencyRecord> Table => storage.Table;

    #region Owned units and enlistment

    public ValueTask<IUnitOfWork> BeginOwnedUnitAsync(CancellationToken cancellationToken = default)
    {
        return unitOfWorkFactory.BeginAsync(cancellationToken: cancellationToken);
    }

    public void ValidateEnlistment(IUnitOfWork unitOfWork)
    {
        Argument.IsNotNull(unitOfWork);

        if (unitOfWork.Resource is IRelationalUnitOfWorkResource)
        {
            throw new InvalidOperationException(
                "The unit of work runs on a database transaction, but Headless.Idempotency.InMemory keeps records "
                    + "in process memory, which cannot commit or roll back with it. Call enlisted idempotency methods "
                    + "on a resource-less unit (IUnitOfWorkFactory.RunAsync with no database), or use IIdempotentOperations for "
                    + "autonomous calls."
            );
        }
    }

    #endregion

    #region Lock

    public async ValueTask<IdempotencyRecordState> LockOrAdmitAsync(
        IUnitOfWork unitOfWork,
        IdempotencyRecordKey key,
        IdempotencyFingerprint fingerprint,
        TimeSpan leaseDuration,
        TimeSpan retention,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(fingerprint);
        var transaction = await _LockAsync(unitOfWork, key, cancellationToken).ConfigureAwait(false);
        var now = transaction.Now(timeProvider);

        if (transaction.Read(key) is { } existing)
        {
            return _State(existing, now, inserted: false);
        }

        var grant = RowLeaseRules.Grant(default, now, leaseDuration, _AdmitOptions, storage.NextGeneration());
        var inserted = new InMemoryIdempotencyRecord(grant.Next, fingerprint, Result: null, _Add(now, retention));
        _Stage(unitOfWork, transaction, key, inserted);

        return _State(inserted, now, inserted: true);
    }

    public async ValueTask<IdempotencyRecordState?> LockAsync(
        IUnitOfWork unitOfWork,
        IdempotencyRecordKey key,
        CancellationToken cancellationToken = default
    )
    {
        var transaction = await _LockAsync(unitOfWork, key, cancellationToken).ConfigureAwait(false);

        return transaction.Read(key) is { } record
            ? _State(record, transaction.Now(timeProvider), inserted: false)
            : null;
    }

    #endregion

    #region Admit, complete, release

    public async ValueTask<IdempotencyRecordGrant> AdmitAsync(
        IUnitOfWork unitOfWork,
        IdempotencyRecordKey key,
        IdempotencyFingerprint fingerprint,
        TimeSpan leaseDuration,
        TimeSpan retention,
        bool keepRecoveryPoint,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(fingerprint);
        var transaction = await _LockAsync(unitOfWork, key, cancellationToken).ConfigureAwait(false);
        var record = transaction.Read(key) ?? throw _NotWritten(key, "admit");
        var now = transaction.Now(timeProvider);

        // Drawn only now, under the record's lock: a generation drawn before the lock could be lower than one a
        // still-open admission already holds. Drawn from the store-wide counter rather than the record's own count,
        // because a purged key comes back and an old token must never match the new record's generations.
        var grant = RowLeaseRules.Grant(record.Lease, now, leaseDuration, _AdmitOptions, storage.NextGeneration());

        if (!grant.Wrote)
        {
            throw new InvalidOperationException(
                $"Could not admit an attempt on the idempotency record '{key.Key}': it was held by a live attempt "
                    + "inside the unit that locked it and found it free."
            );
        }

        // Also the in-place reset of a record past its retention: every outcome field is overwritten.
        _Stage(
            unitOfWork,
            transaction,
            key,
            new InMemoryIdempotencyRecord(
                grant.Next,
                fingerprint,
                Result: null,
                _Extend(record.RetentionUntil, now, retention),
                keepRecoveryPoint ? record.RecoveryPoint : null,
                keepRecoveryPoint ? record.Tags : null
            )
        );

        return new IdempotencyRecordGrant(grant.Next.Generation, grant.Next.ExpiresAt!.Value);
    }

    public async ValueTask CompleteAsync(
        IUnitOfWork unitOfWork,
        IdempotencyRecordKey key,
        long generation,
        ReadOnlyMemory<byte> result,
        string contract,
        TimeSpan retention,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(contract);
        var transaction = await _LockAsync(unitOfWork, key, cancellationToken).ConfigureAwait(false);

        if (transaction.Read(key) is not { } record)
        {
            throw new StaleAdmissionException(key.ToKey(), generation, IdempotentLeaseStatus.Stale);
        }

        var now = transaction.Now(timeProvider);
        var settled = RowLeaseRules.Settle(record.Lease, generation, now);

        if (!settled.Wrote)
        {
            throw new StaleAdmissionException(key.ToKey(), generation, _ToLeaseStatus(settled.Status));
        }

        // The result copies the caller's bytes.
        _Stage(
            unitOfWork,
            transaction,
            key,
            record with
            {
                Lease = settled.Next,
                Result = new IdempotentResult(result.Span, contract),
                RetentionUntil = _Extend(record.RetentionUntil, now, retention),
                RecoveryPoint = null,
            }
        );
    }

    public async ValueTask SetRecoveryPointAsync(
        IUnitOfWork unitOfWork,
        IdempotencyRecordKey key,
        long generation,
        string point,
        ReadOnlyMemory<byte> state,
        string contract,
        CancellationToken cancellationToken = default
    )
    {
        var transaction = await _LockAsync(unitOfWork, key, cancellationToken).ConfigureAwait(false);

        if (transaction.Read(key) is not { } record)
        {
            throw new StaleAdmissionException(key.ToKey(), generation, IdempotentLeaseStatus.Stale);
        }

        var status = RowLeaseRules.Judge(record.Lease, generation, transaction.Now(timeProvider));

        if (status != LeaseFenceStatus.Current)
        {
            throw new StaleAdmissionException(key.ToKey(), generation, _ToLeaseStatus(status));
        }

        // Staged like every other write, so the point reaches the table only when the unit completes and a rollback
        // drops it with the step's own work. The point copies the caller's bytes.
        _Stage(
            unitOfWork,
            transaction,
            key,
            record with
            {
                RecoveryPoint = new IdempotentRecoveryPoint(point, state.Span, contract),
            }
        );
    }

    public async ValueTask<IdempotentLeaseStatus> ReleaseAsync(
        IUnitOfWork unitOfWork,
        IdempotencyRecordKey key,
        long generation,
        TimeSpan retention,
        CancellationToken cancellationToken = default
    )
    {
        var transaction = await _LockAsync(unitOfWork, key, cancellationToken).ConfigureAwait(false);

        if (transaction.Read(key) is not { } record)
        {
            return IdempotentLeaseStatus.Stale;
        }

        var now = transaction.Now(timeProvider);
        var released = RowLeaseRules.Release(record.Lease, generation, now);

        if (!released.Wrote)
        {
            return _ToLeaseStatus(released.Status);
        }

        _Stage(
            unitOfWork,
            transaction,
            key,
            record with
            {
                Lease = released.Next,
                RetentionUntil = _Extend(record.RetentionUntil, now, retention),
            }
        );

        return IdempotentLeaseStatus.Released;
    }

    #endregion

    #region Renew and peek

    public async ValueTask<IdempotentLeaseRenewal> RenewAsync(
        IdempotencyRecordKey key,
        long generation,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default
    )
    {
        using var held = await Table.LockAsync(key, cancellationToken).ConfigureAwait(false);

        if (Table.Read(key) is not { } record)
        {
            return new IdempotentLeaseRenewal(IdempotentLeaseStatus.Stale, ExpiresAt: null);
        }

        var renewed = RowLeaseRules.Renew(record.Lease, generation, timeProvider.GetUtcNow(), leaseDuration);

        if (renewed.Wrote)
        {
            Table.Write(key, record with { Lease = renewed.Next });
        }

        // The relational store maps the same statuses: an older generation is stale even when a newer attempt has
        // since released the record, because only the generation that ended it can see how it ended.
        return renewed.Status switch
        {
            LeaseRenewalStatus.Renewed => new(IdempotentLeaseStatus.Current, renewed.Next.ExpiresAt),
            LeaseRenewalStatus.Expired => new(IdempotentLeaseStatus.Expired, renewed.Next.ExpiresAt),
            LeaseRenewalStatus.Settled => new(IdempotentLeaseStatus.Completed, ExpiresAt: null),
            LeaseRenewalStatus.Released => new(IdempotentLeaseStatus.Released, ExpiresAt: null),
            _ => new(IdempotentLeaseStatus.Stale, ExpiresAt: null),
        };
    }

    public ValueTask<IdempotencyPeekStatus> PeekAsync(
        IdempotencyRecordKey key,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        // No lock: the committed row is an immutable snapshot, so this never waits behind a unit that holds the key,
        // and a unit's uncommitted writes are invisible to it.
        var now = timeProvider.GetUtcNow();

        if (Table.Read(key) is not { } record)
        {
            return ValueTask.FromResult(IdempotencyPeekStatus.Absent);
        }

        var isLive = _IsLive(record.Lease, now);

        // A live attempt keeps its record active past retention (matching AdmitAsync, InspectAsync, and PurgeAsync).
        if (record.RetentionUntil <= now && !isLive)
        {
            return ValueTask.FromResult(IdempotencyPeekStatus.Absent);
        }

        if (record.Lease.State == RowLeaseState.Settled)
        {
            return ValueTask.FromResult(IdempotencyPeekStatus.Completed);
        }

        return ValueTask.FromResult(isLive ? IdempotencyPeekStatus.Pending : IdempotencyPeekStatus.Released);
    }

    public ValueTask<IdempotentResult?> GetResultAsync(
        IdempotencyRecordKey key,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The same lock-free committed snapshot PeekAsync reads.
        var result =
            Table.Read(key) is { Lease.State: RowLeaseState.Settled } record
            && record.RetentionUntil > timeProvider.GetUtcNow()
                ? record.Result
                : null;

        return ValueTask.FromResult(result);
    }

    public IdempotencyStoreInfo Info { get; } =
        new("Headless.Idempotency.InMemory", Location: null, PurgeDeletesRecords: true);

    public ValueTask<IdempotencyRecordSnapshot?> InspectAsync(
        IdempotencyRecordKey key,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The same lock-free committed snapshot PeekAsync reads, judged on one clock reading.
        var now = timeProvider.GetUtcNow();

        if (Table.Read(key) is not { } record)
        {
            return ValueTask.FromResult<IdempotencyRecordSnapshot?>(null);
        }

        var lease = record.Lease;
        var isActive = lease.State == RowLeaseState.Active;
        var isLive = _IsLive(lease, now);

        // A live attempt keeps its record past retention (the purge skips it, and it may still complete).
        if (record.RetentionUntil <= now && !isLive)
        {
            return ValueTask.FromResult<IdempotencyRecordSnapshot?>(null);
        }

        var status = lease.State switch
        {
            RowLeaseState.Settled => IdempotencyPeekStatus.Completed,
            _ when isLive => IdempotencyPeekStatus.Pending,
            _ => IdempotencyPeekStatus.Released,
        };

        // Generation 0 is a fresh lease's default, which no admission ever draws: the key was never admitted.
        var snapshot = new IdempotencyRecordSnapshot
        {
            Key = key.ToKey(),
            Status = status,
            Generation = lease.Generation == 0 ? null : lease.Generation,
            TakeoverCount = lease.TakeoverCount,
            Fingerprint = record.Fingerprint,
            LeaseExpiresAt = isActive ? lease.ExpiresAt : null,
            IsLeaseExpired = isActive && !isLive,
            RetentionUntil = record.RetentionUntil,
            ObservedAt = now,
            ResultContract = record.Result?.Contract,
            ResultSizeBytes = record.Result?.Payload.Length,
            RecoveryPoint = record.RecoveryPoint?.Name,
            RecoveryContract = record.RecoveryPoint?.Contract,
            RecoveryStateSizeBytes = record.RecoveryPoint?.State.Length,
        };

        return ValueTask.FromResult<IdempotencyRecordSnapshot?>(snapshot);
    }

    #endregion

    #region Purge

    public ValueTask<int> PurgeAsync(TimeSpan olderThan, int limit, CancellationToken cancellationToken = default)
    {
        Argument.IsPositiveOrZero(olderThan);
        Argument.IsPositive(limit);

        var now = timeProvider.GetUtcNow();

        // No retention can have ended before the earliest representable instant, so an age reaching past it deletes
        // nothing rather than overflowing.
        if (olderThan > now - DateTimeOffset.MinValue)
        {
            return ValueTask.FromResult(0);
        }

        var cutoff = now - olderThan;
        var deleted = 0;

        foreach (var (key, candidate) in Table.Rows)
        {
            if (deleted >= limit)
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (!_IsPurgeable(candidate, cutoff, now))
            {
                continue;
            }

            // A record a unit holds is left for a later purge rather than waited on, the in-memory form of SKIP
            // LOCKED: the purge never deletes a record under a unit that is deciding on it.
            using var held = Table.TryLock(key);

            if (held is null || Table.Read(key) is not { } record || !_IsPurgeable(record, cutoff, now))
            {
                continue;
            }

            Table.Write(key, row: null);
            deleted++;
        }

        return ValueTask.FromResult(deleted);
    }

    private static bool _IsPurgeable(InMemoryIdempotencyRecord record, DateTimeOffset cutoff, DateTimeOffset now)
    {
        // A live lease keeps its record even past retention, because its attempt may still complete.
        return record.RetentionUntil <= cutoff && !_IsLive(record.Lease, now);
    }

    #endregion

    #region Tags and result replacement

    public async ValueTask AddTagsAsync(
        IUnitOfWork unitOfWork,
        IdempotencyRecordKey key,
        long generation,
        IReadOnlyList<string> tags,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(tags);
        var transaction = await _LockAsync(unitOfWork, key, cancellationToken).ConfigureAwait(false);

        if (transaction.Read(key) is not { } record)
        {
            throw new StaleAdmissionException(key.ToKey(), generation, IdempotentLeaseStatus.Stale);
        }

        var status = RowLeaseRules.Judge(record.Lease, generation, transaction.Now(timeProvider));

        if (status != LeaseFenceStatus.Current)
        {
            throw new StaleAdmissionException(key.ToKey(), generation, _ToLeaseStatus(status));
        }

        var existing = record.Tags ?? ImmutableHashSet.Create<string>(StringComparer.Ordinal);
        var merged = existing.Union(tags);

        if (!ReferenceEquals(merged, existing))
        {
            _Stage(unitOfWork, transaction, key, record with { Tags = merged });
        }
    }

    public async ValueTask<bool> ReplaceResultAsync(
        IUnitOfWork unitOfWork,
        IdempotencyRecordKey key,
        ReadOnlyMemory<byte> result,
        string contract,
        string? expectedContract,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(contract);
        var transaction = await _LockAsync(unitOfWork, key, cancellationToken).ConfigureAwait(false);

        if (
            transaction.Read(key) is not { Lease.State: RowLeaseState.Settled } record
            || (
                expectedContract is not null
                && !string.Equals(record.Result?.Contract, expectedContract, StringComparison.Ordinal)
            )
        )
        {
            return false;
        }

        _Stage(unitOfWork, transaction, key, record with { Result = new IdempotentResult(result.Span, contract) });

        return true;
    }

    public async ValueTask<int> ReplaceResultsByTagAsync(
        IUnitOfWork unitOfWork,
        string tenantId,
        string tag,
        ReadOnlyMemory<byte> result,
        string contract,
        string? expectedContract,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(unitOfWork);
        Argument.IsNotNull(tenantId);
        Argument.IsNotNull(tag);
        Argument.IsNotNull(contract);

        var transaction = Table.Join(unitOfWork);
        var tracked = _unitTrackedKeys.GetOrCreateValue(unitOfWork);
        var candidates = new HashSet<IdempotencyRecordKey>();
        var stagedKeys = new HashSet<IdempotencyRecordKey>();

        foreach (var key in tracked.SnapshotStaged())
        {
            stagedKeys.Add(key);

            if (
                string.Equals(key.TenantId, tenantId, StringComparison.Ordinal)
                && _HasCandidateTag(transaction.Read(key), tag)
            )
            {
                candidates.Add(key);
            }
        }

        foreach (var (key, committed) in Table.Rows)
        {
            // Include tagged records even while Active: another unit may be settling the row right now, and locking
            // it below waits for that commit before re-evaluating LeaseState, matching relational UPDATE locking.
            if (
                !stagedKeys.Contains(key)
                && string.Equals(key.TenantId, tenantId, StringComparison.Ordinal)
                && _HasCandidateTag(committed, tag)
            )
            {
                candidates.Add(key);
            }
        }

        if (candidates.Count == 0)
        {
            return 0;
        }

        // Lock newly acquired candidate keys in one deterministic order to avoid deadlocks among concurrent tag scrubs.
        var ordered = candidates.ToList();
        ordered.Sort(static (a, b) => string.CompareOrdinal(LockName(a), LockName(b)));

        var replaced = 0;

        foreach (var key in ordered)
        {
            var alreadyHeld = tracked.IsLocked(key);
            await transaction.LockAsync(key, cancellationToken).ConfigureAwait(false);
            var current = transaction.Read(key);

            if (_MatchesSettledTag(current, tag, expectedContract))
            {
                _Stage(
                    unitOfWork,
                    transaction,
                    key,
                    current! with
                    {
                        Result = new IdempotentResult(result.Span, contract),
                    }
                );
                tracked.AddLocked(key);
                replaced++;
            }
            else if (!alreadyHeld)
            {
                transaction.Unlock(key);
            }
        }

        return replaced;
    }

    private void _Stage(
        IUnitOfWork unitOfWork,
        UnitRowTransaction<IdempotencyRecordKey, InMemoryIdempotencyRecord> transaction,
        IdempotencyRecordKey key,
        InMemoryIdempotencyRecord record
    )
    {
        transaction.Stage(key, record);
        _unitTrackedKeys.GetOrCreateValue(unitOfWork).AddStaged(key);
    }

    private static bool _HasCandidateTag(InMemoryIdempotencyRecord? record, string tag)
    {
        return record is { Lease.State: RowLeaseState.Settled or RowLeaseState.Active, Tags: { } tags }
            && tags.Contains(tag);
    }

    private static bool _MatchesSettledTag(InMemoryIdempotencyRecord? record, string tag, string? expectedContract)
    {
        return record is { Lease.State: RowLeaseState.Settled, Tags: { } tags }
            && tags.Contains(tag)
            && (
                expectedContract is null
                || string.Equals(record.Result?.Contract, expectedContract, StringComparison.Ordinal)
            );
    }

    private sealed class UnitTrackedKeys
    {
        private readonly Lock _gate = new();
        private readonly HashSet<IdempotencyRecordKey> _locked = [];
        private readonly HashSet<IdempotencyRecordKey> _staged = [];

        public void AddLocked(IdempotencyRecordKey key)
        {
            lock (_gate)
            {
                _locked.Add(key);
            }
        }

        public bool IsLocked(IdempotencyRecordKey key)
        {
            lock (_gate)
            {
                return _locked.Contains(key);
            }
        }

        public void AddStaged(IdempotencyRecordKey key)
        {
            lock (_gate)
            {
                _staged.Add(key);
            }
        }

        public IdempotencyRecordKey[] SnapshotStaged()
        {
            lock (_gate)
            {
                return [.. _staged];
            }
        }
    }

    #endregion

    #region Helpers

    private async ValueTask<UnitRowTransaction<IdempotencyRecordKey, InMemoryIdempotencyRecord>> _LockAsync(
        IUnitOfWork unitOfWork,
        IdempotencyRecordKey key,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(unitOfWork);

        var transaction = Table.Join(unitOfWork);
        await transaction.LockAsync(key, cancellationToken).ConfigureAwait(false);
        _unitTrackedKeys.GetOrCreateValue(unitOfWork).AddLocked(key);

        return transaction;
    }

    private static IdempotencyRecordState _State(InMemoryIdempotencyRecord record, DateTimeOffset now, bool inserted)
    {
        // The same mapping the relational store reads: an active or settled lease names the generation that holds or
        // completed the record, and only an active one has an expiry the feature may judge.
        var lease = record.Lease;
        var holdsGeneration = lease.State is RowLeaseState.Active or RowLeaseState.Settled;
        var leaseExpiresAt = lease.State == RowLeaseState.Active ? lease.ExpiresAt : null;

        return new IdempotencyRecordState(
            inserted,
            lease.State == RowLeaseState.Settled ? IdempotencyRecordStatus.Completed : IdempotencyRecordStatus.Pending,
            record.Fingerprint,
            holdsGeneration ? lease.Generation : null,
            leaseExpiresAt,
            record.Result,
            record.RetentionUntil,
            IsRetentionElapsed: record.RetentionUntil <= now,
            IsLeaseLive: leaseExpiresAt > now,
            LastGeneration: lease.Generation,
            record.RecoveryPoint
        )
        {
            ObservedAt = now,
        };
    }

    private static bool _IsLive(RowLeaseSnapshot lease, DateTimeOffset now)
    {
        return lease.State == RowLeaseState.Active && lease.ExpiresAt > now;
    }

    private static IdempotentLeaseStatus _ToLeaseStatus(LeaseSettlementStatus status)
    {
        return status switch
        {
            LeaseSettlementStatus.Released => IdempotentLeaseStatus.Released,
            LeaseSettlementStatus.Expired => IdempotentLeaseStatus.Expired,
            LeaseSettlementStatus.Settled => IdempotentLeaseStatus.Completed,
            _ => IdempotentLeaseStatus.Stale,
        };
    }

    private static IdempotentLeaseStatus _ToLeaseStatus(LeaseFenceStatus status)
    {
        return status switch
        {
            LeaseFenceStatus.Expired => IdempotentLeaseStatus.Expired,
            LeaseFenceStatus.Settled => IdempotentLeaseStatus.Completed,
            LeaseFenceStatus.Released => IdempotentLeaseStatus.Released,
            _ => IdempotentLeaseStatus.Stale,
        };
    }

    private static InvalidOperationException _NotWritten(IdempotencyRecordKey key, string verb)
    {
        // The caller locked or inserted the record in this unit, so it cannot have gone since; reaching here means the
        // caller skipped the lock.
        return new InvalidOperationException(
            $"Could not {verb} the idempotency record '{key.Key}': it was not found inside the unit that locked it."
        );
    }

    private static DateTimeOffset _Extend(DateTimeOffset current, DateTimeOffset now, TimeSpan retention)
    {
        // Retention only ever extends: a write sets it to the later of its current value and now plus the retention.
        var extended = _Add(now, retention);

        return extended > current ? extended : current;
    }

    private static DateTimeOffset _Add(DateTimeOffset instant, TimeSpan duration)
    {
        // Saturates instead of overflowing: an instant past the last representable one never comes anyway.
        return duration >= DateTimeOffset.MaxValue - instant ? DateTimeOffset.MaxValue : instant + duration;
    }

    internal static string LockName(IdempotencyRecordKey key)
    {
        // Length-prefixed, so no tenant and key can run together into another record's name.
        return string.Create(CultureInfo.InvariantCulture, $"{key.TenantId.Length}:{key.TenantId}{key.Key}");
    }

    #endregion
}
