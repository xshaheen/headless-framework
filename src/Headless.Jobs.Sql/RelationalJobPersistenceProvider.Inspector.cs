// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.SqlTypes;
using Headless.Checks;
using Headless.Context;
using Headless.Jobs.Internal;
using Headless.Sql;
using Headless.UnitOfWork;

namespace Headless.Jobs;

/// <summary>
/// The reads behind the job inspector, on the store's own connection or on a unit of work's, and payload erasure.
/// </summary>
/// <remarks>
/// None of them skips a locked row. A live run is write-locked whenever its lease renews or its progress is saved, so a
/// read that skipped it would report a running job as not live, and an erasure that skipped one would report that nothing
/// remains.
/// </remarks>
internal sealed partial class RelationalJobPersistenceProvider
{
    #region Liveness

    public Task<IReadOnlySet<Guid>> GetLiveJobIdsAsync(
        IReadOnlyCollection<Guid> jobIds,
        JobTenantFilter tenant,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(jobIds);
        Argument.IsNotNull(tenant);

        return _runner.ReadAsync(
            "jobs.live-job-ids",
            (session, ct) => _InspectorReadLiveJobIdsAsync(session, jobIds, tenant, ct),
            cancellationToken
        );
    }

    public Task<IReadOnlySet<string>> GetLiveCorrelationIdsAsync(
        IReadOnlyCollection<string> correlationIds,
        JobTenantFilter tenant,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(correlationIds);
        Argument.IsNotNull(tenant);

        return _runner.ReadAsync(
            "jobs.live-correlation-ids",
            (session, ct) => _InspectorReadLiveCorrelationIdsAsync(session, correlationIds, tenant, ct),
            cancellationToken
        );
    }

    public Task<KeyedJobSnapshot?> FindKeyedJobAsync(JobKeyScope scope, JobKey key, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(scope);
        Argument.IsNotNull(key);

        return _runner.ReadAsync(
            "jobs.find-keyed-job",
            (session, ct) => _InspectorFindKeyedJobAsync(session, scope, key, ct),
            cancellationToken
        );
    }

    private async Task<IReadOnlySet<Guid>> _InspectorReadLiveJobIdsAsync(
        JobsSession session,
        IReadOnlyCollection<Guid> jobIds,
        JobTenantFilter tenant,
        CancellationToken cancellationToken
    )
    {
        var live = new HashSet<Guid>();

        foreach (var chunk in jobIds.Distinct().Chunk(_IdChunkSize))
        {
            foreach (var kind in Enum.GetValues<JobRunKind>())
            {
                var filter = _InspectorLiveRuns(kind, tenant);
                filter.Where(Dialect.InList("r.Id", filter.Name((c, name) => c.Ids(name, chunk)), SqlColumnType.Guid));
                await using var command = session.Command(
                    $"SELECT r.Id FROM {_DashboardRunSource(kind, withoutWaiting: false)} {filter.Clause}"
                );
                var found = await filter
                    .Bind(command)
                    .ReadAsync(static reader => reader.GetGuid(0), cancellationToken)
                    .ConfigureAwait(false);
                live.UnionWith(found);
            }
        }

        return live;
    }

    private async Task<IReadOnlySet<string>> _InspectorReadLiveCorrelationIdsAsync(
        JobsSession session,
        IReadOnlyCollection<string> correlationIds,
        JobTenantFilter tenant,
        CancellationToken cancellationToken
    )
    {
        var wanted = correlationIds.Where(static id => id is not null).ToHashSet(StringComparer.Ordinal);
        var live = new HashSet<string>(StringComparer.Ordinal);

        foreach (var chunk in wanted.Chunk(_IdChunkSize))
        {
            foreach (var kind in Enum.GetValues<JobRunKind>())
            {
                var column =
                    $"r.{(kind == JobRunKind.TimeJob ? Tables.TimeJobs.CorrelationId : Tables.CronJobOccurrences.CorrelationId)}";
                var filter = _InspectorLiveRuns(kind, tenant);
                var parameter = filter.Name((c, name) => c.Texts(name, chunk, CausalScope.IdMaxLength));
                filter.Where(
                    Dialect.InList(column, parameter, SqlColumnType.LookupText(CausalScope.IdMaxLength, chunk))
                );
                // SQL Server treats values that differ only in trailing spaces as one, so their length keeps them apart.
                var distinct = Tables.IsSqlServer ? $"{column}, DATALENGTH({column})" : column;
                await using var command = session.Command(
                    $"SELECT DISTINCT {distinct} FROM {_DashboardRunSource(kind, withoutWaiting: false)} {filter.Clause}"
                );
                var found = await filter
                    .Bind(command)
                    .ReadAsync(static reader => reader.GetString(0), cancellationToken)
                    .ConfigureAwait(false);
                // The store's equality may be looser than ordinal, so only an exact match counts.
                live.UnionWith(found.Where(wanted.Contains));
            }
        }

        return live;
    }

