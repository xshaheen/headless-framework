// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs.Internal;
using Headless.Sql;

namespace Headless.Jobs;

/// <summary>Removal of time-job trees, workflows included, and of single cron occurrences.</summary>
internal sealed partial class RelationalJobPersistenceProvider
{
    private const int _MaxTreeDeleteRetries = 3;
    private const double _TreeDeleteRetryBaseMilliseconds = 50;
    private const double _TreeDeleteRetryMaxMilliseconds = 500;

    /// <summary>Test seam invoked once a tree is discovered, before its first delete.</summary>
    internal Func<Task>? OnTreeDeleteBeforeFirstDelete { get; set; }

    public Task<int> RemoveTimeJobsAsync(Guid[] timeJobIds, CancellationToken cancellationToken = default)
    {
        return _RemoveTimeJobTreesAsync(timeJobIds, rootGuard: null, cancellationToken);
    }

    public async Task<bool> RemoveTimeJobIfUnchangedAsync(
        Guid jobId,
        DateTimeOffset expectedChangedAt,
        CancellationToken cancellationToken = default
    )
    {
        var table = Tables.TimeJobs;
        var guard = new TreeDeleteGuard(
            $"{table.Id} = @rootId AND {table.ChangedAt} = @expectedChangedAt "
                + $"AND {table.Status} <> {_Literal(JobStatus.InProgress)}",
            command => command.Guid("rootId", jobId).Instant("expectedChangedAt", expectedChangedAt)
        );

        return await _RemoveTimeJobTreesAsync([jobId], guard, cancellationToken).ConfigureAwait(false) > 0;
    }

    public async Task<bool> RemoveCancelRequestedTimeJobAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        // A chain member, workflow member, or keyed row fails the guard here, so the keyed retention check never throws
        // for it, and the guard's row lock and its child check commit with the delete.
        var table = Tables.TimeJobs;
        var guard = new TreeDeleteGuard(
            $"{table.Id} = @rootId AND {table.Status} = {_Literal(JobStatus.InProgress)} "
                + $"AND {table.CancelRequested} = {Tables.True} AND {table.WorkflowId} IS NULL "
                + $"AND {table.BusinessKey} IS NULL AND {table.ParentId} IS NULL "
                + $"AND NOT EXISTS (SELECT 1 FROM {table.Sql} AS child WHERE child.{table.ParentId} = @rootId)",
            command => command.Guid("rootId", jobId)
        );

