// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Jobs.Internal;
using Headless.Sql;

namespace Headless.Jobs;

/// <summary>
/// Change reads over the marker every write stamps, and the after-commit re-stamp of writes enlisted in a caller's unit
/// of work.
/// </summary>
internal sealed partial class RelationalJobPersistenceProvider
{
    public Task<DateTimeOffset?> GetLatestChangeMarkerAsync(CancellationToken cancellationToken = default)
    {
        return _runner.ReadAsync(
            "jobs.read-latest-change-marker",
            async (session, ct) =>
            {
                // Each subquery is one seek on its table's (ChangedAt, Id) index, and an empty table reads as null.
                await using var query = session.Command(
                    $"""
                    SELECT (SELECT MAX({Tables.TimeJobs.ChangedAt}) FROM {Tables.TimeJobs.Sql}),
                        (SELECT MAX({Tables.CronJobs.ChangedAt}) FROM {Tables.CronJobs.Sql}),
                        (SELECT MAX({Tables.CronJobOccurrences.ChangedAt}) FROM {Tables.CronJobOccurrences.Sql}),
                        (SELECT MAX({Tables.WorkflowInstances.ChangedAt}) FROM {Tables.WorkflowInstances.Sql})
                    """
                );
                var rows = await query
                    .ReadAsync(
                        static reader =>
                        {
                            var row = new JobsRowReader(reader);

                            DateTimeOffset?[] latest =
                            [
                                row.NullableInstant(),
                                row.NullableInstant(),
                                row.NullableInstant(),
                                row.NullableInstant(),
                            ];

                            return latest.Max();
                        },
                        ct
                    )
                    .ConfigureAwait(false);

                return rows[0];
            },
            cancellationToken
        );
    }

    public Task<IReadOnlyList<JobChange>> ReadChangedRowsAsync(
        JobChangeKind kind,
        DateTimeOffset after,
        DateTimeOffset through,
        JobChangePosition? resumeAfter,
        int maxCount,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(maxCount);

        var (table, idColumn, changedAt) = _ChangeSource(kind);

        // The keyset arm is added only when the pass has a position, so a pass's first page is a plain range seek.
        var keyset = resumeAfter is null
            ? string.Empty
            : $" AND ({changedAt} > @positionAt OR ({changedAt} = @positionAt AND {idColumn} > @positionId))";
        var visible =
            kind == JobChangeKind.TimeJob
                ? $" AND {Tables.TimeJobs.Function} <> '{JobContract.WorkflowCompletionFunction}'"
                : string.Empty;

        return _runner.ReadAsync<IReadOnlyList<JobChange>>(
            "jobs.read-changed-rows",
            async (session, ct) =>
            {
                await using var query = session.Command(
                    $"""
                    SELECT {idColumn}, {changedAt}
                    FROM {table}
                    WHERE {changedAt} > @after AND {changedAt} <= @through{keyset}{visible}
                    ORDER BY {changedAt}, {idColumn}
                    {Dialect.Limit("take")}
                    """
                );

                if (resumeAfter is { } position)
                {
                    query.Instant("positionAt", position.ChangedAt).Guid("positionId", position.Id);
                }

                return await query
                    .Instant("after", after)
                    .Instant("through", through)
                    .Int32("take", maxCount)
                    .ReadAsync(
                        reader =>
                        {
                            var row = new JobsRowReader(reader);

                            return new JobChange
                            {
                                Kind = kind,
                                Id = row.Guid(),
                                ChangedAt = row.Instant(),
                            };
                        },
                        ct
                    )
                    .ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    // A write enlisted in the caller's transaction was stamped when it ran, which can be long before the caller
    // committed; by then another node's change read may have passed that stamp. Re-stamping after commit moves the rows
    // to the current end of the change stream.
    public async Task RestampChangesAsync(JobChangeKind kind, Guid[] ids, CancellationToken cancellationToken)
    {
        if (ids.Length == 0)
        {
            return;
        }

        var (table, idColumn, changedAt) = _ChangeSource(kind);

        await _runner
            .StatementAsync(
                "jobs.restamp-changes",
                async (session, ct) =>
                {
                    var affected = 0;

                    foreach (var chunk in ids.Chunk(_IdChunkSize))
                    {
                        await using var update = session.Command(
                            $"""
                            UPDATE {table}
                            SET {changedAt} = {Dialect.NextChangeMarker(changedAt)}
                            WHERE {Dialect.InList(idColumn, "ids", SqlColumnType.Guid)}
                            """
                        );
                        affected += await update.Ids("ids", chunk).ExecuteAsync(ct).ConfigureAwait(false);
                    }

                    return affected;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public Task RestampWorkflowInstanceChangeAsync(Guid workflowId, CancellationToken cancellationToken)
    {
        return RestampChangesAsync(JobChangeKind.Workflow, [workflowId], cancellationToken);
    }

    private (string Table, string Id, string ChangedAt) _ChangeSource(JobChangeKind kind)
    {
        return kind switch
        {
            JobChangeKind.TimeJob => (Tables.TimeJobs.Sql, Tables.TimeJobs.Id, Tables.TimeJobs.ChangedAt),
            JobChangeKind.CronJob => (Tables.CronJobs.Sql, Tables.CronJobs.Id, Tables.CronJobs.ChangedAt),
            JobChangeKind.CronJobOccurrence => (
                Tables.CronJobOccurrences.Sql,
                Tables.CronJobOccurrences.Id,
                Tables.CronJobOccurrences.ChangedAt
            ),
            JobChangeKind.Workflow => (
                Tables.WorkflowInstances.Sql,
                Tables.WorkflowInstances.Id,
                Tables.WorkflowInstances.ChangedAt
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown change kind."),
        };
    }
}
