// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Jobs.Internal;
using Headless.Sql;
using Headless.UnitOfWork;

namespace Headless.Jobs;

internal sealed partial class RelationalJobPersistenceProvider
{
    public Task<SchedulePolicySnapshot> GetSchedulePoliciesAsync(CancellationToken cancellationToken = default)
    {
        return _runner.ReadAsync("jobs.schedule-policies", _ReadSchedulePolicySnapshotAsync, cancellationToken);
    }

    public Task<SchedulePolicySnapshot> ReadSchedulePoliciesAsync(
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    )
    {
        _ValidateResource(relationalResource);
        var session = _runner.Session(relationalResource.Connection, relationalResource.Transaction);

        return _ReadSchedulePolicySnapshotAsync(session, cancellationToken);
    }

    public async Task<SchedulePolicyChange> ChangeSchedulePoliciesAsync(
        Func<SchedulePolicyState, SchedulePolicyChange> plan,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(plan);

        var change = await _runner
            .TransactionAsync(
                "jobs.schedule-policy-change",
                (session, ct) => _ChangeSchedulePoliciesAsync(session, plan, ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        await InvalidateCronExpressionsCacheAsync().ConfigureAwait(false);

        return change;
    }

    private async Task<SchedulePolicyChange> _ChangeSchedulePoliciesAsync(
        JobsSession session,
        Func<SchedulePolicyState, SchedulePolicyChange> plan,
        CancellationToken cancellationToken
    )
    {
        // One writer at a time: a version is computed from the stored graph, and a new policy has no row to lock.
        await JobsKeyLock.AcquireSchedulePoliciesAsync(session, cancellationToken).ConfigureAwait(false);

        var cron = Tables.CronJobs;

        // Holds every referencing definition until commit, so no dispatcher advances a position being recomputed.
        await using (
            var hold = session.Command(
                $"UPDATE {cron.Sql} SET {cron.ScheduleRevision} = {cron.ScheduleRevision} WHERE {cron.SchedulePolicyName} IS NOT NULL"
            )
        )
        {
            await hold.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }

        List<CronJobEntity> cronJobs;

        await using (
            var read = session.Command(
                $"SELECT {cron.ColumnList} FROM {cron.Sql} WHERE {cron.SchedulePolicyName} IS NOT NULL"
            )
        )
        {
            cronJobs = await read.ReadAsync(JobsRows.CronJob, cancellationToken).ConfigureAwait(false);
        }

        var snapshot = await _ReadSchedulePolicySnapshotAsync(session, cancellationToken).ConfigureAwait(false);
        var pending = await _ReadPendingPolicyOccurrencesAsync(session, snapshot.StoreNow, cancellationToken)
            .ConfigureAwait(false);
        var change = plan(
            new SchedulePolicyState
            {
                Policies = snapshot.Policies,
                CronJobs = cronJobs,
                PendingOccurrences = pending,
                StoreNow = snapshot.StoreNow,
            }
        );

        foreach (var policy in change.Upserts)
        {
            await _UpsertSchedulePolicyAsync(session, policy, snapshot.StoreNow, cancellationToken)
                .ConfigureAwait(false);
        }

        var table = Tables.SchedulePolicies;

        foreach (var name in change.Deletes)
        {
            await using var delete = session.Command($"DELETE FROM {table.Sql} WHERE {table.Name} = @name");
            await delete.Text("name", name).ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var reprojection in change.Reprojections)
        {
            await using var write = session.Command(
                $"""
                UPDATE {cron.Sql}
                SET {cron.NextDueAt} = @nextDueAt, {cron.SchedulePolicyVersion} = @policyVersion,
                    {cron.EvaluationFingerprint} = @fingerprint, {cron.FingerprintFailureCount} = 0,
                    {cron.FingerprintRetryAfter} = NULL, {cron.ChangedAt} = {Dialect.NextChangeMarker(cron.ChangedAt)}
                WHERE {cron.Id} = @id
                """
            );
            await write
                .Guid("id", reprojection.CronJobId)
                .Instant("nextDueAt", reprojection.NextDueAt)
                .Int64("policyVersion", reprojection.SchedulePolicyVersion)
                .Text("fingerprint", reprojection.EvaluationFingerprint)
                .ExecuteAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        await _RetireExcludedOccurrencesAsync(
                session,
                change.RetiredOccurrenceIds,
                snapshot.StoreNow,
                cancellationToken
            )
            .ConfigureAwait(false);

        return change;
    }

    private async Task<List<CronPendingOccurrence>> _ReadPendingPolicyOccurrencesAsync(
        JobsSession session,
        DateTimeOffset storeNow,
        CancellationToken cancellationToken
    )
    {
        var cron = Tables.CronJobs;
        var occurrences = Tables.CronJobOccurrences;

        await using var command = session.Command(
            $"""
            SELECT {occurrences.Id}, {occurrences.CronJobId}, {occurrences.ScheduledAt} FROM {occurrences.Sql}
            WHERE {occurrences.Status} IN ({_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)})
              AND {occurrences.ScheduledAt} > @now
              AND {occurrences.CronJobId} IN (SELECT {cron.Id} FROM {cron.Sql} WHERE {cron.SchedulePolicyName} IS NOT NULL)
            """
        );

        return await command
            .Instant("now", storeNow)
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);

                    return new CronPendingOccurrence(row.Guid(), row.Guid(), row.Instant());
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task _RetireExcludedOccurrencesAsync(
        JobsSession session,
        IReadOnlyList<Guid> occurrenceIds,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        if (occurrenceIds.Count == 0)
        {
            return;
        }

        var table = Tables.CronJobOccurrences;
        var set = _CronSkipSet(
            now,
            SchedulePolicyPlanner.RetiredOccurrenceReason,
            CronOccurrenceDisposition.ReplacementOwed
        );
        var retired = Dialect.InList(table.Id, "JobsOccurrenceIds", SqlColumnType.Guid);

        await using var command = session.Command(
            $"UPDATE {table.Sql} SET {set.Assignments()} WHERE {retired} AND {table.Status} IN ({_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)})"
        );
        set.Bind(command);
        await command
            .Ids("JobsOccurrenceIds", [.. occurrenceIds])
            .ExecuteAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task _UpsertSchedulePolicyAsync(
        JobsSession session,
        SchedulePolicy policy,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.SchedulePolicies;
        var definition = SchedulePolicyJson.Serialize(policy);

        await using (
            var update = session.Command(
                $"""
                UPDATE {table.Sql}
                SET {table.Version} = @version, {table.SeedOwner} = @seedOwner, {table.Definition} = @definition,
                    {table.UpdatedAt} = @now
                WHERE {table.Name} = @name
                """
            )
        )
        {
            var updated = await update
                .Text("name", policy.Name)
                .Int64("version", policy.Version)
                .Text("seedOwner", policy.SeedOwner)
                .Text("definition", definition)
                .Instant("now", now)
                .ExecuteAsync(cancellationToken)
                .ConfigureAwait(false);

            if (updated != 0)
            {
                return;
            }
        }

        await using var insert = session.Command(
            $"INSERT INTO {table.Sql} ({table.ColumnList}) VALUES (@name, @version, @seedOwner, @definition, @now, @now)"
        );
        await insert
            .Text("name", policy.Name)
            .Int64("version", policy.Version)
            .Text("seedOwner", policy.SeedOwner)
            .Text("definition", definition)
            .Instant("now", now)
            .ExecuteAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<SchedulePolicySnapshot> _ReadSchedulePolicySnapshotAsync(
        JobsSession session,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.SchedulePolicies;
        await using var command = session.Command(
            $"SELECT {table.Version}, {table.SeedOwner}, {table.Definition} FROM {table.Sql}"
        );
        var policies = await command
            .ReadAsync(
                static reader =>
                {
                    var row = new JobsRowReader(reader);
                    var version = row.Int64();
                    var seedOwner = row.NullableString();

                    // The columns are authoritative for what the definition document also carries.
                    return SchedulePolicyJson.Deserialize(row.String()) with
                    {
                        Version = version,
                        SeedOwner = seedOwner,
                    };
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return new SchedulePolicySnapshot
        {
            Policies = policies,
            StoreNow = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false),
        };
    }
}
