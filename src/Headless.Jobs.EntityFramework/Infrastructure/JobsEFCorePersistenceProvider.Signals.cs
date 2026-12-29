// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Headless.Checks;
using Headless.Fencing;
using Headless.Internal;
using Headless.Jobs.Internal;
using Headless.Sql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

#pragma warning disable MA0133 // EF must keep DateTime.UtcNow in expression trees so providers translate the database clock before assignment.
namespace Headless.Jobs.Infrastructure;

// Workflow wait and external signal store protocol for relational providers (PostgreSQL, SQL Server, portable EF).
// Lock order invariant across every writer:
//   Level 0a: JobsKeyLock bucket lock jobs:sigcap (unowned/unmatched send paths only, before Level 0b and row locks)
//   Level 0b: JobsKeyLock key lock jobs:sig (ordinal key order; Enqueue and unowned send paths, before any row lock)
//   Level 1: WorkflowInstances row
//   Level 2: TimeJobs member rows (single statement ORDER BY Id)
//   Level 3: TimeJobs completion row
//   Level 4: JobSignalKeys rows (single statement ORDER BY ScopeKey, SignalName, Occurrence)
internal sealed partial class JobsEfCorePersistenceProvider<TDbContext, TTimeJob, TCronJob>
    where TDbContext : DbContext
    where TTimeJob : TimeJobEntity<TTimeJob>, new()
    where TCronJob : CronJobEntity, new()
{
    // Internal signal thrown before any write when a narrow-lock Reserved probe races with parent arming or stranded
    // timeout; causes the enclosing transaction or savepoint to roll back and restart with full settlement locks.
#pragma warning disable CA1064 // Internal control-flow sentinel caught inside this partial class; never escapes the persistence boundary.
    private sealed class SignalStateChangedRetryException : Exception;
#pragma warning restore CA1064

    private const int _MaxSignalDeadlockAttempts = 5;
    private const int _SignalMappingUnknown = 0;
    private const int _SignalMapped = 1;
    private const int _SignalNotMapped = -1;

    private int _signalKeysMapping = _SignalMappingUnknown;

    private bool _SignalKeysMapped()
    {
        var known = Volatile.Read(ref _signalKeysMapping);
        if (known != _SignalMappingUnknown)
        {
            return known == _SignalMapped;
        }

        using var dbContext = DbContextFactory.CreateDbContext();
        var mapped = dbContext.Model.FindEntityType(typeof(JobSignalKeyEntity)) is not null;
        Volatile.Write(ref _signalKeysMapping, mapped ? _SignalMapped : _SignalNotMapped);

        return mapped;
    }

    private static bool _IsSignalKeysMapped(DbContext dbContext) =>
        dbContext.Model.FindEntityType(typeof(JobSignalKeyEntity)) is not null;

    #region Public_IJobPersistenceProvider_Signal_Members

    public async Task<JobSignalSendResult> SendWorkflowSignalAsync(
        JobSignalSendRequest request,
        CancellationToken cancellationToken = default
    )
    {
        _ValidateSignalSendRequest(request);

        var forceFullSettlementLocks = false;
        return await _ExecuteSignalTransactionWithDeadlockRetryAsync(
                async (dbContext, ct) =>
                {
                    try
                    {
                        return await _SendWorkflowSignalCoreAsync(dbContext, request, forceFullSettlementLocks, ct)
                            .ConfigureAwait(false);
                    }
                    catch (SignalStateChangedRetryException) when (!forceFullSettlementLocks)
                    {
                        forceFullSettlementLocks = true;
                        throw;
                    }
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<WorkflowWaitTimeoutResult> TimeoutWorkflowWaitAsync(
        FencedRow<Guid> waitRow,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(waitRow);

        return await _ExecuteSignalTransactionWithDeadlockRetryAsync(
                async (dbContext, ct) =>
                    await _TimeoutWorkflowWaitCoreAsync(dbContext, waitRow, ct).ConfigureAwait(false),
                cancellationToken
            )
            .ConfigureAwait(false);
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

        if (!JobValuesMapped())
        {
            return Task.FromResult(JobStoredSignalValue.Missing);
        }

        return ExecuteReadWithDeadlockRetryAsync(
            async (dbContext, ct) =>
            {
                var reader = await dbContext
                    .Set<TTimeJob>()
                    .AsNoTracking()
                    .Where(x => x.Id == readerJobId && x.WorkflowId != null && x.WorkflowId == workflowId)
                    .Select(x => new
                    {
                        x.ParentId,
                        x.TenantId,
                        x.CompensationForStepId,
                    })
                    .FirstOrDefaultAsync(ct)
                    .ConfigureAwait(false);

                if (
                    reader is null
                    || !JobContract.IsWorkflowTenantAllowed(reader.TenantId, callerTenantId, rejectCrossTenant)
                )
                {
                    return JobStoredSignalValue.Missing;
                }

                // Walk the ancestor chain (starting at the compensated step for an undo job, or ParentId for a forward
                // step) in bounded hops to locate the one wait with this signal name.
                var currentId = reader.CompensationForStepId ?? reader.ParentId;
                Guid? waitId = null;

                for (var hop = 0; hop < JobValueLimits.MaxPredecessorWalkHops && currentId is { } targetId; hop++)
                {
                    var ancestor = await dbContext
                        .Set<TTimeJob>()
                        .AsNoTracking()
                        .Where(x => x.Id == targetId && x.WorkflowId != null && x.WorkflowId == workflowId)
                        .Select(x => new
                        {
                            x.Id,
                            x.ParentId,
                            x.Function,
                            x.SignalName,
                        })
                        .FirstOrDefaultAsync(ct)
                        .ConfigureAwait(false);

                    if (ancestor is null)
                    {
                        return JobStoredSignalValue.Missing;
                    }

                    if (
                        JobContract.IsWorkflowWaitFunction(ancestor.Function)
                        && string.Equals(ancestor.SignalName, signalName, StringComparison.Ordinal)
                    )
                    {
                        waitId = ancestor.Id;
                        break;
                    }

                    currentId = ancestor.ParentId;
                }

                if (waitId is not { } ownerWaitId)
                {
                    return JobStoredSignalValue.Missing;
                }

                var stored = await dbContext
                    .Set<JobValueEntity>()
                    .AsNoTracking()
                    .Where(x =>
                        x.OwnerKind == JobValueOwnerKind.TimeJob
                        && x.OwnerId == ownerWaitId
                        && x.ValueKind == JobValueKind.Signal
                        && x.Name == signalName
                    )
                    .Select(x => new
                    {
                        x.Version,
                        x.Payload,
                        x.SavedAt,
                    })
                    .FirstOrDefaultAsync(ct)
                    .ConfigureAwait(false);

                return stored is null
                    ? new JobStoredSignalValue { Authorized = true }
                    : new JobStoredSignalValue
                    {
                        Authorized = true,
                        Version = stored.Version,
                        Payload = stored.Payload,
                        SavedAt = stored.SavedAt,
                    };
            },
            cancellationToken
        );
    }

    public async Task<JobSignalSweepResult> SweepExpiredSignalKeysAsync(
        int maxBatchSize,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(maxBatchSize);

        if (!_SignalKeysMapped())
        {
            return JobSignalSweepResult.Empty;
        }

        // Each statement commits alone only while the connection is outside the caller's TransactionScope.
        return await AmbientTransaction
            .RunSuppressedAsync((self: this, maxBatchSize, cancellationToken), static state =>
                state.self._SweepExpiredSignalKeysCoreAsync(state.maxBatchSize, state.cancellationToken)
            )
            .ConfigureAwait(false);
    }

    private async Task<JobSignalSweepResult> _SweepExpiredSignalKeysCoreAsync(
        int maxBatchSize,
        CancellationToken cancellationToken
    )
    {
        await using var dbContext = await DbContextFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);

        if (!_IsSignalKeysMapped(dbContext))
        {
            return JobSignalSweepResult.Empty;
        }

        var provider = dbContext.Database.ProviderName;
        var mapping = JobSignalKeyRelationalMapping.Create(dbContext);
        var connection = JobsLeaseRows.Connection(dbContext);
        var openedHere = false;

        try
        {
            if (connection.State != ConnectionState.Open)
            {
                await dbContext.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
                openedHere = true;
            }

            if (string.Equals(provider, JobsSqlDialects.PostgreSql, StringComparison.Ordinal))
            {
                return await _SweepPostgreSqlAsync(connection, mapping, maxBatchSize, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (string.Equals(provider, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal))
            {
                return await _SweepSqlServerAsync(connection, mapping, maxBatchSize, cancellationToken)
                    .ConfigureAwait(false);
            }

            return await _SweepPortableAsync(dbContext, maxBatchSize, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (SqlCancellation.IsCancellation(ex, cancellationToken))
        {
            throw SqlCancellation.ToOperationCanceled(ex, cancellationToken);
        }
        finally
        {
            if (openedHere)
            {
                await dbContext.Database.CloseConnectionAsync().ConfigureAwait(false);
            }
        }
    }

    public Task<IReadOnlyList<JobUnmatchedSignalReply>> GetUnmatchedSignalRepliesAsync(
        int limit,
        JobUnmatchedSignalCursor? after,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(limit);

        if (!_SignalKeysMapped())
        {
            return Task.FromResult<IReadOnlyList<JobUnmatchedSignalReply>>([]);
        }

        return ExecuteReadWithDeadlockRetryAsync<IReadOnlyList<JobUnmatchedSignalReply>>(
            async (dbContext, ct) =>
            {
                if (!_IsSignalKeysMapped(dbContext))
                {
                    return [];
                }

                var now = await GetStoreUtcNowAsync(dbContext, ct).ConfigureAwait(false);

                var query = dbContext
                    .Set<JobSignalKeyEntity>()
                    .AsNoTracking()
                    .Where(x =>
                        x.State == JobSignalKeyState.Unmatched
                        && x.OwnerJobId == null
                        && x.EarlyReplyExpiresAt != null
                        && x.EarlyReplyExpiresAt > now
                    );

                if (after is not null)
                {
                    var afterReceivedAt = after.ReceivedAt;
                    var afterScopeKey = after.ScopeKey;
                    var afterSignalName = after.SignalName;
                    var afterOccurrence = after.Occurrence;
                    query = query.Where(x =>
                        x.ReceivedAt < afterReceivedAt
                        || (
                            x.ReceivedAt == afterReceivedAt
                            && (
                                string.Compare(x.ScopeKey, afterScopeKey) > 0
                                || (
                                    x.ScopeKey == afterScopeKey
                                    && (
                                        string.Compare(x.SignalName, afterSignalName) > 0
                                        || (
                                            x.SignalName == afterSignalName
                                            && string.Compare(x.Occurrence, afterOccurrence) > 0
                                        )
                                    )
                                )
                            )
                        )
                    );
                }

                return await query
                    .OrderByDescending(x => x.ReceivedAt)
                    .ThenBy(x => x.ScopeKey)
                    .ThenBy(x => x.SignalName)
                    .ThenBy(x => x.Occurrence)
                    .Take(limit)
                    .Select(x => new JobUnmatchedSignalReply
                    {
                        SignalName = x.SignalName,
                        Occurrence = x.Occurrence,
                        Version = x.PayloadVersion ?? JobContract.InitialVersion,
                        TenantId = x.TenantId,
                        ReceivedAt = x.ReceivedAt ?? DateTimeOffset.MinValue,
                        ExpiresAt = x.EarlyReplyExpiresAt!.Value,
                    })
                    .ToArrayAsync(ct)
                    .ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    #endregion

    #region Enqueue_Reservation

    private static List<TTimeJob> _CollectAndValidateWorkflowWaits(TTimeJob root)
    {
        var flattened = new List<TTimeJob>();
        var pending = new Stack<TTimeJob>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            flattened.Add(node);
            foreach (var child in node.Children)
            {
                pending.Push(child);
            }
        }

        return ChainRunConditionRules.CollectAndValidateWorkflowWaits(root, flattened);
    }

    // Must run inside an active transaction BEFORE inserting the workflow rows. Acquires Level 0b advisory locks in
    // ordinal order, batch-probes existing keys, attaches live unmatched early replies against the live database clock,
    // replaces expired unmatched replies via conditional delete (returning the actually removed rows for post-commit
    // expiry telemetry), and throws InvalidOperationException on any collision without relying on unique-constraint faults.
    private async Task<List<ExpiredUnmatchedSignalReply>> _ReserveWorkflowSignalKeysAsync(
        TDbContext dbContext,
        Guid workflowId,
        List<TTimeJob> waits,
        CancellationToken cancellationToken
    )
    {
        var replacedExpired = new List<ExpiredUnmatchedSignalReply>();
        if (waits.Count == 0)
        {
            return replacedExpired;
        }

        _ValidateSignalModelOrdinalIfSupported(dbContext);

        var orderedWaits = waits
            .Select(w => new WaitReservationTarget(
                JobContract.CanonicalScopeKey(w.TenantId),
                w.SignalName!,
                w.SignalOccurrence!,
                w.Id,
                w.SignalVersion,
                w
            ))
            .OrderBy(static x => x.ScopeKey, StringComparer.Ordinal)
            .ThenBy(static x => x.SignalName, StringComparer.Ordinal)
            .ThenBy(static x => x.Occurrence, StringComparer.Ordinal)
            .ToArray();

        await JobsKeyLock
            .AcquireSignalKeysAsync(
                dbContext,
                orderedWaits.Select(static x => (x.ScopeKey, x.SignalName, x.Occurrence)),
                cancellationToken
            )
            .ConfigureAwait(false);

        var provider = dbContext.Database.ProviderName;
        var existingByKey = await _FetchExistingSignalKeyMetadataBatchAsync(
                dbContext,
                provider,
                orderedWaits,
                cancellationToken
            )
            .ConfigureAwait(false);

        foreach (var target in orderedWaits)
        {
            var tuple = (target.ScopeKey, target.SignalName, target.Occurrence);
            if (existingByKey.TryGetValue(tuple, out var existing) && existing.State != JobSignalKeyState.Unmatched)
            {
                throw new InvalidOperationException(
                    $"Signal key '{target.SignalName}' occurrence '{target.Occurrence}' is already reserved or used in scope '{target.ScopeKey}'."
                );
            }
        }

        var existingUnmatchedTargets = orderedWaits
            .Where(t => existingByKey.ContainsKey((t.ScopeKey, t.SignalName, t.Occurrence)))
            .ToArray();

        HashSet<(string ScopeKey, string SignalName, string Occurrence)> attachedKeys;
        if (existingUnmatchedTargets.Length == 0)
        {
            attachedKeys = [];
        }
        else if (provider is JobsSqlDialects.PostgreSql or "Microsoft.EntityFrameworkCore.SqlServer")
        {
            var mapping = JobSignalKeyRelationalMapping.Create(dbContext);
            // Capture one store timestamp so attach (> now) and expired-delete (<= now) partition all unmatched rows
            // cleanly even if the database clock steps backward between the two statements.
            var now = await GetStoreUtcNowAsync(dbContext, cancellationToken).ConfigureAwait(false);

            // Statement 1: attach all still-live unmatched replies evaluated under row lock.
            attachedKeys = await _AttachLiveUnmatchedBatchRelationalAsync(
                    dbContext,
                    provider,
                    mapping,
                    workflowId,
                    existingUnmatchedTargets,
                    now,
                    cancellationToken
                )
                .ConfigureAwait(false);

            // Statement 2: conditionally delete any remaining previously-seen unmatched rows that expired before or
            // during attachment, capturing only the rows this enqueue actually removed (not ones already swept).
            var expiredCandidates = existingUnmatchedTargets
                .Where(t => !attachedKeys.Contains((t.ScopeKey, t.SignalName, t.Occurrence)))
                .ToArray();
            if (expiredCandidates.Length > 0)
            {
                var removed = await _DeleteExpiredUnmatchedBatchRelationalAsync(
                        dbContext,
                        provider,
                        mapping,
                        expiredCandidates,
                        now,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                replacedExpired.AddRange(removed);
            }
        }
        else
        {
            attachedKeys = [];
            var signalKeys = dbContext.Set<JobSignalKeyEntity>();
            var now = await GetStoreUtcNowAsync(dbContext, cancellationToken).ConfigureAwait(false);

            foreach (var target in existingUnmatchedTargets)
            {
                var updated = await signalKeys
                    .Where(x =>
                        x.ScopeKey == target.ScopeKey
                        && x.SignalName == target.SignalName
                        && x.Occurrence == target.Occurrence
                        && x.State == JobSignalKeyState.Unmatched
                        && x.OwnerJobId == null
                        && x.EarlyReplyExpiresAt != null
                        && x.EarlyReplyExpiresAt > now
                    )
                    .ExecuteUpdateAsync(
                        setters =>
                            setters
                                .SetProperty(x => x.State, JobSignalKeyState.Reserved)
                                .SetProperty(x => x.OwnerJobId, target.OwnerJobId)
                                .SetProperty(x => x.WorkflowId, workflowId)
                                .SetProperty(x => x.ExpectedVersion, target.ExpectedVersion)
                                .SetProperty(x => x.EarlyReplyExpiresAt, (DateTimeOffset?)null),
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                if (updated == 1)
                {
                    attachedKeys.Add((target.ScopeKey, target.SignalName, target.Occurrence));
                }
                else
                {
                    var deleted = await signalKeys
                        .Where(x =>
                            x.ScopeKey == target.ScopeKey
                            && x.SignalName == target.SignalName
                            && x.Occurrence == target.Occurrence
                            && x.State == JobSignalKeyState.Unmatched
                            && x.OwnerJobId == null
                            && x.EarlyReplyExpiresAt <= now
                        )
                        .ExecuteDeleteAsync(cancellationToken)
                        .ConfigureAwait(false);
                    if (
                        deleted == 1
                        && existingByKey.TryGetValue(
                            (target.ScopeKey, target.SignalName, target.Occurrence),
                            out var meta
                        )
                    )
                    {
                        replacedExpired.Add(
                            new ExpiredUnmatchedSignalReply
                            {
                                SignalName = target.SignalName,
                                Occurrence = target.Occurrence,
                                TenantId = meta.TenantId,
                                Version = meta.PayloadVersion,
                                ReceivedAt = meta.ReceivedAt,
                            }
                        );
                    }
                }
            }
        }

        var toInsert = new List<JobSignalKeyEntity>(orderedWaits.Length - attachedKeys.Count);
        foreach (var target in orderedWaits)
        {
            if (attachedKeys.Contains((target.ScopeKey, target.SignalName, target.Occurrence)))
            {
                continue;
            }

            toInsert.Add(
                new JobSignalKeyEntity
                {
                    ScopeKey = target.ScopeKey,
                    SignalName = target.SignalName,
                    Occurrence = target.Occurrence,
                    TenantId = target.Wait.TenantId,
                    OwnerJobId = target.OwnerJobId,
                    WorkflowId = workflowId,
                    ExpectedVersion = target.ExpectedVersion,
                    State = JobSignalKeyState.Reserved,
                }
            );
        }

        if (toInsert.Count > 0)
        {
            await dbContext.Set<JobSignalKeyEntity>().AddRangeAsync(toInsert, cancellationToken).ConfigureAwait(false);
        }

        return replacedExpired;
    }

    private sealed record WaitReservationTarget(
        string ScopeKey,
        string SignalName,
        string Occurrence,
        Guid OwnerJobId,
        string? ExpectedVersion,
        TTimeJob Wait
    );

    private sealed record ExistingSignalKeyMeta(
        JobSignalKeyState State,
        string? TenantId,
        string? PayloadVersion,
        DateTimeOffset? ReceivedAt
    );

    private static async Task<
        Dictionary<(string ScopeKey, string SignalName, string Occurrence), ExistingSignalKeyMeta>
    > _FetchExistingSignalKeyMetadataBatchAsync(
        TDbContext dbContext,
        string? provider,
        WaitReservationTarget[] targets,
        CancellationToken cancellationToken
    )
    {
        var result = new Dictionary<(string ScopeKey, string SignalName, string Occurrence), ExistingSignalKeyMeta>(
            targets.Length
        );

        if (provider is JobsSqlDialects.PostgreSql or "Microsoft.EntityFrameworkCore.SqlServer")
        {
            var m = JobSignalKeyRelationalMapping.Create(dbContext);
            var connection = JobsLeaseRows.Connection(dbContext);
            var transaction = JobsLeaseRows.Transaction(dbContext);
            var payload = JsonSerializer.Serialize(
                targets.Select(static t => new
                {
                    t.ScopeKey,
                    t.SignalName,
                    t.Occurrence,
                })
            );

            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
            cmd.CommandText = string.Equals(provider, JobsSqlDialects.PostgreSql, StringComparison.Ordinal)
                ? $"""
                    SELECT s.{m.ScopeKey}, s.{m.SignalName}, s.{m.Occurrence}, s.{m.State}, s.{m.TenantId}, s.{m.PayloadVersion}, s.{m.ReceivedAt}
                    FROM {m.Table} AS s
                    INNER JOIN jsonb_to_recordset(CAST(@keys AS jsonb)) AS k("ScopeKey" text, "SignalName" text, "Occurrence" text)
                        ON s.{m.ScopeKey} = k."ScopeKey"
                       AND s.{m.SignalName} = k."SignalName"
                       AND s.{m.Occurrence} = k."Occurrence";
                    """
                : $"""
                    SELECT s.{m.ScopeKey}, s.{m.SignalName}, s.{m.Occurrence}, s.{m.State}, s.{m.TenantId}, s.{m.PayloadVersion}, s.{m.ReceivedAt}
                    FROM {m.Table} AS s
                    INNER JOIN OPENJSON(@keys) WITH (
                        ScopeKey nvarchar(202) '$.ScopeKey',
                        SignalName nvarchar(200) '$.SignalName',
                        Occurrence nvarchar(200) '$.Occurrence'
                    ) AS k
                        ON s.{m.ScopeKey} = k.ScopeKey
                       AND s.{m.SignalName} = k.SignalName
                       AND s.{m.Occurrence} = k.Occurrence;
                    """;
#pragma warning restore CA2100
            _AddParameter(cmd, "keys", payload, DbType.String);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var scopeKey = reader.GetString(0);
                var signalName = reader.GetString(1);
                var occurrence = reader.GetString(2);
                var state = Enum.Parse<JobSignalKeyState>(reader.GetString(3), ignoreCase: false);
                var tenantId = await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false)
                    ? null
                    : reader.GetString(4);
                var payloadVersion = await reader.IsDBNullAsync(5, cancellationToken).ConfigureAwait(false)
                    ? null
                    : reader.GetString(5);
                var receivedAt = await reader.IsDBNullAsync(6, cancellationToken).ConfigureAwait(false)
                    ? (DateTimeOffset?)null
                    : await reader.GetFieldValueAsync<DateTimeOffset>(6, cancellationToken).ConfigureAwait(false);
                result[(scopeKey, signalName, occurrence)] = new ExistingSignalKeyMeta(
                    state,
                    tenantId,
                    payloadVersion,
                    receivedAt
                );
            }

            return result;
        }

        // Portable fallback (e.g., SQLite): filter by distinct SignalName/Occurrence sets then match exact tuples.
        var signalKeys = dbContext.Set<JobSignalKeyEntity>();
        foreach (var target in targets)
        {
            var row = await signalKeys
                .AsNoTracking()
                .Where(x =>
                    x.ScopeKey == target.ScopeKey
                    && x.SignalName == target.SignalName
                    && x.Occurrence == target.Occurrence
                )
                .Select(x => new
                {
                    x.State,
                    x.TenantId,
                    x.PayloadVersion,
                    x.ReceivedAt,
                })
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (row is not null)
            {
                result[(target.ScopeKey, target.SignalName, target.Occurrence)] = new ExistingSignalKeyMeta(
                    row.State,
                    row.TenantId,
                    row.PayloadVersion,
                    row.ReceivedAt
                );
            }
        }

        return result;
    }

    private static async Task<
        HashSet<(string ScopeKey, string SignalName, string Occurrence)>
    > _AttachLiveUnmatchedBatchRelationalAsync(
        TDbContext dbContext,
        string provider,
        JobSignalKeyRelationalMapping m,
        Guid workflowId,
        WaitReservationTarget[] targets,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var attached = new HashSet<(string ScopeKey, string SignalName, string Occurrence)>();
        var connection = JobsLeaseRows.Connection(dbContext);
        var transaction = JobsLeaseRows.Transaction(dbContext);
        var payload = JsonSerializer.Serialize(
            targets.Select(static t => new
            {
                t.ScopeKey,
                t.SignalName,
                t.Occurrence,
                t.OwnerJobId,
                t.ExpectedVersion,
            })
        );

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
        cmd.CommandText = string.Equals(provider, JobsSqlDialects.PostgreSql, StringComparison.Ordinal)
            ? $"""
                WITH targets AS (
                         SELECT *
                         FROM jsonb_to_recordset(CAST(@targets AS jsonb)) AS t(
                             "ScopeKey" text,
                             "SignalName" text,
                             "Occurrence" text,
                             "OwnerJobId" uuid,
                             "ExpectedVersion" text
                         )
                     )
                UPDATE {m.Table} AS s
                SET {m.State} = '{nameof(JobSignalKeyState.Reserved)}',
                    {m.OwnerJobId} = targets."OwnerJobId",
                    {m.WorkflowId} = @workflowId,
                    {m.ExpectedVersion} = targets."ExpectedVersion",
                    {m.EarlyReplyExpiresAt} = NULL
                FROM targets
                WHERE s.{m.ScopeKey} = targets."ScopeKey"
                  AND s.{m.SignalName} = targets."SignalName"
                  AND s.{m.Occurrence} = targets."Occurrence"
                  AND s.{m.State} = '{nameof(JobSignalKeyState.Unmatched)}'
                  AND s.{m.OwnerJobId} IS NULL
                  AND s.{m.EarlyReplyExpiresAt} IS NOT NULL
                  AND s.{m.EarlyReplyExpiresAt} > @now
                RETURNING s.{m.ScopeKey}, s.{m.SignalName}, s.{m.Occurrence};
                """
            : $"""
                UPDATE s
                SET {m.State} = '{nameof(JobSignalKeyState.Reserved)}',
                    {m.OwnerJobId} = t.OwnerJobId,
                    {m.WorkflowId} = @workflowId,
                    {m.ExpectedVersion} = t.ExpectedVersion,
                    {m.EarlyReplyExpiresAt} = NULL
                OUTPUT inserted.{m.ScopeKey}, inserted.{m.SignalName}, inserted.{m.Occurrence}
                FROM {m.Table} AS s
                INNER JOIN OPENJSON(@targets) WITH (
                    ScopeKey nvarchar(202) '$.ScopeKey',
                    SignalName nvarchar(200) '$.SignalName',
                    Occurrence nvarchar(200) '$.Occurrence',
                    OwnerJobId uniqueidentifier '$.OwnerJobId',
                    ExpectedVersion nvarchar({JobContract.VersionMaxLength.ToString(
                    CultureInfo.InvariantCulture
                )}) '$.ExpectedVersion'
                ) AS t
                    ON s.{m.ScopeKey} = t.ScopeKey
                   AND s.{m.SignalName} = t.SignalName
                   AND s.{m.Occurrence} = t.Occurrence
                WHERE s.{m.State} = '{nameof(JobSignalKeyState.Unmatched)}'
                  AND s.{m.OwnerJobId} IS NULL
                  AND s.{m.EarlyReplyExpiresAt} IS NOT NULL
                  AND s.{m.EarlyReplyExpiresAt} > @now;
                """;
#pragma warning restore CA2100
        _AddParameter(cmd, "workflowId", workflowId, DbType.Guid);
        _AddParameter(cmd, "targets", payload, DbType.String);
        _AddParameter(cmd, "now", now.ToUniversalTime(), DbType.DateTimeOffset);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            attached.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }

        return attached;
    }

    private static async Task<List<ExpiredUnmatchedSignalReply>> _DeleteExpiredUnmatchedBatchRelationalAsync(
        TDbContext dbContext,
        string provider,
        JobSignalKeyRelationalMapping m,
        WaitReservationTarget[] candidates,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var removed = new List<ExpiredUnmatchedSignalReply>(candidates.Length);
        var connection = JobsLeaseRows.Connection(dbContext);
        var transaction = JobsLeaseRows.Transaction(dbContext);
        var payload = JsonSerializer.Serialize(
            candidates.Select(static t => new
            {
                t.ScopeKey,
                t.SignalName,
                t.Occurrence,
            })
        );

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
        cmd.CommandText = string.Equals(provider, JobsSqlDialects.PostgreSql, StringComparison.Ordinal)
            ? $"""
                WITH targets AS (
                         SELECT *
                         FROM jsonb_to_recordset(CAST(@targets AS jsonb)) AS t(
                             "ScopeKey" text,
                             "SignalName" text,
                             "Occurrence" text
                         )
                     )
                DELETE FROM {m.Table} AS s
                USING targets
                WHERE s.{m.ScopeKey} = targets."ScopeKey"
                  AND s.{m.SignalName} = targets."SignalName"
                  AND s.{m.Occurrence} = targets."Occurrence"
                  AND s.{m.State} = '{nameof(JobSignalKeyState.Unmatched)}'
                  AND s.{m.OwnerJobId} IS NULL
                  AND s.{m.EarlyReplyExpiresAt} IS NOT NULL
                  AND s.{m.EarlyReplyExpiresAt} <= @now
                RETURNING s.{m.SignalName}, s.{m.Occurrence}, s.{m.TenantId}, s.{m.PayloadVersion}, s.{m.ReceivedAt};
                """
            : $"""
                DELETE s
                OUTPUT DELETED.{m.SignalName}, DELETED.{m.Occurrence}, DELETED.{m.TenantId}, DELETED.{m.PayloadVersion}, DELETED.{m.ReceivedAt}
                FROM {m.Table} AS s
                INNER JOIN OPENJSON(@targets) WITH (
                    ScopeKey nvarchar(202) '$.ScopeKey',
                    SignalName nvarchar(200) '$.SignalName',
                    Occurrence nvarchar(200) '$.Occurrence'
                ) AS t
                    ON s.{m.ScopeKey} = t.ScopeKey
                   AND s.{m.SignalName} = t.SignalName
                   AND s.{m.Occurrence} = t.Occurrence
                WHERE s.{m.State} = '{nameof(JobSignalKeyState.Unmatched)}'
                  AND s.{m.OwnerJobId} IS NULL
                  AND s.{m.EarlyReplyExpiresAt} IS NOT NULL
                  AND s.{m.EarlyReplyExpiresAt} <= @now;
                """;
#pragma warning restore CA2100
        _AddParameter(cmd, "targets", payload, DbType.String);
        _AddParameter(cmd, "now", now.ToUniversalTime(), DbType.DateTimeOffset);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            removed.Add(
                new ExpiredUnmatchedSignalReply
                {
                    SignalName = reader.GetString(0),
                    Occurrence = reader.GetString(1),
                    TenantId = await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false)
                        ? null
                        : reader.GetString(2),
                    Version = await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false)
                        ? null
                        : reader.GetString(3),
                    ReceivedAt = await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false)
                        ? null
                        : await reader.GetFieldValueAsync<DateTimeOffset>(4, cancellationToken).ConfigureAwait(false),
                }
            );
        }

        return removed;
    }

    #endregion

    #region Signal_Arrival

    // Core signal-delivery kernel. Runs inside a caller-owned transaction (coordinated unit.Jobs) or a fresh
    // deadlock-retried store transaction. Never commits or starts a transaction itself.
    private async Task<JobSignalSendResult> _SendWorkflowSignalCoreAsync(
        TDbContext dbContext,
        JobSignalSendRequest request,
        bool forceFullSettlementLocks,
        CancellationToken cancellationToken
    )
    {
        _ValidateSignalModelOrdinalIfSupported(dbContext);

        var scopeKey = JobContract.CanonicalScopeKey(request.TenantId);
        var signalName = request.SignalName;
        var occurrence = request.Occurrence;
        var version = request.Version;

        // Discovery read (no locks yet). An already-committed owned key never needs Level 0a/0b advisory locks because
        // Enqueue rejects collisions on owned keys and owned sends never fall back to inserting an unmatched reply.
        var probe = await dbContext
            .Set<JobSignalKeyEntity>()
            .AsNoTracking()
            .Where(x => x.ScopeKey == scopeKey && x.SignalName == signalName && x.Occurrence == occurrence)
            .Select(x => new
            {
                x.OwnerJobId,
                x.WorkflowId,
                x.State,
            })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (probe is { OwnerJobId: { } waitJobId })
        {
            return await _SendSignalToOwnedWaitAsync(
                    dbContext,
                    request,
                    scopeKey,
                    waitJobId,
                    probe.WorkflowId,
                    probe.State,
                    forceFullSettlementLocks,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        // Unowned key (missing, Unmatched, or detached Consumed/Closed tombstone that a concurrent sweep could remove):
        // always acquire Level 0a (per-bucket quota lock) BEFORE Level 0b (per-key lock) and before any row lock so
        // multi-send units of work and concurrent tombstone sweeps cannot invert locks or bypass quota admission.
        await JobsKeyLock
            .AcquireSignalQuotaLockAsync(dbContext, scopeKey, signalName, cancellationToken)
            .ConfigureAwait(false);
        await JobsKeyLock
            .AcquireSignalKeysAsync(dbContext, [(scopeKey, signalName, occurrence)], cancellationToken)
            .ConfigureAwait(false);

        // Re-probe after Level 0 locks (unlocked) in case an Enqueue committed while we waited, preserving
        // Level 0a -> 0b -> Level 1 -> Level 2 -> Level 3 -> Level 4 lock order.
        var reprobe = await dbContext
            .Set<JobSignalKeyEntity>()
            .AsNoTracking()
            .Where(x => x.ScopeKey == scopeKey && x.SignalName == signalName && x.Occurrence == occurrence)
            .Select(x => new
            {
                x.OwnerJobId,
                x.WorkflowId,
                x.State,
            })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (reprobe is { OwnerJobId: { } newlyOwnedWaitId })
        {
            return await _SendSignalToOwnedWaitAsync(
                    dbContext,
                    request,
                    scopeKey,
                    newlyOwnedWaitId,
                    reprobe.WorkflowId,
                    reprobe.State,
                    forceFullSettlementLocks,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        var lockedKey = await _LockSingleSignalKeyAsync(
                dbContext,
                scopeKey,
                signalName,
                occurrence,
                includePendingPayload: false,
                cancellationToken
            )
            .ConfigureAwait(false);
        var now = await GetStoreUtcNowAsync(dbContext, cancellationToken).ConfigureAwait(false);

        if (lockedKey is not null)
        {
            // Level 0b (jobs:sig) was acquired before reprobe, so OwnerJobId cannot transition from null to non-null.
            if (lockedKey.OwnerJobId is not null)
            {
                throw new InvalidOperationException(
                    $"Signal key '{signalName}' occurrence '{occurrence}' became owned while holding its advisory lock."
                );
            }

            switch (lockedKey.State)
            {
                case JobSignalKeyState.Consumed:
                    return new JobSignalSendResult
                    {
                        Outcome = _MatchesPayload(lockedKey, version, request.PayloadDigest)
                            ? JobSignalOutcome.AlreadyDelivered
                            : JobSignalOutcome.Conflict,
                    };

                case JobSignalKeyState.Closed:
                    return new JobSignalSendResult { Outcome = JobSignalOutcome.Closed };

                case JobSignalKeyState.Unmatched when lockedKey.EarlyReplyExpiresAt is { } exp && exp > now:
                    return new JobSignalSendResult
                    {
                        Outcome = _MatchesPayload(lockedKey, version, request.PayloadDigest)
                            ? JobSignalOutcome.Stored
                            : JobSignalOutcome.Conflict,
                    };
            }
        }

        // Fence quota admission with a shared per-(ScopeKey, SignalName) bucket write so a caller transaction running
        // under PostgreSQL REPEATABLE READ or SQL Server SNAPSHOT with an older snapshot raises a retriable
        // serialization conflict instead of admitting past MaxUnmatchedReplies.
        await _TouchSignalQuotaBucketAsync(dbContext, scopeKey, signalName, cancellationToken).ConfigureAwait(false);

        // No active key (or replacing an expired unmatched reply): enforce the unmatched reply bound BEFORE writing.
        var activeUnmatched = await dbContext
            .Set<JobSignalKeyEntity>()
            .AsNoTracking()
            .CountAsync(
                x =>
                    x.ScopeKey == scopeKey
                    && x.SignalName == signalName
                    && x.State == JobSignalKeyState.Unmatched
                    && x.OwnerJobId == null
                    && x.EarlyReplyExpiresAt != null
                    && x.EarlyReplyExpiresAt > now,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (activeUnmatched >= request.MaxUnmatchedReplies)
        {
            throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Unmatched early replies for signal '{signalName}' in scope '{scopeKey}' reached the configured limit of {request.MaxUnmatchedReplies}."
                )
            );
        }

        ExpiredUnmatchedSignalReply? replacedExpired = null;
        if (lockedKey is { State: JobSignalKeyState.Unmatched })
        {
            // Conditional delete avoids racing with a concurrent sweep; report expiry only when this delete removed it.
            var deleted = await dbContext
                .Set<JobSignalKeyEntity>()
                .Where(x =>
                    x.ScopeKey == scopeKey
                    && x.SignalName == signalName
                    && x.Occurrence == occurrence
                    && x.State == JobSignalKeyState.Unmatched
                    && x.OwnerJobId == null
                    && x.EarlyReplyExpiresAt <= now
                )
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);

            if (deleted == 1)
            {
                replacedExpired = new ExpiredUnmatchedSignalReply
                {
                    SignalName = lockedKey.SignalName,
                    Occurrence = lockedKey.Occurrence,
                    TenantId = lockedKey.TenantId,
                    Version = lockedKey.PayloadVersion,
                    ReceivedAt = lockedKey.ReceivedAt,
                };
            }
        }

        await dbContext
            .Set<JobSignalKeyEntity>()
            .AddAsync(
                new JobSignalKeyEntity
                {
                    ScopeKey = scopeKey,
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
                    EarlyReplyExpiresAt = JobContract.SafeAddOffset(now, request.EarlyReplyLifetime),
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return new JobSignalSendResult { Outcome = JobSignalOutcome.Stored, ReplacedExpiredReply = replacedExpired };
    }

    private static async Task _TouchSignalQuotaBucketAsync(
        TDbContext dbContext,
        string scopeKey,
        string signalName,
        CancellationToken cancellationToken
    )
    {
        var provider = dbContext.Database.ProviderName;
        if (provider is not (JobsSqlDialects.PostgreSql or "Microsoft.EntityFrameworkCore.SqlServer"))
        {
            return;
        }

        var bucket = JobSignalQuotaBucketRelationalMapping.TryCreate(dbContext);
        if (bucket is null)
        {
            return;
        }

        var connection = JobsLeaseRows.Connection(dbContext);
        var transaction = JobsLeaseRows.Transaction(dbContext);
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
        var tableLiteral = bucket.Table.Replace("'", "''", StringComparison.Ordinal);
        var keySignature = $"{bucket.ScopeKey},{bucket.SignalName}".Replace("'", "''", StringComparison.Ordinal);
        cmd.CommandText = string.Equals(provider, JobsSqlDialects.PostgreSql, StringComparison.Ordinal)
            ? $"""
                INSERT INTO {bucket.Table} ({bucket.ScopeKey}, {bucket.SignalName}, {bucket.Revision})
                VALUES (@scopeKey, @signalName, 1)
                ON CONFLICT ({bucket.ScopeKey}, {bucket.SignalName})
                DO UPDATE SET {bucket.Revision} = {bucket.Table}.{bucket.Revision} + 1;
                """
            : $"""
                IF EXISTS (SELECT 1 FROM {bucket.Table} WITH (UPDLOCK, ROWLOCK, REPEATABLEREAD, FORCESEEK) WHERE {bucket.ScopeKey} = @scopeKey AND {bucket.SignalName} = @signalName)
                BEGIN
                    UPDATE stored
                    SET {bucket.Revision} = stored.{bucket.Revision} + 1
                    FROM {bucket.Table} AS stored WITH (FORCESEEK)
                    WHERE stored.{bucket.ScopeKey} = @scopeKey AND stored.{bucket.SignalName} = @signalName;
                END
                ELSE
                BEGIN
                    IF @@TRANCOUNT = 0 THROW 51004, N'This statement requires an active transaction on SQL Server.', 1;
                    DECLARE @hfLockResource nvarchar(255) = N'hf:key:' + CONVERT(nvarchar(64), HASHBYTES('SHA2_256', CONVERT(varbinary(max), N'{tableLiteral}') + 0x00000000 + CONVERT(varbinary(max), N'{keySignature}') + 0x00000000 + CONVERT(binary(4), ISNULL(DATALENGTH(@scopeKey), -1)) + ISNULL(CONVERT(varbinary(max), @scopeKey), 0x) + CONVERT(binary(4), ISNULL(DATALENGTH(@signalName), -1)) + ISNULL(CONVERT(varbinary(max), @signalName), 0x)), 2);
                    DECLARE @hfLockResult int, @hfLockError int, @hfLockMessage nvarchar(2048);
                    EXEC @hfLockResult = sp_getapplock @Resource = @hfLockResource, @LockMode = N'Exclusive', @LockOwner = N'Transaction';
                    IF @hfLockResult < 0 BEGIN SET @hfLockError = CASE @hfLockResult WHEN -3 THEN {SqlErrorCodes.SqlServer.ApplicationLockDeadlockVictim} WHEN -1 THEN {SqlErrorCodes.SqlServer.ApplicationLockTimeout} WHEN -2 THEN {SqlErrorCodes.SqlServer.ApplicationLockCanceled} ELSE 51000 END; SET @hfLockMessage = CASE @hfLockResult WHEN -3 THEN N'The application lock request was chosen as a deadlock victim.' WHEN -1 THEN N'The application lock request timed out.' WHEN -2 THEN N'The application lock request was canceled.' ELSE N'The application lock was not granted.' END; THROW @hfLockError, @hfLockMessage, 1; END;
                    IF EXISTS (SELECT 1 FROM {bucket.Table} WITH (UPDLOCK, ROWLOCK, REPEATABLEREAD, FORCESEEK) WHERE {bucket.ScopeKey} = @scopeKey AND {bucket.SignalName} = @signalName)
                    BEGIN
                        UPDATE stored
                        SET {bucket.Revision} = stored.{bucket.Revision} + 1
                        FROM {bucket.Table} AS stored WITH (FORCESEEK)
                        WHERE stored.{bucket.ScopeKey} = @scopeKey AND stored.{bucket.SignalName} = @signalName;
                    END
                    ELSE
                    BEGIN
                        INSERT INTO {bucket.Table} ({bucket.ScopeKey}, {bucket.SignalName}, {bucket.Revision})
                        VALUES (@scopeKey, @signalName, 1);
                    END;
                END;
                """;
#pragma warning restore CA2100
        _AddParameter(cmd, "scopeKey", scopeKey, DbType.String);
        _AddParameter(cmd, "signalName", signalName, DbType.String);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<JobSignalSendResult> _SendSignalToOwnedWaitAsync(
        TDbContext dbContext,
        JobSignalSendRequest request,
        string scopeKey,
        Guid waitJobId,
        Guid? workflowId,
        JobSignalKeyState probedState,
        bool forceFullSettlementLocks,
        CancellationToken cancellationToken
    )
    {
        // Level 1: lock the workflow instance BEFORE any member or key lock so concurrent workflow deletion
        // (which locks Level 1 before deleting deepest-level TimeJobs first) cannot deadlock with owned redelivery.
        LockedWorkflowInstance? lockedInstance = null;
        if (workflowId is { } wfId && _IsWorkflowInstanceMapped(dbContext))
        {
            lockedInstance = await _LockWorkflowInstanceAsync(dbContext, wfId, cancellationToken).ConfigureAwait(false);
            if (lockedInstance is null)
            {
                // Workflow deletion already committed and detached the key; classify from the tombstone alone.
                var detachedKey = await _LockSingleSignalKeyAsync(
                        dbContext,
                        scopeKey,
                        request.SignalName,
                        request.Occurrence,
                        includePendingPayload: false,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                return _ClassifyDetachedOrTerminalKey(detachedKey, request.Version, request.PayloadDigest);
            }
        }

        // Narrow lock path: terminal redeliveries (Consumed/Closed) and Reserved early-reply storage do not settle
        // descendants, so lock only the single Level 4 key without reading PendingPayload or locking the subtree.
        // If a Reserved key transitioned to Armed (or became stranded past its deadline) concurrently, roll back and
        // restart with full Level 1 -> Level 2 -> Level 3 -> Level 4 settlement locks.
        if (
            !forceFullSettlementLocks
            && probedState is JobSignalKeyState.Consumed or JobSignalKeyState.Closed or JobSignalKeyState.Reserved
        )
        {
            var narrowKey = await _LockSingleSignalKeyAsync(
                    dbContext,
                    scopeKey,
                    request.SignalName,
                    request.Occurrence,
                    includePendingPayload: false,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (narrowKey is null || narrowKey.State is JobSignalKeyState.Consumed or JobSignalKeyState.Closed)
            {
                return _ClassifyDetachedOrTerminalKey(narrowKey, request.Version, request.PayloadDigest);
            }

            if (narrowKey.State == JobSignalKeyState.Reserved)
            {
                var narrowNow = await GetStoreUtcNowAsync(dbContext, cancellationToken).ConfigureAwait(false);
                if (lockedInstance?.DeadlineAt is { } narrowDeadline && narrowNow >= narrowDeadline)
                {
                    throw new SignalStateChangedRetryException();
                }

                var strandedDeadline = await _TryGetStrandedWaitDeadlineAsync(dbContext, waitJobId, cancellationToken)
                    .ConfigureAwait(false);

                if (
                    strandedDeadline is { } strandedDue
                    && (
                        (narrowKey.PayloadDigest is null && narrowNow >= strandedDue)
                        || (
                            narrowKey.PayloadDigest is not null
                            && narrowKey.ReceivedAt is { } heldAt
                            && heldAt >= strandedDue
                        )
                    )
                )
                {
                    throw new SignalStateChangedRetryException();
                }

                return await _StoreReservedSignalReplyInTxAsync(
                        dbContext,
                        narrowKey,
                        request,
                        narrowNow,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            // State moved from Reserved to Armed between discovery and Level 4 lock; restart under full locks.
            throw new SignalStateChangedRetryException();
        }

        // Full settlement path: discover the wait and its reachable children/subtrees before taking row locks so we
        // lock Level 1 (already held) -> Level 2 (members ordered by Id) -> Level 3 (completion) -> Level 4 (keys).
        var memberIds = await _DiscoverWaitSettlementMemberIdsAsync(dbContext, waitJobId, cancellationToken)
            .ConfigureAwait(false);

        // Level 2: lock member rows in SQL ORDER BY Id.
        var lockedMembers = await _LockTimeJobsByIdOrderAsync(dbContext, memberIds, cancellationToken)
            .ConfigureAwait(false);

        // Level 3: lock workflow completion row.
        if (workflowId is { } completionWfId)
        {
            await _LockWorkflowCompletionRowAsync(dbContext, completionWfId, cancellationToken).ConfigureAwait(false);
        }

        // Level 4: lock signal keys owned by any member in this settlement set (ordered by key).
        // Project PendingPayload only when a descendant wait exists that may immediately consume a held early reply.
        var hasDescendantWait = lockedMembers.Values.Any(x =>
            x.Id != waitJobId && JobContract.IsWorkflowWaitFunction(x.Function)
        );
        var lockedKeys = await _LockSignalKeysByOwnerOrPrimaryAsync(
                dbContext,
                memberIds,
                (scopeKey, request.SignalName, request.Occurrence),
                includePendingPayload: hasDescendantWait,
                cancellationToken
            )
            .ConfigureAwait(false);

        var keyRow = lockedKeys.FirstOrDefault(x =>
            string.Equals(x.ScopeKey, scopeKey, StringComparison.Ordinal)
            && string.Equals(x.SignalName, request.SignalName, StringComparison.Ordinal)
            && string.Equals(x.Occurrence, request.Occurrence, StringComparison.Ordinal)
        );

        var now = await GetStoreUtcNowAsync(dbContext, cancellationToken).ConfigureAwait(false);

        if (keyRow is null || keyRow.State is JobSignalKeyState.Consumed or JobSignalKeyState.Closed)
        {
            return _ClassifyDetachedOrTerminalKey(keyRow, request.Version, request.PayloadDigest);
        }

        switch (keyRow.State)
        {
            case JobSignalKeyState.Reserved:
                if (lockedInstance?.DeadlineAt is { } reservedDeadline && now >= reservedDeadline)
                {
                    var expiredChanged = new List<Guid>();
                    if (lockedMembers.TryGetValue(waitJobId, out var expiredWait))
                    {
                        await _CancelWaitAndReleaseCompletionInTxAsync(
                                dbContext,
                                expiredWait,
                                keyRow,
                                lockedMembers,
                                lockedKeys,
                                now,
                                expiredChanged,
                                cancellationToken
                            )
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await _CloseSignalKeysInTxAsync(dbContext, [keyRow], now, cancellationToken)
                            .ConfigureAwait(false);
                        if (workflowId is { } expiredWfId)
                        {
                            await BringFutureWorkflowCompletionForwardAsync(dbContext, expiredWfId, cancellationToken)
                                .ConfigureAwait(false);
                            await _ReleaseReadyWorkflowCompletionInTxAsync(
                                    dbContext,
                                    expiredWfId,
                                    now,
                                    cancellationToken
                                )
                                .ConfigureAwait(false);
                        }
                    }

                    return new JobSignalSendResult
                    {
                        Outcome = JobSignalOutcome.Closed,
                        EarliestWakeAt = now,
                        ChangedJobIds = expiredChanged,
                    };
                }

                if (lockedMembers.TryGetValue(waitJobId, out var reservedWait) && reservedWait.Status == JobStatus.Idle)
                {
                    var strandedInfo = await _TryGetStrandedWaitParentInfoAsync(
                            dbContext,
                            reservedWait,
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                    if (
                        strandedInfo is { } info
                        && (
                            (keyRow.PayloadDigest is null && now >= info.DueAt)
                            || (
                                keyRow.PayloadDigest is not null
                                && keyRow.ReceivedAt is { } heldAt
                                && heldAt >= info.DueAt
                            )
                        )
                    )
                    {
                        reservedWait.WaitArmedAt = info.ParentExecutedAt;
                        reservedWait.ScheduledAt = info.DueAt;
                        var strandedChanged = new List<Guid>();
                        var strandedWake = await _TimeoutArmedWaitInTxAsync(
                                dbContext,
                                reservedWait,
                                keyRow,
                                lockedMembers,
                                lockedKeys,
                                now,
                                settledByFence: false,
                                strandedChanged,
                                cancellationToken
                            )
                            .ConfigureAwait(false);

                        return new JobSignalSendResult
                        {
                            Outcome = JobSignalOutcome.Closed,
                            EarliestWakeAt = strandedWake,
                            ChangedJobIds = strandedChanged,
                        };
                    }
                }

                return await _StoreReservedSignalReplyInTxAsync(dbContext, keyRow, request, now, cancellationToken)
                    .ConfigureAwait(false);

            case JobSignalKeyState.Armed:
                if (!lockedMembers.TryGetValue(waitJobId, out var waitJob))
                {
                    await _CloseSignalKeysInTxAsync(dbContext, [keyRow], now, cancellationToken).ConfigureAwait(false);
                    return new JobSignalSendResult { Outcome = JobSignalOutcome.Closed };
                }

                var armedWorkflowExpired = lockedInstance?.DeadlineAt is { } armedDeadline && now >= armedDeadline;

                if (waitJob.CancelRequested || armedWorkflowExpired)
                {
                    var cancelChanged = new List<Guid>();
                    await _CancelWaitAndReleaseCompletionInTxAsync(
                            dbContext,
                            waitJob,
                            keyRow,
                            lockedMembers,
                            lockedKeys,
                            now,
                            cancelChanged,
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                    return new JobSignalSendResult
                    {
                        Outcome = JobSignalOutcome.Closed,
                        EarliestWakeAt = now,
                        ChangedJobIds = cancelChanged,
                    };
                }

                // Store-clock expiry check against the immutable wait deadline wins even if the timeout handler has
                // not fired yet or a retry backoff shifted ScheduledAt.
                if (
                    JobContract.AuthoritativeWaitDeadline(
                        waitJob.WaitArmedAt,
                        waitJob.WaitTimeoutTicks,
                        waitJob.ScheduledAt
                    )
                        is { } due
                    && now >= due
                )
                {
                    var timedOutChanged = new List<Guid>();
                    var timedOutWake = await _TimeoutArmedWaitInTxAsync(
                            dbContext,
                            waitJob,
                            keyRow,
                            lockedMembers,
                            lockedKeys,
                            now,
                            settledByFence: false,
                            timedOutChanged,
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                    return new JobSignalSendResult
                    {
                        Outcome = JobSignalOutcome.Closed,
                        EarliestWakeAt = timedOutWake,
                        ChangedJobIds = timedOutChanged,
                    };
                }

                if (!string.Equals(keyRow.ExpectedVersion, request.Version, StringComparison.Ordinal))
                {
                    return new JobSignalSendResult { Outcome = JobSignalOutcome.Conflict };
                }

                var deliveredChanged = new List<Guid>();
                var discarded = new List<DiscardedWaitEarlyReply>();
                var wake = await _ConsumeWaitSignalInTxAsync(
                        dbContext,
                        waitJob,
                        keyRow,
                        lockedMembers,
                        lockedKeys,
                        request.Version,
                        request.PayloadDigest,
                        request.Payload,
                        armAt: null,
                        now,
                        deliveredChanged,
                        discarded,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                return new JobSignalSendResult
                {
                    Outcome = JobSignalOutcome.Delivered,
                    EarliestWakeAt = wake,
                    ChangedJobIds = deliveredChanged,
                    DiscardedVersionMismatches = discarded,
                };

            default:
                return new JobSignalSendResult { Outcome = JobSignalOutcome.Closed };
        }
    }

    private static JobSignalSendResult _ClassifyDetachedOrTerminalKey(
        JobSignalKeyEntity? keyRow,
        string version,
        string payloadDigest
    )
    {
        if (keyRow is null)
        {
            return new JobSignalSendResult { Outcome = JobSignalOutcome.Closed };
        }

        return keyRow.State switch
        {
            JobSignalKeyState.Consumed => new JobSignalSendResult
            {
                Outcome = _MatchesPayload(keyRow, version, payloadDigest)
                    ? JobSignalOutcome.AlreadyDelivered
                    : JobSignalOutcome.Conflict,
            },
            _ => new JobSignalSendResult { Outcome = JobSignalOutcome.Closed },
        };
    }

    private static async Task<JobSignalSendResult> _StoreReservedSignalReplyInTxAsync(
        TDbContext dbContext,
        JobSignalKeyEntity keyRow,
        JobSignalSendRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        if (!string.Equals(keyRow.ExpectedVersion, request.Version, StringComparison.Ordinal))
        {
            return new JobSignalSendResult { Outcome = JobSignalOutcome.Conflict };
        }

        if (keyRow.PayloadDigest is not null)
        {
            return new JobSignalSendResult
            {
                Outcome = _MatchesPayload(keyRow, request.Version, request.PayloadDigest)
                    ? JobSignalOutcome.Stored
                    : JobSignalOutcome.Conflict,
            };
        }

        await dbContext
            .Set<JobSignalKeyEntity>()
            .Where(x =>
                x.ScopeKey == keyRow.ScopeKey && x.SignalName == keyRow.SignalName && x.Occurrence == keyRow.Occurrence
            )
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(x => x.PayloadVersion, request.Version)
                        .SetProperty(x => x.PayloadDigest, request.PayloadDigest)
                        .SetProperty(x => x.PendingPayload, request.Payload)
                        .SetProperty(x => x.ReceivedAt, now)
                        .SetProperty(x => x.EarlyReplyExpiresAt, (DateTimeOffset?)null),
                cancellationToken
            )
            .ConfigureAwait(false);

        return new JobSignalSendResult { Outcome = JobSignalOutcome.Stored };
    }

    private static async Task<DateTimeOffset?> _TryGetStrandedWaitDeadlineAsync(
        TDbContext dbContext,
        Guid waitJobId,
        CancellationToken cancellationToken
    )
    {
        var wait = await dbContext
            .Set<TTimeJob>()
            .AsNoTracking()
            .Where(x => x.Id == waitJobId)
            .Select(x => new
            {
                x.Status,
                x.ParentId,
                x.RunCondition,
                x.DecisionPath,
                x.WaitTimeoutTicks,
            })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (
            wait is null
            || wait.Status != JobStatus.Idle
            || wait.ParentId is not { } parentId
            || wait.WaitTimeoutTicks is not { } timeoutTicks
        )
        {
            return null;
        }

        var parent = await dbContext
            .Set<TTimeJob>()
            .AsNoTracking()
            .Where(x => x.Id == parentId)
            .Select(x => new
            {
                x.Status,
                x.ExecutedAt,
                x.SelectedDecisionPath,
            })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (
            parent is null
            || parent.ExecutedAt is not { } parentExecutedAt
            || !ChainRunConditionRules.ParentTerminalMatches(
                wait.RunCondition,
                parent.Status,
                parent.SelectedDecisionPath,
                wait.DecisionPath
            )
        )
        {
            return null;
        }

        return JobContract.SafeAddOffsetStrict(parentExecutedAt, TimeSpan.FromTicks(timeoutTicks));
    }

    private static async Task<(
        DateTimeOffset ParentExecutedAt,
        DateTimeOffset DueAt
    )?> _TryGetStrandedWaitParentInfoAsync(
        TDbContext dbContext,
        LockedTimeJob waitJob,
        CancellationToken cancellationToken
    )
    {
        if (waitJob.ParentId is not { } parentId || waitJob.WaitTimeoutTicks is not { } timeoutTicks)
        {
            return null;
        }

        var parent = await dbContext
            .Set<TTimeJob>()
            .AsNoTracking()
            .Where(x => x.Id == parentId)
            .Select(x => new
            {
                x.Status,
                x.ExecutedAt,
                x.SelectedDecisionPath,
            })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (
            parent is null
            || parent.ExecutedAt is not { } parentExecutedAt
            || !ChainRunConditionRules.ParentTerminalMatches(
                waitJob.RunCondition,
                parent.Status,
                parent.SelectedDecisionPath,
                waitJob.DecisionPath
            )
        )
        {
            return null;
        }

        return (parentExecutedAt, JobContract.SafeAddOffsetStrict(parentExecutedAt, TimeSpan.FromTicks(timeoutTicks)));
    }

    #endregion

    #region Timeout_Handler

    private async Task<WorkflowWaitTimeoutResult> _TimeoutWorkflowWaitCoreAsync(
        TDbContext dbContext,
        FencedRow<Guid> waitRow,
        CancellationToken cancellationToken
    )
    {
        var preWorkflowId = await dbContext
            .Set<TTimeJob>()
            .AsNoTracking()
            .Where(x => x.Id == waitRow.Key)
            .Select(x => x.WorkflowId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        var memberIds = await _DiscoverWaitSettlementMemberIdsAsync(dbContext, waitRow.Key, cancellationToken)
            .ConfigureAwait(false);
        if (memberIds.Count == 0)
        {
            return WorkflowWaitTimeoutResult.Lost;
        }

        // Level 1: lock the workflow instance BEFORE Level 2 member locks so wait timeouts serialize cleanly with
        // cancellation, deadline adjudication, and workflow deletion under global Level 1 -> Level 2 -> Level 3 -> Level 4.
        LockedWorkflowInstance? lockedInstance = null;
        if (preWorkflowId is { } preWfId && _IsWorkflowInstanceMapped(dbContext))
        {
            lockedInstance = await _LockWorkflowInstanceAsync(dbContext, preWfId, cancellationToken)
                .ConfigureAwait(false);
        }

        // Level 2: lock members in SQL ORDER BY Id.
        var lockedMembers = await _LockTimeJobsByIdOrderAsync(dbContext, memberIds, cancellationToken)
            .ConfigureAwait(false);

        if (!lockedMembers.TryGetValue(waitRow.Key, out var waitJob))
        {
            return WorkflowWaitTimeoutResult.Lost;
        }

        // Level 3: lock completion row.
        if (waitJob.WorkflowId is { } wfId)
        {
            await _LockWorkflowCompletionRowAsync(dbContext, wfId, cancellationToken).ConfigureAwait(false);
        }

        // Level 4: lock owned signal keys in ordinal key order (no PendingPayload needed for timeout).
        var lockedKeys = await _LockSignalKeysByOwnersAsync(
                dbContext,
                memberIds,
                includePendingPayload: false,
                cancellationToken
            )
            .ConfigureAwait(false);

        var now = await GetStoreUtcNowAsync(dbContext, cancellationToken).ConfigureAwait(false);

        if (ChainRunConditionRules.IsTerminal(waitJob.Status))
        {
            return WorkflowWaitTimeoutResult.AlreadySettled;
        }

        var table = JobsLeaseRows.TimeJobs<TTimeJob>(dbContext);
        var addressed = JobsLeaseRows.On(table, waitRow);
        var connection = JobsLeaseRows.Connection(dbContext);
        var transaction = JobsLeaseRows.Transaction(dbContext);

        // Verify active lease fence on the database clock.
        if (
            waitJob.Status != JobStatus.InProgress
            || waitJob.Lease.Generation != waitRow.Generation
            || waitJob.Lease.State != RowLeaseState.Active
            || waitJob.Lease.ExpiresAt is null
            || waitJob.Lease.ExpiresAt <= now
        )
        {
            return WorkflowWaitTimeoutResult.Lost;
        }

        var keyRow = lockedKeys.FirstOrDefault(x => x.OwnerJobId == waitJob.Id);
        if (keyRow is null)
        {
            return WorkflowWaitTimeoutResult.AlreadySettled;
        }

        var waitWorkflowExpired = lockedInstance?.DeadlineAt is { } waitWfDeadline && now >= waitWfDeadline;

        if (waitJob.CancelRequested || waitWorkflowExpired)
        {
            var isSqlite = string.Equals(
                dbContext.Database.ProviderName,
                JobsSqlDialects.Sqlite,
                StringComparison.Ordinal
            );
            var cancelSet = JobsRowSet
                .For<TTimeJob>(dbContext)
                .Value(nameof(TimeJobEntity.Status), JobStatus.Cancelled)
                .Value(nameof(TimeJobEntity.CancelRequested), value: true);
            if (isSqlite)
            {
                cancelSet.Value(nameof(TimeJobEntity.ExecutedAt), now).Value(nameof(TimeJobEntity.UpdatedAt), now);
            }
            else
            {
                cancelSet.DatabaseNow(nameof(TimeJobEntity.ExecutedAt)).DatabaseNow(nameof(TimeJobEntity.UpdatedAt));
            }

            var cancelAtCol = cancelSet.Column(nameof(TimeJobEntity.CancelRequestedAt));
            var cancelAtNow = isSqlite
                ? cancelSet.Parameter(nameof(TimeJobEntity.CancelRequestedAt), now)
                : cancelSet.DatabaseNowSql(nameof(TimeJobEntity.CancelRequestedAt));
            cancelSet.Expression(nameof(TimeJobEntity.CancelRequestedAt), $"COALESCE({cancelAtCol}, {cancelAtNow})");
            var settledCancel = await FencedRows
                .SettleAsync(table, connection, transaction, addressed, cancelSet.ToWrite(), cancellationToken)
                .ConfigureAwait(false);
            if (settledCancel != LeaseSettlementStatus.Settled)
            {
                return WorkflowWaitTimeoutResult.Lost;
            }

            waitJob.Status = JobStatus.Cancelled;

            // Mirror _SendSignalToOwnedWaitAsync: skip every Idle descendant (timed and untimed) using already-locked
            // Level 2 members and Level 4 keys, then bring forward and release workflow completion.
            var directChildIds = lockedMembers
                .Values.Where(x => x.ParentId == waitJob.Id && x.Status == JobStatus.Idle)
                .Select(static x => x.Id)
                .ToList();
            if (directChildIds.Count > 0)
            {
                await _SkipSubtreeFromLockedMembersAsync(
                        dbContext,
                        directChildIds,
                        lockedMembers,
                        lockedKeys,
                        ChainRunConditionRules.ParentCancelledSkipReason,
                        now,
                        changedIds: null,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            await _CloseSignalKeysInTxAsync(dbContext, [keyRow], now, cancellationToken).ConfigureAwait(false);

            if (waitJob.WorkflowId is { } cancelWfId)
            {
                await BringFutureWorkflowCompletionForwardAsync(dbContext, cancelWfId, cancellationToken)
                    .ConfigureAwait(false);
                await _ReleaseReadyWorkflowCompletionInTxAsync(dbContext, cancelWfId, now, cancellationToken)
                    .ConfigureAwait(false);
            }

            return new WorkflowWaitTimeoutResult
            {
                Outcome = WorkflowWaitTimeoutOutcome.Cancelled,
                EarliestWakeAt = now,
            };
        }

        if (keyRow.State is JobSignalKeyState.Consumed or JobSignalKeyState.Closed)
        {
            return WorkflowWaitTimeoutResult.AlreadySettled;
        }

        if (keyRow.State == JobSignalKeyState.Reserved)
        {
            // Never act on a Reserved key: hand back unarmed.
            var releaseSet = JobsRowSet
                .For<TTimeJob>(dbContext)
                .Value(nameof(TimeJobEntity.Status), JobStatus.Idle)
                .Value(nameof(TimeJobEntity.ScheduledAt), (DateTimeOffset?)null)
                .DatabaseNow(nameof(TimeJobEntity.UpdatedAt));
            var released = await FencedRows
                .ReleaseAsync(table, connection, transaction, addressed, releaseSet.ToWrite(), cancellationToken)
                .ConfigureAwait(false);

            return released == LeaseSettlementStatus.Released
                ? new WorkflowWaitTimeoutResult { Outcome = WorkflowWaitTimeoutOutcome.Waiting }
                : WorkflowWaitTimeoutResult.Lost;
        }

        if (
            JobContract.AuthoritativeWaitDeadline(waitJob.WaitArmedAt, waitJob.WaitTimeoutTicks, waitJob.ScheduledAt)
                is { } due
            && now < due
        )
        {
            var releaseSet = JobsRowSet
                .For<TTimeJob>(dbContext)
                .Value(nameof(TimeJobEntity.Status), JobStatus.Idle)
                .DatabaseNow(nameof(TimeJobEntity.UpdatedAt));
            var released = await FencedRows
                .ReleaseAsync(table, connection, transaction, addressed, releaseSet.ToWrite(), cancellationToken)
                .ConfigureAwait(false);

            return released == LeaseSettlementStatus.Released
                ? new WorkflowWaitTimeoutResult { Outcome = WorkflowWaitTimeoutOutcome.Waiting, NextDueAt = due }
                : WorkflowWaitTimeoutResult.Lost;
        }

        var timeoutMessage =
            $"Workflow wait timed out waiting for signal '{waitJob.SignalName}' (occurrence '{waitJob.SignalOccurrence}').";
        var failSet = JobsRowSet
            .For<TTimeJob>(dbContext)
            .Value(nameof(TimeJobEntity.Status), JobStatus.Failed)
            .Value(nameof(TimeJobEntity.FailureFingerprint), JobFailureFingerprints.WaitTimedOut)
            .Value(nameof(TimeJobEntity.ExceptionMessage), timeoutMessage)
            .DatabaseNow(nameof(TimeJobEntity.ExecutedAt))
            .DatabaseNow(nameof(TimeJobEntity.UpdatedAt));
        var settled = await FencedRows
            .SettleAsync(table, connection, transaction, addressed, failSet.ToWrite(), cancellationToken)
            .ConfigureAwait(false);

        if (settled != LeaseSettlementStatus.Settled)
        {
            return WorkflowWaitTimeoutResult.Lost;
        }

        if (AttemptsMapped<TimeJobAttemptEntity>())
        {
            await JobsAttemptLedger
                .CloseAsync<TimeJobAttemptEntity>(
                    dbContext,
                    [(waitJob.Id, waitJob.Lease.Holder)],
                    StoreAttemptEnd(JobAttemptOutcome.Failed, timeoutMessage, JobFailureFingerprints.WaitTimedOut),
                    insertWhenMissing: true,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        var changed = new List<Guid>();
        var earliestWake = await _TimeoutArmedWaitInTxAsync(
                dbContext,
                waitJob,
                keyRow,
                lockedMembers,
                lockedKeys,
                now,
                settledByFence: true,
                changed,
                cancellationToken
            )
            .ConfigureAwait(false);

        return new WorkflowWaitTimeoutResult
        {
            Outcome = WorkflowWaitTimeoutOutcome.TimedOut,
            EarliestWakeAt = earliestWake,
        };
    }

    #endregion

    #region Parent_Settlement_And_Recovery_Arming

    // Called by BasePersistenceProvider.UpdateTimeJobAsync on successful workflow step settlements.
    // Returns null when the parent has no idle unarmed wait child (fast path: zero overhead for non-wait steps).
    protected override async Task<int?> TryUpdateWorkflowStepWithWaitArmingAsync(
        JobExecutionState functionContexts,
        FencedRow<Guid> row,
        JobAttemptEnd? endedAttempt,
        bool needsValues,
        CancellationToken cancellationToken
    )
    {
        if (
            functionContexts.WorkflowId is not { } workflowId
            || functionContexts.HasDirectWaitChild == false
            || !_SignalKeysMapped()
        )
        {
            return null;
        }

        // When the step carries HasDirectWaitChild == true from the frozen graph, skip the separate probe context.
        // Only run the fallback probe when a caller constructed JobExecutionState manually without hydrating the hint.
        if (functionContexts.HasDirectWaitChild is null)
        {
            var hasUnarmedWaitChild = await ExecuteReadWithDeadlockRetryAsync(
                    (probeContext, ct) =>
                        !_IsSignalKeysMapped(probeContext)
                            ? Task.FromResult(false)
                            : probeContext
                                .Set<TTimeJob>()
                                .AsNoTracking()
                                .AnyAsync(
                                    x =>
                                        x.ParentId == row.Key
                                        && x.Function == JobContract.WorkflowWaitFunction
                                        && x.Status == JobStatus.Idle
                                        && x.ScheduledAt == null,
                                    ct
                                ),
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (!hasUnarmedWaitChild)
            {
                return null;
            }
        }

        var discardedAfterCommit = new List<DiscardedWaitEarlyReply>();

        var result = await _ExecuteSignalTransactionWithDeadlockRetryAsync(
                async (dbContext, ct) =>
                {
                    discardedAfterCommit.Clear();

                    var waitChildIds = await dbContext
                        .Set<TTimeJob>()
                        .AsNoTracking()
                        .Where(x =>
                            x.ParentId == row.Key
                            && x.Function == JobContract.WorkflowWaitFunction
                            && x.Status == JobStatus.Idle
                            && x.ScheduledAt == null
                        )
                        .Select(x => x.Id)
                        .ToArrayAsync(ct)
                        .ConfigureAwait(false);

                    // Collect parent + wait children + any reachable settlement members under those waits.
                    var memberIdSet = new HashSet<Guid> { row.Key };
                    foreach (var waitId in waitChildIds)
                    {
                        var subIds = await _DiscoverWaitSettlementMemberIdsAsync(dbContext, waitId, ct)
                            .ConfigureAwait(false);
                        memberIdSet.UnionWith(subIds);
                    }

                    // Level 2: lock parent + waits + reachable settlement rows in SQL ORDER BY Id.
                    var lockedMembers = await _LockTimeJobsByIdOrderAsync(dbContext, [.. memberIdSet], ct)
                        .ConfigureAwait(false);

                    // Level 3: lock completion row.
                    await _LockWorkflowCompletionRowAsync(dbContext, workflowId, ct).ConfigureAwait(false);

                    // Apply fenced parent settlement write.
                    var outcome = await JobsClaimedWrite
                        .ApplyAsync(
                            JobsLeaseRows.TimeJobs<TTimeJob>(dbContext),
                            dbContext,
                            row,
                            functionContexts,
                            MappingExtensions.TimeJobWrite<TTimeJob>(
                                dbContext,
                                functionContexts,
                                TimeProvider.GetUtcNow()
                            ),
                            ct
                        )
                        .ConfigureAwait(false);

                    if (outcome == ClaimedWriteOutcome.Rejected)
                    {
                        return 0;
                    }

                    if (outcome == ClaimedWriteOutcome.Applied)
                    {
                        if (endedAttempt is not null && AttemptsMapped<TimeJobAttemptEntity>())
                        {
                            await JobsAttemptLedger
                                .CloseAsync<TimeJobAttemptEntity>(
                                    dbContext,
                                    [(functionContexts.JobId, functionContexts.ClaimOwner)],
                                    endedAttempt,
                                    insertWhenMissing: true,
                                    ct
                                )
                                .ConfigureAwait(false);
                        }

                        if (needsValues)
                        {
                            var pendingResult = functionContexts.PropertiesToUpdate.Contains(
                                nameof(JobExecutionState.PendingStepResult)
                            )
                                ? functionContexts.PendingStepResult
                                : null;
                            await ApplySuccessValuesAsync(
                                    dbContext,
                                    JobValueOwnerKind.TimeJob,
                                    functionContexts.JobId,
                                    pendingResult,
                                    ct
                                )
                                .ConfigureAwait(false);
                        }

                        // Re-read the parent's persisted terminal stamp and selected decision path.
                        var parentState = await dbContext
                            .Set<TTimeJob>()
                            .AsNoTracking()
                            .Where(x => x.Id == row.Key)
                            .Select(x => new
                            {
                                x.Status,
                                x.ExecutedAt,
                                x.SelectedDecisionPath,
                            })
                            .SingleAsync(ct)
                            .ConfigureAwait(false);

                        var now = await GetStoreUtcNowAsync(dbContext, ct).ConfigureAwait(false);
                        var parentTerminalAt = parentState.ExecutedAt ?? now;

                        // Level 4: lock owned signal keys for the discovered member set in ordinal key order.
                        // Include PendingPayload because arming may consume a held early reply immediately.
                        var lockedKeys = await _LockSignalKeysByOwnersAsync(
                                dbContext,
                                [.. memberIdSet],
                                includePendingPayload: true,
                                ct
                            )
                            .ConfigureAwait(false);

                        foreach (var waitId in waitChildIds)
                        {
                            if (!lockedMembers.TryGetValue(waitId, out var waitJob))
                            {
                                continue;
                            }

                            if (
                                !ChainRunConditionRules.ParentTerminalMatches(
                                    waitJob.RunCondition,
                                    parentState.Status,
                                    parentState.SelectedDecisionPath,
                                    waitJob.DecisionPath
                                )
                            )
                            {
                                continue;
                            }

                            await _ArmWaitInTxAsync(
                                    dbContext,
                                    waitJob,
                                    parentTerminalAt,
                                    lockedMembers,
                                    lockedKeys,
                                    now,
                                    changedIds: null,
                                    discardedAfterCommit,
                                    ct
                                )
                                .ConfigureAwait(false);
                        }
                    }

                    return 1;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        _LogDiscardedEarlyReplies(discardedAfterCommit);
        return result;
    }

    // Pre-locks a cancellation root (or fan-out/join group) and its reachable subtree in strict Level 2 (ORDER BY Id)
    // -> Level 3 (completion row) order before any TimeJobs mutation runs.
    protected override async Task PreLockCancellationSubtreeAsync(
        TDbContext dbContext,
        Guid[] rootJobIds,
        CancellationToken cancellationToken
    )
    {
        if (rootJobIds.Length == 0 || !_IsSignalKeysMapped(dbContext))
        {
            return;
        }

        var memberIds = await _DiscoverSubtreeMemberIdsAsync(dbContext, rootJobIds, cancellationToken)
            .ConfigureAwait(false);
        if (memberIds.Count == 0)
        {
            return;
        }

        // Level 2: lock member + reachable subtree in SQL ORDER BY Id.
        var lockedMembers = await _LockTimeJobsByIdOrderAsync(dbContext, memberIds, cancellationToken)
            .ConfigureAwait(false);

        // Level 3: lock completion row(s) in Id order.
        var workflowIds = lockedMembers
            .Values.Where(static x => x.WorkflowId.HasValue)
            .Select(static x => x.WorkflowId!.Value)
            .Distinct()
            .Order();
        foreach (var wfId in workflowIds)
        {
            await _LockWorkflowCompletionRowAsync(dbContext, wfId, cancellationToken).ConfigureAwait(false);
        }
    }

    // Arms one or more matching idle unarmed wait rows and closes any deferred closing-skipped or cancelled wait
    // keys in ONE single ordinal-ordered Level 4 lock pass inside an existing transaction.
    protected override Task<DateTimeOffset?> ArmMatchingWaitsInTransactionAsync(
        TDbContext dbContext,
        Guid[] waitIds,
        IReadOnlyCollection<Guid>? additionalClosingSkippedIds,
        IReadOnlyCollection<Guid>? directCloseJobIds,
        CancellationToken cancellationToken
    ) =>
        _ArmMatchingWaitsCoreAsync(
            dbContext,
            waitIds,
            preLockedMemberIds: null,
            preLockedMembers: null,
            additionalClosingSkippedIds,
            directCloseJobIds,
            cancellationToken
        );

    private async Task<DateTimeOffset?> _ArmMatchingWaitsCoreAsync(
        TDbContext dbContext,
        Guid[] waitIds,
        HashSet<Guid>? preLockedMemberIds,
        Dictionary<Guid, LockedTimeJob>? preLockedMembers,
        IReadOnlyCollection<Guid>? additionalClosingSkippedIds,
        IReadOnlyCollection<Guid>? directCloseJobIds,
        CancellationToken cancellationToken
    )
    {
        if (!_IsSignalKeysMapped(dbContext))
        {
            return null;
        }

        // Resolve which deferred skipped rows are closing waits via unlocked AsNoTracking reads before taking Level 4.
        var closingSkippedWaitIds = additionalClosingSkippedIds is { Count: > 0 }
            ? await _FilterClosingSkippedWaitIdsAsync(dbContext, additionalClosingSkippedIds, cancellationToken)
                .ConfigureAwait(false)
            : [];

        var hasDirectClose = directCloseJobIds is { Count: > 0 };
        if (waitIds.Length == 0 && closingSkippedWaitIds.Count == 0 && !hasDirectClose)
        {
            return null;
        }

        var memberIdSet = preLockedMemberIds ?? [];
        var lockedMembers = preLockedMembers ?? [];

        if (waitIds.Length > 0)
        {
            if (preLockedMemberIds is null || preLockedMembers is null)
            {
                var discovered = await _DiscoverSubtreeMemberIdsAsync(dbContext, waitIds, cancellationToken)
                    .ConfigureAwait(false);
                memberIdSet.UnionWith(discovered);

                if (memberIdSet.Count > 0)
                {
                    // Level 2: lock wait rows and potential settlement rows in SQL ORDER BY Id.
                    lockedMembers = await _LockTimeJobsByIdOrderAsync(dbContext, [.. memberIdSet], cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            if (memberIdSet.Count > 0)
            {
                var workflowIds = new HashSet<Guid>();
                foreach (var waitId in waitIds)
                {
                    if (lockedMembers.TryGetValue(waitId, out var w) && w.WorkflowId is { } wfId)
                    {
                        workflowIds.Add(wfId);
                    }
                }

                // Level 3: lock completion row(s) in Id order.
                foreach (var wfId in workflowIds.Order())
                {
                    await _LockWorkflowCompletionRowAsync(dbContext, wfId, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        // Union all Level 4 signal-key owners (wait settlement subtrees + closing skipped waits + direct cancelled rows)
        // so every Level 4 lock is acquired in ONE ordinal-ordered statement.
        var allKeyOwnerIds = new HashSet<Guid>(memberIdSet);
        var closeOwnerIds = new HashSet<Guid>(closingSkippedWaitIds);
        if (directCloseJobIds is { Count: > 0 })
        {
            closeOwnerIds.UnionWith(directCloseJobIds);
        }

        allKeyOwnerIds.UnionWith(closeOwnerIds);

        if (allKeyOwnerIds.Count == 0)
        {
            return null;
        }

        // Level 4: lock all signal keys in ordinal key order in one batch. Include PendingPayload only when arming.
        var lockedKeys = await _LockSignalKeysByOwnersAsync(
                dbContext,
                [.. allKeyOwnerIds],
                includePendingPayload: waitIds.Length > 0,
                cancellationToken
            )
            .ConfigureAwait(false);

        var now = await GetStoreUtcNowAsync(dbContext, cancellationToken).ConfigureAwait(false);
        DateTimeOffset? earliest = null;
        var discarded = new List<DiscardedWaitEarlyReply>();

        if (waitIds.Length > 0 && lockedMembers.Count > 0)
        {
            var parentIds = waitIds
                .Select(id => lockedMembers.TryGetValue(id, out var w) ? w.ParentId : null)
                .Where(static pid => pid.HasValue)
                .Select(static pid => pid!.Value)
                .Distinct()
                .ToArray();

            var parents = await dbContext
                .Set<TTimeJob>()
                .AsNoTracking()
                .Where(x => ((IEnumerable<Guid>)parentIds).Contains(x.Id))
                .Select(x => new
                {
                    x.Id,
                    x.Status,
                    x.ExecutedAt,
                    x.SelectedDecisionPath,
                })
                .ToDictionaryAsync(x => x.Id, cancellationToken)
                .ConfigureAwait(false);

            foreach (var waitId in waitIds)
            {
                if (
                    !lockedMembers.TryGetValue(waitId, out var waitJob)
                    || waitJob.Status != JobStatus.Idle
                    || waitJob.ScheduledAt is not null
                    || waitJob.ParentId is not { } parentId
                    || !parents.TryGetValue(parentId, out var parent)
                    || !ChainRunConditionRules.ParentTerminalMatches(
                        waitJob.RunCondition,
                        parent.Status,
                        parent.SelectedDecisionPath,
                        waitJob.DecisionPath
                    )
                )
                {
                    continue;
                }

                var wake = await _ArmWaitInTxAsync(
                        dbContext,
                        waitJob,
                        parent.ExecutedAt ?? now,
                        lockedMembers,
                        lockedKeys,
                        now,
                        changedIds: null,
                        discarded,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                if (wake is { } candidate && (earliest is null || candidate < earliest))
                {
                    earliest = candidate;
                }
            }
        }

        if (closeOwnerIds.Count > 0 && lockedKeys.Count > 0)
        {
            var keysToClose = lockedKeys
                .Where(k =>
                    k.OwnerJobId is { } oid
                    && closeOwnerIds.Contains(oid)
                    && k.State is JobSignalKeyState.Reserved or JobSignalKeyState.Armed
                )
                .ToList();
            if (keysToClose.Count > 0)
            {
                await _CloseSignalKeysInTxAsync(dbContext, keysToClose, now, cancellationToken).ConfigureAwait(false);
            }
        }

        _LogDiscardedEarlyReplies(discarded);
        return earliest;
    }

    private sealed class StrandedWorkflowWaitPlan(
        Guid[] waitIds,
        List<Guid> directCloseIds,
        HashSet<Guid> memberIdSet,
        Dictionary<Guid, LockedTimeJob> lockedMembers
    ) : PreparedStrandedWorkflowWaits
    {
        public Guid[] WaitIds { get; } = waitIds;

        public List<Guid> DirectCloseIds { get; } = directCloseIds;

        public HashSet<Guid> MemberIdSet { get; } = memberIdSet;

        public Dictionary<Guid, LockedTimeJob> LockedMembers { get; } = lockedMembers;
    }

    // Phase 1 (Level 2) of stranded-wait recovery: discovers unarmed waits whose parent is already terminal,
    // executes all Level 2 skip mutations without closing Level 4 keys, and locks the to-arm wait subtrees in Id
    // order BEFORE any Level 3 workflow completion update runs.
    protected override async Task<PreparedStrandedWorkflowWaits?> PrepareStrandedWorkflowWaitsAsync(
        TDbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        if (!_IsSignalKeysMapped(dbContext))
        {
            return null;
        }

        var jobs = dbContext.Set<TTimeJob>();
        var strandedWaits = await jobs.AsNoTracking()
            .Where(x =>
                x.Function == JobContract.WorkflowWaitFunction
                && x.Status == JobStatus.Idle
                && x.ScheduledAt == null
                && x.ParentId != null
            )
            .Join(
                jobs.AsNoTracking(),
                child => child.ParentId,
                parent => (Guid?)parent.Id,
                (child, parent) =>
                    new
                    {
                        child.Id,
                        child.RunCondition,
                        child.DecisionPath,
                        ParentStatus = parent.Status,
                        ParentSelectedDecisionPath = parent.SelectedDecisionPath,
                    }
            )
            .Where(x =>
                x.ParentStatus == JobStatus.Succeeded
                || x.ParentStatus == JobStatus.DueDone
                || x.ParentStatus == JobStatus.Failed
                || x.ParentStatus == JobStatus.Cancelled
            )
            .Take(JobsClaimStrategyDefaults.MaxClaimBatchSize)
            .ToArrayAsync(cancellationToken)
            .ConfigureAwait(false);

        var toArm = new List<Guid>();
        var toSkipDecisionPrune = new List<Guid>();
        var toSkipCancel = new List<Guid>();
        var toSkipParentFailed = new List<Guid>();

        foreach (var row in strandedWaits)
        {
            if (
                ChainRunConditionRules.ParentTerminalMatches(
                    row.RunCondition,
                    row.ParentStatus,
                    row.ParentSelectedDecisionPath,
                    row.DecisionPath
                )
            )
            {
                toArm.Add(row.Id);
            }
            else if (row.ParentStatus == JobStatus.Cancelled)
            {
                toSkipCancel.Add(row.Id);
            }
            else if (row.ParentStatus is JobStatus.Succeeded or JobStatus.DueDone)
            {
                toSkipDecisionPrune.Add(row.Id);
            }
            else
            {
                toSkipParentFailed.Add(row.Id);
            }
        }

        var directClose = new List<Guid>();

        if (
            (toSkipDecisionPrune.Count > 0 || toSkipCancel.Count > 0 || toSkipParentFailed.Count > 0)
            && OnBeforeReconcileMismatchSkipAsync is { } beforeSkip
        )
        {
            await beforeSkip().ConfigureAwait(false);
        }

        if (toSkipDecisionPrune.Count > 0)
        {
            var skipped = await SkipIdleSubtreeWithReasonAsync(
                    dbContext,
                    [.. toSkipDecisionPrune],
                    ChainRunConditionRules.DecisionPathNotSelectedReason,
                    ChainRunConditionRules.DecisionDescendantSkippedReason,
                    closeSignalKeys: false,
                    cancellationToken,
                    SkipIdleGuardKind.ParentTerminalRunConditionMismatched
                )
                .ConfigureAwait(false);
            directClose.AddRange(skipped);
        }

        if (toSkipCancel.Count > 0)
        {
            var skipped = await SkipIdleSubtreeWithReasonAsync(
                    dbContext,
                    [.. toSkipCancel],
                    ChainRunConditionRules.ParentCancelledSkipReason,
                    ChainRunConditionRules.ParentCancelledCascadeSkipReason,
                    closeSignalKeys: false,
                    cancellationToken,
                    SkipIdleGuardKind.ParentTerminalRunConditionMismatched
                )
                .ConfigureAwait(false);
            directClose.AddRange(skipped);
        }

        if (toSkipParentFailed.Count > 0)
        {
            await SkipIdleSubtreeWithReasonAsync(
                    dbContext,
                    [.. toSkipParentFailed],
                    ChainRunConditionRules.RunConditionMismatchReason,
                    ChainRunConditionRules.AncestorSkippedReason,
                    closeSignalKeys: false,
                    cancellationToken,
                    SkipIdleGuardKind.ParentTerminalRunConditionMismatched
                )
                .ConfigureAwait(false);
        }

        var memberIdSet = new HashSet<Guid>();
        var lockedMembers = new Dictionary<Guid, LockedTimeJob>();
        if (toArm.Count > 0)
        {
            var discovered = await _DiscoverSubtreeMemberIdsAsync(dbContext, [.. toArm], cancellationToken)
                .ConfigureAwait(false);
            memberIdSet.UnionWith(discovered);

            if (memberIdSet.Count > 0)
            {
                // Level 2: acquire wait and settlement member row locks in Id order before Level 3 completion updates.
                lockedMembers = await _LockTimeJobsByIdOrderAsync(dbContext, [.. memberIdSet], cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        if (toArm.Count == 0 && directClose.Count == 0)
        {
            return null;
        }

        return new StrandedWorkflowWaitPlan([.. toArm], directClose, memberIdSet, lockedMembers);
    }

    // Phase 2 (Level 3 + Level 4) of stranded-wait recovery: reuses the Level 2 row locks taken before
    // _BringEndedWorkflowCompletionsForwardAsync, locks any remaining Level 3 completion rows, and executes ONE
    // ordinal-ordered Level 4 signal-key pass for all armed waits and closing keys.
    protected override async Task CompleteStrandedWorkflowWaitsAsync(
        TDbContext dbContext,
        PreparedStrandedWorkflowWaits? prepared,
        IReadOnlyCollection<Guid>? deferredSkippedIds,
        IReadOnlyCollection<Guid>? directCloseJobIds,
        CancellationToken cancellationToken
    )
    {
        if (!_IsSignalKeysMapped(dbContext))
        {
            return;
        }

        var plan = prepared as StrandedWorkflowWaitPlan;
        var waitIds = plan?.WaitIds ?? [];
        var directClose = new List<Guid>();
        if (plan is { DirectCloseIds.Count: > 0 })
        {
            directClose.AddRange(plan.DirectCloseIds);
        }

        if (directCloseJobIds is { Count: > 0 })
        {
            directClose.AddRange(directCloseJobIds);
        }

        if (waitIds.Length > 0 || deferredSkippedIds is { Count: > 0 } || directClose.Count > 0)
        {
            await _ArmMatchingWaitsCoreAsync(
                    dbContext,
                    waitIds,
                    preLockedMemberIds: plan?.MemberIdSet,
                    preLockedMembers: plan?.LockedMembers,
                    additionalClosingSkippedIds: deferredSkippedIds,
                    directCloseJobIds: directClose,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
    }

    #endregion

    #region Shared_InTx_State_Transitions

    private static async Task _CancelWaitAndReleaseCompletionInTxAsync(
        TDbContext dbContext,
        LockedTimeJob waitJob,
        JobSignalKeyEntity keyRow,
        Dictionary<Guid, LockedTimeJob> lockedMembers,
        List<JobSignalKeyEntity> lockedKeys,
        DateTimeOffset now,
        List<Guid>? changedIds,
        CancellationToken cancellationToken
    )
    {
        if (!ChainRunConditionRules.IsTerminal(waitJob.Status))
        {
            await dbContext
                .Set<TTimeJob>()
                .Where(x => x.Id == waitJob.Id)
                .ExecuteUpdateAsync(
                    setters =>
                        setters
                            .SetChangedAt()
                            .SetProperty(x => x.Status, JobStatus.Cancelled)
                            .SetProperty(x => x.CancelRequested, valueExpression: true)
                            .SetProperty(x => x.CancelRequestedAt, x => x.CancelRequestedAt ?? now)
                            .SetProperty(x => x.ExecutedAt, now)
                            .EndLease(RowLeaseState.Revoked)
                            .SetProperty(x => x.UpdatedAt, now),
                    cancellationToken
                )
                .ConfigureAwait(false);
            waitJob.Status = JobStatus.Cancelled;
            changedIds?.Add(waitJob.Id);

            var childIds = lockedMembers
                .Values.Where(x => x.ParentId == waitJob.Id && x.Status == JobStatus.Idle)
                .Select(static x => x.Id)
                .ToList();
            if (childIds.Count > 0)
            {
                await _SkipSubtreeFromLockedMembersAsync(
                        dbContext,
                        childIds,
                        lockedMembers,
                        lockedKeys,
                        ChainRunConditionRules.ParentCancelledSkipReason,
                        now,
                        changedIds,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
        }

        await _CloseSignalKeysInTxAsync(dbContext, [keyRow], now, cancellationToken).ConfigureAwait(false);

        if (waitJob.WorkflowId is { } wfId)
        {
            await BringFutureWorkflowCompletionForwardAsync(dbContext, wfId, cancellationToken).ConfigureAwait(false);
            await _ReleaseReadyWorkflowCompletionInTxAsync(dbContext, wfId, now, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<DateTimeOffset?> _ArmWaitInTxAsync(
        TDbContext dbContext,
        LockedTimeJob waitJob,
        DateTimeOffset parentTerminalAt,
        Dictionary<Guid, LockedTimeJob> lockedMembers,
        List<JobSignalKeyEntity> lockedKeys,
        DateTimeOffset now,
        List<Guid>? changedIds,
        List<DiscardedWaitEarlyReply> discarded,
        CancellationToken cancellationToken
    )
    {
        if (
            waitJob.Status != JobStatus.Idle
            || waitJob.ScheduledAt is not null
            || waitJob.SignalName is not { } signalName
            || waitJob.SignalOccurrence is not { } occurrence
            || waitJob.WaitTimeoutTicks is not { } timeoutTicks
        )
        {
            return null;
        }

        var keyRow = lockedKeys.FirstOrDefault(x => x.OwnerJobId == waitJob.Id);
        if (keyRow is null || keyRow.State != JobSignalKeyState.Reserved)
        {
            return null;
        }

        if (waitJob.WorkflowId is { } armWfId)
        {
            var armDeadline = await _TryGetWorkflowDeadlineAtNoLockAsync(dbContext, armWfId, cancellationToken)
                .ConfigureAwait(false);
            if (armDeadline is { } wfDeadline && now >= wfDeadline)
            {
                await _CancelWaitAndReleaseCompletionInTxAsync(
                        dbContext,
                        waitJob,
                        keyRow,
                        lockedMembers,
                        lockedKeys,
                        now,
                        changedIds,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                return now;
            }
        }

        var dueAt = JobContract.SafeAddOffsetStrict(parentTerminalAt, TimeSpan.FromTicks(timeoutTicks));

        if (keyRow.PayloadDigest is not null && keyRow.PendingPayload is not null)
        {
            if (string.Equals(keyRow.PayloadVersion, waitJob.SignalVersion, StringComparison.Ordinal))
            {
                // Arbitrate against the immutable parent-based deadline: an on-time held reply survives delayed
                // recovery, while a reply received at or after dueAt must time out instead of being delivered.
                if (keyRow.ReceivedAt is { } receivedAt && receivedAt >= dueAt)
                {
                    waitJob.WaitArmedAt = parentTerminalAt;
                    waitJob.ScheduledAt = dueAt;
                    return await _TimeoutArmedWaitInTxAsync(
                            dbContext,
                            waitJob,
                            keyRow,
                            lockedMembers,
                            lockedKeys,
                            now,
                            settledByFence: false,
                            changedIds,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                }

                return await _ConsumeWaitSignalInTxAsync(
                        dbContext,
                        waitJob,
                        keyRow,
                        lockedMembers,
                        lockedKeys,
                        keyRow.PayloadVersion!,
                        keyRow.PayloadDigest,
                        keyRow.PendingPayload,
                        armAt: parentTerminalAt,
                        now,
                        changedIds,
                        discarded,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }

            // Version mismatch on an early reply attached before arming: discard and evaluate deadline below.
            discarded.Add(
                new DiscardedWaitEarlyReply
                {
                    WorkflowId = waitJob.WorkflowId ?? Guid.Empty,
                    WaitJobId = waitJob.Id,
                    SignalName = signalName,
                    Occurrence = occurrence,
                    ExpectedVersion = waitJob.SignalVersion ?? JobContract.InitialVersion,
                    ActualVersion = keyRow.PayloadVersion ?? string.Empty,
                }
            );

            keyRow.PayloadVersion = null;
            keyRow.PayloadDigest = null;
            keyRow.PendingPayload = null;
            keyRow.ReceivedAt = null;
        }

        // If recovery runs after the immutable deadline with no valid on-time held reply, settle timeout immediately.
        if (now >= dueAt)
        {
            waitJob.WaitArmedAt = parentTerminalAt;
            waitJob.ScheduledAt = dueAt;
            return await _TimeoutArmedWaitInTxAsync(
                    dbContext,
                    waitJob,
                    keyRow,
                    lockedMembers,
                    lockedKeys,
                    now,
                    settledByFence: false,
                    changedIds,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        keyRow.State = JobSignalKeyState.Armed;

        await dbContext
            .Set<JobSignalKeyEntity>()
            .Where(x =>
                x.ScopeKey == keyRow.ScopeKey && x.SignalName == keyRow.SignalName && x.Occurrence == keyRow.Occurrence
            )
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(x => x.State, JobSignalKeyState.Armed)
                        .SetProperty(x => x.PayloadVersion, keyRow.PayloadVersion)
                        .SetProperty(x => x.PayloadDigest, keyRow.PayloadDigest)
                        .SetProperty(x => x.PendingPayload, keyRow.PendingPayload)
                        .SetProperty(x => x.ReceivedAt, keyRow.ReceivedAt),
                cancellationToken
            )
            .ConfigureAwait(false);

        await dbContext
            .Set<TTimeJob>()
            .Where(x => x.Id == waitJob.Id && x.Status == JobStatus.Idle)
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetChangedAt()
                        .SetProperty(x => x.WaitArmedAt, parentTerminalAt)
                        .SetProperty(x => x.ScheduledAt, dueAt)
                        .EndLease(RowLeaseState.Revoked)
                        .SetProperty(x => x.UpdatedAt, now),
                cancellationToken
            )
            .ConfigureAwait(false);

        waitJob.WaitArmedAt = parentTerminalAt;
        waitJob.ScheduledAt = dueAt;
        changedIds?.Add(waitJob.Id);
        return dueAt;
    }

    private async Task<DateTimeOffset?> _ConsumeWaitSignalInTxAsync(
        TDbContext dbContext,
        LockedTimeJob waitJob,
        JobSignalKeyEntity keyRow,
        Dictionary<Guid, LockedTimeJob> lockedMembers,
        List<JobSignalKeyEntity> lockedKeys,
        string version,
        string digest,
        byte[] payload,
        DateTimeOffset? armAt,
        DateTimeOffset now,
        List<Guid>? changedIds,
        List<DiscardedWaitEarlyReply> discarded,
        CancellationToken cancellationToken
    )
    {
        // Write payload into JobValues owned by the wait row.
        if (JobValuesMapped())
        {
            await dbContext
                .Set<JobValueEntity>()
                .AddAsync(
                    new JobValueEntity
                    {
                        OwnerKind = JobValueOwnerKind.TimeJob,
                        OwnerId = waitJob.Id,
                        ValueKind = JobValueKind.Signal,
                        Name = waitJob.SignalName!,
                        Version = version,
                        Payload = [.. payload],
                        SavedAt = now,
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
            await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        keyRow.State = JobSignalKeyState.Consumed;
        keyRow.PayloadVersion = version;
        keyRow.PayloadDigest = digest;
        keyRow.PendingPayload = null;
        keyRow.ReceivedAt ??= now;
        keyRow.ClosedAt = now;
        keyRow.EarlyReplyExpiresAt = null;

        await dbContext
            .Set<JobSignalKeyEntity>()
            .Where(x =>
                x.ScopeKey == keyRow.ScopeKey && x.SignalName == keyRow.SignalName && x.Occurrence == keyRow.Occurrence
            )
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(x => x.State, JobSignalKeyState.Consumed)
                        .SetProperty(x => x.PayloadVersion, version)
                        .SetProperty(x => x.PayloadDigest, digest)
                        .SetProperty(x => x.PendingPayload, (byte[]?)null)
                        .SetProperty(x => x.ReceivedAt, keyRow.ReceivedAt)
                        .SetProperty(x => x.ClosedAt, now)
                        .SetProperty(x => x.EarlyReplyExpiresAt, (DateTimeOffset?)null),
                cancellationToken
            )
            .ConfigureAwait(false);

        var armedAt = waitJob.WaitArmedAt ?? armAt ?? now;
        await dbContext
            .Set<TTimeJob>()
            .Where(x => x.Id == waitJob.Id)
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetChangedAt()
                        .SetProperty(x => x.Status, JobStatus.Succeeded)
                        .SetProperty(x => x.WaitArmedAt, armedAt)
                        .SetProperty(x => x.ExecutedAt, now)
                        .EndLease(RowLeaseState.Revoked)
                        .SetProperty(x => x.UpdatedAt, now),
                cancellationToken
            )
            .ConfigureAwait(false);

        waitJob.Status = JobStatus.Succeeded;
        waitJob.WaitArmedAt = armedAt;
        changedIds?.Add(waitJob.Id);

        DateTimeOffset? earliestWake = null;
        var hasReleasedRunnable = false;
        var onSuccessChildren = new List<LockedTimeJob>();
        var catchRoots = new List<Guid>();

        foreach (var child in lockedMembers.Values.Where(x => x.ParentId == waitJob.Id && x.Status == JobStatus.Idle))
        {
            if (child.RunCondition == RunCondition.OnSuccess)
            {
                onSuccessChildren.Add(child);
            }
            else if (child.RunCondition == RunCondition.OnFailure)
            {
                catchRoots.Add(child.Id);
            }
        }

        // Skip OnFailure (Catch) subtrees BEFORE arming OnSuccess waits so a chained wait consuming an early reply
        // sees every untaken Catch branch already terminal when checking workflow completion readiness.
        if (catchRoots.Count > 0)
        {
            await _SkipSubtreeFromLockedMembersAsync(
                    dbContext,
                    catchRoots,
                    lockedMembers,
                    lockedKeys,
                    ChainRunConditionRules.WaitBranchNotTakenReason,
                    now,
                    changedIds,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        var waitChildren = new List<LockedTimeJob>();
        var ordinaryChildren = new List<LockedTimeJob>();
        foreach (var child in onSuccessChildren)
        {
            if (JobContract.IsWorkflowWaitFunction(child.Function))
            {
                waitChildren.Add(child);
            }
            else
            {
                ordinaryChildren.Add(child);
            }
        }

        if (ordinaryChildren.Count > 0)
        {
            var wake = await _ReleaseWaitSuccessorsInTxAsync(
                    dbContext,
                    ordinaryChildren,
                    now,
                    changedIds,
                    cancellationToken
                )
                .ConfigureAwait(false);
            if (earliestWake is null || wake < earliestWake)
            {
                earliestWake = wake;
            }

            hasReleasedRunnable = true;
        }

        foreach (var child in waitChildren)
        {
            var wake = await _ArmWaitInTxAsync(
                    dbContext,
                    child,
                    now,
                    lockedMembers,
                    lockedKeys,
                    now,
                    changedIds,
                    discarded,
                    cancellationToken
                )
                .ConfigureAwait(false);
            if (wake is { } candidate && (earliestWake is null || candidate < earliestWake))
            {
                earliestWake = candidate;
            }

            // If the chained wait consumed an early reply immediately and left no runnable child of its own,
            // keep hasReleasedRunnable false so ready workflow completion is released below.
            if (child.Status != JobStatus.Succeeded)
            {
                hasReleasedRunnable = true;
            }
        }

        if (!hasReleasedRunnable && waitJob.WorkflowId is { } wfId)
        {
            await BringFutureWorkflowCompletionForwardAsync(dbContext, wfId, cancellationToken).ConfigureAwait(false);
            await _ReleaseReadyWorkflowCompletionInTxAsync(dbContext, wfId, now, cancellationToken)
                .ConfigureAwait(false);
            if (earliestWake is null || now < earliestWake)
            {
                earliestWake = now;
            }
        }

        return earliestWake;
    }

    private static async Task<DateTimeOffset?> _TimeoutArmedWaitInTxAsync(
        TDbContext dbContext,
        LockedTimeJob waitJob,
        JobSignalKeyEntity keyRow,
        Dictionary<Guid, LockedTimeJob> lockedMembers,
        List<JobSignalKeyEntity> lockedKeys,
        DateTimeOffset now,
        bool settledByFence,
        List<Guid>? changedIds,
        CancellationToken cancellationToken
    )
    {
        await _CloseSignalKeysInTxAsync(dbContext, [keyRow], now, cancellationToken).ConfigureAwait(false);

        if (!settledByFence)
        {
            var timeoutMessage =
                $"Workflow wait timed out waiting for signal '{waitJob.SignalName}' (occurrence '{waitJob.SignalOccurrence}').";
            var armedAt = waitJob.WaitArmedAt;
            var scheduledAt = waitJob.ScheduledAt;
            await dbContext
                .Set<TTimeJob>()
                .Where(x => x.Id == waitJob.Id)
                .ExecuteUpdateAsync(
                    setters =>
                        setters
                            .SetChangedAt()
                            .SetProperty(x => x.Status, JobStatus.Failed)
                            .SetProperty(x => x.FailureFingerprint, JobFailureFingerprints.WaitTimedOut)
                            .SetProperty(x => x.ExceptionMessage, timeoutMessage)
                            .SetProperty(x => x.WaitArmedAt, armedAt)
                            .SetProperty(x => x.ScheduledAt, scheduledAt)
                            .SetProperty(x => x.ExecutedAt, now)
                            .EndLease(RowLeaseState.Revoked)
                            .SetProperty(x => x.UpdatedAt, now),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        waitJob.Status = JobStatus.Failed;
        changedIds?.Add(waitJob.Id);

        DateTimeOffset? earliestWake = null;
        var hasReleasedCatch = false;
        var catchChildren = new List<LockedTimeJob>();
        var untakenRoots = new List<Guid>();

        foreach (var child in lockedMembers.Values.Where(x => x.ParentId == waitJob.Id && x.Status == JobStatus.Idle))
        {
            if (child.RunCondition == RunCondition.OnFailure)
            {
                catchChildren.Add(child);
            }
            else if (child.RunCondition is RunCondition.OnSuccess or RunCondition.OnDecision)
            {
                untakenRoots.Add(child.Id);
            }
        }

        if (catchChildren.Count > 0)
        {
            var wake = await _ReleaseWaitSuccessorsInTxAsync(
                    dbContext,
                    catchChildren,
                    now,
                    changedIds,
                    cancellationToken
                )
                .ConfigureAwait(false);
            if (earliestWake is null || wake < earliestWake)
            {
                earliestWake = wake;
            }

            hasReleasedCatch = true;
        }

        if (untakenRoots.Count > 0)
        {
            await _SkipSubtreeFromLockedMembersAsync(
                    dbContext,
                    untakenRoots,
                    lockedMembers,
                    lockedKeys,
                    ChainRunConditionRules.WaitBranchNotTakenReason,
                    now,
                    changedIds,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        if (!hasReleasedCatch && waitJob.WorkflowId is { } wfId)
        {
            await BringFutureWorkflowCompletionForwardAsync(dbContext, wfId, cancellationToken).ConfigureAwait(false);
            await _ReleaseReadyWorkflowCompletionInTxAsync(dbContext, wfId, now, cancellationToken)
                .ConfigureAwait(false);
            if (earliestWake is null || now < earliestWake)
            {
                earliestWake = now;
            }
        }

        return earliestWake;
    }

    private static async Task<DateTimeOffset> _ReleaseWaitSuccessorsInTxAsync(
        TDbContext dbContext,
        List<LockedTimeJob> children,
        DateTimeOffset now,
        List<Guid>? changedIds,
        CancellationToken cancellationToken
    )
    {
        var immediateIds = new List<Guid>(children.Count);
        var futureIds = new List<Guid>();
        var earliestWake = DateTimeOffset.MaxValue;

        foreach (var child in children)
        {
            var targetDue = child.ScheduledAt is { } existing && existing > now ? existing : now;
            if (targetDue < earliestWake)
            {
                earliestWake = targetDue;
            }

            if (child.ScheduledAt is { } existingFuture && existingFuture > now)
            {
                futureIds.Add(child.Id);
            }
            else
            {
                immediateIds.Add(child.Id);
                child.ScheduledAt = now;
            }

            changedIds?.Add(child.Id);
        }

        foreach (var chunk in immediateIds.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
        {
            await dbContext
                .Set<TTimeJob>()
                .Where(x => ((IEnumerable<Guid>)chunk).Contains(x.Id) && x.Status == JobStatus.Idle)
                .ExecuteUpdateAsync(
                    setters =>
                        setters
                            .SetChangedAt()
                            .SetProperty(x => x.ScheduledAt, now)
                            .SetProperty(
                                x => x.EligibleAt,
                                x =>
                                    x.WorkflowId != null
                                    && x.JoinPolicy == null
                                    && x.Function != JobContract.WorkflowWaitFunction
                                    && x.Function != JobContract.WorkflowCompletionFunction
                                        ? (DateTimeOffset?)now
                                        : x.EligibleAt
                            )
                            .EndLease(RowLeaseState.Revoked)
                            .SetProperty(x => x.UpdatedAt, now),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        foreach (var child in children.Where(c => futureIds.Contains(c.Id)))
        {
            var eligibleAt = child.ScheduledAt!.Value;
            if (eligibleAt < now)
            {
                eligibleAt = now;
            }

            await dbContext
                .Set<TTimeJob>()
                .Where(x => x.Id == child.Id && x.Status == JobStatus.Idle)
                .ExecuteUpdateAsync(
                    setters =>
                        setters
                            .SetChangedAt()
                            .SetProperty(
                                x => x.EligibleAt,
                                x =>
                                    x.WorkflowId != null
                                    && x.JoinPolicy == null
                                    && x.Function != JobContract.WorkflowWaitFunction
                                    && x.Function != JobContract.WorkflowCompletionFunction
                                        ? (DateTimeOffset?)eligibleAt
                                        : x.EligibleAt
                            )
                            .EndLease(RowLeaseState.Revoked)
                            .SetProperty(x => x.UpdatedAt, now),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return earliestWake == DateTimeOffset.MaxValue ? now : earliestWake;
    }

    private static async Task _SkipSubtreeFromLockedMembersAsync(
        TDbContext dbContext,
        List<Guid> rootIds,
        Dictionary<Guid, LockedTimeJob> lockedMembers,
        List<JobSignalKeyEntity> lockedKeys,
        string reason,
        DateTimeOffset now,
        List<Guid>? changedIds,
        CancellationToken cancellationToken
    )
    {
        var toSkip = new List<Guid>();
        var queue = new Queue<Guid>(rootIds);
        var visited = new HashSet<Guid>(rootIds);

        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            if (!lockedMembers.TryGetValue(id, out var member) || member.Status != JobStatus.Idle)
            {
                continue;
            }

            toSkip.Add(id);
            member.Status = JobStatus.Skipped;
            changedIds?.Add(id);

            foreach (var child in lockedMembers.Values)
            {
                if (child.ParentId == id && visited.Add(child.Id))
                {
                    queue.Enqueue(child.Id);
                }
            }
        }

        if (toSkip.Count == 0)
        {
            return;
        }

        foreach (var chunk in toSkip.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
        {
            await dbContext
                .Set<TTimeJob>()
                .Where(x => ((IEnumerable<Guid>)chunk).Contains(x.Id) && x.Status == JobStatus.Idle)
                .ExecuteUpdateAsync(
                    setters =>
                        setters
                            .SetChangedAt()
                            .SetProperty(x => x.Status, JobStatus.Skipped)
                            .SetProperty(x => x.SkippedReason, reason)
                            .SetProperty(x => x.ExecutedAt, now)
                            .EndLease(RowLeaseState.Revoked)
                            .SetProperty(x => x.UpdatedAt, now),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        var skippedSet = toSkip.ToHashSet();
        var keysToClose = lockedKeys.Where(x => x.OwnerJobId is { } oid && skippedSet.Contains(oid)).ToList();
        if (keysToClose.Count > 0)
        {
            await _CloseSignalKeysInTxAsync(dbContext, keysToClose, now, cancellationToken).ConfigureAwait(false);
        }
    }

    private static Task<int> _ReleaseReadyWorkflowCompletionInTxAsync(
        TDbContext dbContext,
        Guid workflowId,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var jobs = dbContext.Set<TTimeJob>();
        return jobs.Where(x =>
                x.WorkflowId != null
                && x.WorkflowId == workflowId
                && x.Function == JobContract.WorkflowCompletionFunction
                && x.Status == JobStatus.Idle
            )
            .WhereWorkflowCompletionReady(jobs)
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetChangedAt()
                        .SetProperty(x => x.ScheduledAt, now)
                        .EndLease(RowLeaseState.Revoked)
                        .SetProperty(x => x.UpdatedAt, now),
                cancellationToken
            );
    }

    #endregion

    #region Closing_And_Detachment_Hooks

    // Closes signal keys owned by the given job IDs inside an open transaction (takes Level 4 locks in key order).
    protected override async Task CloseSignalKeysForJobsInTransactionAsync(
        TDbContext dbContext,
        IReadOnlyCollection<Guid> jobIds,
        CancellationToken cancellationToken
    )
    {
        if (jobIds.Count == 0 || !_IsSignalKeysMapped(dbContext))
        {
            return;
        }

        var lockedKeys = await _LockSignalKeysByOwnersAsync(
                dbContext,
                jobIds,
                includePendingPayload: false,
                cancellationToken
            )
            .ConfigureAwait(false);
        var openKeys = lockedKeys
            .Where(static k => k.State is JobSignalKeyState.Reserved or JobSignalKeyState.Armed)
            .ToList();
        if (openKeys.Count == 0)
        {
            return;
        }

        var now = await GetStoreUtcNowAsync(dbContext, cancellationToken).ConfigureAwait(false);
        await _CloseSignalKeysInTxAsync(dbContext, openKeys, now, cancellationToken).ConfigureAwait(false);
    }

    // Closes all open (Reserved or Armed) signal keys belonging to a workflow inside an open transaction.
    // Used by CancelWorkflowAsync and CompleteWorkflowAsync (for Succeeded/Cancelled only; NEVER for Failed).
    private async Task _CloseOpenSignalKeysForWorkflowInTxAsync(
        TDbContext dbContext,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        if (!_IsSignalKeysMapped(dbContext))
        {
            return;
        }

        var lockedKeys = await _LockSignalKeysByWorkflowIdsAsync(
                dbContext,
                [workflowId],
                includePendingPayload: false,
                cancellationToken
            )
            .ConfigureAwait(false);
        var openKeys = lockedKeys
            .Where(static k => k.State is JobSignalKeyState.Reserved or JobSignalKeyState.Armed)
            .ToList();
        if (openKeys.Count == 0)
        {
            return;
        }

        var now = await GetStoreUtcNowAsync(dbContext, cancellationToken).ConfigureAwait(false);
        await _CloseSignalKeysInTxAsync(dbContext, openKeys, now, cancellationToken).ConfigureAwait(false);
    }

    // Detaches all signal keys belonging to deleted workflows: closes any Reserved/Armed keys, drops pending payloads,
    // nulls OwnerJobId and WorkflowId, stamps WorkflowDeletedAt, and sets TombstoneExpiresAt = max(ClosedAt, now) + retention.
    private async Task _DetachSignalKeysForDeletedWorkflowsInTxAsync(
        TDbContext dbContext,
        Guid[] workflowIds,
        CancellationToken cancellationToken
    )
    {
        if (workflowIds.Length == 0 || !_IsSignalKeysMapped(dbContext))
        {
            return;
        }

        var lockedKeys = await _LockSignalKeysByWorkflowIdsAsync(
                dbContext,
                workflowIds,
                includePendingPayload: false,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (lockedKeys.Count == 0)
        {
            return;
        }

        var now = await GetStoreUtcNowAsync(dbContext, cancellationToken).ConfigureAwait(false);
        var defaultExpiry = JobContract.SafeAddOffset(now, SignalTombstoneRetention);

        // Preserve TombstoneExpiresAt = max(ClosedAt, WorkflowDeletedAt) + retention even across backward DB clock
        // adjustments: keys whose ClosedAt is already ahead of now get their own expiry; all others update in bulk.
        var futureClosedTerminalKeys = lockedKeys
            .Where(k =>
                k.State is JobSignalKeyState.Consumed or JobSignalKeyState.Closed
                && k.ClosedAt is { } closedAt
                && closedAt > now
            )
            .ToList();

        // Set-based updates over workflowIds replace per-key round trips while keeping locks acquired in key order.
        foreach (var chunk in workflowIds.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
        {
            // 1. Open keys (Reserved/Armed) close at now and expire at now + retention.
            await dbContext
                .Set<JobSignalKeyEntity>()
                .Where(x =>
                    x.WorkflowId != null
                    && ((IEnumerable<Guid>)chunk).Contains(x.WorkflowId.Value)
                    && (x.State == JobSignalKeyState.Reserved || x.State == JobSignalKeyState.Armed)
                )
                .ExecuteUpdateAsync(
                    setters =>
                        setters
                            .SetProperty(x => x.State, JobSignalKeyState.Closed)
                            .SetProperty(x => x.ClosedAt, now)
                            .SetProperty(x => x.PendingPayload, (byte[]?)null)
                            .SetProperty(x => x.EarlyReplyExpiresAt, (DateTimeOffset?)null)
                            .SetProperty(x => x.OwnerJobId, (Guid?)null)
                            .SetProperty(x => x.WorkflowId, (Guid?)null)
                            .SetProperty(x => x.WorkflowDeletedAt, now)
                            .SetProperty(x => x.TombstoneExpiresAt, defaultExpiry),
                    cancellationToken
                )
                .ConfigureAwait(false);

            // 2. Already terminal keys with ClosedAt <= now (or null) keep their State and ClosedAt and detach in bulk.
            await dbContext
                .Set<JobSignalKeyEntity>()
                .Where(x =>
                    x.WorkflowId != null
                    && ((IEnumerable<Guid>)chunk).Contains(x.WorkflowId.Value)
                    && (x.State == JobSignalKeyState.Consumed || x.State == JobSignalKeyState.Closed)
                    && (x.ClosedAt == null || x.ClosedAt <= now)
                )
                .ExecuteUpdateAsync(
                    setters =>
                        setters
                            .SetProperty(x => x.PendingPayload, (byte[]?)null)
                            .SetProperty(x => x.EarlyReplyExpiresAt, (DateTimeOffset?)null)
                            .SetProperty(x => x.OwnerJobId, (Guid?)null)
                            .SetProperty(x => x.WorkflowId, (Guid?)null)
                            .SetProperty(x => x.WorkflowDeletedAt, now)
                            .SetProperty(x => x.TombstoneExpiresAt, defaultExpiry),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        // 3. Rare backward-clock terminal keys where ClosedAt > now keep max(ClosedAt, now) + retention.
        foreach (var key in futureClosedTerminalKeys)
        {
            var expiry = JobContract.SafeAddOffset(key.ClosedAt!.Value, SignalTombstoneRetention);
            await dbContext
                .Set<JobSignalKeyEntity>()
                .Where(x =>
                    x.ScopeKey == key.ScopeKey && x.SignalName == key.SignalName && x.Occurrence == key.Occurrence
                )
                .ExecuteUpdateAsync(
                    setters =>
                        setters
                            .SetProperty(x => x.PendingPayload, (byte[]?)null)
                            .SetProperty(x => x.EarlyReplyExpiresAt, (DateTimeOffset?)null)
                            .SetProperty(x => x.OwnerJobId, (Guid?)null)
                            .SetProperty(x => x.WorkflowId, (Guid?)null)
                            .SetProperty(x => x.WorkflowDeletedAt, now)
                            .SetProperty(x => x.TombstoneExpiresAt, expiry),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
    }

    // Walks from each skipped wait job up to its first non-Skipped ancestor to decide whether its signal key must
    // close (cancelled ancestor, succeeded parent pruning an untaken decision or Catch branch, or timed-out wait) or
    // stay Reserved (failed non-wait parent).
    protected override async Task CloseSignalKeysForClosingSkippedRowsAsync(
        TDbContext dbContext,
        IReadOnlyCollection<Guid> skippedJobIds,
        CancellationToken cancellationToken
    )
    {
        if (skippedJobIds.Count == 0 || !_IsSignalKeysMapped(dbContext))
        {
            return;
        }

        var closingWaitIds = await _FilterClosingSkippedWaitIdsAsync(dbContext, skippedJobIds, cancellationToken)
            .ConfigureAwait(false);

        if (closingWaitIds.Count > 0)
        {
            await CloseSignalKeysForJobsInTransactionAsync(dbContext, closingWaitIds, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async Task<List<Guid>> _FilterClosingSkippedWaitIdsAsync(
        TDbContext dbContext,
        IReadOnlyCollection<Guid> skippedJobIds,
        CancellationToken cancellationToken
    )
    {
        if (skippedJobIds.Count == 0)
        {
            return [];
        }

        var skippedIds = skippedJobIds as Guid[] ?? [.. skippedJobIds.Distinct()];

        // Filter down to skipped wait rows first (most skips have zero wait rows, so zero ancestor walks!).
        var waitRows = new List<(Guid Id, Guid? ParentId, string? SkippedReason)>();
        foreach (var chunk in skippedIds.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
        {
            var chunkWaits = await dbContext
                .Set<TTimeJob>()
                .AsNoTracking()
                .Where(x => ((IEnumerable<Guid>)chunk).Contains(x.Id) && x.Function == JobContract.WorkflowWaitFunction)
                .Select(x => new
                {
                    x.Id,
                    x.ParentId,
                    x.SkippedReason,
                })
                .ToArrayAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var w in chunkWaits)
            {
                waitRows.Add((w.Id, w.ParentId, w.SkippedReason));
            }
        }

        if (waitRows.Count == 0)
        {
            return [];
        }

        var closingWaitIds = new List<Guid>(waitRows.Count);
        foreach (var (waitId, parentId, skippedReason) in waitRows)
        {
            if (
                string.Equals(skippedReason, ChainRunConditionRules.WaitBranchNotTakenReason, StringComparison.Ordinal)
                || string.Equals(
                    skippedReason,
                    ChainRunConditionRules.ParentCancelledSkipReason,
                    StringComparison.Ordinal
                )
                || string.Equals(
                    skippedReason,
                    ChainRunConditionRules.ParentCancelledCascadeSkipReason,
                    StringComparison.Ordinal
                )
                || string.Equals(
                    skippedReason,
                    ChainRunConditionRules.CancelledAncestorSkippedReason,
                    StringComparison.Ordinal
                )
            )
            {
                closingWaitIds.Add(waitId);
                continue;
            }

            if (await _HasClosingNonSkippedAncestorAsync(dbContext, parentId, cancellationToken).ConfigureAwait(false))
            {
                closingWaitIds.Add(waitId);
            }
        }

        return closingWaitIds;
    }

    private static async Task<bool> _HasClosingNonSkippedAncestorAsync(
        TDbContext dbContext,
        Guid? parentId,
        CancellationToken cancellationToken
    )
    {
        var currentParentId = parentId;

        for (var hop = 0; hop < JobValueLimits.MaxPredecessorWalkHops && currentParentId is { } pid; hop++)
        {
            var parent = await dbContext
                .Set<TTimeJob>()
                .AsNoTracking()
                .Where(x => x.Id == pid)
                .Select(x => new
                {
                    x.ParentId,
                    x.Function,
                    x.Status,
                })
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);

            if (parent is null)
            {
                return false;
            }

            if (parent.Status != JobStatus.Skipped)
            {
                return ChainRunConditionRules.ShouldCloseWaitSignalForNonSkippedAncestor(
                    parent.Status,
                    parent.Function
                );
            }

            currentParentId = parent.ParentId;
        }

        return false;
    }

    private static async Task _CloseSignalKeysInTxAsync(
        TDbContext dbContext,
        List<JobSignalKeyEntity> keys,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var ownedIds = new List<Guid>(keys.Count);
        var unownedKeys = new List<JobSignalKeyEntity>();

        foreach (var key in keys)
        {
            if (key.State is not (JobSignalKeyState.Reserved or JobSignalKeyState.Armed))
            {
                continue;
            }

            key.State = JobSignalKeyState.Closed;
            key.ClosedAt = now;
            key.PendingPayload = null;
            key.EarlyReplyExpiresAt = null;

            if (key.OwnerJobId is { } ownerId)
            {
                ownedIds.Add(ownerId);
            }
            else
            {
                unownedKeys.Add(key);
            }
        }

        foreach (var chunk in ownedIds.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
        {
            await dbContext
                .Set<JobSignalKeyEntity>()
                .Where(x =>
                    x.OwnerJobId != null
                    && ((IEnumerable<Guid>)chunk).Contains(x.OwnerJobId.Value)
                    && (x.State == JobSignalKeyState.Reserved || x.State == JobSignalKeyState.Armed)
                )
                .ExecuteUpdateAsync(
                    setters =>
                        setters
                            .SetProperty(x => x.State, JobSignalKeyState.Closed)
                            .SetProperty(x => x.ClosedAt, now)
                            .SetProperty(x => x.PendingPayload, (byte[]?)null)
                            .SetProperty(x => x.EarlyReplyExpiresAt, (DateTimeOffset?)null),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        foreach (var key in unownedKeys)
        {
            await dbContext
                .Set<JobSignalKeyEntity>()
                .Where(x =>
                    x.ScopeKey == key.ScopeKey
                    && x.SignalName == key.SignalName
                    && x.Occurrence == key.Occurrence
                    && (x.State == JobSignalKeyState.Reserved || x.State == JobSignalKeyState.Armed)
                )
                .ExecuteUpdateAsync(
                    setters =>
                        setters
                            .SetProperty(x => x.State, JobSignalKeyState.Closed)
                            .SetProperty(x => x.ClosedAt, now)
                            .SetProperty(x => x.PendingPayload, (byte[]?)null)
                            .SetProperty(x => x.EarlyReplyExpiresAt, (DateTimeOffset?)null),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
    }

    #endregion

    #region Bounded_Sweeps

    private static async Task<JobSignalSweepResult> _SweepPostgreSqlAsync(
        DbConnection connection,
        JobSignalKeyRelationalMapping m,
        int maxBatchSize,
        CancellationToken cancellationToken
    )
    {
        var expiredUnmatched = new List<ExpiredUnmatchedSignalReply>();

        await using (var cmd = connection.CreateCommand())
        {
            // Inline the enum state literal and use statement_timestamp() (STABLE) so PostgreSQL uses an Index Cond
            // bound on IX_JobSignalKeys_EarlyReplyExpiresAt instead of scanning future-only rows.
            // The rows are locked in a WITH query, which must run once; MATERIALIZED says so. In an IN subquery a nested
            // loop can run the LIMIT again for each outer row; each run skips what this statement already deleted and
            // takes another row.
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
            cmd.CommandText = $"""
                WITH doomed AS MATERIALIZED (
                    SELECT ctid
                    FROM {m.Table}
                    WHERE {m.State} = '{nameof(JobSignalKeyState.Unmatched)}'
                      AND {m.OwnerJobId} IS NULL
                      AND {m.EarlyReplyExpiresAt} IS NOT NULL
                      AND {m.EarlyReplyExpiresAt} <= statement_timestamp()
                    ORDER BY {m.EarlyReplyExpiresAt}
                    LIMIT @batchSize
                    FOR UPDATE SKIP LOCKED
                )
                DELETE FROM {m.Table} AS target
                USING doomed
                WHERE target.ctid = doomed.ctid
                RETURNING {m.SignalName}, {m.Occurrence}, {m.TenantId}, {m.PayloadVersion}, {m.ReceivedAt};
                """;
#pragma warning restore CA2100
            _AddParameter(cmd, "batchSize", maxBatchSize, DbType.Int32);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                expiredUnmatched.Add(
                    new ExpiredUnmatchedSignalReply
                    {
                        SignalName = reader.GetString(0),
                        Occurrence = reader.GetString(1),
                        TenantId = await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false)
                            ? null
                            : reader.GetString(2),
                        Version = await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false)
                            ? null
                            : reader.GetString(3),
                        ReceivedAt = await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false)
                            ? null
                            : await reader
                                .GetFieldValueAsync<DateTimeOffset>(4, cancellationToken)
                                .ConfigureAwait(false),
                    }
                );
            }
        }

        int deletedTombstones;
        await using (var cmd = connection.CreateCommand())
        {
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
            cmd.CommandText = $"""
                WITH doomed AS MATERIALIZED (
                    SELECT ctid
                    FROM {m.Table}
                    WHERE {m.OwnerJobId} IS NULL
                      AND {m.State} IN ('{nameof(JobSignalKeyState.Consumed)}', '{nameof(JobSignalKeyState.Closed)}')
                      AND {m.TombstoneExpiresAt} IS NOT NULL
                      AND {m.TombstoneExpiresAt} <= statement_timestamp()
                    ORDER BY {m.TombstoneExpiresAt}
                    LIMIT @batchSize
                    FOR UPDATE SKIP LOCKED
                )
                DELETE FROM {m.Table} AS target
                USING doomed
                WHERE target.ctid = doomed.ctid;
                """;
#pragma warning restore CA2100
            _AddParameter(cmd, "batchSize", maxBatchSize, DbType.Int32);

            deletedTombstones = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return new JobSignalSweepResult
        {
            ExpiredUnmatchedReplies = expiredUnmatched,
            DeletedTombstones = deletedTombstones,
        };
    }

    private static async Task<JobSignalSweepResult> _SweepSqlServerAsync(
        DbConnection connection,
        JobSignalKeyRelationalMapping m,
        int maxBatchSize,
        CancellationToken cancellationToken
    )
    {
        var expiredUnmatched = new List<ExpiredUnmatchedSignalReply>();

        await using (var cmd = connection.CreateCommand())
        {
            // Inline the enum state literal so SQL Server matches the filtered index IX_JobSignalKeys_EarlyReplyExpiresAt.
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
            cmd.CommandText = $"""
                WITH target AS (
                    SELECT TOP (@batchSize) *
                    FROM {m.Table} {JobsSqlDialects.SqlServerSkipLockedDeleteHint}
                    WHERE {m.State} = '{nameof(JobSignalKeyState.Unmatched)}'
                      AND {m.OwnerJobId} IS NULL
                      AND {m.EarlyReplyExpiresAt} IS NOT NULL
                      AND {m.EarlyReplyExpiresAt} <= TODATETIMEOFFSET(SYSUTCDATETIME(), 0)
                    ORDER BY {m.EarlyReplyExpiresAt}
                )
                DELETE FROM target
                OUTPUT DELETED.{m.SignalName}, DELETED.{m.Occurrence}, DELETED.{m.TenantId}, DELETED.{m.PayloadVersion}, DELETED.{m.ReceivedAt};
                """;
#pragma warning restore CA2100
            _AddParameter(cmd, "batchSize", maxBatchSize, DbType.Int32);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                expiredUnmatched.Add(
                    new ExpiredUnmatchedSignalReply
                    {
                        SignalName = reader.GetString(0),
                        Occurrence = reader.GetString(1),
                        TenantId = await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false)
                            ? null
                            : reader.GetString(2),
                        Version = await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false)
                            ? null
                            : reader.GetString(3),
                        ReceivedAt = await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false)
                            ? null
                            : await reader
                                .GetFieldValueAsync<DateTimeOffset>(4, cancellationToken)
                                .ConfigureAwait(false),
                    }
                );
            }
        }

        int deletedTombstones;
        await using (var cmd = connection.CreateCommand())
        {
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
            cmd.CommandText = $"""
                WITH target AS (
                    SELECT TOP (@batchSize) *
                    FROM {m.Table} {JobsSqlDialects.SqlServerSkipLockedDeleteHint}
                    WHERE {m.OwnerJobId} IS NULL
                      AND {m.State} IN ('{nameof(JobSignalKeyState.Consumed)}', '{nameof(JobSignalKeyState.Closed)}')
                      AND {m.TombstoneExpiresAt} IS NOT NULL
                      AND {m.TombstoneExpiresAt} <= TODATETIMEOFFSET(SYSUTCDATETIME(), 0)
                    ORDER BY {m.TombstoneExpiresAt}
                )
                DELETE FROM target;
                """;
#pragma warning restore CA2100
            _AddParameter(cmd, "batchSize", maxBatchSize, DbType.Int32);

            deletedTombstones = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return new JobSignalSweepResult
        {
            ExpiredUnmatchedReplies = expiredUnmatched,
            DeletedTombstones = deletedTombstones,
        };
    }

    private async Task<JobSignalSweepResult> _SweepPortableAsync(
        TDbContext dbContext,
        int maxBatchSize,
        CancellationToken cancellationToken
    )
    {
        var now = TimeProvider.GetUtcNow();
        var signalKeys = dbContext.Set<JobSignalKeyEntity>();

        var expiredRows = await signalKeys
            .AsNoTracking()
            .Where(x =>
                x.State == JobSignalKeyState.Unmatched
                && x.OwnerJobId == null
                && x.EarlyReplyExpiresAt != null
                && x.EarlyReplyExpiresAt <= now
            )
            .OrderBy(x => x.EarlyReplyExpiresAt)
            .Take(maxBatchSize)
            .ToArrayAsync(cancellationToken)
            .ConfigureAwait(false);

        var expiredMeta = new List<ExpiredUnmatchedSignalReply>(expiredRows.Length);
        foreach (var row in expiredRows)
        {
            var removed = await signalKeys
                .Where(x =>
                    x.ScopeKey == row.ScopeKey
                    && x.SignalName == row.SignalName
                    && x.Occurrence == row.Occurrence
                    && x.State == JobSignalKeyState.Unmatched
                    && x.OwnerJobId == null
                    && x.EarlyReplyExpiresAt <= now
                )
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);

            if (removed == 1)
            {
                expiredMeta.Add(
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

        var deletedTombstones = await signalKeys
            .Where(x =>
                x.OwnerJobId == null
                && (x.State == JobSignalKeyState.Consumed || x.State == JobSignalKeyState.Closed)
                && x.TombstoneExpiresAt != null
                && x.TombstoneExpiresAt <= now
            )
            .OrderBy(x => x.TombstoneExpiresAt)
            .Take(maxBatchSize)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);

        return new JobSignalSweepResult
        {
            ExpiredUnmatchedReplies = expiredMeta,
            DeletedTombstones = deletedTombstones,
        };
    }

    #endregion

    #region Discovery_And_Locking_Helpers

    private static Task<List<Guid>> _DiscoverWaitSettlementMemberIdsAsync(
        TDbContext dbContext,
        Guid waitJobId,
        CancellationToken cancellationToken
    ) => _DiscoverSubtreeMemberIdsAsync(dbContext, [waitJobId], cancellationToken);

    private static async Task<List<Guid>> _DiscoverSubtreeMemberIdsAsync(
        TDbContext dbContext,
        Guid[] rootJobIds,
        CancellationToken cancellationToken
    )
    {
        if (rootJobIds.Length == 0)
        {
            return [];
        }

        var jobs = dbContext.Set<TTimeJob>();
        var discovered = new HashSet<Guid>(rootJobIds);
        var frontier = new List<Guid>(discovered);

        // Discover the full reachable subtree (direct successors + Catch subtree + OnSuccess subtree for
        // cancellation, timeout pruning, or chained waits). Bounded by MaxChainDepth / MaxWorkflowNodes.
        for (var depth = 0; frontier.Count > 0 && depth < JobValueLimits.MaxPredecessorWalkHops; depth++)
        {
            var nextFrontier = new List<Guid>();
            foreach (var chunk in frontier.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
            {
                var childIds = await jobs.AsNoTracking()
                    .Where(x => x.ParentId != null && ((IEnumerable<Guid>)chunk).Contains(x.ParentId.Value))
                    .Select(x => x.Id)
                    .ToArrayAsync(cancellationToken)
                    .ConfigureAwait(false);

                foreach (var childId in childIds)
                {
                    if (discovered.Add(childId))
                    {
                        nextFrontier.Add(childId);
                    }
                }
            }

            frontier = nextFrontier;
        }

        return [.. discovered];
    }

    // Level 2 lock: locks all requested TimeJob rows in SQL ORDER BY Id order using FOR UPDATE (PG) or
    // WITH (UPDLOCK, ROWLOCK) (SQL Server) so concurrent writers never invert lock order even under SQL Server's
    // uniqueidentifier byte ordering.
    private static async Task<Dictionary<Guid, LockedTimeJob>> _LockTimeJobsByIdOrderAsync(
        TDbContext dbContext,
        List<Guid> ids,
        CancellationToken cancellationToken
    )
    {
        var result = new Dictionary<Guid, LockedTimeJob>(ids.Count);
        if (ids.Count == 0)
        {
            return result;
        }

        var distinctIds = ids.Distinct().ToArray();
        var provider = dbContext.Database.ProviderName;
        var jobs = JobsEntityTable.For<TTimeJob>(dbContext);
        var table = jobs.Name;
        var leaseCols = JobsLeaseColumns.For(jobs);

        var idCol = jobs.Column(nameof(TimeJobEntity.Id));
        var parentCol = jobs.Column(nameof(TimeJobEntity.ParentId));
        var workflowCol = jobs.Column(nameof(TimeJobEntity.WorkflowId));
        var funcCol = jobs.Column(nameof(TimeJobEntity.Function));
        var statusCol = jobs.Column(nameof(TimeJobEntity.Status));
        var runCondCol = jobs.Column(nameof(TimeJobEntity.RunCondition));
        var decPathCol = jobs.Column(nameof(TimeJobEntity.DecisionPath));
        var scheduledAtCol = jobs.Column(nameof(TimeJobEntity.ScheduledAt));
        var cancelCol = jobs.Column(nameof(TimeJobEntity.CancelRequested));
        var sigNameCol = jobs.Column(nameof(TimeJobEntity.SignalName));
        var sigVerCol = jobs.Column(nameof(TimeJobEntity.SignalVersion));
        var sigOccCol = jobs.Column(nameof(TimeJobEntity.SignalOccurrence));
        var timeoutCol = jobs.Column(nameof(TimeJobEntity.WaitTimeoutTicks));
        var armedAtCol = jobs.Column(nameof(TimeJobEntity.WaitArmedAt));

        var connection = JobsLeaseRows.Connection(dbContext);
        var transaction = JobsLeaseRows.Transaction(dbContext);

        var selectCols =
            $"{idCol}, {parentCol}, {workflowCol}, {funcCol}, {statusCol}, {runCondCol}, {decPathCol}, {scheduledAtCol}, {cancelCol}, "
            + $"{sigNameCol}, {sigVerCol}, {sigOccCol}, {timeoutCol}, {armedAtCol}, "
            + $"{leaseCols.Generation}, {leaseCols.State}, {leaseCols.ExpiresAt}, {leaseCols.Holder}, {leaseCols.TakeoverCount}";

        // Use a single JSON-list parameter on PostgreSQL (jsonb_array_elements_text) and SQL Server (OPENJSON) so
        // large batches lock every row in one ORDER BY Id statement without hitting SQL Server's 2,100-parameter limit.
        if (provider is JobsSqlDialects.PostgreSql or "Microsoft.EntityFrameworkCore.SqlServer")
        {
            await _LockTimeJobsBatchAsync(
                    connection,
                    transaction,
                    provider,
                    table,
                    idCol,
                    selectCols,
                    distinctIds,
                    result,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        else
        {
            Array.Sort(distinctIds);
            foreach (var chunk in distinctIds.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
            {
                await _LockTimeJobsBatchAsync(
                        connection,
                        transaction,
                        provider,
                        table,
                        idCol,
                        selectCols,
                        chunk,
                        result,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
        }

        return result;
    }

    private static async Task _LockTimeJobsBatchAsync(
        DbConnection connection,
        DbTransaction? transaction,
        string? provider,
        string table,
        string idCol,
        string selectCols,
        Guid[] batchIds,
        Dictionary<Guid, LockedTimeJob> result,
        CancellationToken cancellationToken
    )
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;

        var inClause = _BindGuidListClause(cmd, provider, idCol, "ids", batchIds);
        string sql = provider switch
        {
            JobsSqlDialects.PostgreSql => $"""
                SELECT {selectCols}
                FROM {table}
                WHERE {inClause}
                ORDER BY {idCol}
                FOR UPDATE
                """,
            "Microsoft.EntityFrameworkCore.SqlServer" => $"""
                SELECT {selectCols}
                FROM {table} WITH (UPDLOCK, ROWLOCK)
                WHERE {inClause}
                ORDER BY {idCol}
                """,
            _ => $"""
                SELECT {selectCols}
                FROM {table}
                WHERE {inClause}
                ORDER BY {idCol}
                """,
        };

#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
        cmd.CommandText = sql;
#pragma warning restore CA2100

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = reader.GetGuid(0);
            var parentId = await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false)
                ? (Guid?)null
                : reader.GetGuid(1);
            var workflowId = await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false)
                ? (Guid?)null
                : reader.GetGuid(2);
            var function = reader.GetString(3);
            var status = Enum.Parse<JobStatus>(reader.GetString(4), ignoreCase: false);
            var runCondition = await reader.IsDBNullAsync(5, cancellationToken).ConfigureAwait(false)
                ? (RunCondition?)null
                : Enum.Parse<RunCondition>(reader.GetString(5), ignoreCase: false);
            var decisionPath = await reader.IsDBNullAsync(6, cancellationToken).ConfigureAwait(false)
                ? null
                : reader.GetString(6);
            // SQLite keeps this column as UTC text without an offset, whose zone the driver takes from an app-wide switch.
            DateTimeOffset? scheduledAt =
                await reader.IsDBNullAsync(7, cancellationToken).ConfigureAwait(false) ? null
                : string.Equals(provider, JobsSqlDialects.Sqlite, StringComparison.Ordinal)
                    ? JobsStoreClock.AsInstant(reader.GetDateTime(7))
                : await reader.GetFieldValueAsync<DateTimeOffset>(7, cancellationToken).ConfigureAwait(false);
            var cancelRequested = reader.GetBoolean(8);
            var sigName = await reader.IsDBNullAsync(9, cancellationToken).ConfigureAwait(false)
                ? null
                : reader.GetString(9);
            var sigVer = await reader.IsDBNullAsync(10, cancellationToken).ConfigureAwait(false)
                ? null
                : reader.GetString(10);
            var sigOcc = await reader.IsDBNullAsync(11, cancellationToken).ConfigureAwait(false)
                ? null
                : reader.GetString(11);
            var timeoutTicks = await reader.IsDBNullAsync(12, cancellationToken).ConfigureAwait(false)
                ? (long?)null
                : reader.GetInt64(12);
            var armedAt = await reader.IsDBNullAsync(13, cancellationToken).ConfigureAwait(false)
                ? (DateTimeOffset?)null
                : await reader.GetFieldValueAsync<DateTimeOffset>(13, cancellationToken).ConfigureAwait(false);

            var generation = reader.GetInt64(14);
            var leaseState = (RowLeaseState)Convert.ToInt32(reader.GetValue(15), CultureInfo.InvariantCulture);
            var leaseExpiresAt = await reader.IsDBNullAsync(16, cancellationToken).ConfigureAwait(false)
                ? (DateTimeOffset?)null
                : await reader.GetFieldValueAsync<DateTimeOffset>(16, cancellationToken).ConfigureAwait(false);
            var leaseHolder = await reader.IsDBNullAsync(17, cancellationToken).ConfigureAwait(false)
                ? null
                : reader.GetString(17);
            var takeoverCount = reader.GetInt32(18);

            result[id] = new LockedTimeJob
            {
                Id = id,
                ParentId = parentId,
                WorkflowId = workflowId,
                Function = function,
                Status = status,
                RunCondition = runCondition,
                DecisionPath = decisionPath,
                ScheduledAt = scheduledAt,
                CancelRequested = cancelRequested,
                SignalName = sigName,
                SignalVersion = sigVer,
                SignalOccurrence = sigOcc,
                WaitTimeoutTicks = timeoutTicks,
                WaitArmedAt = armedAt,
                Lease = new RowLeaseSnapshot(generation, leaseState, leaseExpiresAt, leaseHolder, takeoverCount),
            };
        }
    }

    private static string _BindGuidListClause(
        DbCommand cmd,
        string? provider,
        string columnSql,
        string paramName,
        Guid[] ids
    )
    {
        if (string.Equals(provider, JobsSqlDialects.PostgreSql, StringComparison.Ordinal))
        {
            _AddParameter(cmd, paramName, JsonSerializer.Serialize(ids), DbType.String);
            return $"{columnSql} IN (SELECT value::uuid FROM jsonb_array_elements_text(CAST(@{paramName} AS jsonb)) AS value)";
        }

        if (string.Equals(provider, "Microsoft.EntityFrameworkCore.SqlServer", StringComparison.Ordinal))
        {
            _AddParameter(cmd, paramName, JsonSerializer.Serialize(ids), DbType.String);
            return $"{columnSql} IN (SELECT CAST([value] AS uniqueidentifier) FROM OPENJSON(@{paramName}))";
        }

        var names = new string[ids.Length];
        for (var i = 0; i < ids.Length; i++)
        {
            var pName = $"{paramName}_{i.ToString(CultureInfo.InvariantCulture)}";
            names[i] = "@" + pName;
            _AddParameter(cmd, pName, ids[i], DbType.Guid);
        }

        return $"{columnSql} IN ({string.Join(", ", names)})";
    }

    // Level 3 lock: locks the workflow completion row.
    private static async Task _LockWorkflowCompletionRowAsync(
        TDbContext dbContext,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        var mapping = TimeJobRelationalMapping.Create<TDbContext, TTimeJob>(dbContext);
        var provider = dbContext.Database.ProviderName;
        var connection = JobsLeaseRows.Connection(dbContext);
        var transaction = JobsLeaseRows.Transaction(dbContext);

        string sql = provider switch
        {
            JobsSqlDialects.PostgreSql => $"""
                SELECT {mapping.Id}
                FROM {mapping.Table}
                WHERE {mapping.WorkflowId} IS NOT NULL
                  AND {mapping.WorkflowId} = @workflowId
                  AND {mapping.Function} = @completionFunction
                FOR UPDATE
                """,
            "Microsoft.EntityFrameworkCore.SqlServer" => $"""
                SELECT {mapping.Id}
                FROM {mapping.Table} WITH (UPDLOCK, ROWLOCK)
                WHERE {mapping.WorkflowId} IS NOT NULL
                  AND {mapping.WorkflowId} = @workflowId
                  AND {mapping.Function} = @completionFunction
                """,
            _ => $"""
                SELECT {mapping.Id}
                FROM {mapping.Table}
                WHERE {mapping.WorkflowId} IS NOT NULL
                  AND {mapping.WorkflowId} = @workflowId
                  AND {mapping.Function} = @completionFunction
                """,
        };

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
        cmd.CommandText = sql;
#pragma warning restore CA2100
        _AddParameter(cmd, "workflowId", workflowId, DbType.Guid);
        _AddParameter(cmd, "completionFunction", JobContract.WorkflowCompletionFunction, DbType.String);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            // Drain to guarantee lock acquisition before returning.
        }
    }

    // Level 4 lock: locks a single JobSignalKeys row by canonical key.
    private static async Task<JobSignalKeyEntity?> _LockSingleSignalKeyAsync(
        TDbContext dbContext,
        string scopeKey,
        string signalName,
        string occurrence,
        bool includePendingPayload,
        CancellationToken cancellationToken
    )
    {
        var m = JobSignalKeyRelationalMapping.Create(dbContext);
        var where = $"{m.ScopeKey} = @scopeKey AND {m.SignalName} = @signalName AND {m.Occurrence} = @occurrence";
        var rows = await _LockSignalKeysWithSqlAsync(
                dbContext,
                m,
                where,
                cmd =>
                {
                    _AddParameter(cmd, "scopeKey", scopeKey, DbType.String);
                    _AddParameter(cmd, "signalName", signalName, DbType.String);
                    _AddParameter(cmd, "occurrence", occurrence, DbType.String);
                },
                includePendingPayload,
                cancellationToken
            )
            .ConfigureAwait(false);
        return rows.Count > 0 ? rows[0] : null;
    }

    // Level 4 lock: locks all JobSignalKeys owned by any of ownerIds OR matching the primary key, in ordinal key order.
    private static Task<List<JobSignalKeyEntity>> _LockSignalKeysByOwnerOrPrimaryAsync(
        TDbContext dbContext,
        IReadOnlyCollection<Guid> ownerIds,
        (string ScopeKey, string SignalName, string Occurrence) primaryKey,
        bool includePendingPayload,
        CancellationToken cancellationToken
    )
    {
        var distinct = ownerIds as Guid[] ?? [.. ownerIds.Distinct()];
        var m = JobSignalKeyRelationalMapping.Create(dbContext);
        var provider = dbContext.Database.ProviderName;

        if (
            provider is JobsSqlDialects.PostgreSql or "Microsoft.EntityFrameworkCore.SqlServer"
            || distinct.Length <= JobsLeaseGrant.MaxVersionTokensPerStatement
        )
        {
            return _LockSignalKeysWithDynamicWhereAsync(
                dbContext,
                m,
                cmd =>
                {
                    _AddParameter(cmd, "scopeKey", primaryKey.ScopeKey, DbType.String);
                    _AddParameter(cmd, "signalName", primaryKey.SignalName, DbType.String);
                    _AddParameter(cmd, "occurrence", primaryKey.Occurrence, DbType.String);
                    var ownerClause =
                        distinct.Length > 0
                            ? $"{m.OwnerJobId} IS NOT NULL AND {_BindGuidListClause(cmd, provider, m.OwnerJobId, "oids", distinct)}"
                            : "1 = 0";
                    return $"({m.ScopeKey} = @scopeKey AND {m.SignalName} = @signalName AND {m.Occurrence} = @occurrence) OR ({ownerClause})";
                },
                includePendingPayload,
                cancellationToken
            );
        }

        return _LockSignalKeysByOwnerOrPrimaryChunkedAsync(
            dbContext,
            distinct,
            primaryKey,
            includePendingPayload,
            cancellationToken
        );
    }

    private static async Task<List<JobSignalKeyEntity>> _LockSignalKeysByOwnerOrPrimaryChunkedAsync(
        TDbContext dbContext,
        Guid[] distinct,
        (string ScopeKey, string SignalName, string Occurrence) primaryKey,
        bool includePendingPayload,
        CancellationToken cancellationToken
    )
    {
        var seen = new HashSet<(string, string, string)>();
        var result = new List<JobSignalKeyEntity>();
        var primary = await _LockSingleSignalKeyAsync(
                dbContext,
                primaryKey.ScopeKey,
                primaryKey.SignalName,
                primaryKey.Occurrence,
                includePendingPayload,
                cancellationToken
            )
            .ConfigureAwait(false);
        if (primary is not null && seen.Add((primary.ScopeKey, primary.SignalName, primary.Occurrence)))
        {
            result.Add(primary);
        }

        foreach (var chunk in distinct.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
        {
            var rows = await _LockSignalKeysByOwnersAsync(dbContext, chunk, includePendingPayload, cancellationToken)
                .ConfigureAwait(false);
            foreach (var row in rows)
            {
                if (seen.Add((row.ScopeKey, row.SignalName, row.Occurrence)))
                {
                    result.Add(row);
                }
            }
        }

        return result;
    }

    // Level 4 lock: locks all JobSignalKeys owned by ownerIds in ordinal key order.
    private static Task<List<JobSignalKeyEntity>> _LockSignalKeysByOwnersAsync(
        TDbContext dbContext,
        IReadOnlyCollection<Guid> ownerIds,
        bool includePendingPayload,
        CancellationToken cancellationToken
    )
    {
        var distinct = ownerIds as Guid[] ?? [.. ownerIds.Distinct()];
        if (distinct.Length == 0)
        {
            return Task.FromResult(new List<JobSignalKeyEntity>());
        }

        var m = JobSignalKeyRelationalMapping.Create(dbContext);
        var provider = dbContext.Database.ProviderName;
        if (
            provider is JobsSqlDialects.PostgreSql or "Microsoft.EntityFrameworkCore.SqlServer"
            || distinct.Length <= JobsLeaseGrant.MaxVersionTokensPerStatement
        )
        {
            return _LockSignalKeysWithDynamicWhereAsync(
                dbContext,
                m,
                cmd =>
                    $"{m.OwnerJobId} IS NOT NULL AND {_BindGuidListClause(cmd, provider, m.OwnerJobId, "oids", distinct)}",
                includePendingPayload,
                cancellationToken
            );
        }

        return _LockSignalKeysByGuidColumnChunkedAsync(
            dbContext,
            m,
            m.OwnerJobId,
            distinct,
            includePendingPayload,
            cancellationToken
        );
    }

    // Level 4 lock: locks all JobSignalKeys belonging to workflowIds in ordinal key order.
    private static Task<List<JobSignalKeyEntity>> _LockSignalKeysByWorkflowIdsAsync(
        TDbContext dbContext,
        IReadOnlyCollection<Guid> workflowIds,
        bool includePendingPayload,
        CancellationToken cancellationToken
    )
    {
        var distinct = workflowIds as Guid[] ?? [.. workflowIds.Distinct()];
        if (distinct.Length == 0)
        {
            return Task.FromResult(new List<JobSignalKeyEntity>());
        }

        var m = JobSignalKeyRelationalMapping.Create(dbContext);
        var provider = dbContext.Database.ProviderName;
        if (
            provider is JobsSqlDialects.PostgreSql or "Microsoft.EntityFrameworkCore.SqlServer"
            || distinct.Length <= JobsLeaseGrant.MaxVersionTokensPerStatement
        )
        {
            return _LockSignalKeysWithDynamicWhereAsync(
                dbContext,
                m,
                cmd =>
                    $"{m.WorkflowId} IS NOT NULL AND {_BindGuidListClause(cmd, provider, m.WorkflowId, "wfids", distinct)}",
                includePendingPayload,
                cancellationToken
            );
        }

        return _LockSignalKeysByGuidColumnChunkedAsync(
            dbContext,
            m,
            m.WorkflowId,
            distinct,
            includePendingPayload,
            cancellationToken
        );
    }

    private static async Task<List<JobSignalKeyEntity>> _LockSignalKeysByGuidColumnChunkedAsync(
        TDbContext dbContext,
        JobSignalKeyRelationalMapping m,
        string columnSql,
        Guid[] distinct,
        bool includePendingPayload,
        CancellationToken cancellationToken
    )
    {
        var provider = dbContext.Database.ProviderName;
        var rows = new List<JobSignalKeyEntity>();
        Array.Sort(distinct);
        foreach (var chunk in distinct.Chunk(JobsLeaseGrant.MaxVersionTokensPerStatement))
        {
            var chunkRows = await _LockSignalKeysWithDynamicWhereAsync(
                    dbContext,
                    m,
                    cmd => $"{columnSql} IS NOT NULL AND {_BindGuidListClause(cmd, provider, columnSql, "ids", chunk)}",
                    includePendingPayload,
                    cancellationToken
                )
                .ConfigureAwait(false);
            rows.AddRange(chunkRows);
        }

        return rows;
    }

    private static Task<List<JobSignalKeyEntity>> _LockSignalKeysWithSqlAsync(
        TDbContext dbContext,
        JobSignalKeyRelationalMapping m,
        string whereClause,
        Action<DbCommand> bindParameters,
        bool includePendingPayload,
        CancellationToken cancellationToken
    ) =>
        _LockSignalKeysWithDynamicWhereAsync(
            dbContext,
            m,
            cmd =>
            {
                bindParameters(cmd);
                return whereClause;
            },
            includePendingPayload,
            cancellationToken
        );

    private static async Task<List<JobSignalKeyEntity>> _LockSignalKeysWithDynamicWhereAsync(
        TDbContext dbContext,
        JobSignalKeyRelationalMapping m,
        Func<DbCommand, string> buildWhereAndBind,
        bool includePendingPayload,
        CancellationToken cancellationToken
    )
    {
        var provider = dbContext.Database.ProviderName;
        var isSqlite = string.Equals(provider, JobsSqlDialects.Sqlite, StringComparison.Ordinal);
        var connection = JobsLeaseRows.Connection(dbContext);
        var transaction = JobsLeaseRows.Transaction(dbContext);

        var payloadCol = includePendingPayload ? m.PendingPayload : "NULL";
        var cols =
            $"{m.ScopeKey}, {m.SignalName}, {m.Occurrence}, {m.TenantId}, {m.OwnerJobId}, {m.WorkflowId}, "
            + $"{m.ExpectedVersion}, {m.State}, {m.PayloadVersion}, {m.PayloadDigest}, {payloadCol}, "
            + $"{m.ReceivedAt}, {m.EarlyReplyExpiresAt}, {m.ClosedAt}, {m.WorkflowDeletedAt}, {m.TombstoneExpiresAt}";

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        var whereClause = buildWhereAndBind(cmd);

        string sql = provider switch
        {
            JobsSqlDialects.PostgreSql => $"""
                SELECT {cols}
                FROM {m.Table}
                WHERE {whereClause}
                ORDER BY {m.ScopeKey}, {m.SignalName}, {m.Occurrence}
                FOR UPDATE
                """,
            "Microsoft.EntityFrameworkCore.SqlServer" => $"""
                SELECT {cols}
                FROM {m.Table} WITH (UPDLOCK, ROWLOCK)
                WHERE {whereClause}
                ORDER BY {m.ScopeKey}, {m.SignalName}, {m.Occurrence}
                """,
            _ => $"""
                SELECT {cols}
                FROM {m.Table}
                WHERE {whereClause}
                ORDER BY {m.ScopeKey}, {m.SignalName}, {m.Occurrence}
                """,
        };

#pragma warning disable CA2100 // SQL identifiers are provider-delimited EF metadata; runtime values are parameters.
        cmd.CommandText = sql;
#pragma warning restore CA2100

        var rows = new List<JobSignalKeyEntity>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(
                new JobSignalKeyEntity
                {
                    ScopeKey = reader.GetString(0),
                    SignalName = reader.GetString(1),
                    Occurrence = reader.GetString(2),
                    TenantId = await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false)
                        ? null
                        : reader.GetString(3),
                    OwnerJobId = await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false)
                        ? null
                        : reader.GetGuid(4),
                    WorkflowId = await reader.IsDBNullAsync(5, cancellationToken).ConfigureAwait(false)
                        ? null
                        : reader.GetGuid(5),
                    ExpectedVersion = await reader.IsDBNullAsync(6, cancellationToken).ConfigureAwait(false)
                        ? null
                        : reader.GetString(6),
                    State = Enum.Parse<JobSignalKeyState>(reader.GetString(7), ignoreCase: false),
                    PayloadVersion = await reader.IsDBNullAsync(8, cancellationToken).ConfigureAwait(false)
                        ? null
                        : reader.GetString(8),
                    PayloadDigest = await reader.IsDBNullAsync(9, cancellationToken).ConfigureAwait(false)
                        ? null
                        : reader.GetString(9),
                    PendingPayload =
                        !includePendingPayload
                        || await reader.IsDBNullAsync(10, cancellationToken).ConfigureAwait(false)
                            ? null
                            : await reader.GetFieldValueAsync<byte[]>(10, cancellationToken).ConfigureAwait(false),
                    ReceivedAt = await _ReadNullableSignalTimestampAsync(reader, 11, isSqlite, cancellationToken)
                        .ConfigureAwait(false),
                    EarlyReplyExpiresAt = await _ReadNullableSignalTimestampAsync(
                            reader,
                            12,
                            isSqlite,
                            cancellationToken
                        )
                        .ConfigureAwait(false),
                    ClosedAt = await _ReadNullableSignalTimestampAsync(reader, 13, isSqlite, cancellationToken)
                        .ConfigureAwait(false),
                    WorkflowDeletedAt = await _ReadNullableSignalTimestampAsync(reader, 14, isSqlite, cancellationToken)
                        .ConfigureAwait(false),
                    TombstoneExpiresAt = await _ReadNullableSignalTimestampAsync(
                            reader,
                            15,
                            isSqlite,
                            cancellationToken
                        )
                        .ConfigureAwait(false),
                }
            );
        }

        return rows;
    }

    private static async Task<DateTimeOffset?> _ReadNullableSignalTimestampAsync(
        DbDataReader reader,
        int ordinal,
        bool isSqlite,
        CancellationToken cancellationToken
    )
    {
        if (await reader.IsDBNullAsync(ordinal, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        if (isSqlite)
        {
            var ticks = reader.GetInt64(ordinal);
            return new DateTimeOffset(ticks, TimeSpan.Zero);
        }

        return await reader.GetFieldValueAsync<DateTimeOffset>(ordinal, cancellationToken).ConfigureAwait(false);
    }

    #endregion

    #region Utilities

    private static void _ValidateSignalSendRequest(JobSignalSendRequest request)
    {
        Argument.IsNotNull(request);
        if (request.TenantId is not null)
        {
            JobContract.ValidateName(request.TenantId);
            Argument.HasMaxLength(request.TenantId, JobsTenancyOptions.TenantIdMaxLength);
        }

        JobContract.ValidateName(request.SignalName);
        JobContract.ValidateVersion(request.Version);
        JobContract.ValidateName(request.Occurrence);
        Argument.IsNotNullOrWhiteSpace(request.PayloadDigest);
        Argument.IsNotNull(request.Payload);
        JobContract.ValidateWaitTimeout(request.EarlyReplyLifetime, nameof(request.EarlyReplyLifetime));
        Argument.IsPositive(request.MaxUnmatchedReplies);
    }

    private static void _ValidateSignalModelOrdinalIfSupported(DbContext dbContext)
    {
        if (
            dbContext.Database.ProviderName
            is "Npgsql.EntityFrameworkCore.PostgreSQL"
                or "Microsoft.EntityFrameworkCore.SqlServer"
        )
        {
            JobSignalKeyConfigurations.ValidateOrdinalScope(dbContext);
        }
    }

    private static bool _MatchesPayload(JobSignalKeyEntity keyRow, string version, string digest) =>
        string.Equals(keyRow.PayloadVersion, version, StringComparison.Ordinal)
        && string.Equals(keyRow.PayloadDigest, digest, StringComparison.Ordinal);

    private void _LogDiscardedEarlyReplies(List<DiscardedWaitEarlyReply> discarded)
    {
        if (discarded.Count == 0)
        {
            return;
        }

        foreach (var entry in discarded)
        {
            JobsSignalLog.EarlyReplyVersionMismatchDiscarded(
                Logger,
                entry.WorkflowId,
                entry.WaitJobId,
                entry.SignalName,
                entry.ExpectedVersion,
                entry.ActualVersion
            );
        }
    }

    private async Task<TResult> _ExecuteSignalTransactionWithDeadlockRetryAsync<TResult>(
        Func<TDbContext, CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken
    )
    {
        for (var retry = 0; ; retry++)
        {
            var commitStarted = false;
            ISqlDialect? dialect = null;
            try
            {
                return await JobsStoreTransaction
                    .ExecuteAsync<TDbContext, TResult>(
                        DbContextFactory,
                        async (attempt, ct) =>
                        {
                            dialect = JobsSqlDialects.Resolve(attempt.DbContext);
                            var result = await operation(attempt.DbContext, ct).ConfigureAwait(false);
                            commitStarted = true;
                            await attempt.CommitAsync(ct).ConfigureAwait(false);
                            return result;
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            catch (SignalStateChangedRetryException) when (!commitStarted && retry + 1 < _MaxSignalDeadlockAttempts)
            {
                // Narrow-lock Reserved probe saw a concurrent transition to Armed or stranded timeout; retry immediately
                // in a fresh transaction with full settlement locks.
            }
            catch (Exception ex)
                when (!commitStarted
                    && retry + 1 < _MaxSignalDeadlockAttempts
                    && !cancellationToken.IsCancellationRequested
                    && dialect is not null
                    && _IsRetryableDeadlock(dialect, ex)
                )
            {
                // Real wall-clock delay so a frozen FakeTimeProvider cannot hang deadlock recovery.
                await Task.Delay(TimeSpan.FromMilliseconds(10 * (retry + 1)), TimeProvider.System, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private sealed class LockedTimeJob
    {
        public Guid Id { get; init; }
        public Guid? ParentId { get; init; }
        public Guid? WorkflowId { get; init; }
        public string Function { get; init; } = string.Empty;
        public JobStatus Status { get; set; }
        public RunCondition? RunCondition { get; init; }
        public string? DecisionPath { get; init; }
        public DateTimeOffset? ScheduledAt { get; set; }
        public bool CancelRequested { get; init; }
        public string? SignalName { get; init; }
        public string? SignalVersion { get; init; }
        public string? SignalOccurrence { get; init; }
        public long? WaitTimeoutTicks { get; init; }
        public DateTimeOffset? WaitArmedAt { get; set; }
        public RowLeaseSnapshot Lease { get; init; }
    }

    #endregion
}