    private JobsDashboardFilter _InspectorLiveRuns(JobRunKind kind, JobTenantFilter tenant)
    {
        var filter = new JobsDashboardFilter();
        var isTimeJob = kind == JobRunKind.TimeJob;
        filter.Where(
            $"r.{(isTimeJob ? Tables.TimeJobs.Status : Tables.CronJobOccurrences.Status)} IN ({_DashboardLiveStatuses})"
        );
        _DashboardWhereTenant(
            filter,
            $"r.{(isTimeJob ? Tables.TimeJobs.TenantId : Tables.CronJobOccurrences.TenantId)}",
            tenant
        );

        if (isTimeJob)
        {
            filter.Where($"r.{Tables.TimeJobs.Function} <> '{JobContract.WorkflowCompletionFunction}'");
        }

        return filter;
    }

    private async Task<KeyedJobSnapshot?> _InspectorFindKeyedJobAsync(
        JobsSession session,
        JobKeyScope scope,
        JobKey key,
        CancellationToken cancellationToken
    )
    {
        var job = await _KeyedReadCurrentAsync(session, scope, key, cancellationToken).ConfigureAwait(false);

        return job is null
            ? null
            : new KeyedJobSnapshot
            {
                RunId = job.Id,
                Function = job.Function,
                ContractVersion = job.ContractVersion,
                BusinessKey = key.Value,
                Generation = job.Generation!.Value,
                Status = job.Status,
                ScheduledAt = job.ScheduledAt,
                ExecutedAt = job.ExecutedAt,
                TenantId = job.TenantId,
                CancelRequested = job.CancelRequested,
            };
    }

    #endregion

    #region Enlisted reads

    public Task<JobRunSummary?> ReadRunAsync(
        Guid id,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    )
    {
        return _DashboardReadRunAsync(
            _InspectorSession(relationalResource),
            id,
            withoutWaiting: false,
            cancellationToken
        );
    }

