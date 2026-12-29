// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using Headless.Checks;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;

namespace Headless.Fencing.InMemory;

/// <summary>
/// The in-memory lease store: one process-local table of lease rows, one exclusive lock per lease key, and one
/// store-wide generation counter. Every verb takes its key's lock and only then reads the injected
/// <see cref="TimeProvider" />, once, so a decision is never made on a clock read from before a lock wait. Inside one
/// unit the reading never goes back behind one the unit already took, so a renewal in the unit that granted a lease
/// never ends it earlier than the grant did.
/// </summary>
/// <remarks>
/// <para>
/// The injected clock is the authority here, the single-process counterpart of the relational providers' database
/// clock. State lives in this singleton and disappears with the process, so it coordinates the callers of one process
/// only.
/// </para>
/// <para>
/// An enlisted call runs on a unit that carries no relational resource: the unit itself is the commit boundary. The
/// key's lock is held until the unit ends, the call's writes reach the table only when the unit completes, and a
/// rollback or an abandoned unit drops them. A unit whose work commits in a database is refused, because lease state
/// in this process cannot commit or roll back with that transaction.
/// </para>
/// </remarks>
internal sealed class InMemoryLeaseStore(
    InMemoryLeaseStorage storage,
    IUnitOfWorkFactory unitOfWorkFactory,
    TimeProvider timeProvider
) : ILeaseStore
{
    // The inspector's order: tenant, kind, then resource, each ordinal, as the relational key compares.
    private static readonly Comparer<LeaseKey> _KeyOrder = Comparer<LeaseKey>.Create(_CompareKeys);

    // Tracks keys staged inside each active unit so ClaimExpiredEnlistedAsync observes uncommitted writes made
    // earlier in the same unit alongside committed rows without widening UnitRowTransaction's API surface.
    private readonly ConditionalWeakTable<IUnitOfWork, UnitStagedKeys> _unitStagedKeys = [];

    private InMemoryRowTable<LeaseKey, InMemoryLease> Table => storage.Table;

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
                "The unit of work runs on a database transaction, but Headless.Fencing.InMemory keeps leases in "
                    + "process memory, which cannot commit or roll back with it. Call enlisted lease methods on a "
                    + "resource-less unit (IUnitOfWorkFactory.RunAsync with no database), or use IFencedLeases for "
                    + "autonomous calls."
            );
        }
    }

    #endregion

    #region Grant

    public async ValueTask<LeaseGrantResult> GrantAsync(
        LeaseKey key,
        TimeSpan duration,
        LeaseGrantOptions options,
        CancellationToken cancellationToken = default
    )
    {
        using var held = await Table.LockAsync(key, cancellationToken).ConfigureAwait(false);

        var (result, row) = _Grant(Table.Read(key), key, duration, options, timeProvider.GetUtcNow());

        if (row is not null)
        {
            Table.Write(key, row);
        }

        return result;
    }

    public async ValueTask<LeaseGrantResult> GrantEnlistedAsync(
        IUnitOfWork unitOfWork,
        LeaseKey key,
        TimeSpan duration,
        LeaseGrantOptions options,
        CancellationToken cancellationToken = default
    )
    {
        var transaction = await _LockAsync(unitOfWork, key, cancellationToken).ConfigureAwait(false);

        var (result, row) = _Grant(transaction.Read(key), key, duration, options, transaction.Now(timeProvider));

        if (row is not null)
        {
            _Stage(unitOfWork, transaction, key, row);
        }

        return result;
    }

    private (LeaseGrantResult Result, InMemoryLease? Row) _Grant(
        InMemoryLease? existing,
        LeaseKey key,
        TimeSpan duration,
        LeaseGrantOptions options,
        DateTimeOffset now
    )
    {
        if (existing is { State: InMemoryLeaseState.Active } live && live.ExpiresAt > now)
        {
            // The live holder retrying its grant (after a lost response, say) gets its own attempt back unchanged:
            // same generation, same expiry, nothing written.
            if (options.Holder is not null && string.Equals(live.Holder, options.Holder, StringComparison.Ordinal))
            {
                return (
                    LeaseGrantResult.Granted(
                        key.ToLease(live.Generation),
                        live.ExpiresAt,
                        live.TakeoverCount,
                        live.Progress
                    ),
                    null
                );
            }

            return (LeaseGrantResult.Held(live.Generation, live.ExpiresAt, live.TakeoverCount), null);
        }

        if (existing is { State: InMemoryLeaseState.Active } expired && options.Takeover == LeaseTakeover.AfterSweep)
        {
            return (LeaseGrantResult.Expired(expired.Generation, expired.ExpiresAt, expired.TakeoverCount), null);
        }

        // Drawn only now, under the key's lock: a generation drawn before the lock could be lower than one a
        // still-open grant already holds.
        var generation = storage.NextGeneration();
        var isTakeover = existing is { State: InMemoryLeaseState.Active };

        // A takeover counts one more expired holder; any other grant keeps the count, which a settlement, release, or
        // revocation already reset and a sweep's abandonment already raised. Progress is kept either way, so every later
        // attempt resumes from the last one recorded until the work settles.
        var row = new InMemoryLease(
            generation,
            InMemoryLeaseState.Active,
            now,
            _Add(now, duration),
            EndedAt: null,
            TakeoverCount: (existing?.TakeoverCount ?? 0) + (isTakeover ? 1 : 0),
            Progress: existing?.Progress,
            Holder: options.Holder
        );
        var lease = key.ToLease(generation);

        var result = isTakeover
            ? LeaseGrantResult.Takeover(lease, row.ExpiresAt, existing!.Generation, row.TakeoverCount, row.Progress)
            : LeaseGrantResult.Granted(lease, row.ExpiresAt, row.TakeoverCount, row.Progress);

        return (result, row);
    }

    #endregion

    #region Renew, settle, release

    public async ValueTask<LeaseRenewalResult> RenewAsync(
        LeaseKey key,
        long generation,
        TimeSpan duration,
        LeaseProgress? progress,
        CancellationToken cancellationToken = default
    )
    {
        using var held = await Table.LockAsync(key, cancellationToken).ConfigureAwait(false);

        var (result, row) = _Renew(Table.Read(key), generation, duration, progress, timeProvider.GetUtcNow());

        if (row is not null)
        {
            Table.Write(key, row);
        }

        return result;
    }

    public async ValueTask<LeaseRenewalResult> RenewEnlistedAsync(
        IUnitOfWork unitOfWork,
        LeaseKey key,
        long generation,
        TimeSpan duration,
        LeaseProgress? progress,
        CancellationToken cancellationToken = default
    )
    {
        var transaction = await _LockAsync(unitOfWork, key, cancellationToken).ConfigureAwait(false);

        var (result, row) = _Renew(
            transaction.Read(key),
            generation,
            duration,
            progress,
            transaction.Now(timeProvider)
        );

        if (row is not null)
        {
            _Stage(unitOfWork, transaction, key, row);
        }

        return result;
    }

    public async ValueTask<LeaseSettlementStatus> SettleAsync(
        LeaseKey key,
        long generation,
        CancellationToken cancellationToken = default
    )
    {
        using var held = await Table.LockAsync(key, cancellationToken).ConfigureAwait(false);

        var (status, row) = _End(Table.Read(key), generation, InMemoryLeaseState.Settled, timeProvider.GetUtcNow());

        if (row is not null)
        {
            Table.Write(key, row);
        }

        return status;
    }

    public async ValueTask<LeaseSettlementStatus> SettleEnlistedAsync(
        IUnitOfWork unitOfWork,
        LeaseKey key,
        long generation,
        CancellationToken cancellationToken = default
    )
    {
        var transaction = await _LockAsync(unitOfWork, key, cancellationToken).ConfigureAwait(false);

        var (status, row) = _End(
            transaction.Read(key),
            generation,
            InMemoryLeaseState.Settled,
            transaction.Now(timeProvider)
        );

        if (row is not null)
        {
            _Stage(unitOfWork, transaction, key, row);
        }

        return status;
    }

    public async ValueTask<LeaseSettlementStatus> ReleaseAsync(
        LeaseKey key,
        long generation,
        CancellationToken cancellationToken = default
    )
    {
        using var held = await Table.LockAsync(key, cancellationToken).ConfigureAwait(false);

        var (status, row) = _End(Table.Read(key), generation, InMemoryLeaseState.Released, timeProvider.GetUtcNow());

        if (row is not null)
        {
            Table.Write(key, row);
        }

        return status;
    }

    public async ValueTask<LeaseSettlementStatus> ReleaseEnlistedAsync(
        IUnitOfWork unitOfWork,
        LeaseKey key,
        long generation,
        CancellationToken cancellationToken = default
    )
    {
        var transaction = await _LockAsync(unitOfWork, key, cancellationToken).ConfigureAwait(false);

        var (status, row) = _End(
            transaction.Read(key),
            generation,
            InMemoryLeaseState.Released,
            transaction.Now(timeProvider)
        );

        if (row is not null)
        {
            _Stage(unitOfWork, transaction, key, row);
        }

        return status;
    }

    private static (LeaseRenewalResult Result, InMemoryLease? Row) _Renew(
        InMemoryLease? existing,
        long generation,
        TimeSpan duration,
        LeaseProgress? progress,
        DateTimeOffset now
    )
    {
        var renewedUntil = _Add(now, duration);

        // Progress is written only in the row that extends the lease, so a refused renewal leaves it untouched.
        return _Classify(existing, generation, now) switch
        {
            LeaseFenceStatus.Current => (
                new LeaseRenewalResult(LeaseRenewalStatus.Renewed, renewedUntil),
                existing! with
                {
                    ExpiresAt = renewedUntil,
                    Progress = progress ?? existing.Progress,
                }
            ),
            LeaseFenceStatus.Expired => (new LeaseRenewalResult(LeaseRenewalStatus.Expired, existing!.ExpiresAt), null),
            LeaseFenceStatus.Settled => (new LeaseRenewalResult(LeaseRenewalStatus.Settled, ExpiresAt: null), null),
            LeaseFenceStatus.Released => (new LeaseRenewalResult(LeaseRenewalStatus.Released, ExpiresAt: null), null),
            LeaseFenceStatus.Abandoned => (new LeaseRenewalResult(LeaseRenewalStatus.Abandoned, ExpiresAt: null), null),
            LeaseFenceStatus.Revoked => (new LeaseRenewalResult(LeaseRenewalStatus.Revoked, ExpiresAt: null), null),
            _ => (new LeaseRenewalResult(LeaseRenewalStatus.Stale, ExpiresAt: null), null),
        };
    }

    private static (LeaseSettlementStatus Status, InMemoryLease? Row) _End(
        InMemoryLease? existing,
        long generation,
        InMemoryLeaseState ended,
        DateTimeOffset now
    )
    {
        // A settled or released row at this generation reports its state whichever verb asked, so a retried
        // settlement reports success and a release after a settlement reports that the attempt settled. A revoked
        // row is never success: the attempt did not end it.
        return _Classify(existing, generation, now) switch
        {
            LeaseFenceStatus.Current => (
                ended == InMemoryLeaseState.Settled ? LeaseSettlementStatus.Settled : LeaseSettlementStatus.Released,
                existing! with
                {
                    State = ended,
                    EndedAt = now,
                    TakeoverCount = 0,
                    Progress = null,
                }
            ),
            LeaseFenceStatus.Settled => (LeaseSettlementStatus.Settled, null),
            LeaseFenceStatus.Released => (LeaseSettlementStatus.Released, null),
            LeaseFenceStatus.Abandoned => (LeaseSettlementStatus.Abandoned, null),
            LeaseFenceStatus.Revoked => (LeaseSettlementStatus.Revoked, null),
            LeaseFenceStatus.Expired => (LeaseSettlementStatus.Expired, null),
            _ => (LeaseSettlementStatus.Stale, null),
        };
    }

    #endregion

    #region Fence

    public async ValueTask<LeaseFenceStatus> FenceEnlistedAsync(
        IUnitOfWork unitOfWork,
        LeaseKey key,
        long generation,
        CancellationToken cancellationToken = default
    )
    {
        // The key's lock stays with the unit until it ends, so the answer holds for every later call the unit makes
        // in this process. It guards nothing outside the process.
        var transaction = await _LockAsync(unitOfWork, key, cancellationToken).ConfigureAwait(false);

        return _Classify(transaction.Read(key), generation, transaction.Now(timeProvider));
    }

    #endregion

    #region Status

    public ValueTask<LeaseFenceStatus> GetStatusAsync(
        LeaseKey key,
        long generation,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The committed row, read without the key's lock, like the relational providers' lockless status read.
        return ValueTask.FromResult(_Classify(Table.Read(key), generation, timeProvider.GetUtcNow()));
    }

    public ValueTask<LeaseFenceStatus> GetStatusAsync(
        LeaseKey key,
        long generation,
        DbConnection connection,
        DbTransaction? transaction,
        CancellationToken cancellationToken = default
    )
    {
        // The store has no database, so the caller's connection has nothing to read; the answer is the committed row's.
        return GetStatusAsync(key, generation, cancellationToken);
    }

    public ValueTask<LeaseSnapshot?> GetCurrentAsync(LeaseKey key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The committed row, read without the key's lock, like the status read.
        if (Table.Read(key) is not { } row)
        {
            return ValueTask.FromResult<LeaseSnapshot?>(null);
        }

        return ValueTask.FromResult<LeaseSnapshot?>(_Snapshot(key, row, timeProvider.GetUtcNow()));
    }

    public ValueTask<LeaseSnapshot?> GetCurrentAsync(
        LeaseKey key,
        DbConnection connection,
        DbTransaction? transaction,
        CancellationToken cancellationToken = default
    )
    {
        // The store has no database, so the caller's connection has nothing to read; the answer is the committed row's.
        return GetCurrentAsync(key, cancellationToken);
    }

    #endregion

    #region Inspection

    public ValueTask<IReadOnlyList<LeaseSnapshot>> ListAsync(
        LeaseListFilter filter,
        LeaseKey? after,
        int limit,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(filter);
        Argument.IsPositive(limit);
        cancellationToken.ThrowIfCancellationRequested();

        // One clock read judges every row, as one relational statement does.
        var now = timeProvider.GetUtcNow();
        IReadOnlyList<LeaseSnapshot> page =
        [
            .. Table
                .Rows.Where(pair =>
                    _Matches(pair.Key, pair.Value, filter, now)
                    && (after is not { } cursor || _CompareKeys(pair.Key, cursor) > 0)
                )
                .OrderBy(static pair => pair.Key, _KeyOrder)
                .Take(limit)
                .Select(pair => _Snapshot(pair.Key, pair.Value, now)),
        ];

        return ValueTask.FromResult(page);
    }

    public ValueTask<FencedLeaseCounts> CountAsync(
        LeaseListFilter filter,
        int cap,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(filter);
        Argument.IsPositive(cap);
        cancellationToken.ThrowIfCancellationRequested();

        var now = timeProvider.GetUtcNow();
        long live = 0,
            expired = 0,
            ended = 0;

        foreach (var (key, row) in Table.Rows)
        {
            if (!_Matches(key, row, filter, now))
            {
                continue;
            }

            switch (_StateOf(row, now))
            {
                case FencedLeaseStateFilter.Live:
                    live++;
                    break;
                case FencedLeaseStateFilter.Expired:
                    expired++;
                    break;
                default:
                    ended++;
                    break;
            }
        }

        return ValueTask.FromResult(
            new FencedLeaseCounts(LeaseCount.Of(live, cap), LeaseCount.Of(expired, cap), LeaseCount.Of(ended, cap))
        );
    }

    public ValueTask<IReadOnlyList<string>> ListKindsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<string> kinds =
        [
            .. Table.Rows.Keys.Select(static key => key.Kind).Distinct().Order(StringComparer.Ordinal),
        ];

        return ValueTask.FromResult(kinds);
    }

    private static bool _Matches(LeaseKey key, InMemoryLease row, LeaseListFilter filter, DateTimeOffset now)
    {
        return (filter.TenantId is null || string.Equals(key.TenantId, filter.TenantId, StringComparison.Ordinal))
            && (filter.Kind is null || string.Equals(key.Kind, filter.Kind, StringComparison.Ordinal))
            && (
                filter.ResourcePrefix is null
                || key.Resource.StartsWith(filter.ResourcePrefix, StringComparison.Ordinal)
            )
            && (filter.State == FencedLeaseStateFilter.All || _StateOf(row, now) == filter.State);
    }

    private static FencedLeaseStateFilter _StateOf(InMemoryLease row, DateTimeOffset now)
    {
        if (row.State != InMemoryLeaseState.Active)
        {
            return FencedLeaseStateFilter.Ended;
        }

        return row.ExpiresAt > now ? FencedLeaseStateFilter.Live : FencedLeaseStateFilter.Expired;
    }

    private static int _CompareKeys(LeaseKey left, LeaseKey right)
    {
        var byTenant = string.CompareOrdinal(left.TenantId, right.TenantId);

        if (byTenant != 0)
        {
            return byTenant;
        }

        var byKind = string.CompareOrdinal(left.Kind, right.Kind);

        return byKind != 0 ? byKind : string.CompareOrdinal(left.Resource, right.Resource);
    }

    private static LeaseSnapshot _Snapshot(LeaseKey key, InMemoryLease row, DateTimeOffset now)
    {
        // The progress bytes stay in the store: an operator view gets their size and contract only.
        return new LeaseSnapshot
        {
            Lease = key.ToLease(row.Generation),
            Status = _Classify(row, row.Generation, now),
            ExpiresAt = row.ExpiresAt,
            Holder = row.Holder,
            TakeoverCount = row.TakeoverCount,
            GrantedAt = row.GrantedAt,
            EndedAt = row.EndedAt,
            ProgressSizeBytes = row.Progress?.Payload.Length,
            ProgressContract = row.Progress?.Contract,
        };
    }

    #endregion

    #region Revoke

    public async ValueTask<FencedLease?> RevokeAsync(LeaseKey key, CancellationToken cancellationToken = default)
    {
        using var held = await Table.LockAsync(key, cancellationToken).ConfigureAwait(false);

        // Any active attempt ends, live or expired; an ended or missing row has nothing to revoke.
        if (Table.Read(key) is not { State: InMemoryLeaseState.Active } row)
        {
            return null;
        }

        Table.Write(
            key,
            row with
            {
                State = InMemoryLeaseState.Revoked,
                EndedAt = timeProvider.GetUtcNow(),
                TakeoverCount = 0,
                Progress = null,
            }
        );

        return key.ToLease(row.Generation);
    }

    #endregion

    #region Sweep and purge

    public ValueTask<ExpiredLease?> ClaimExpiredEnlistedAsync(
        IUnitOfWork unitOfWork,
        string kind,
        ExpiredLease? after,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        Argument.IsNotNull(kind);
        cancellationToken.ThrowIfCancellationRequested();

        var transaction = Table.Join(unitOfWork);
        var now = transaction.Now(timeProvider);
        var cursor = after is null
            ? (LeaseCursor?)null
            : new LeaseCursor(after.ExpiresAt, after.TenantId ?? "", after.Resource);

        var stagedKeys = _unitStagedKeys.TryGetValue(unitOfWork, out var tracked) ? tracked.Snapshot() : [];
        HashSet<LeaseKey>? stagedSet = stagedKeys.Length > 0 ? [.. stagedKeys] : null;
        var candidates = new List<LeaseCursor>();

        foreach (var (key, row) in Table.Rows)
        {
            if (stagedSet is not null && stagedSet.Contains(key))
            {
                continue;
            }

            if (_IsClaimable(key, row, kind, now, cursor))
            {
                candidates.Add(new LeaseCursor(row.ExpiresAt, key.TenantId, key.Resource));
            }
        }

        foreach (var key in stagedKeys)
        {
            if (transaction.Read(key) is { } row && _IsClaimable(key, row, kind, now, cursor))
            {
                candidates.Add(new LeaseCursor(row.ExpiresAt, key.TenantId, key.Resource));
            }
        }

        candidates.Sort();

        foreach (var candidate in candidates)
        {
            var key = new LeaseKey(candidate.TenantId, kind, candidate.Resource);

            // A key another unit holds (another sweeper's claim, a fence, an open grant) is passed over rather than
            // waited on, so concurrent sweepers never hand one lease to two handlers and never wait on each other.
            if (!transaction.TryLock(key))
            {
                continue;
            }

            // Re-read under the lock: the row may have been taken over, settled, or purged since the scan.
            var row = transaction.Read(key);

            if (row is null || !_IsClaimable(key, row, kind, now, cursor))
            {
                transaction.Unlock(key);

                continue;
            }

            var abandoned = row with
            {
                State = InMemoryLeaseState.Abandoned,
                EndedAt = now,
                TakeoverCount = row.TakeoverCount + 1,
            };
            _Stage(unitOfWork, transaction, key, abandoned);

            return ValueTask.FromResult<ExpiredLease?>(
                key.ToExpiredLease(
                    abandoned.Generation,
                    abandoned.ExpiresAt,
                    abandoned.TakeoverCount,
                    abandoned.Progress
                )
            );
        }

        return ValueTask.FromResult<ExpiredLease?>(null);
    }

    public ValueTask<int> PurgeAsync(string kind, TimeSpan olderThan, CancellationToken cancellationToken = default) =>
        PurgeBatchAsync(kind, olderThan, int.MaxValue, cancellationToken);

    public ValueTask<int> PurgeBatchAsync(
        string kind,
        TimeSpan olderThan,
        int batchSize,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(kind);
        Argument.IsPositiveOrZero(olderThan);
        Argument.IsPositive(batchSize);
        cancellationToken.ThrowIfCancellationRequested();

        var now = timeProvider.GetUtcNow();

        // No lease can have ended before the earliest representable instant, so an age reaching past it deletes
        // nothing rather than overflowing.
        if (olderThan > now - DateTimeOffset.MinValue)
        {
            return ValueTask.FromResult(0);
        }

        var cutoff = now - olderThan;
        var deleted = 0;

        foreach (var (key, candidate) in Table.Rows)
        {
            if (deleted >= batchSize)
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (!_IsPurgeable(key, candidate, kind, cutoff))
            {
                continue;
            }

            // A key a unit holds is left for a later purge, the in-memory form of SKIP LOCKED.
            using var held = Table.TryLock(key);

            if (held is null || Table.Read(key) is not { } row || !_IsPurgeable(key, row, kind, cutoff))
            {
                continue;
            }

            Table.Write(key, row: null);
            deleted++;
        }

        return ValueTask.FromResult(deleted);
    }

    private static bool _IsClaimable(
        LeaseKey key,
        InMemoryLease row,
        string kind,
        DateTimeOffset now,
        LeaseCursor? cursor
    )
    {
        return string.Equals(key.Kind, kind, StringComparison.Ordinal)
            && row.State == InMemoryLeaseState.Active
            && row.ExpiresAt <= now
            && (
                cursor is null || new LeaseCursor(row.ExpiresAt, key.TenantId, key.Resource).CompareTo(cursor.Value) > 0
            );
    }

    private static bool _IsPurgeable(LeaseKey key, InMemoryLease row, string kind, DateTimeOffset cutoff)
    {
        return string.Equals(key.Kind, kind, StringComparison.Ordinal)
            && row.State != InMemoryLeaseState.Active
            && row.EndedAt <= cutoff;
    }

    #endregion

    #region Helpers

    private void _Stage(
        IUnitOfWork unitOfWork,
        UnitRowTransaction<LeaseKey, InMemoryLease> transaction,
        LeaseKey key,
        InMemoryLease row
    )
    {
        transaction.Stage(key, row);
        _unitStagedKeys.GetOrCreateValue(unitOfWork).Add(key);
    }

    private async ValueTask<UnitRowTransaction<LeaseKey, InMemoryLease>> _LockAsync(
        IUnitOfWork unitOfWork,
        LeaseKey key,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(unitOfWork);

        var transaction = Table.Join(unitOfWork);
        await transaction.LockAsync(key, cancellationToken).ConfigureAwait(false);

        return transaction;
    }

    private static LeaseFenceStatus _Classify(InMemoryLease? row, long generation, DateTimeOffset now)
    {
        if (row is null || row.Generation != generation)
        {
            return LeaseFenceStatus.Stale;
        }

        return row.State switch
        {
            InMemoryLeaseState.Settled => LeaseFenceStatus.Settled,
            InMemoryLeaseState.Released => LeaseFenceStatus.Released,
            InMemoryLeaseState.Abandoned => LeaseFenceStatus.Abandoned,
            InMemoryLeaseState.Revoked => LeaseFenceStatus.Revoked,
            _ when row.ExpiresAt > now => LeaseFenceStatus.Current,
            _ => LeaseFenceStatus.Expired,
        };
    }

    private static DateTimeOffset _Add(DateTimeOffset instant, TimeSpan duration)
    {
        // Saturates instead of overflowing: an expiry past the last representable instant never comes anyway.
        return duration >= DateTimeOffset.MaxValue - instant ? DateTimeOffset.MaxValue : instant + duration;
    }

    internal static string LockName(LeaseKey key)
    {
        // Length-prefixed, so no tenant, kind, and resource can run together into another key's name.
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{key.TenantId.Length}:{key.TenantId}{key.Kind.Length}:{key.Kind}{key.Resource}"
        );
    }

    #endregion

    private sealed class UnitStagedKeys
    {
        private readonly Lock _gate = new();
        private readonly HashSet<LeaseKey> _keys = [];

        public void Add(LeaseKey key)
        {
            lock (_gate)
            {
                _keys.Add(key);
            }
        }

        public LeaseKey[] Snapshot()
        {
            lock (_gate)
            {
                return [.. _keys];
            }
        }
    }

    /// <summary>The sweep's visiting order: expiry, then tenant, then resource, each compared ordinally.</summary>
    private readonly record struct LeaseCursor(DateTimeOffset ExpiresAt, string TenantId, string Resource)
        : IComparable<LeaseCursor>
    {
        public int CompareTo(LeaseCursor other)
        {
            var byExpiry = ExpiresAt.CompareTo(other.ExpiresAt);

            if (byExpiry != 0)
            {
                return byExpiry;
            }

            var byTenant = string.CompareOrdinal(TenantId, other.TenantId);

            return byTenant != 0 ? byTenant : string.CompareOrdinal(Resource, other.Resource);
        }
    }
}
