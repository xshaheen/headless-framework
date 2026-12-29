// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;
using Headless.Sql;

namespace Headless.Jobs;

/// <summary>Durable workflow step results and per-job checkpoints.</summary>
internal sealed partial class RelationalJobPersistenceProvider
{
    private const int _ValueDeleteBatchSize = 1000;

    public Task<JobStoredStepResult> ReadWorkflowStepResultAsync(
        Guid workflowId,
        Guid readerJobId,
        string? callerTenantId,
        bool rejectCrossTenant,
        string resultName,
        CancellationToken cancellationToken = default
    )
    {
        JobContract.ValidateName(resultName);

        return _runner.ReadAsync(
            "jobs.read-workflow-step-result",
            async (session, ct) =>
            {
                var reader = await _ReadValueScopeAsync(session, workflowId, readerJobId, ct).ConfigureAwait(false);

                if (
                    reader is null
                    || !JobContract.IsWorkflowTenantAllowed(reader.TenantId, callerTenantId, rejectCrossTenant)
                )
                {
                    return JobStoredStepResult.Unauthorized;
                }

                // An undo job reads with the scope of the step it compensates: that step's ancestor chain, plus its own
                // branch value when it compensates a fan-out branch.
                var anchor = reader;

                if (reader.CompensationForStepId is { } compensatedStepId)
                {
                    anchor = await _ReadValueScopeAsync(session, workflowId, compensatedStepId, ct)
                        .ConfigureAwait(false);

                    if (anchor is null)
                    {
                        return JobStoredStepResult.Unauthorized;
                    }
                }

                // A branch of a fan-out may read its own row by the group's key.
                if (anchor.JoinId is not null && string.Equals(anchor.ResultName, resultName, StringComparison.Ordinal))
                {
                    return await _ReadStepValueAsync(session, anchor.Id, anchor.Status, resultName, ct)
                        .ConfigureAwait(false);
                }

                var producers = await _ReadProducersAsync(session, workflowId, resultName, ct).ConfigureAwait(false);

                // Two rows are read so that a fan-out group is recognized and refused for a scalar read.
                if (producers.Count == 0 || producers.Exists(static producer => producer.JoinId is not null))
                {
                    return JobStoredStepResult.Unauthorized;
                }

                var (producerId, _, producerStatus) = producers[0];
                var allowed =
                    producerId == anchor.Id
                        ? reader.CompensationForStepId is not null
                        : await _IsStrictPredecessorAsync(session, workflowId, anchor.ParentId, producerId, ct)
                            .ConfigureAwait(false);

                return allowed
                    ? await _ReadStepValueAsync(session, producerId, producerStatus, resultName, ct)
                        .ConfigureAwait(false)
                    : JobStoredStepResult.Unauthorized;
            },
            cancellationToken
        );
    }

