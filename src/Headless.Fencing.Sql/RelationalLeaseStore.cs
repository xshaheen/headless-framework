// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using Headless.Checks;
using Headless.Internal;
using Headless.Sql;
using Headless.UnitOfWork;

namespace Headless.Fencing;

/// <summary>
/// The relational lease store, written once against <see cref="ISqlDialect" />. Every verb that can wait on a lease
/// row first takes the row's update-intent lock and only then reads the database clock, once, in the statement that
/// decides, so a decision is never made on a clock read from before a lock wait.
/// </summary>
/// <remarks>
/// <para>
/// Renew, settle, release, and fence are one fenced transition each: a single conditional <c>UPDATE</c> whose
/// <c>WHERE</c> is the fence (this generation, active, unexpired by the database clock), so the check and the write
/// cannot disagree. A refusal is classified from the row the locking read found, never re-read.
/// </para>
/// <para>
/// A grant is the same transition with the opposite fence (no live holder) and a new generation drawn in its
/// assignment, so a generation is drawn only for a grant that applies and only after the row's lock is held. An
/// absent row is inserted by a statement that cannot raise a duplicate-key error inside a caller's transaction.
/// </para>
/// <para>
/// Autonomous verbs open their own connection at READ COMMITTED, commit before returning, and retry a transient fault
/// raised before the commit (<see cref="SqlAutonomousTransaction" />). Enlisted verbs run on the unit's connection and transaction, never commit, and never retry:
/// the failure has already rolled back the caller's transaction, so only the unit's owner can run it again. The status
/// read is the exception: one statement with no transaction (<see cref="SqlAutonomousRead" />), so it never takes
/// SQLite's write lock and pays no <c>BEGIN</c> or <c>COMMIT</c> round trip.
/// </para>
/// </remarks>
#pragma warning disable CA2100 // SQL text is rendered once from validated identifiers and dialect statements; values are parameters.
internal sealed class RelationalLeaseStore : ILeaseStore, ILeaseEnlistedGrantGuard
{
    // Each purge batch is its own short transaction so a large purge never holds many row locks at once.
    private const int _PurgeBatchSize = 1000;

    // A lost insert race means another transaction committed the row between the locking read and the insert, so the
    // next locking read finds it. Only a row purged again in that window could send the loop round once more.
    private const int _MaxGrantRounds = 5;

    // timestamptz and datetimeoffset both reach back past year 1, so a purge cutoff further back than this would
    // overflow. No lease can have ended that long ago, so clamping the age deletes exactly the same rows.
    private static readonly TimeSpan _MaxPurgeAge = TimeSpan.FromDays(700_000);

    private readonly RelationalFencingStorage _storage;
    private readonly ISqlDialect _dialect;
    private readonly FencingTable _t;
    private readonly IUnitOfWorkFactory _unitOfWorkFactory;
    private readonly TimeProvider _timeProvider;
    private readonly SupersededLeaseGenerations _superseded = new();
    private readonly string _grantSql;
    private readonly string _grantAfterSweepSql;
    private readonly string _holderLiveSql;
    private readonly string _regrantSql;
    private readonly string _regrantProgressSql;
    private readonly string _statusSql;
    private readonly string _currentSql;
    private readonly string _revokeSql;
    private readonly string _insertSql;
    private readonly string _renewSql;
    private readonly string _renewWithProgressSql;
    private readonly string _settleSql;
    private readonly string _releaseSql;
    private readonly string _fenceSql;
    private readonly string _claimFirstSql;
    private readonly string _claimAfterSql;
    private readonly string _purgeSql;
    private readonly string _snapshotColumns;
    private readonly string _kindsSql;
    private readonly ConcurrentDictionary<ListShape, string> _listSql = new();
    private readonly ConcurrentDictionary<ListShape, string> _countSql = new();