        return await _RemoveTimeJobTreesAsync([jobId], guard, cancellationToken).ConfigureAwait(false) > 0;
    }

    public Task<bool> RemoveCronJobOccurrenceIfUnchangedAsync(
        Guid occurrenceId,
        DateTimeOffset expectedChangedAt,
        CancellationToken cancellationToken = default
    )
    {
        return _runner.TransactionAsync(
            "jobs.remove-occurrence",
            async (session, ct) =>
            {
                var table = Tables.CronJobOccurrences;

                await using var command = session.Command(
                    $"DELETE FROM {table.Sql} WHERE {table.Id} = @id AND {table.ChangedAt} = @expectedChangedAt "
                        + $"AND {table.Status} <> {_Literal(JobStatus.InProgress)}"
                );
                command.Guid("id", occurrenceId).Instant("expectedChangedAt", expectedChangedAt);

                if (await command.ExecuteAsync(ct).ConfigureAwait(false) == 0)
                {
                    return false;
                }

                await _DeleteOwnerValuesAsync(session, JobValueOwnerKind.CronJobOccurrence, [occurrenceId], ct)
                    .ConfigureAwait(false);

                return true;
            },
            cancellationToken
        );
    }

    private Task<int> _RemoveTimeJobTreesAsync(
        Guid[] timeJobIds,
        TreeDeleteGuard? rootGuard,
        CancellationToken cancellationToken
    )
    {
        return timeJobIds.Length == 0
            ? Task.FromResult(0)
            : _DeleteTreeWithConflictRetryAsync(
                "jobs.remove-time-jobs",
                (session, ct) => _DeleteTimeJobTreesAsync(session, timeJobIds, rootGuard, ct),
                cancellationToken
            );
    }

    // The parent foreign key does not cascade, so a child appended after discovery fails the parent delete and rolls the
    // whole tree back. The runner does not call that transient; a fresh discovery resolves it.
    private async Task<T> _DeleteTreeWithConflictRetryAsync<T>(
        string operation,
        Func<JobsSession, CancellationToken, Task<T>> body,
        CancellationToken cancellationToken
    )
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await _runner.TransactionAsync(operation, body, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
                when (attempt <= _MaxTreeDeleteRetries
                    && !cancellationToken.IsCancellationRequested
                    && RelationalFaults.IsReferenceViolation(exception)
                )
            {
                logger.TimeJobTreeDeleteConflictRetry(exception, attempt);

                var backoff = Math.Min(
                    _TreeDeleteRetryBaseMilliseconds * Math.Pow(2, attempt - 1),
                    _TreeDeleteRetryMaxMilliseconds
                );
#pragma warning disable CA5394 // Jitter spreads retries apart; nothing depends on its unpredictability.
                var jittered = backoff * (0.5 + (Random.Shared.NextDouble() / 2));
#pragma warning restore CA5394

                await Task.Delay(TimeSpan.FromMilliseconds(jittered), TimeProvider.System, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    // With a root guard, the call deletes one root only while the guard still matches it, checked under the row lock
    // the delete then holds through commit; a tree the guard cannot delete is refused with a zero count, not a throw.
    private async Task<int> _DeleteTimeJobTreesAsync(
        JobsSession session,
        Guid[] timeJobIds,
        TreeDeleteGuard? rootGuard,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var requested = await _ReadTreeDeleteRowsAsync(session, table.Id, timeJobIds, cancellationToken)
            .ConfigureAwait(false);

        if (requested.Count == 0)
        {
            return 0;
        }

        // Only rows seen here are deleted, so a workflow enqueued after this read cannot be removed without its
        // instance having been locked.
        Guid[] existingIds = [.. requested.Select(static row => row.Id)];

        if (requested.Exists(static row => JobContract.IsWorkflowCompletionFunction(row.Function)))
        {
            return rootGuard is null ? throw TimeJobEditGuard.WorkflowCompletionRowRefused() : 0;
        }

        if (requested.Exists(static row => row.CompensationForStepId is not null))
        {
            return rootGuard is null ? throw TimeJobEditGuard.CompensationJobMutationRefused() : 0;
        }

        if (requested.Exists(static row => row.WorkflowId is not null && row.ParentId is not null))
        {
            return rootGuard is null ? throw TimeJobEditGuard.WorkflowMemberDeleteRefused() : 0;
        }

        Guid[] workflowIds =
        [
            .. requested
                .Where(static row => row.WorkflowId is not null)
                .Select(static row => row.WorkflowId!.Value)
                .Distinct()
                .Order(),
        ];

        // Instances are locked before any of their rows, the order every workflow writer follows.
        foreach (var workflowId in workflowIds)
        {
            var instance = await session.LockInstanceAsync(workflowId, cancellationToken).ConfigureAwait(false);

            if (instance is not null && !instance.Status.IsFinal())
            {
                return rootGuard is null ? throw TimeJobEditGuard.WorkflowRunningDeleteRefused() : 0;
            }
        }

        // Nothing cascades, so the subtree is resolved here. A surviving descendant is never harmless: an untimed one
        // can never be claimed, and a timed one without its parent would run unconditionally. The visited set also
        // ends a corrupted cycle.
        var levels = new List<Guid[]> { existingIds };
        var visited = new HashSet<Guid>(existingIds);
        var frontier = existingIds;

        while (frontier.Length > 0)
        {
            var parents = frontier;
            var childIds = await _ReadIdsAsync(
                    session,
                    $"{table.ParentId} IS NOT NULL AND {Dialect.InList(table.ParentId, "parents", SqlColumnType.Guid)}",
                    command => command.Ids("parents", parents),
                    cancellationToken
                )
                .ConfigureAwait(false);

            frontier = [.. childIds.Where(visited.Add)];

            if (frontier.Length > 0)
            {
                levels.Add(frontier);
            }
        }

        Guid[] completionIds = [];

        if (workflowIds.Length > 0)
        {
            var workflowRows = await _ReadTreeDeleteRowsAsync(session, table.WorkflowId, workflowIds, cancellationToken)
                .ConfigureAwait(false);

            completionIds =
            [
                .. workflowRows
                    .Where(static row => JobContract.IsWorkflowCompletionFunction(row.Function))
                    .Select(static row => row.Id),
            ];

            Guid[] otherMembers =
            [
                .. workflowRows
                    .Where(static row => !JobContract.IsWorkflowCompletionFunction(row.Function))
                    .Select(static row => row.Id)
                    .Where(visited.Add),
            ];

            if (otherMembers.Length > 0)
            {
                levels.Add(otherMembers);
            }
        }

        if (OnTreeDeleteBeforeFirstDelete is { } beforeFirstDelete)
        {
            await beforeFirstDelete().ConfigureAwait(false);
        }

        // Run locks come before any row lock, the guard's included, so the order matches the other writers.
        Guid[] retainedIds = [.. visited];
        await JobsKeyLock.AcquireRunsAsync(session, retainedIds, cancellationToken).ConfigureAwait(false);

        if (rootGuard is not null)
        {
            // A write that changes nothing takes the root's row lock, so no claim, requeue, or completion can move
            // the row between this check and the delete.
            await using var hold = session.Command(
                $"UPDATE {table.Sql} SET {table.Status} = {table.Status} WHERE {rootGuard.Condition}"
            );
            rootGuard.Bind(hold);

            if (await hold.ExecuteAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                return 0;
            }
        }

        var inRetained = Dialect.InList(table.Id, "ids", SqlColumnType.Guid);

        if (
            await _ExistsAsync(
                    session,
                    $"{inRetained} AND {table.BusinessKey} IS NOT NULL",
                    command => command.Ids("ids", retainedIds),
                    cancellationToken
                )
                .ConfigureAwait(false)
        )
        {
            throw new InvalidOperationException(
                "Keyed jobs and all historical generations are retained indefinitely. No member of this delete batch was removed."
            );
        }

        // A branch or join goes only with its fan-out node, whose subtree is the whole group.
        await using (
            var groups = session.Command(
                $"SELECT {table.ParentId} FROM {table.Sql} WHERE {inRetained} "
                    + $"AND ({table.JoinId} IS NOT NULL OR {table.JoinPolicy} IS NOT NULL)"
            )
        )
        {
            groups.Ids("ids", retainedIds);

            var groupParents = await groups
                .ReadAsync(static reader => new JobsRowReader(reader).NullableGuid(), cancellationToken)
                .ConfigureAwait(false);

            if (groupParents.Exists(parentId => parentId is not { } id || !visited.Contains(id)))
            {
                return rootGuard is null ? throw TimeJobEditGuard.FanOutPartialDeleteRefused() : 0;
            }
        }

        // A deleted row leaves no marker behind, so a surviving parent carries the change. Read before the delete,
        // which removes the rows that name the parent.
        Guid[] survivingParentIds =
        [
            .. requested
                .Where(row => row.ParentId is { } parentId && !visited.Contains(parentId))
                .Select(static row => row.ParentId!.Value)
                .Distinct(),
        ];

        var deleted = 0;

        // Deepest level first. One statement a level: a level can hold a parent and its child when both were requested.
        for (var level = levels.Count - 1; level >= 0; level--)
        {
            deleted += await _DeleteTimeJobRowsAsync(session, levels[level], cancellationToken).ConfigureAwait(false);
        }

        if (completionIds.Length > 0)
        {
            await _DeleteTimeJobRowsAsync(session, completionIds, cancellationToken).ConfigureAwait(false);
        }

        await _DeleteOwnerValuesAsync(
                session,
                JobValueOwnerKind.TimeJob,
                [.. retainedIds, .. completionIds],
                cancellationToken
            )
            .ConfigureAwait(false);

        if (workflowIds.Length > 0)
        {
            await _DeleteWorkflowRecordsAsync(session, workflowIds, cancellationToken).ConfigureAwait(false);
        }

        if (survivingParentIds.Length > 0)
        {
            var set = JobsRowSet.For(Tables, table);

            await using var stamp = session.Command(
                $"UPDATE {table.Sql} SET {set.Assignments()} WHERE {set.InIds(table.Id, survivingParentIds)}"
            );
            set.Bind(stamp);
            await stamp.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }

        return deleted;
    }

    private async Task<int> _DeleteTimeJobRowsAsync(
        JobsSession session,
        Guid[] ids,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;

        await using var command = session.Command(
            $"{JobsSqlHints.DeleteBySeek(Tables, table.Sql, table.PrimaryKey)} "
                + $"WHERE {Dialect.InList(table.Id, "ids", SqlColumnType.Guid)}"
        );
        command.Ids("ids", ids);

        return await command.ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }

    // The instance goes last: the other records name it.
    private async Task _DeleteWorkflowRecordsAsync(
        JobsSession session,
        Guid[] workflowIds,
        CancellationToken cancellationToken
    )
    {
        await _DetachSignalKeysForDeletedWorkflowsAsync(session, workflowIds, cancellationToken).ConfigureAwait(false);

        var descriptors = Tables.CompensationDescriptors;
        var events = Tables.WorkflowEvents;
        var instances = Tables.WorkflowInstances;

        foreach (
            var (table, column, index) in new (JobsTable, string, string)[]
            {
                (descriptors, descriptors.WorkflowId, descriptors.WorkflowStepIndex),
                (events, events.WorkflowId, events.PrimaryKey),
                (instances, instances.Id, instances.PrimaryKey),
            }
        )
        {
            await using var command = session.Command(
                $"{JobsSqlHints.DeleteBySeek(Tables, table.Sql, index)} "
                    + $"WHERE {Dialect.InList(column, "workflows", SqlColumnType.Guid)}"
            );
            command.Ids("workflows", workflowIds);
            await command.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<List<TreeDeleteRow>> _ReadTreeDeleteRowsAsync(
        JobsSession session,
        string keyColumn,
        Guid[] keys,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;

        await using var command = session.Command(
            $"SELECT {table.Id}, {table.Function}, {table.ParentId}, {table.WorkflowId}, "
                + $"{table.CompensationForStepId} FROM {table.Sql} "
                + $"WHERE {keyColumn} IS NOT NULL AND {Dialect.InList(keyColumn, "keys", SqlColumnType.Guid)}"
        );
        command.Ids("keys", keys);

        return await command
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return new TreeDeleteRow(
                        Id: row.Guid(),
                        Function: row.String(),
                        ParentId: row.NullableGuid(),
                        WorkflowId: row.NullableGuid(),
                        CompensationForStepId: row.NullableGuid()
                    );
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private sealed record TreeDeleteGuard(string Condition, Action<JobsCommand> Bind);

    private sealed record TreeDeleteRow(
        Guid Id,
        string Function,
        Guid? ParentId,
        Guid? WorkflowId,
        Guid? CompensationForStepId
    );
}