    public Task<IReadOnlyList<JobStoredJoinBranchResult>> ReadWorkflowJoinBranchResultsAsync(
        Guid workflowId,
        Guid readerJobId,
        string? callerTenantId,
        bool rejectCrossTenant,
        string resultName,
        int maxTotalPayloadBytes,
        CancellationToken cancellationToken = default
    )
    {
        JobContract.ValidateName(resultName);
        Argument.IsPositive(maxTotalPayloadBytes);

        return _runner.ReadAsync<IReadOnlyList<JobStoredJoinBranchResult>>(
            "jobs.read-workflow-join-results",
            async (session, ct) =>
            {
                var reader = await _ReadValueScopeAsync(session, workflowId, readerJobId, ct).ConfigureAwait(false);

                if (
                    reader is null
                    || !JobContract.IsWorkflowTenantAllowed(reader.TenantId, callerTenantId, rejectCrossTenant)
                )
                {
                    return [];
                }

                var anchor = reader;

                if (reader.CompensationForStepId is { } compensatedStepId)
                {
                    anchor = await _ReadValueScopeAsync(session, workflowId, compensatedStepId, ct)
                        .ConfigureAwait(false);

                    if (anchor is null)
                    {
                        return [];
                    }
                }

                var table = Tables.TimeJobs;
                List<Guid> joins;

                await using (
                    var query = session.Command(
                        $"""
                        SELECT {table.JoinId}
                        FROM {table.Sql}
                        WHERE {table.WorkflowId} = @workflowId AND {table.ResultName} = @resultName
                            AND {table.JoinId} IS NOT NULL
                            AND {table.Function} <> '{JobContract.WorkflowCompletionFunction}'
                        ORDER BY {table.Id}
                        {Dialect.Limit("take")}
                        """
                    )
                )
                {
                    joins = await query
                        .Guid("workflowId", workflowId)
                        .Text("resultName", resultName, JobsColumnLengths.Name)
                        .Int32("take", 1)
                        .ReadAsync(static row => row.GetGuid(0), ct)
                        .ConfigureAwait(false);
                }

                if (joins.Count == 0)
                {
                    return [];
                }

                var joinId = joins[0];

                // Allowed for the join itself, any strict descendant of it, and an undo of either.
                if (
                    anchor.Id != joinId
                    && !await _IsStrictPredecessorAsync(session, workflowId, anchor.ParentId, joinId, ct)
                        .ConfigureAwait(false)
                )
                {
                    return [];
                }

                return await _ReadJoinBranchValuesAsync(
                        session,
                        workflowId,
                        joinId,
                        resultName,
                        maxTotalPayloadBytes,
                        ct
                    )
                    .ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    public Task<JobStoredCheckpoint?> GetJobCheckpointAsync(
        JobValueOwnerKind ownerKind,
        Guid ownerId,
        string name,
        CancellationToken cancellationToken = default
    )
    {
        JobContract.ValidateName(name);

        return _runner.ReadAsync(
            "jobs.read-checkpoint",
            async (session, ct) =>
            {
                var values = Tables.JobValues;

                await using var query = session.Command(
                    $"""
                    SELECT {values.Version}, {values.Payload}, {values.SavedAt}
                    FROM {values.Sql}
                    WHERE {values.OwnerKind} = @ownerKind AND {values.OwnerId} = @ownerId
                        AND {values.ValueKind} = {_Literal(JobValueKind.Checkpoint)} AND {values.Name} = @name
                    """
                );

                return await query
                    .Enum<JobValueOwnerKind>("ownerKind", ownerKind)
                    .Guid("ownerId", ownerId)
                    .Text("name", name, JobsColumnLengths.Name)
                    .ReadFirstAsync(
                        static reader =>
                        {
                            var row = new JobsRowReader(reader);

                            return new JobStoredCheckpoint
                            {
                                Version = row.String(),
                                Payload = row.Binary(),
                                SavedAt = row.Instant(),
                            };
                        },
                        ct
                    )
                    .ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    public Task<bool> SaveJobCheckpointAsync(
        JobValueOwnerKind ownerKind,
        Guid ownerId,
        long claimGeneration,
        string name,
        string version,
        byte[] payload,
        int maxKeysPerRow,
        CancellationToken cancellationToken = default
    )
    {
        JobContract.ValidateName(name);
        JobContract.ValidateVersion(version);
        Argument.IsNotNull(payload);
        Argument.IsPositive(maxKeysPerRow);

        IJobsLeasedTable owner =
            ownerKind == JobValueOwnerKind.CronJobOccurrence ? Tables.CronJobOccurrences : Tables.TimeJobs;
        var row = new FencedRow<Guid>(JobsClaimedWrite.LeaseTable(Tables, owner).Name, ownerId, claimGeneration);

        return _runner.TransactionAsync(
            "jobs.save-checkpoint",
            async (session, ct) =>
            {
                // The write locks the owner row and checks its live lease and running status in this transaction, so a
                // concurrent settlement, reclaim, or delete cannot interleave with the save.
                var set = JobsRowSet.For(Tables, owner);
                set.Now(
                    ownerKind == JobValueOwnerKind.CronJobOccurrence
                        ? Tables.CronJobOccurrences.UpdatedAt
                        : Tables.TimeJobs.UpdatedAt
                );

                if (!await JobsClaimedWrite.WriteRunningAsync(session, owner, row, set, ct).ConfigureAwait(false))
                {
                    return false;
                }

                var values = Tables.JobValues;
                var savedAt = await _StoreNowAsync(session, ct).ConfigureAwait(false);
                var checkpoints =
                    $"{values.OwnerKind} = @ownerKind AND {values.OwnerId} = @ownerId"
                    + $" AND {values.ValueKind} = {_Literal(JobValueKind.Checkpoint)}";

                await using (
                    var update = session.Command(
                        $"""
                        UPDATE {values.Sql}
                        SET {values.Version} = @version, {values.Payload} = @payload, {values.SavedAt} = @savedAt
                        WHERE {checkpoints} AND {values.Name} = @name
                        """
                    )
                )
                {
                    var updated = await update
                        .Enum<JobValueOwnerKind>("ownerKind", ownerKind)
                        .Guid("ownerId", ownerId)
                        .Text("name", name, JobsColumnLengths.Name)
                        .Text("version", version)
                        .Binary("payload", payload)
                        .Instant("savedAt", savedAt)
                        .ExecuteAsync(ct)
                        .ConfigureAwait(false);

                    if (updated != 0)
                    {
                        return true;
                    }
                }

                await using (var count = session.Command($"SELECT COUNT(*) FROM {values.Sql} WHERE {checkpoints}"))
                {
                    var existing = await count
                        .Enum<JobValueOwnerKind>("ownerKind", ownerKind)
                        .Guid("ownerId", ownerId)
                        .ReadFirstAsync(
                            static reader => Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture),
                            ct
                        )
                        .ConfigureAwait(false);

                    if (existing >= maxKeysPerRow)
                    {
                        throw new InvalidOperationException(
                            string.Create(
                                CultureInfo.InvariantCulture,
                                $"Cannot save checkpoint '{name}': row {ownerId:D} already stores the maximum of {maxKeysPerRow} checkpoint keys."
                            )
                        );
                    }
                }

                await _InsertValueAsync(
                        session,
                        ownerKind,
                        ownerId,
                        JobValueKind.Checkpoint,
                        name,
                        version,
                        payload,
                        savedAt,
                        ct
                    )
                    .ConfigureAwait(false);

                return true;
            },
            cancellationToken
        );
    }

    // A success drops the run's checkpoints and keeps a time job's step result, in the settling transaction.
    private async Task _ApplySuccessValuesAsync(
        JobsSession session,
        JobValueOwnerKind ownerKind,
        Guid ownerId,
        JobPendingStepResult? pendingStepResult,
        CancellationToken cancellationToken
    )
    {
        await _DeleteOwnerCheckpointsAsync(session, ownerKind, [ownerId], cancellationToken).ConfigureAwait(false);

        if (pendingStepResult is null || ownerKind != JobValueOwnerKind.TimeJob)
        {
            return;
        }

        var savedAt = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);
        await _InsertValueAsync(
                session,
                ownerKind,
                ownerId,
                JobValueKind.StepResult,
                pendingStepResult.Name,
                pendingStepResult.Version,
                pendingStepResult.Payload,
                savedAt,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private Task _DeleteOwnerValuesAsync(
        JobsSession session,
        JobValueOwnerKind ownerKind,
        IReadOnlyCollection<Guid> ownerIds,
        CancellationToken cancellationToken
    )
    {
        return _DeleteValuesAsync(session, ownerKind, ownerIds, condition: null, cancellationToken);
    }

    private Task _DeleteOwnerCheckpointsAsync(
        JobsSession session,
        JobValueOwnerKind ownerKind,
        IReadOnlyCollection<Guid> ownerIds,
        CancellationToken cancellationToken
    )
    {
        var condition = $" AND {Tables.JobValues.ValueKind} = {_Literal(JobValueKind.Checkpoint)}";

        return _DeleteValuesAsync(session, ownerKind, ownerIds, condition, cancellationToken);
    }

    private async Task _DeleteValuesAsync(
        JobsSession session,
        JobValueOwnerKind ownerKind,
        IReadOnlyCollection<Guid> ownerIds,
        string? condition,
        CancellationToken cancellationToken
    )
    {
        var values = Tables.JobValues;

        foreach (var chunk in ownerIds.Distinct().Chunk(_ValueDeleteBatchSize))
        {
            await using var delete = session.Command(
                $"""
                {JobsSqlHints.DeleteBySeek(Tables, values.Sql, values.PrimaryKey)}
                WHERE {values.OwnerKind} = @ownerKind AND {Dialect.InList(
                    values.OwnerId,
                    "ids",
                    SqlColumnType.Guid
                )}{condition}
                """
            );
            await delete
                .Enum<JobValueOwnerKind>("ownerKind", ownerKind)
                .Ids("ids", chunk)
                .ExecuteAsync(cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task _InsertValueAsync(
        JobsSession session,
        JobValueOwnerKind ownerKind,
        Guid ownerId,
        JobValueKind valueKind,
        string name,
        string version,
        byte[] payload,
        DateTimeOffset savedAt,
        CancellationToken cancellationToken
    )
    {
        var values = Tables.JobValues;

        await using var insert = session.Command(
            $"""
            INSERT INTO {values.Sql}
                ({values.OwnerKind}, {values.OwnerId}, {values.ValueKind}, {values.Name}, {values.Version},
                    {values.Payload}, {values.SavedAt})
            VALUES (@ownerKind, @ownerId, @valueKind, @name, @version, @payload, @savedAt)
            """
        );
        await insert
            .Enum<JobValueOwnerKind>("ownerKind", ownerKind)
            .Guid("ownerId", ownerId)
            .Enum<JobValueKind>("valueKind", valueKind)
            .Text("name", name)
            .Text("version", version)
            .Binary("payload", payload)
            .Instant("savedAt", savedAt)
            .ExecuteAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private sealed record ValueScope(
        Guid Id,
        Guid? ParentId,
        string? TenantId,
        Guid? JoinId,
        string? ResultName,
        JobStatus Status,
        Guid? CompensationForStepId
    );

    private async Task<ValueScope?> _ReadValueScopeAsync(
        JobsSession session,
        Guid workflowId,
        Guid jobId,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;

        await using var query = session.Command(
            $"""
            SELECT {table.Id}, {table.ParentId}, {table.TenantId}, {table.JoinId}, {table.ResultName}, {table.Status},
                {table.CompensationForStepId}
            FROM {table.Sql}
            WHERE {table.Id} = @id AND {table.WorkflowId} = @workflowId
            """
        );

        return await query
            .Guid("id", jobId)
            .Guid("workflowId", workflowId)
            .ReadFirstAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return new ValueScope(
                        row.Guid(),
                        row.NullableGuid(),
                        row.NullableString(),
                        row.NullableGuid(),
                        row.NullableString(),
                        row.Enum<JobStatus>(),
                        row.NullableGuid()
                    );
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<List<(Guid Id, Guid? JoinId, JobStatus Status)>> _ReadProducersAsync(
        JobsSession session,
        Guid workflowId,
        string resultName,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;

        await using var query = session.Command(
            $"""
            SELECT {table.Id}, {table.JoinId}, {table.Status}
            FROM {table.Sql}
            WHERE {table.WorkflowId} = @workflowId AND {table.ResultName} = @resultName
                AND {table.Function} <> '{JobContract.WorkflowCompletionFunction}'
            ORDER BY {table.Id}
            {Dialect.Limit("take")}
            """
        );

        return await query
            .Guid("workflowId", workflowId)
            .Text("resultName", resultName, JobsColumnLengths.Name)
            .Int32("take", 2)
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return (row.Guid(), row.NullableGuid(), row.Enum<JobStatus>());
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<JobStoredStepResult> _ReadStepValueAsync(
        JobsSession session,
        Guid producerId,
        JobStatus producerStatus,
        string resultName,
        CancellationToken cancellationToken
    )
    {
        var values = Tables.JobValues;

        await using var query = session.Command(
            $"""
            SELECT {values.Version}, {values.Payload}, {values.SavedAt}
            FROM {values.Sql}
            WHERE {values.OwnerKind} = {_Literal(JobValueOwnerKind.TimeJob)} AND {values.OwnerId} = @ownerId
                AND {values.ValueKind} = {_Literal(JobValueKind.StepResult)} AND {values.Name} = @name
            """
        );
        var stored = await query
            .Guid("ownerId", producerId)
            .Text("name", resultName, JobsColumnLengths.Name)
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return (Version: row.String(), Payload: row.Binary(), SavedAt: row.Instant());
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return stored.Count == 0
            ? new JobStoredStepResult { Authorized = true, ProducerStatus = producerStatus }
            : new JobStoredStepResult
            {
                Authorized = true,
                ProducerStatus = producerStatus,
                Version = stored[0].Version,
                Payload = stored[0].Payload,
                SavedAt = stored[0].SavedAt,
            };
    }

    private async Task<bool> _IsStrictPredecessorAsync(
        JobsSession session,
        Guid workflowId,
        Guid? readerParentId,
        Guid candidateAncestorId,
        CancellationToken cancellationToken
    )
    {
        if (readerParentId is null)
        {
            return false;
        }

        if (readerParentId == candidateAncestorId)
        {
            return true;
        }

        // The whole workflow's edges are read at once, so a deep chain never pays one round trip per hop.
        var table = Tables.TimeJobs;

        await using var query = session.Command(
            $"SELECT {table.Id}, {table.ParentId} FROM {table.Sql} WHERE {table.WorkflowId} = @workflowId"
        );
        var edges = await query
            .Guid("workflowId", workflowId)
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return (Id: row.Guid(), ParentId: row.NullableGuid());
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        var parents = edges.ToDictionary(static edge => edge.Id, static edge => edge.ParentId);
        var current = readerParentId;

        for (var hop = 0; hop < JobValueLimits.MaxPredecessorWalkHops && current is { } currentId; hop++)
        {
            if (currentId == candidateAncestorId)
            {
                return true;
            }

            if (!parents.TryGetValue(currentId, out current))
            {
                return false;
            }
        }

        return false;
    }

    private async Task<IReadOnlyList<JobStoredJoinBranchResult>> _ReadJoinBranchValuesAsync(
        JobsSession session,
        Guid workflowId,
        Guid joinId,
        string resultName,
        int maxTotalPayloadBytes,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var values = Tables.JobValues;

        await using var query = session.Command(
            $"""
            SELECT b.{table.Id}, b.{table.Function}, b.{table.StepName}, b.{table.Status},
                v.{values.Version}, v.{values.Payload}
            FROM {table.Sql} AS b
            LEFT JOIN {values.Sql} AS v
                ON v.{values.OwnerId} = b.{table.Id}
                AND v.{values.OwnerKind} = {_Literal(JobValueOwnerKind.TimeJob)}
                AND v.{values.ValueKind} = {_Literal(JobValueKind.StepResult)}
                AND v.{values.Name} = @resultName
            WHERE b.{table.WorkflowId} = @workflowId AND b.{table.JoinId} = @joinId
                AND b.{table.ResultName} = @resultName
                AND b.{table.Function} <> '{JobContract.WorkflowCompletionFunction}'
            ORDER BY b.{table.Id}
            """
        );
        long totalPayloadBytes = 0;
        var results = await query
            .Guid("workflowId", workflowId)
            .Guid("joinId", joinId)
            .Text("resultName", resultName, JobsColumnLengths.Name)
            .ReadAsync(
                reader =>
                {
                    var row = new JobsRowReader(reader);
                    var result = new JobStoredJoinBranchResult
                    {
                        Id = row.Guid(),
                        Function = row.String(),
                        Label = row.NullableString(),
                        Status = row.Enum<JobStatus>(),
                        Version = row.NullableString(),
                        Payload = row.NullableBinary(),
                    };

                    // Checked row by row, so an oversized group stops the read instead of being buffered whole.
                    totalPayloadBytes += result.Payload?.Length ?? 0;

                    return totalPayloadBytes <= maxTotalPayloadBytes
                        ? result
                        : throw new InvalidDataException(
                            string.Create(
                                CultureInfo.InvariantCulture,
                                $"Join branch result read for '{resultName}' exceeded the {maxTotalPayloadBytes} byte read cap."
                            )
                        );
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        // SQL Server orders uniqueidentifier by its last bytes, not as .NET compares a Guid, so the branch order is
        // settled here to stay the same on every store.
        results.Sort(static (left, right) => left.Id.CompareTo(right.Id));

        return results;
    }
}