    public RelationalLeaseStore(
        RelationalFencingStorage storage,
        IUnitOfWorkFactory unitOfWorkFactory,
        TimeProvider timeProvider
    )
    {
        _storage = storage;
        _dialect = storage.Dialect;
        _t = storage.Table;
        _unitOfWorkFactory = unitOfWorkFactory;
        _timeProvider = timeProvider;

        const string now = SqlDialectTokens.Now;
        var t = _t;
        var active = FencingTable.StateLiteral(FencingTable.Active);
        var deadline = _dialect.ShiftByDuration(now, "Duration");
        var live = $"{t.State} = {active} AND {t.ExpiresAt} > {now}";
        var current = $"{t.Generation} = @Generation AND {live}";

        // Reads the row's lock and nothing else a decision needs besides its classification; the progress is not
        // read, so a renewal never ships a stored payload back. The holder is small and lets a
        // refused grant recognize its own live attempt while the row is still locked.
        var locked = _dialect.Render(
            new SqlLockedRead(t.Table, t.Key, [t.Generation, t.State, t.ExpiresAt, t.TakeoverCount, t.Holder])
        );
        // Every grant that acquires records who holds the new attempt, replacing the last attempt's holder; a grant
        // without one stores NULL.
        var grantedBy = $"{t.Holder} = @Holder";

        // Only a takeover of an expired active attempt counts one more, because a sweep already counted an abandoned
        // one and a settlement, release, or revocation reset the count. Progress is left as it is, so the new attempt can resume.
        _grantSql =
            locked
            + _dialect.Render(
                new SqlFencedTransition(
                    t.Table,
                    t.Key,
                    Fence: $"NOT ({live})",
                    Set: $"""
                    {t.Generation} = {_dialect.NextSequenceValue(t.Sequence)},
                        {t.State} = {active},
                        {t.GrantedAt} = {now},
                        {t.ExpiresAt} = {deadline},
                        {t.EndedAt} = NULL,
                        {t.TakeoverCount} = CASE WHEN {t.State} = {active} THEN {t.TakeoverCount} + 1 ELSE {t.TakeoverCount} END,
                        {grantedBy}
                    """,
                    Returning: [t.Generation, t.ExpiresAt, t.TakeoverCount, t.Progress, t.ProgressContract]
                )
            );
        // The after-sweep grant refuses any active attempt, live or expired, so an expired attempt is never replaced
        // here; only a sweep's abandonment, a revocation, or the attempt's own settlement or release ends it.
        _grantAfterSweepSql =
            locked
            + _dialect.Render(
                new SqlFencedTransition(
                    t.Table,
                    t.Key,
                    Fence: $"{t.State} <> {active}",
                    Set: $"""
                    {t.Generation} = {_dialect.NextSequenceValue(t.Sequence)},
                        {t.State} = {active},
                        {t.GrantedAt} = {now},
                        {t.ExpiresAt} = {deadline},
                        {t.EndedAt} = NULL,
                        {grantedBy}
                    """,
                    Returning: [t.Generation, t.ExpiresAt, t.TakeoverCount, t.Progress, t.ProgressContract]
                )
            );

        var byKey = string.Join(" AND ", t.Key.Select(static k => $"{k.Column} = @{k.Parameter}"));

        // Runs after the after-sweep grant's locking read refused an active row, while this transaction still holds
        // that row, so the clock it reads decides the same row the refusal saw.
        _holderLiveSql = _dialect.Render(
            new SqlClockedStatement(
                $"SELECT CASE WHEN {t.ExpiresAt} > {now} THEN 1 ELSE 0 END FROM {t.Table} WHERE {byKey};"
            )
        );

        // Runs after a grant's locking read refused an active row held by the caller's own holder tag, while this
        // transaction still holds that row: the clock decides whether the attempt is still live, and the progress is
        // what the retried grant hands back.
        _regrantSql = _dialect.Render(
            new SqlClockedStatement(
                $"SELECT CASE WHEN {t.ExpiresAt} > {now} THEN 1 ELSE 0 END, {t.Progress}, {t.ProgressContract} FROM {t.Table} WHERE {byKey};"
            )
        );

        // In Allowed mode the grant fence already proved the refused row was live on its single clock snapshot, so
        // only the progress needs to be read back for the caller's own live attempt.
        _regrantProgressSql = $"SELECT {t.Progress}, {t.ProgressContract} FROM {t.Table} WHERE {byKey};";

        // No lock and no lock hint: a status read never waits on a grant or fence another transaction holds, and on
        // SQL Server it can still wait behind an uncommitted writer when READ_COMMITTED_SNAPSHOT is off.
        _statusSql = _dialect.Render(
            new SqlClockedStatement(
                $"SELECT {t.Generation}, {t.State}, CASE WHEN {t.ExpiresAt} > {now} THEN 1 ELSE 0 END FROM {t.Table} WHERE {byKey};"
            )
            {
                ReadsOneRow = true,
            }
        );

        // Every column an operator view of one attempt needs, in the order _ReadSnapshotAsync reads them. The progress
        // is reduced to its size in the database, so its bytes never leave it.
        _snapshotColumns =
            $"{t.TenantId}, {t.Kind}, {t.Resource}, {t.Generation}, {t.State}, {t.GrantedAt}, {t.ExpiresAt}, "
            + $"CASE WHEN {t.ExpiresAt} > {now} THEN 1 ELSE 0 END, {t.EndedAt}, {t.TakeoverCount}, {t.Holder}, "
            + $"{storage.ReadDialect.ByteLength(t.Progress)}, {t.ProgressContract}";

        // The same lockless one-statement read as the status read, returning the whole attempt the row describes.
        _currentSql = _dialect.Render(
            new SqlClockedStatement($"SELECT {_snapshotColumns} FROM {t.Table} WHERE {byKey};") { ReadsOneRow = true }
        );

        // Reads no clock, so it needs no clocked rendering. The key collations make the order ordinal.
        _kindsSql = $"SELECT DISTINCT {t.Kind} FROM {_dialect.ReadWithoutWaiting(t.Table)} ORDER BY {t.Kind};";

        _insertSql = _dialect.Render(
            new SqlInsertIfAbsent(
                t.Table,
                t.Key,
                [t.Generation, t.State, t.GrantedAt, t.ExpiresAt, t.EndedAt, t.Holder],
                [_dialect.NextSequenceValue(t.Sequence), active, now, deadline, "NULL", "@Holder"],
                [t.Generation, t.ExpiresAt]
            )
        );
        _renewSql = locked + _Transition(current, $"{t.ExpiresAt} = {deadline}");
        // Progress rides in the renewal's own fenced write, so it lands only when the renewal does.
        _renewWithProgressSql =
            locked
            + _Transition(
                current,
                $"{t.ExpiresAt} = {deadline}, {t.Progress} = @Progress, {t.ProgressContract} = @ProgressContract"
            );
        _settleSql = locked + _Transition(current, _EndSet(FencingTable.Settled));
        _releaseSql = locked + _Transition(current, _EndSet(FencingTable.Released));
        // Revoke ends whatever attempt is active, live or expired, by key alone: the caller never held its generation.
        // Its own state tells the attempt's holder that someone else ended it, so a settle or release is refused.
        _revokeSql = locked + _Transition($"{t.State} = {active}", _EndSet(FencingTable.Revoked));
        _fenceSql = locked + _Transition(current, set: null);

        _claimFirstSql = _dialect.Render(_Claim(withCursor: false));
        _claimAfterSql = _dialect.Render(_Claim(withCursor: true));
        _purgeSql = _dialect.Render(
            new SqlDeleteBatch(
                t.Table,
                t.KeyColumns,
                $"{t.Kind} = @Kind AND {t.State} <> {active} AND {t.EndedAt} <= {_dialect.ShiftByDuration(now, "OlderThan", subtract: true)}",
                "BatchSize"
            )
            {
                Seek = true,
            }
        );
    }

    #region Owned units and enlistment

    public ValueTask<IUnitOfWork> BeginOwnedUnitAsync(CancellationToken cancellationToken = default)
    {
        // The unit commits on its own, so its connection must not open inside the caller's TransactionScope.
        return AmbientTransaction.RunSuppressedValueTaskAsync((self: this, cancellationToken), static state =>
            state.self._BeginOwnedUnitCoreAsync(state.cancellationToken)
        );
    }

    private async ValueTask<IUnitOfWork> _BeginOwnedUnitCoreAsync(CancellationToken cancellationToken)
    {
        var connection = _storage.CreateConnection();

        try
        {
            return await _storage
                .BeginOwnedUnit(_unitOfWorkFactory, connection, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);

            throw;
        }
    }

    public void ValidateEnlistment(IUnitOfWork unitOfWork)
    {
        var (connection, _) = _RequireLive(unitOfWork);

        RelationalEnlistment.RequireSameDatabase(
            unitOfWork,
            _storage,
            static storage => storage.CreateConnection(),
            connection,
            _storage.PackageName,
            UnitOfWorkLeasesFeature.Operation
        );
    }

    public void ValidateEnlistedGrant(IUnitOfWork unitOfWork)
    {
        // No unit is exempt, not even one this store began: the expired-lease sweep hands its own unit to caller code
        // that may grant and then roll back, which would let the store draw the same generation again.
        if (_storage.EnlistedGrantRefusal is { } reason)
        {
            throw new NotSupportedException(reason);
        }
    }

    #endregion

    #region Grant

    public ValueTask<LeaseGrantResult> GrantAsync(
        LeaseKey key,
        TimeSpan duration,
        LeaseGrantOptions options,
        CancellationToken cancellationToken = default
    )
    {
        return _RunAutonomousAsync(
            "fencing.grant",
            (connection, transaction, ct) => _GrantAsync(connection, transaction, key, duration, options, ct),
            cancellationToken
        );
    }