    public async Task<IReadOnlyList<JobRunSummary>> ReadRunRowsAsync(
        JobRunKind kind,
        JobRunQuery query,
        JobRunPosition? after,
        int maxCount,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(query);
        Argument.IsPositive(maxCount);

        return await _DashboardReadRunsAsync(
                _InspectorSession(relationalResource),
                kind,
                query,
                after,
                maxCount,
                withoutWaiting: false,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public Task<int> CountRunRowsAsync(
        JobRunKind kind,
        JobRunQuery query,
        int limit,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(query);
        var session = _InspectorSession(relationalResource);

        return limit <= 0
            ? Task.FromResult(0)
            : _DashboardCountRunsAsync(session, kind, query, limit, withoutWaiting: false, cancellationToken);
    }

    public Task<IReadOnlySet<Guid>> ReadLiveJobIdsAsync(
        IReadOnlyCollection<Guid> jobIds,
        JobTenantFilter tenant,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(jobIds);
        Argument.IsNotNull(tenant);

        return _InspectorReadLiveJobIdsAsync(_InspectorSession(relationalResource), jobIds, tenant, cancellationToken);
    }

    public Task<IReadOnlySet<string>> ReadLiveCorrelationIdsAsync(
        IReadOnlyCollection<string> correlationIds,
        JobTenantFilter tenant,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(correlationIds);
        Argument.IsNotNull(tenant);

        return _InspectorReadLiveCorrelationIdsAsync(
            _InspectorSession(relationalResource),
            correlationIds,
            tenant,
            cancellationToken
        );
    }

    public Task<KeyedJobSnapshot?> FindKeyedJobAsync(
        JobKeyScope scope,
        JobKey key,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(scope);
        Argument.IsNotNull(key);

        return _InspectorFindKeyedJobAsync(_InspectorSession(relationalResource), scope, key, cancellationToken);
    }

    // The caller's own connection and transaction, so a read sees what the unit wrote and keeps its isolation level.
    private JobsSession _InspectorSession(IRelationalUnitOfWorkResource relationalResource)
    {
        _ValidateResource(relationalResource);

        return _runner.Session(relationalResource.Connection, relationalResource.Transaction);
    }

    #endregion

    #region Payload erasure

    public Task<JobPayloadErasureResult> EraseJobPayloadsAsync(
        JobPayloadErasureQuery query,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(query);
        Argument.IsInclusiveBetween(query.BatchSize, 1, JobPayloadErasureQuery.MaxBatchSize);
        Guid[]? jobIds = query.JobIds is null ? null : [.. query.JobIds.Distinct()];

        return _runner.TransactionAsync(
            "jobs.erase-payloads",
            (session, ct) => _InspectorEraseAsync(session, query, jobIds, ct),
            cancellationToken
        );
    }

    private async Task<JobPayloadErasureResult> _InspectorEraseAsync(
        JobsSession session,
        JobPayloadErasureQuery query,
        Guid[]? jobIds,
        CancellationToken cancellationToken
    )
    {
        // One past the batch proves more remain. Only owners that still hold a payload are selected, so repeated calls
        // move forward.
        var jobs = await _InspectorReadErasableJobsAsync(session, query, jobIds, cancellationToken)
            .ConfigureAwait(false);
        var targets = jobs.Take(query.BatchSize).ToList();
        var room = query.BatchSize - targets.Count;
        var replies = await _InspectorReadErasableRepliesAsync(session, query, jobIds, room + 1, cancellationToken)
            .ConfigureAwait(false);
        var replyTargets = replies.Take(room).ToList();

        // Instance locks come before job and signal-key locks, the order every workflow writer takes them in. A locked
        // instance that is still finished cannot be reopened until this batch commits. Sort in the engine's key order so
        // concurrent multi-workflow erasures lock instances in one deterministic order.
        var distinctWorkflowIds = targets
            .Select(static x => x.WorkflowId)
            .Concat(replyTargets.Select(static x => x.WorkflowId))
            .OfType<Guid>()
            .Distinct();
        Guid[] workflowIds = Tables.IsSqlServer
            ? [.. distinctWorkflowIds.OrderBy(static id => new SqlGuid(id))]
            : [.. distinctWorkflowIds.Order()];
        var finished = await _InspectorLockFinishedWorkflowsAsync(session, workflowIds, cancellationToken)
            .ConfigureAwait(false);

        var (locked, withRequest) = await _InspectorLockJobsAsync(
                session,
                query,
                jobIds,
                [.. targets.Select(static x => x.Id)],
                finished,
                cancellationToken
            )
            .ConfigureAwait(false);
        var requests = 0;
        var values = 0;
        var compensations = 0;

        if (locked.Length > 0)
        {
            requests = await _InspectorEraseRequestsAsync(session, withRequest, cancellationToken)
                .ConfigureAwait(false);
            values = await _InspectorDeleteValuesAsync(session, locked, cancellationToken).ConfigureAwait(false);
            compensations = await _InspectorEraseCompensationsAsync(session, locked, finished, cancellationToken)
                .ConfigureAwait(false);
        }

        var signals = await _InspectorEraseRepliesAsync(
                session,
                [.. replyTargets.Select(static x => x.Id)],
                finished,
                cancellationToken
            )
            .ConfigureAwait(false);

        return new JobPayloadErasureResult
        {
            TimeJobRequestsErased = requests,
            JobValuesDeleted = values,
            CompensationRequestsErased = compensations,
            SignalPayloadsErased = signals,
            // Fewer rows than chosen means one changed in between; the next call judges it again.
            HasMore =
                jobs.Count > query.BatchSize
                || replies.Count > room
                || locked.Length < targets.Count
                || signals < replyTargets.Count,
        };
    }

    // A workflow that reached a final outcome and has no member a node still holds. A compensating or
    // compensation-failed workflow is not final, so its payloads stay for the rollback.
    private string _InspectorFinishedWorkflow(string workflowId, string instanceCondition = "")
    {
        var instances = Tables.WorkflowInstances;
        var jobs = Tables.TimeJobs;

        return $"EXISTS (SELECT 1 FROM {instances.Sql} AS w WHERE w.{instances.Id} = {workflowId} "
            + $"AND w.{instances.Status} IN ({_DashboardFinalWorkflowStatuses}){instanceCondition}) "
            + $"AND NOT EXISTS (SELECT 1 FROM {jobs.Sql} AS m WHERE m.{jobs.WorkflowId} = {workflowId} "
            + $"AND m.{jobs.LeaseState} = {_ActiveLease} AND m.{jobs.LeaseExpiresAt} > {{now}})";
    }

    private JobsDashboardFilter _InspectorErasableJobs(JobPayloadErasureQuery query, Guid[]? jobIds)
    {
        var table = Tables.TimeJobs;
        var filter = new JobsDashboardFilter();

        if (query.Tenant is { } tenant)
        {
            _DashboardWhereTenant(filter, $"r.{table.TenantId}", tenant);
        }

        if (query.CorrelationId is { } correlationId)
        {
            var parameter = filter.Parameter((c, name) => c.Text(name, correlationId));
            filter.Where(_DashboardOrdinalEquals($"r.{table.CorrelationId}", parameter));
        }

        // Also asked of a finished workflow's members: a row that can still run keeps its payload.
        filter.Where($"r.{table.Status} IN ({JobsTerminalStatuses.All})");

        var before = query.CompletedBefore is { } instant
            ? filter.Parameter((c, name) => c.Instant(name, instant))
            : null;
        var ids = jobIds is null ? null : filter.Name((c, name) => c.Ids(name, jobIds));
        var standalone =
            $"r.{table.WorkflowId} IS NULL "
            + $"AND NOT (r.{table.LeaseState} = {_ActiveLease} AND r.{table.LeaseExpiresAt} > {{now}})";
        var member =
            $"r.{table.WorkflowId} IS NOT NULL AND "
            + _InspectorFinishedWorkflow(
                $"r.{table.WorkflowId}",
                before is null
                    ? ""
                    : $" AND COALESCE(w.{Tables.WorkflowInstances.CompletedAt}, "
                        + $"w.{Tables.WorkflowInstances.ChangedAt}) < {before}"
            );

        if (before is not null)
        {
            standalone += $" AND COALESCE(r.{table.ExecutedAt}, r.{table.UpdatedAt}) < {before}";
        }

        if (ids is not null)
        {
            var selected = Dialect.InList($"r.{table.Id}", ids, SqlColumnType.Guid);
            standalone += $" AND {selected}";
            // A workflow's identifier covers all its jobs.
            member += $" AND ({selected} OR {Dialect.InList($"r.{table.WorkflowId}", ids, SqlColumnType.Guid)})";
        }

        return filter.Where($"(({standalone}) OR ({member}))");
    }

    private async Task<List<(Guid Id, Guid? WorkflowId)>> _InspectorReadErasableJobsAsync(
        JobsSession session,
        JobPayloadErasureQuery query,
        Guid[]? jobIds,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var values = Tables.JobValues;
        var descriptors = Tables.CompensationDescriptors;
        var filter = _InspectorErasableJobs(query, jobIds);
        var limit = filter.Name((c, name) => c.Int32(name, query.BatchSize + 1));

        // One branch per payload store, each driven by an index that holds only rows with something left to erase. A
        // single OR over them would walk every finished job.
        string branch(string alias, string from, string payload) =>
            $"SELECT * FROM (SELECT DISTINCT r.{table.Id} AS JobsId, r.{table.WorkflowId} AS JobsWorkflowId "
            + $"FROM {from} {filter.Clause} AND {payload} ORDER BY r.{table.Id} {Dialect.Limit(limit)}) AS {alias}";

        var requests = branch("a", $"{table.Sql} AS r", $"r.{table.Request} IS NOT NULL");
        var saved = branch(
            "b",
            $"{values.Sql} AS v INNER JOIN {table.Sql} AS r ON r.{table.Id} = v.{values.OwnerId}",
            $"v.{values.OwnerKind} = {_Literal(JobValueOwnerKind.TimeJob)}"
        );
        var undo = branch(
            "c",
            $"{descriptors.Sql} AS c INNER JOIN {table.Sql} AS r "
                + $"ON r.{table.Id} = c.{descriptors.StepId} AND r.{table.WorkflowId} = c.{descriptors.WorkflowId}",
            $"c.{descriptors.Request} IS NOT NULL"
        );
        await using var command = session.Command(
            $"SELECT u.JobsId, u.JobsWorkflowId FROM ({requests} UNION {saved} UNION {undo}) AS u "
                + $"ORDER BY u.JobsId {Dialect.Limit(limit)}"
        );

        return await filter
            .Bind(command)
            .ReadAsync(
                static reader => (reader.GetGuid(0), reader.IsDBNull(1) ? (Guid?)null : reader.GetGuid(1)),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<List<(Guid Id, Guid? WorkflowId)>> _InspectorReadErasableRepliesAsync(
        JobsSession session,
        JobPayloadErasureQuery query,
        Guid[]? jobIds,
        int maxCount,
        CancellationToken cancellationToken
    )
    {
        var keys = Tables.SignalKeys;
        var jobs = Tables.TimeJobs;
        var filter = new JobsDashboardFilter();
        filter.Where($"s.{keys.PendingPayload} IS NOT NULL");

        if (query.Tenant is { } tenant)
        {
            _DashboardWhereTenant(filter, $"s.{keys.TenantId}", tenant);
        }

        if (query.CompletedBefore is { } before)
        {
            filter.Where($"s.{keys.ReceivedAt} < {filter.Parameter((c, name) => c.Instant(name, before))}");
        }

        var owned =
            $"s.{keys.OwnerJobId} IS NOT NULL AND s.{keys.WorkflowId} IS NOT NULL AND "
            + _InspectorFinishedWorkflow($"s.{keys.WorkflowId}");

        if (jobIds is not null)
        {
            var ids = filter.Name((c, name) => c.Ids(name, jobIds));
            owned +=
                $" AND ({Dialect.InList($"s.{keys.WorkflowId}", ids, SqlColumnType.Guid)} "
                + $"OR {Dialect.InList($"s.{keys.OwnerJobId}", ids, SqlColumnType.Guid)})";
        }

        if (query.CorrelationId is { } correlationId)
        {
            var parameter = filter.Parameter((c, name) => c.Text(name, correlationId));
            owned +=
                $" AND EXISTS (SELECT 1 FROM {jobs.Sql} AS o WHERE o.{jobs.Id} = s.{keys.OwnerJobId} "
                + $"AND {_DashboardOrdinalEquals($"o.{jobs.CorrelationId}", parameter)})";
        }

        // A reply no wait owns has no correlation id and no job identifier, so neither filter can select it.
        filter.Where(
            query.CorrelationId is null && jobIds is null ? $"(s.{keys.OwnerJobId} IS NULL OR ({owned}))" : $"({owned})"
        );
        var limit = filter.Name((c, name) => c.Int32(name, maxCount));
        await using var command = session.Command(
            $"SELECT s.{keys.Id}, s.{keys.WorkflowId} FROM {keys.Sql} AS s {filter.Clause} "
                + $"ORDER BY s.{keys.Id} {Dialect.Limit(limit)}"
        );

        return await filter
            .Bind(command)
            .ReadAsync(
                static reader => (reader.GetGuid(0), reader.IsDBNull(1) ? (Guid?)null : reader.GetGuid(1)),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<Guid[]> _InspectorLockFinishedWorkflowsAsync(
        JobsSession session,
        Guid[] workflowIds,
        CancellationToken cancellationToken
    )
    {
        if (workflowIds.Length == 0)
        {
            return [];
        }

        var table = Tables.WorkflowInstances;
        var hint = Tables.IsSqlServer ? " WITH (UPDLOCK, ROWLOCK, FORCESEEK)" : "";
        var lockClause = Tables.IsPostgreSql ? " FOR UPDATE" : "";
        // Predicate Status directly on the locked row (never a self-subquery) so PostgreSQL EvalPlanQual and SQL Server
        // RCSI evaluate the live committed status after acquiring the lock rather than a pre-lock snapshot.
        await using var command = session.Command(
            $"SELECT i.{table.Id} FROM {table.Sql} AS i{hint} "
                + $"WHERE {Dialect.InList($"i.{table.Id}", "ids", SqlColumnType.Guid)} "
                + $"AND i.{table.Status} IN ({_DashboardFinalWorkflowStatuses}) ORDER BY i.{table.Id}{lockClause}"
        );
        var locked = await command
            .Ids("ids", workflowIds)
            .ReadAsync(static reader => reader.GetGuid(0), cancellationToken)
            .ConfigureAwait(false);

        if (locked.Count == 0)
        {
            return [];
        }

        // Check active member leases in a follow-up statement after the instance locks are held, so the check runs on a
        // post-lock snapshot and cannot race with a concurrent reopen.
        var jobs = Tables.TimeJobs;
        Guid[] lockedIds = [.. locked];
        await using var active = session.Command(
            $"SELECT DISTINCT m.{jobs.WorkflowId} FROM {jobs.Sql} AS m "
                + $"WHERE {Dialect.InList($"m.{jobs.WorkflowId}", "ids", SqlColumnType.Guid)} "
                + $"AND m.{jobs.LeaseState} = {_ActiveLease} AND m.{jobs.LeaseExpiresAt} > {{now}}"
        );
        var leased = (
            await active
                .Ids("ids", lockedIds)
                .ReadAsync(static reader => reader.GetGuid(0), cancellationToken)
                .ConfigureAwait(false)
        ).ToHashSet();

        return leased.Count == 0 ? lockedIds : [.. lockedIds.Where(id => !leased.Contains(id))];
    }

    // Judges the chosen jobs again under their row locks, so none changes before its payloads are gone.
    private async Task<(Guid[] Locked, Guid[] WithRequest)> _InspectorLockJobsAsync(
        JobsSession session,
        JobPayloadErasureQuery query,
        Guid[]? jobIds,
        Guid[] targets,
        Guid[] finishedWorkflowIds,
        CancellationToken cancellationToken
    )
    {
        if (targets.Length == 0)
        {
            return ([], []);
        }

        var table = Tables.TimeJobs;
        var filter = _InspectorErasableJobs(query, jobIds);
        filter.Where(
            Dialect.InList($"r.{table.Id}", filter.Name((c, name) => c.Ids(name, targets)), SqlColumnType.Guid)
        );

        // A member is taken only while its instance lock is held. A workflow that finished after the instances were
        // locked is left for the next call, because nothing stops it from being reopened while this one erases it.
        var lockedMember =
            finishedWorkflowIds.Length == 0
                ? ""
                : " OR "
                    + Dialect.InList(
                        $"r.{table.WorkflowId}",
                        filter.Name((c, name) => c.Ids(name, finishedWorkflowIds)),
                        SqlColumnType.Guid
                    );
        filter.Where($"(r.{table.WorkflowId} IS NULL{lockedMember})");
        var hint = Tables.IsSqlServer ? " WITH (UPDLOCK, ROWLOCK, FORCESEEK)" : "";
        var lockClause = Tables.IsPostgreSql ? " FOR UPDATE" : "";
        await using var command = session.Command(
            $"SELECT r.{table.Id}, CASE WHEN r.{table.Request} IS NULL THEN 0 ELSE 1 END "
                + $"FROM {table.Sql} AS r{hint} {filter.Clause} ORDER BY r.{table.Id}{lockClause}"
        );
        var rows = await filter
            .Bind(command)
            .ReadAsync(
                static reader => (Id: reader.GetGuid(0), HasRequest: _DashboardInt(reader, 1) == 1),
                cancellationToken
            )
            .ConfigureAwait(false);

        return ([.. rows.Select(static x => x.Id)], [.. rows.Where(static x => x.HasRequest).Select(static x => x.Id)]);
    }

    private async Task<int> _InspectorEraseRequestsAsync(
        JobsSession session,
        Guid[] ids,
        CancellationToken cancellationToken
    )
    {
        if (ids.Length == 0)
        {
            return 0;
        }

        var table = Tables.TimeJobs;
        // UpdatedAt stays: erasure must not extend retention or move the row past a cutoff.
        var set = JobsRowSet.For(Tables, table).Expression(table.Request, "NULL");
        await using var command = session.Command(
            $"UPDATE {table.Sql} SET {set.Assignments()} "
                + $"WHERE {Dialect.InList(table.Id, "ids", SqlColumnType.Guid)}"
        );
        set.Bind(command);

        return await command.Ids("ids", ids).ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> _InspectorDeleteValuesAsync(
        JobsSession session,
        Guid[] ownerIds,
        CancellationToken cancellationToken
    )
    {
        var values = Tables.JobValues;
        await using var command = session.Command(
            $"DELETE FROM {values.Sql} WHERE {values.OwnerKind} = {_Literal(JobValueOwnerKind.TimeJob)} "
                + $"AND {Dialect.InList(values.OwnerId, "ids", SqlColumnType.Guid)}"
        );

        return await command.Ids("ids", ownerIds).ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> _InspectorEraseCompensationsAsync(
        JobsSession session,
        Guid[] stepIds,
        Guid[] workflowIds,
        CancellationToken cancellationToken
    )
    {
        if (workflowIds.Length == 0)
        {
            return 0;
        }

        // A step belongs to one workflow, so matching both lists selects exactly the chosen steps' descriptors.
        var table = Tables.CompensationDescriptors;
        await using var command = session.Command(
            $"UPDATE {table.Sql} SET {table.Request} = NULL WHERE {table.Request} IS NOT NULL "
                + $"AND {Dialect.InList(table.WorkflowId, "workflows", SqlColumnType.Guid)} "
                + $"AND {Dialect.InList(table.StepId, "ids", SqlColumnType.Guid)}"
        );

        return await command
            .Ids("workflows", workflowIds)
            .Ids("ids", stepIds)
            .ExecuteAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<int> _InspectorEraseRepliesAsync(
        JobsSession session,
        Guid[] ids,
        Guid[] finishedWorkflowIds,
        CancellationToken cancellationToken
    )
    {
        if (ids.Length == 0)
        {
            return 0;
        }

        var table = Tables.SignalKeys;
        var chosen = Dialect.InList(table.Id, "ids", SqlColumnType.Guid);
        var early = $"{table.OwnerJobId} IS NULL AND {table.State} = {_Literal(JobSignalKeyState.Unmatched)}";
        int removed;

        // An early reply is removed whole, as expiry removes it: a key left with a digest and no payload would accept
        // the same reply again as already stored, and the wait that takes the key would never receive it.
        await using (
            var delete = session.Command(
                $"DELETE FROM {table.Sql} WHERE {chosen} AND {early} AND {table.PendingPayload} IS NOT NULL"
            )
        )
        {
            removed = await delete.Ids("ids", ids).ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }

        // A reply a wait took since it was chosen belongs to a running workflow, which this condition leaves alone.
        var detached = $"{table.OwnerJobId} IS NULL AND {table.State} <> {_Literal(JobSignalKeyState.Unmatched)}";
        var owned =
            finishedWorkflowIds.Length == 0
                ? ""
                : $" OR ({table.OwnerJobId} IS NOT NULL "
                    + $"AND {Dialect.InList(table.WorkflowId, "workflows", SqlColumnType.Guid)})";
        await using var update = session.Command(
            $"UPDATE {table.Sql} SET {table.PendingPayload} = NULL "
                + $"WHERE {chosen} AND {table.PendingPayload} IS NOT NULL AND (({detached}){owned})"
        );
        update.Ids("ids", ids);

        if (finishedWorkflowIds.Length > 0)
        {
            update.Ids("workflows", finishedWorkflowIds);
        }

        return removed + await update.ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }

    #endregion
}
