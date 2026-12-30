// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;
using Headless.Sql;

namespace Headless.Jobs;

/// <summary>Skipping a job or workflow root that missed its maximum lateness before its first attempt.</summary>
internal sealed partial class RelationalJobPersistenceProvider
{
    public Task<bool> SettleMaxLatenessExpiredJobAsync(
        FencedRow<Guid> row,
        FencedRow<Guid>[] leasedDescendants,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(row);
        Argument.IsNotNull(leasedDescendants);

        return _runner.TransactionAsync(
            "jobs.settle-max-lateness-expired-job",
            (session, ct) => _SettleMaxLatenessExpiredJobAsync(session, row, leasedDescendants, ct),
            cancellationToken
        );
    }

    private async Task<bool> _SettleMaxLatenessExpiredJobAsync(
        JobsSession session,
        FencedRow<Guid> row,
        FencedRow<Guid>[] leasedDescendants,
        CancellationToken cancellationToken
    )
    {
        // The row roots a workflow exactly when an instance carries its id. The instance locks before any member, and
        // the members lock in id order, as every other writer of a workflow takes them.
        var instance = await session.LockInstanceAsync(row.Key, cancellationToken).ConfigureAwait(false);
        var endsWorkflow = instance is { Status: JobWorkflowStatus.Running, EndReason: null };
        var members = endsWorkflow
            ? await _LockUnfinishedMembersAsync(session, row.Key, cancellationToken).ConfigureAwait(false)
            : [];
        var now = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);

        // An ended or deadline-expired workflow belongs to that ending: skipping only its root would strand it.
        if (instance is not null && (!endsWorkflow || instance.DeadlineAt <= now))
        {
            return false;
        }

        var table = Tables.TimeJobs;
        var condition =
            $"{table.Status} = {_Literal(JobStatus.InProgress)} AND {JobsClaimedWrite.NeverAttempted(Tables)}";

        if (
            !await _SkipLeasedRowAsync(
                    session,
                    row,
                    ChainRunConditionRules.MaxLatenessExceededReason,
                    now,
                    // SQLite's "now" above is this node's clock, so the check reads the database clock itself.
                    at =>
                        $"{condition} AND {JobsClaimedWrite.PastMaxLateness(Tables, string.Empty, Tables.IsSqlite ? SqlDialectTokens.Now : at)}",
                    cancellationToken
                )
                .ConfigureAwait(false)
        )
        {
            return false;
        }

        if (!endsWorkflow)
        {
            return true;
        }

        await _SkipWorkflowMembersAsync(session, row.Key, members, leasedDescendants, now, cancellationToken)
            .ConfigureAwait(false);
        await _CloseSignalKeysForWorkflowAsync(session, row.Key, cancellationToken).ConfigureAwait(false);
        await _FinishWorkflowAsync(
                session,
                instance!,
                JobWorkflowStatus.Running,
                JobWorkflowStatus.Skipped,
                JobWorkflowEndReason.MaxLateness,
                round: null,
                now,
                cancellationToken
            )
            .ConfigureAwait(false);

        return true;
    }

    private async Task<bool> _SkipLeasedRowAsync(
        JobsSession session,
        FencedRow<Guid> row,
        string reason,
        DateTimeOffset now,
        Func<string, string> condition,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var leases = Tables.TimeJobLeases;
        var set = JobsRowSet.For(Tables, table);
        var at = set.Parameter((command, name) => command.Instant(name, now));
        set.Expression(table.Status, _Literal(JobStatus.Skipped))
            .Value(table.SkippedReason, (command, name) => command.Text(name, reason))
            .Null(table.AttemptStartedAt)
            .Expression(table.ExecutedAt, at)
            .Expression(table.UpdatedAt, at);

        var settlement = await FencedRows
            .SettleAsync<Guid, bool>(
                leases,
                session.Connection,
                session.Transaction,
                JobsClaimedWrite.On(leases, row),
                set.ToWrite(condition(at)),
                static (_, _) => ValueTask.FromResult(true),
                cancellationToken
            )
            .ConfigureAwait(false);

        return settlement.IsAccepted;
    }

    // Nothing has run, so no compensation is armed: every other step is skipped and the completion job has nothing to
    // decide.
    private async Task _SkipWorkflowMembersAsync(
        JobsSession session,
        Guid workflowId,
        List<UnfinishedMember> members,
        FencedRow<Guid>[] leasedDescendants,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var leased = leasedDescendants.ToDictionary(static row => row.Key);
        var unleased = new List<Guid>(members.Count);

        foreach (var member in members)
        {
            if (member.Id == workflowId)
            {
                continue;
            }

            if (
                !leased.TryGetValue(member.Id, out var claimed)
                || !await _SkipLeasedRowAsync(
                        session,
                        claimed,
                        ChainRunConditionRules.AncestorSkippedReason,
                        now,
                        _ => $"{table.Status} IN ({_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)})",
                        cancellationToken
                    )
                    .ConfigureAwait(false)
            )
            {
                unleased.Add(member.Id);
            }
        }

        if (unleased.Count != 0)
        {
            var skipped = _SettledWith(now, JobStatus.Skipped);
            skipped.Value(table.SkippedReason, static (command, name) =>
                command.Text(name, ChainRunConditionRules.AncestorSkippedReason)
            );

            await using var skip = session.Command(
                $"UPDATE {table.Sql} SET {skipped.Assignments()} WHERE {skipped.InIds(table.Id, [.. unleased])}"
            );
            skipped.Bind(skip);
            await skip.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }

        var completed = _SettledWith(now, JobStatus.Succeeded);
        var workflow = completed.Parameter((command, name) => command.Guid(name, workflowId));

        await using var completion = session.Command(
            $"UPDATE {table.Sql} SET {completed.Assignments()} WHERE {table.WorkflowId} = {workflow} "
                + $"AND {table.Function} = '{JobContract.WorkflowCompletionFunction}'"
        );
        completed.Bind(completion);
        await completion.ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }

    // Ends a row no handler ran for: the status, its stamps, and whatever lease a node still holds on it.
    private JobsRowSet _SettledWith(DateTimeOffset now, JobStatus status)
    {
        var table = Tables.TimeJobs;
        var set = JobsRowSet.For(Tables, table);
        var at = set.Parameter((command, name) => command.Instant(name, now));

        return set.Expression(table.Status, _Literal(status))
            .Null(table.AttemptStartedAt)
            .Expression(table.ExecutedAt, at)
            .Expression(table.UpdatedAt, at)
            .EndLease(table, RowLeaseState.Revoked);
    }
}