    public async ValueTask<LeaseGrantResult> GrantEnlistedAsync(
        IUnitOfWork unitOfWork,
        LeaseKey key,
        TimeSpan duration,
        LeaseGrantOptions options,
        CancellationToken cancellationToken = default
    )
    {
        // Re-checked here rather than trusted from validation: the caller may have ended the transaction or closed the
        // connection in between, and a statement on either would fail with a less useful message or run outside it.
        var (connection, transaction) = _RequireLive(Argument.IsNotNull(unitOfWork));

        return await _GrantAsync(connection, transaction, key, duration, options, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<LeaseGrantResult> _GrantAsync(
        DbConnection connection,
        DbTransaction transaction,
        LeaseKey key,
        TimeSpan duration,
        LeaseGrantOptions options,
        CancellationToken cancellationToken
    )
    {
        var afterSweep = options.Takeover == LeaseTakeover.AfterSweep;

        for (var round = 1; round <= _MaxGrantRounds; round++)
        {
            SqlFenced<LeaseRow, GrantedRow> granted;

            await using (
                var command = _Command(afterSweep ? _grantAfterSweepSql : _grantSql, connection, transaction, key)
            )
            {
                _dialect.AddDuration(command, "Duration", duration);
                _AddGrantedBy(command, options);
                granted = await _ExecuteAsync(command, lockedRead: true, _ReadGrantedAsync, cancellationToken)
                    .ConfigureAwait(false);
            }

            var decided = granted.Match(
                accepted: (row, before) =>
                    before!.State == FencingTable.Active
                        ? LeaseGrantResult.Takeover(
                            key.ToLease(row.Generation),
                            row.ExpiresAt,
                            before.Generation,
                            row.TakeoverCount,
                            row.Progress
                        )
                        : LeaseGrantResult.Granted(
                            key.ToLease(row.Generation),
                            row.ExpiresAt,
                            row.TakeoverCount,
                            row.Progress
                        ),
                // The fence refuses only a live holder; with no row at all there is nothing to refuse, so insert.
                rejected: before =>
                    before is null
                        ? null
                        : LeaseGrantResult.Held(before.Generation, before.ExpiresAt, before.TakeoverCount)
            );

            if (
                decided is { Status: LeaseGrantStatus.Held }
                && options.Holder is not null
                && string.Equals(granted.Before?.Holder, options.Holder, StringComparison.Ordinal)
            )
            {
                if (!afterSweep)
                {
                    // In Allowed mode the fence refused only a live attempt on its single clock snapshot; hand the
                    // caller's own attempt back with its progress without re-reading the clock.
                    return await _RegrantLiveAsync(connection, transaction, key, granted.Before!, cancellationToken)
                        .ConfigureAwait(false);
                }

                // In AfterSweep mode the fence refuses both live and expired active attempts: judge liveness once
                // while the row is still locked and hand back either the live attempt or Expired.
                var regranted = await _RegrantAsync(connection, transaction, key, granted.Before!, cancellationToken)
                    .ConfigureAwait(false);

                return regranted
                    ?? LeaseGrantResult.Expired(
                        decided.HolderGeneration!.Value,
                        decided.ExpiresAt,
                        decided.TakeoverCount
                    );
            }

            if (decided is { Status: LeaseGrantStatus.Held } && afterSweep)
            {
                // The after-sweep fence refuses an expired attempt as well as a live one; tell them apart on the
                // database clock while the row is still locked.
                decided = await _IsHolderLiveAsync(connection, transaction, key, cancellationToken)
                    .ConfigureAwait(false)
                    ? decided
                    : LeaseGrantResult.Expired(
                        decided.HolderGeneration!.Value,
                        decided.ExpiresAt,
                        decided.TakeoverCount
                    );
            }

            if (decided is not null)
            {
                return decided;
            }

            await using var insert = _Command(_insertSql, connection, transaction, key);
            _dialect.AddDuration(insert, "Duration", duration);
            _AddGrantedBy(insert, options);
            var inserted = await _ExecuteAsync(insert, lockedRead: false, _ReadInsertedAsync, cancellationToken)
                .ConfigureAwait(false);

            // Not inserted: another transaction committed the row after the locking read; the next round finds it.
            var result = inserted.Match<LeaseGrantResult?>(
                accepted: (row, _) => LeaseGrantResult.Granted(key.ToLease(row.Generation), row.ExpiresAt),
                rejected: static _ => null
            );

            if (result is not null)
            {
                return result;
            }
        }

        throw new InvalidOperationException(
            $"The lease '{key.Kind}/{key.Resource}' changed between every locking read and insert for "
                + $"{_MaxGrantRounds} rounds; the grant gave up instead of looping."
        );
    }

    private void _AddGrantedBy(DbCommand command, LeaseGrantOptions options)
    {
        _dialect.AddParameter(
            command,
            "Holder",
            SqlColumnType.Text(FencingFieldLimits.HolderMaxLength),
            options.Holder
        );
    }

    private async Task<LeaseGrantResult> _RegrantLiveAsync(
        DbConnection connection,
        DbTransaction transaction,
        LeaseKey key,
        LeaseRow before,
        CancellationToken cancellationToken
    )
    {
        await using var command = _Command(_regrantProgressSql, connection, transaction, key);
        await using var reader = await _ReaderAsync(command, cancellationToken).ConfigureAwait(false);

        LeaseProgress? progress = null;

        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            progress = await _ReadProgressAsync(reader, 0, cancellationToken).ConfigureAwait(false);
        }

        return LeaseGrantResult.Granted(
            key.ToLease(before.Generation),
            before.ExpiresAt,
            before.TakeoverCount,
            progress
        );
    }

    private async Task<LeaseGrantResult?> _RegrantAsync(
        DbConnection connection,
        DbTransaction transaction,
        LeaseKey key,
        LeaseRow before,
        CancellationToken cancellationToken
    )
    {
        await using var command = _Command(_regrantSql, connection, transaction, key);
        await using var reader = await _ReaderAsync(command, cancellationToken).ConfigureAwait(false);

        // The refused row is locked by this transaction, so it is still there to read. An attempt that expired
        // since the refusal is not handed back; the grant answers as it would for any other holder.
        if (
            !await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            || Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture) != 1
        )
        {
            return null;
        }

        var progress = await _ReadProgressAsync(reader, 1, cancellationToken).ConfigureAwait(false);

        return LeaseGrantResult.Granted(
            key.ToLease(before.Generation),
            before.ExpiresAt,
            before.TakeoverCount,
            progress
        );
    }

    #endregion

    #region Renew, settle, release, fence

    public ValueTask<LeaseRenewalResult> RenewAsync(
        LeaseKey key,
        long generation,
        TimeSpan duration,
        LeaseProgress? progress,
        CancellationToken cancellationToken = default
    )
    {
        return _RunAutonomousAsync(
            "fencing.renew",
            (connection, transaction, ct) =>
                _RenewAsync(connection, transaction, key, generation, duration, progress, ct),
            cancellationToken
        );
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
        var (connection, transaction) = _RequireLive(Argument.IsNotNull(unitOfWork));

        return await _RenewAsync(connection, transaction, key, generation, duration, progress, cancellationToken)
            .ConfigureAwait(false);
    }

    public ValueTask<LeaseSettlementStatus> SettleAsync(
        LeaseKey key,
        long generation,
        CancellationToken cancellationToken = default
    )
    {
        return _RunAutonomousAsync(
            "fencing.settle",
            (connection, transaction, ct) =>
                _EndAsync(connection, transaction, _settleSql, LeaseSettlementStatus.Settled, key, generation, ct),
            cancellationToken
        );
    }

    public async ValueTask<LeaseSettlementStatus> SettleEnlistedAsync(
        IUnitOfWork unitOfWork,
        LeaseKey key,
        long generation,
        CancellationToken cancellationToken = default
    )
    {
        var (connection, transaction) = _RequireLive(Argument.IsNotNull(unitOfWork));

        return await _EndAsync(
                connection,
                transaction,
                _settleSql,
                LeaseSettlementStatus.Settled,
                key,
                generation,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public ValueTask<LeaseSettlementStatus> ReleaseAsync(
        LeaseKey key,
        long generation,
        CancellationToken cancellationToken = default
    )
    {
        return _RunAutonomousAsync(
            "fencing.release",
            (connection, transaction, ct) =>
                _EndAsync(connection, transaction, _releaseSql, LeaseSettlementStatus.Released, key, generation, ct),
            cancellationToken
        );
    }

    public async ValueTask<LeaseSettlementStatus> ReleaseEnlistedAsync(
        IUnitOfWork unitOfWork,
        LeaseKey key,
        long generation,
        CancellationToken cancellationToken = default
    )
    {
        var (connection, transaction) = _RequireLive(Argument.IsNotNull(unitOfWork));

        return await _EndAsync(
                connection,
                transaction,
                _releaseSql,
                LeaseSettlementStatus.Released,
                key,
                generation,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async ValueTask<LeaseFenceStatus> FenceEnlistedAsync(
        IUnitOfWork unitOfWork,
        LeaseKey key,
        long generation,
        CancellationToken cancellationToken = default
    )
    {
        var (connection, transaction) = _RequireLive(Argument.IsNotNull(unitOfWork));

        await using var command = _Command(_fenceSql, connection, transaction, key);
        _dialect.AddParameter(command, "Generation", SqlColumnType.Int64, generation);
        var fenced = await _ExecuteAsync(
                command,
                lockedRead: true,
                static (_, _) => ValueTask.FromResult(true),
                cancellationToken
            )
            .ConfigureAwait(false);

        return fenced.Match(
            accepted: static (_, _) => LeaseFenceStatus.Current,
            rejected: before => _Rejection(key, before, generation)
        );
    }

    private async Task<LeaseRenewalResult> _RenewAsync(
        DbConnection connection,
        DbTransaction transaction,
        LeaseKey key,
        long generation,
        TimeSpan duration,
        LeaseProgress? progress,
        CancellationToken cancellationToken
    )
    {
        await using var command = _Command(
            progress is null ? _renewSql : _renewWithProgressSql,
            connection,
            transaction,
            key
        );
        _dialect.AddParameter(command, "Generation", SqlColumnType.Int64, generation);
        _dialect.AddDuration(command, "Duration", duration);

        if (progress is not null)
        {
            _dialect.AddParameter(command, "Progress", SqlColumnType.Binary, progress.Payload);
            _dialect.AddParameter(
                command,
                "ProgressContract",
                SqlColumnType.Text(FencingFieldLimits.ProgressContractMaxLength),
                progress.Contract
            );
        }

        var renewed = await _ExecuteAsync(command, lockedRead: true, _ReadExpiryAsync, cancellationToken)
            .ConfigureAwait(false);

        return renewed.Match(
            accepted: static (expiresAt, _) => new LeaseRenewalResult(LeaseRenewalStatus.Renewed, expiresAt),
            rejected: before =>
                _Rejection(key, before, generation) switch
                {
                    LeaseFenceStatus.Expired => new LeaseRenewalResult(LeaseRenewalStatus.Expired, before!.ExpiresAt),
                    LeaseFenceStatus.Settled => new LeaseRenewalResult(LeaseRenewalStatus.Settled, ExpiresAt: null),
                    LeaseFenceStatus.Released => new LeaseRenewalResult(LeaseRenewalStatus.Released, ExpiresAt: null),
                    LeaseFenceStatus.Abandoned => new LeaseRenewalResult(LeaseRenewalStatus.Abandoned, ExpiresAt: null),
                    LeaseFenceStatus.Revoked => new LeaseRenewalResult(LeaseRenewalStatus.Revoked, ExpiresAt: null),
                    _ => new LeaseRenewalResult(LeaseRenewalStatus.Stale, ExpiresAt: null),
                }
        );
    }

    private async Task<LeaseSettlementStatus> _EndAsync(
        DbConnection connection,
        DbTransaction transaction,
        string sql,
        LeaseSettlementStatus success,
        LeaseKey key,
        long generation,
        CancellationToken cancellationToken
    )
    {
        await using var command = _Command(sql, connection, transaction, key);
        _dialect.AddParameter(command, "Generation", SqlColumnType.Int64, generation);
        var ended = await _ExecuteAsync(command, lockedRead: true, _ReadExpiryAsync, cancellationToken)
            .ConfigureAwait(false);

        // A settled or released row at this generation reports its state whichever verb asked, so a retried settlement
        // reports success and a release after a settlement reports that the attempt settled. A revoked row is never
        // success: the attempt did not end it.
        return ended.Match(
            accepted: (_, _) => success,
            rejected: before =>
                _Rejection(key, before, generation) switch
                {
                    LeaseFenceStatus.Settled => LeaseSettlementStatus.Settled,
                    LeaseFenceStatus.Released => LeaseSettlementStatus.Released,
                    LeaseFenceStatus.Abandoned => LeaseSettlementStatus.Abandoned,
                    LeaseFenceStatus.Revoked => LeaseSettlementStatus.Revoked,
                    LeaseFenceStatus.Expired => LeaseSettlementStatus.Expired,
                    _ => LeaseSettlementStatus.Stale,
                }
        );
    }

    #endregion

    #region Status

    public ValueTask<LeaseFenceStatus> GetStatusAsync(
        LeaseKey key,
        long generation,
        CancellationToken cancellationToken = default
    )
    {
        if (_superseded.Contains(key, generation))
        {
            return ValueTask.FromResult(LeaseFenceStatus.Stale);
        }

        // One statement with no transaction: it reads the row as one consistent view either way, and skipping the
        // BEGIN and COMMIT round trips keeps a per-request liveness check close to the cost of a primary-key read.
        return SqlAutonomousRead.RunAsync(
            "fencing.status",
            _storage.CreateConnection,
            (connection, ct) => _ReadStatusAsync(connection, transaction: null, key, generation, ct),
            _timeProvider,
            cancellationToken
        );
    }

    public async ValueTask<LeaseFenceStatus> GetStatusAsync(
        LeaseKey key,
        long generation,
        DbConnection connection,
        DbTransaction? transaction,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(connection);
        _RequireCallerConnection(connection, transaction);

        if (transaction is null && _superseded.Contains(key, generation))
        {
            return LeaseFenceStatus.Stale;
        }

        // The caller owns the connection, so it gets it back in the state it passed: opened here only for this read.
        var openedHere = connection.State != ConnectionState.Open;

        if (openedHere)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            return await _ReadStatusAsync(connection, transaction, key, generation, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            if (openedHere)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<LeaseFenceStatus> _ReadStatusAsync(
        DbConnection connection,
        DbTransaction? transaction,
        LeaseKey key,
        long generation,
        CancellationToken cancellationToken
    )
    {
        await using var command = _Command(_statusSql, connection, transaction, key);
        await using var reader = await _ReaderAsync(command, cancellationToken).ConfigureAwait(false);

        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            // Not remembered: an absent row is a purged lease, but also a grant whose transaction has not committed.
            return LeaseFenceStatus.Stale;
        }

        var row = new LeaseRow(
            reader.GetInt64(0),
            reader.GetInt16(1),
            ExpiresAt: default,
            TakeoverCount: 0,
            Holder: null
        );
        var live = Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture) == 1;

        if (row.Generation == generation && row.State == FencingTable.Active && live)
        {
            return LeaseFenceStatus.Current;
        }

        // A higher generation on the row means a later grant replaced this one, and generations only grow, so this
        // generation can never be current again. A lower one may be a grant still uncommitted, so it is not remembered.
        // Only committed reads (no caller transaction) populate the process-wide cache: an uncommitted higher
        // generation read inside an open transaction may roll back and leave this generation live again.
        if (transaction is null && row.Generation > generation)
        {
            _superseded.Add(key, generation);
        }

        return _Rejection(key, row, generation);
    }

    public ValueTask<LeaseSnapshot?> GetCurrentAsync(LeaseKey key, CancellationToken cancellationToken = default)
    {
        return SqlAutonomousRead.RunAsync(
            "fencing.current",
            _storage.CreateConnection,
            (connection, ct) => _ReadCurrentAsync(connection, transaction: null, key, ct),
            _timeProvider,
            cancellationToken
        );
    }

    public async ValueTask<LeaseSnapshot?> GetCurrentAsync(
        LeaseKey key,
        DbConnection connection,
        DbTransaction? transaction,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(connection);
        _RequireCallerConnection(connection, transaction);

        // The caller owns the connection, so it gets it back in the state it passed: opened here only for this read.
        var openedHere = connection.State != ConnectionState.Open;

        if (openedHere)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            return await _ReadCurrentAsync(connection, transaction, key, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (openedHere)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<LeaseSnapshot?> _ReadCurrentAsync(
        DbConnection connection,
        DbTransaction? transaction,
        LeaseKey key,
        CancellationToken cancellationToken
    )
    {
        await using var command = _Command(_currentSql, connection, transaction, key);
        await using var reader = await _ReaderAsync(command, cancellationToken).ConfigureAwait(false);

        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? await _ReadSnapshotAsync(reader, cancellationToken).ConfigureAwait(false)
            : null;
    }

    /// <summary>Reads one row of <see cref="_snapshotColumns" /> as the attempt it holds.</summary>
    private static async ValueTask<LeaseSnapshot> _ReadSnapshotAsync(
        DbDataReader reader,
        CancellationToken cancellationToken
    )
    {
        var key = new LeaseKey(reader.GetString(0), reader.GetString(1), reader.GetString(2));
        var generation = reader.GetInt64(3);
        var state = Convert.ToInt16(reader.GetValue(4), CultureInfo.InvariantCulture);
        var grantedAt = await reader.GetFieldValueAsync<DateTimeOffset>(5, cancellationToken).ConfigureAwait(false);
        var expiresAt = await reader.GetFieldValueAsync<DateTimeOffset>(6, cancellationToken).ConfigureAwait(false);
        var live = Convert.ToInt32(reader.GetValue(7), CultureInfo.InvariantCulture) == 1;
        DateTimeOffset? endedAt = await reader.IsDBNullAsync(8, cancellationToken).ConfigureAwait(false)
            ? null
            : await reader.GetFieldValueAsync<DateTimeOffset>(8, cancellationToken).ConfigureAwait(false);
        var takeoverCount = reader.GetInt32(9);
        var holder = await reader.IsDBNullAsync(10, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(10);
        int? progressSize = await reader.IsDBNullAsync(11, cancellationToken).ConfigureAwait(false)
            ? null
            : Convert.ToInt32(reader.GetValue(11), CultureInfo.InvariantCulture);
        var progressContract = await reader.IsDBNullAsync(12, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(12);

        // The row's own generation is judged, so the answer is never stale.
        var row = new LeaseRow(generation, state, expiresAt, takeoverCount, holder);
        var status = state == FencingTable.Active && live ? LeaseFenceStatus.Current : _Rejection(key, row, generation);

        return new LeaseSnapshot
        {
            Lease = key.ToLease(generation),
            Status = status,
            ExpiresAt = expiresAt,
            Holder = holder,
            TakeoverCount = takeoverCount,
            GrantedAt = grantedAt,
            EndedAt = endedAt,
            ProgressSizeBytes = progressSize,
            ProgressContract = progressContract,
        };
    }

    private void _RequireCallerConnection(DbConnection connection, DbTransaction? transaction)
    {
        if (!_dialect.ConnectionType.IsInstanceOfType(connection))
        {
            throw new InvalidOperationException(
                $"{_storage.PackageName} reads lease status only on a {_dialect.ConnectionType.Name}, but the caller "
                    + $"passed a '{connection.GetType().FullName}'."
            );
        }

        if (
            transaction is not null
            && (
                !_dialect.TransactionType.IsInstanceOfType(transaction)
                || !ReferenceEquals(transaction.Connection, connection)
            )
        )
        {
            throw new InvalidOperationException(
                "The transaction is not an open transaction on the connection passed with it, so the status read "
                    + "would run outside it."
            );
        }

        using var configured = _storage.CreateConnection();
        RelationalEnlistment.RequireSameDatabase(configured, connection, _storage.PackageName, "lease status");
    }

    private async Task<bool> _IsHolderLiveAsync(
        DbConnection connection,
        DbTransaction transaction,
        LeaseKey key,
        CancellationToken cancellationToken
    )
    {
        await using var command = _Command(_holderLiveSql, connection, transaction, key);
        await using var reader = await _ReaderAsync(command, cancellationToken).ConfigureAwait(false);

        // The refused row is locked by this transaction, so it is still there to read.
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            && Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture) == 1;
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

        var sql = _listSql.GetOrAdd(_ShapeOf(filter, after is not null), _RenderList);

        return SqlAutonomousRead.RunAsync(
            "fencing.list",
            _storage.CreateConnection,
            async (connection, ct) =>
            {
                await using var command = _Command(sql, connection, transaction: null);
                _AddFilter(command, filter);
                _dialect.AddParameter(command, "Limit", SqlColumnType.Int32, limit);

                if (after is { } cursor)
                {
                    _dialect.AddParameter(
                        command,
                        "AfterTenantId",
                        SqlColumnType.KeyText(FencingFieldLimits.TenantIdMaxLength),
                        cursor.TenantId
                    );
                    _dialect.AddParameter(
                        command,
                        "AfterKind",
                        SqlColumnType.KeyText(FencingFieldLimits.KindMaxLength),
                        cursor.Kind
                    );
                    _dialect.AddParameter(
                        command,
                        "AfterResource",
                        SqlColumnType.KeyText(FencingFieldLimits.ResourceMaxLength),
                        cursor.Resource
                    );
                }

                await using var reader = await _ReaderAsync(command, ct).ConfigureAwait(false);
                var rows = new List<LeaseSnapshot>();

                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    rows.Add(await _ReadSnapshotAsync(reader, ct).ConfigureAwait(false));
                }

                return (IReadOnlyList<LeaseSnapshot>)rows;
            },
            _timeProvider,
            cancellationToken
        );
    }

    public ValueTask<FencedLeaseCounts> CountAsync(
        LeaseListFilter filter,
        int cap,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(filter);
        // The statement reads one row past the cap, so the cap must leave room for it.
        Argument.IsInclusiveBetween(cap, 1, int.MaxValue - 1);

        var sql = _countSql.GetOrAdd(_ShapeOf(filter, after: false), _RenderCount);

        return SqlAutonomousRead.RunAsync(
            "fencing.count",
            _storage.CreateConnection,
            async (connection, ct) =>
            {
                await using var command = _Command(sql, connection, transaction: null);
                _AddFilter(command, filter);
                // One row past the cap proves the count is capped.
                _dialect.AddParameter(command, "Cap", SqlColumnType.Int32, cap + 1);

                await using var reader = await _ReaderAsync(command, ct).ConfigureAwait(false);
                await reader.ReadAsync(ct).ConfigureAwait(false);

                return new FencedLeaseCounts(
                    LeaseCount.Of(Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture), cap),
                    LeaseCount.Of(Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture), cap),
                    LeaseCount.Of(Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture), cap)
                );
            },
            _timeProvider,
            cancellationToken
        );
    }

    public ValueTask<IReadOnlyList<string>> ListKindsAsync(CancellationToken cancellationToken = default)
    {
        return SqlAutonomousRead.RunAsync(
            "fencing.kinds",
            _storage.CreateConnection,
            async (connection, ct) =>
            {
                await using var command = _Command(_kindsSql, connection, transaction: null);
                await using var reader = await _ReaderAsync(command, ct).ConfigureAwait(false);
                var kinds = new List<string>();

                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    kinds.Add(reader.GetString(0));
                }

                return (IReadOnlyList<string>)kinds;
            },
            _timeProvider,
            cancellationToken
        );
    }

    private static ListShape _ShapeOf(LeaseListFilter filter, bool after)
    {
        return new ListShape(
            filter.TenantId is not null,
            filter.Kind is not null,
            filter.ResourcePrefix is not null,
            filter.State,
            after
        );
    }

    private string _RenderList(ListShape shape)
    {
        var t = _t;
        var conditions = _FilterConditions(shape);

        if (_StateCondition(shape.State) is { } state)
        {
            conditions.Add(state);
        }

        if (shape.After)
        {
            conditions.Add(_dialect.KeysetAfter(t.KeyColumns, ["AfterTenantId", "AfterKind", "AfterResource"]));
        }

        // The primary key orders the page, so a keyset position stays valid under any filter.
        return _dialect.Render(
            new SqlClockedStatement(
                $"SELECT {_snapshotColumns} FROM {_dialect.ReadWithoutWaiting(t.Table)}{_Where(conditions)} "
                    + $"ORDER BY {string.Join(", ", t.KeyColumns)} {_dialect.Limit("Limit")};"
            )
        );
    }

    private string _RenderCount(ListShape shape)
    {
        var t = _t;

        // Each state is counted by its own capped subquery, so one capped state never hides another's exact count,
        // and all three judge expiry by the one clock read the statement makes. The subquery stops after cap + 1
        // matching rows, but a rare state can still make the database scan many rows of the others to find them.
        string count(FencedLeaseStateFilter state, string name)
        {
            if (shape.State != FencedLeaseStateFilter.All && shape.State != state)
            {
                return "0";
            }

            var conditions = _FilterConditions(shape);
            conditions.Add(_StateCondition(state)!);

            var rows = _storage.ReadDialect.FirstRows(
                $"FROM {_dialect.ReadWithoutWaiting(t.Table)}{_Where(conditions)}",
                "Cap"
            );

            return $"(SELECT COUNT(*) FROM ({rows}) AS {name})";
        }

        return _dialect.Render(
            new SqlClockedStatement(
                $"SELECT {count(FencedLeaseStateFilter.Live, "live_rows")}, "
                    + $"{count(FencedLeaseStateFilter.Expired, "expired_rows")}, "
                    + $"{count(FencedLeaseStateFilter.Ended, "ended_rows")};"
            )
        );
    }

    private List<string> _FilterConditions(ListShape shape)
    {
        var t = _t;
        var conditions = new List<string>();

        if (shape.Tenant)
        {
            conditions.Add($"{t.TenantId} = @TenantId");
        }

        if (shape.Kind)
        {
            conditions.Add($"{t.Kind} = @Kind");
        }

        if (shape.Prefix)
        {
            conditions.Add(_storage.ReadDialect.StartsWith(t.Resource, "ResourcePrefix"));
        }

        return conditions;
    }

    private static string _Where(List<string> conditions)
    {
        return conditions.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", conditions);
    }

    private string? _StateCondition(FencedLeaseStateFilter state)
    {
        var t = _t;
        var active = FencingTable.StateLiteral(FencingTable.Active);
        const string now = SqlDialectTokens.Now;

        return state switch
        {
            FencedLeaseStateFilter.Live => $"({t.State} = {active} AND {t.ExpiresAt} > {now})",
            FencedLeaseStateFilter.Expired => $"({t.State} = {active} AND {t.ExpiresAt} <= {now})",
            FencedLeaseStateFilter.Ended => $"{t.State} <> {active}",
            _ => null,
        };
    }

    private void _AddFilter(DbCommand command, LeaseListFilter filter)
    {
        if (filter.TenantId is not null)
        {
            _dialect.AddParameter(
                command,
                "TenantId",
                SqlColumnType.KeyText(FencingFieldLimits.TenantIdMaxLength),
                filter.TenantId
            );
        }

        if (filter.Kind is not null)
        {
            _dialect.AddParameter(
                command,
                "Kind",
                SqlColumnType.KeyText(FencingFieldLimits.KindMaxLength),
                filter.Kind
            );
        }

        if (filter.ResourcePrefix is not null)
        {
            var prefix = _storage.ReadDialect.PrefixValue(filter.ResourcePrefix);
            // An escaped SQL Server pattern can be longer than the column, so it binds unsized past that.
            _dialect.AddParameter(
                command,
                "ResourcePrefix",
                SqlColumnType.LookupText(FencingFieldLimits.ResourceMaxLength, prefix),
                prefix
            );
        }
    }

    #endregion

    #region Revoke

    public ValueTask<FencedLease?> RevokeAsync(LeaseKey key, CancellationToken cancellationToken = default)
    {
        return _RunAutonomousAsync(
            "fencing.revoke",
            async (connection, transaction, ct) =>
            {
                await using var command = _Command(_revokeSql, connection, transaction, key);
                var revoked = await _ExecuteAsync(
                        command,
                        lockedRead: true,
                        static (_, _) => ValueTask.FromResult(true),
                        ct
                    )
                    .ConfigureAwait(false);

                // The fence is the active state alone, so an accepted transition ended the generation it locked.
                return revoked.Match<FencedLease?>(
                    accepted: (_, before) => key.ToLease(before!.Generation),
                    rejected: static _ => null
                );
            },
            cancellationToken
        );
    }

    #endregion

    #region Sweep and purge

    public async ValueTask<ExpiredLease?> ClaimExpiredEnlistedAsync(
        IUnitOfWork unitOfWork,
        string kind,
        ExpiredLease? after,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(kind);
        var (connection, transaction) = _RequireLive(Argument.IsNotNull(unitOfWork));

        await using var command = _Command(after is null ? _claimFirstSql : _claimAfterSql, connection, transaction);
        _dialect.AddParameter(command, "Kind", SqlColumnType.KeyText(FencingFieldLimits.KindMaxLength), kind);

        if (after is not null)
        {
            _dialect.AddParameter(command, "AfterExpiresAt", SqlColumnType.Timestamp, after.ExpiresAt);
            _dialect.AddParameter(
                command,
                "AfterTenantId",
                SqlColumnType.KeyText(FencingFieldLimits.TenantIdMaxLength),
                after.TenantId ?? string.Empty
            );
            _dialect.AddParameter(
                command,
                "AfterResource",
                SqlColumnType.KeyText(FencingFieldLimits.ResourceMaxLength),
                after.Resource
            );
        }

        await using var reader = await _ReaderAsync(command, cancellationToken).ConfigureAwait(false);

        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var key = new LeaseKey(reader.GetString(0), kind, reader.GetString(1));
        var expiresAt = await reader.GetFieldValueAsync<DateTimeOffset>(3, cancellationToken).ConfigureAwait(false);
        var progress = await _ReadProgressAsync(reader, 5, cancellationToken).ConfigureAwait(false);

        return key.ToExpiredLease(reader.GetInt64(2), expiresAt, reader.GetInt32(4), progress);
    }

    public async ValueTask<int> PurgeAsync(
        string kind,
        TimeSpan olderThan,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(kind);
        Argument.IsPositiveOrZero(olderThan);

        var total = 0;

        while (true)
        {
            var deleted = await PurgeBatchAsync(kind, olderThan, _PurgeBatchSize, cancellationToken)
                .ConfigureAwait(false);
            total += deleted;

            if (deleted < _PurgeBatchSize)
            {
                return total;
            }
        }
    }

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

        var age = olderThan > _MaxPurgeAge ? _MaxPurgeAge : olderThan;

        return _RunAutonomousAsync(
            "fencing.purge",
            async (connection, transaction, ct) =>
            {
                await using var command = _Command(_purgeSql, connection, transaction);
                _dialect.AddParameter(command, "Kind", SqlColumnType.KeyText(FencingFieldLimits.KindMaxLength), kind);
                _dialect.AddParameter(command, "BatchSize", SqlColumnType.Int32, batchSize);
                _dialect.AddDuration(command, "OlderThan", age);

                return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    #endregion

    #region Helpers

    private string _Transition(string fence, string? set)
    {
        return _dialect.Render(new SqlFencedTransition(_t.Table, _t.Key, fence, set, [_t.ExpiresAt]));
    }

    private string _EndSet(short state)
    {
        // An ended attempt's progress and takeover count belong to work that is finished, so the next grant starts
        // clean.
        return $"""
            {_t.State} = {FencingTable.StateLiteral(state)},
                {_t.EndedAt} = {SqlDialectTokens.Now},
                {_t.TakeoverCount} = 0,
                {_t.Progress} = NULL,
                {_t.ProgressContract} = NULL
            """;
    }

    private SqlClaimNext _Claim(bool withCursor)
    {
        // Skipping locked rows passes over a lease another sweeper is claiming or a fence is holding, so concurrent
        // sweepers never hand one lease to two handlers and never wait on each other. The keyset cursor walks the
        // active expiry index; a lease the caller already visited is behind it, so a lease whose handler threw is left
        // for a later call. Abandoning counts one takeover and keeps the progress, so the next grant resumes it.
        var t = _t;
        var order = new[] { t.ExpiresAt, t.TenantId, t.Resource };
        var cursor = withCursor
            ? " AND " + _dialect.KeysetAfter(order, ["AfterExpiresAt", "AfterTenantId", "AfterResource"])
            : string.Empty;

        return new SqlClaimNext(
            t.Table,
            t.KeyColumns,
            $"{t.Kind} = @Kind AND {t.State} = {FencingTable.StateLiteral(FencingTable.Active)} AND {t.ExpiresAt} <= {SqlDialectTokens.Now}{cursor}",
            order,
            $"""
            {t.State} = {FencingTable.StateLiteral(FencingTable.Abandoned)},
                {t.EndedAt} = {SqlDialectTokens.Now},
                {t.TakeoverCount} = {t.TakeoverCount} + 1
            """,
            [t.TenantId, t.Resource, t.Generation, t.ExpiresAt, t.TakeoverCount, t.Progress, t.ProgressContract]
        );
    }

    private ValueTask<T> _RunAutonomousAsync<T>(
        string operation,
        Func<DbConnection, DbTransaction, CancellationToken, Task<T>> body,
        CancellationToken cancellationToken
    )
    {
        return SqlAutonomousTransaction.RunAsync(
            operation,
            _storage.CreateConnection,
            body,
            _timeProvider,
            cancellationToken
        );
    }

    private DbCommand _Command(string sql, DbConnection connection, DbTransaction? transaction, LeaseKey? key = null)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        command.CommandTimeout = _storage.CommandTimeoutSeconds;

        if (key is { } value)
        {
            _dialect.AddParameter(
                command,
                "TenantId",
                SqlColumnType.KeyText(FencingFieldLimits.TenantIdMaxLength),
                value.TenantId
            );
            _dialect.AddParameter(command, "Kind", SqlColumnType.KeyText(FencingFieldLimits.KindMaxLength), value.Kind);
            _dialect.AddParameter(
                command,
                "Resource",
                SqlColumnType.KeyText(FencingFieldLimits.ResourceMaxLength),
                value.Resource
            );
        }

        return command;
    }

    private static async Task<SqlFenced<LeaseRow, TAccepted>> _ExecuteAsync<TAccepted>(
        DbCommand command,
        bool lockedRead,
        Func<DbDataReader, CancellationToken, ValueTask<TAccepted>> readAccepted,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await SqlFencedCommand
                .ExecuteAsync(command, lockedRead, _ReadRowAsync, readAccepted, cancellationToken)
                .ConfigureAwait(false);
        }
        // SqlClient reports a command it cancelled mid-flight as a provider error; surface the cancellation asked for.
        catch (Exception ex) when (SqlCancellation.IsCancellation(ex, cancellationToken))
        {
            throw SqlCancellation.ToOperationCanceled(ex, cancellationToken);
        }
    }

    private static async Task<DbDataReader> _ReaderAsync(DbCommand command, CancellationToken cancellationToken)
    {
        try
        {
            return await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (SqlCancellation.IsCancellation(ex, cancellationToken))
        {
            throw SqlCancellation.ToOperationCanceled(ex, cancellationToken);
        }
    }

    private static async ValueTask<LeaseRow> _ReadRowAsync(DbDataReader reader, CancellationToken cancellationToken)
    {
        return new LeaseRow(
            reader.GetInt64(0),
            reader.GetInt16(1),
            await reader.GetFieldValueAsync<DateTimeOffset>(2, cancellationToken).ConfigureAwait(false),
            reader.GetInt32(3),
            await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(4)
        );
    }

    private static async ValueTask<GrantedRow> _ReadGrantedAsync(
        DbDataReader reader,
        CancellationToken cancellationToken
    )
    {
        return new GrantedRow(
            reader.GetInt64(1),
            await reader.GetFieldValueAsync<DateTimeOffset>(2, cancellationToken).ConfigureAwait(false),
            reader.GetInt32(3),
            await _ReadProgressAsync(reader, 4, cancellationToken).ConfigureAwait(false)
        );
    }

    private static async ValueTask<GrantedRow> _ReadInsertedAsync(
        DbDataReader reader,
        CancellationToken cancellationToken
    )
    {
        return new GrantedRow(
            reader.GetInt64(1),
            await reader.GetFieldValueAsync<DateTimeOffset>(2, cancellationToken).ConfigureAwait(false),
            TakeoverCount: 0,
            Progress: null
        );
    }

    private static ValueTask<DateTimeOffset> _ReadExpiryAsync(DbDataReader reader, CancellationToken cancellationToken)
    {
        return new(reader.GetFieldValueAsync<DateTimeOffset>(1, cancellationToken));
    }

    /// <summary>Reads a progress payload and its contract from two adjacent columns; both are null when none is stored.</summary>
    private static async Task<LeaseProgress?> _ReadProgressAsync(
        DbDataReader reader,
        int payloadOrdinal,
        CancellationToken cancellationToken
    )
    {
        if (await reader.IsDBNullAsync(payloadOrdinal, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var payload = await reader.GetFieldValueAsync<byte[]>(payloadOrdinal, cancellationToken).ConfigureAwait(false);

        return new LeaseProgress(payload, reader.GetString(payloadOrdinal + 1));
    }

    /// <summary>
    /// Classifies a refused transition from the row its locking read found. The fence is this generation, active, and
    /// unexpired, so a refused row at this generation that is still active is expired.
    /// </summary>
    private static LeaseFenceStatus _Rejection(LeaseKey key, LeaseRow? before, long generation)
    {
        if (before is null || before.Generation != generation)
        {
            return LeaseFenceStatus.Stale;
        }

        return before.State switch
        {
            FencingTable.Settled => LeaseFenceStatus.Settled,
            FencingTable.Released => LeaseFenceStatus.Released,
            FencingTable.Abandoned => LeaseFenceStatus.Abandoned,
            FencingTable.Revoked => LeaseFenceStatus.Revoked,
            FencingTable.Active => LeaseFenceStatus.Expired,
            _ => throw new InvalidOperationException(
                $"The lease '{key.Kind}/{key.Resource}' carries an unknown state {before.State.ToString(CultureInfo.InvariantCulture)}; the table was changed outside this provider."
            ),
        };
    }

    private (DbConnection Connection, DbTransaction Transaction) _RequireLive(IUnitOfWork unitOfWork)
    {
        return RelationalEnlistment.RequireLive(
            unitOfWork,
            _dialect.ConnectionType,
            _dialect.TransactionType,
            _storage.PackageName,
            UnitOfWorkLeasesFeature.Operation
        );
    }

    #endregion

    private sealed record LeaseRow(
        long Generation,
        short State,
        DateTimeOffset ExpiresAt,
        int TakeoverCount,
        string? Holder
    );

    /// <summary>Which optional parts a list statement filters on; each shape renders one statement text.</summary>
    private readonly record struct ListShape(
        bool Tenant,
        bool Kind,
        bool Prefix,
        FencedLeaseStateFilter State,
        bool After
    );

    private sealed record GrantedRow(
        long Generation,
        DateTimeOffset ExpiresAt,
        int TakeoverCount,
        LeaseProgress? Progress
    );
}
#pragma warning restore CA2100
