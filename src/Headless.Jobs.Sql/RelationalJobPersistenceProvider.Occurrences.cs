// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;
using Headless.Sql;

namespace Headless.Jobs;

/// <summary>Cron occurrences: the writes of the attempt that holds a row's lease.</summary>
internal sealed partial class RelationalJobPersistenceProvider
{
    public Task ReleaseAcquiredCronJobOccurrencesAsync(
        FencedRow<Guid>[] rows,
        string claimOwner,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(rows);
        Argument.IsNotNullOrEmpty(claimOwner);

        if (rows.Length == 0)
        {
            return Task.CompletedTask;
        }

        // Key order, so two writers over the same rows lock them in the same order and cannot deadlock.
        var ordered = rows.DistinctBy(static row => row.Key).OrderBy(static row => row.Key).ToArray();

        return _runner.TransactionAsync(
            "jobs.release-cron-occurrences",
            async (session, ct) =>
            {
                var table = Tables.CronJobOccurrences;
                var leases = Tables.CronOccurrenceLeases;
                var released = 0;

                foreach (var row in await _FenceCurrentAsync(session, leases, ordered, ct).ConfigureAwait(false))
                {
                    var release = JobsRowSet.For(Tables, table);
                    release.Expression(table.Status, _Literal(JobStatus.Idle)).Now(table.UpdatedAt);
                    var result = await FencedRows
                        .ReleaseAsync<Guid, bool>(
                            leases,
                            session.Connection,
                            session.Transaction,
                            row,
                            release.ToWrite($"{table.Status} = {_Literal(JobStatus.Queued)}"),
                            static (_, _) => ValueTask.FromResult(true),
                            ct
                        )
                        .ConfigureAwait(false);
                    released += result.IsAccepted ? 1 : 0;
                }

                return released;
            },
            cancellationToken
        );
    }

    public Task<int> ReleaseInProgressCronJobOccurrenceAsync(
        FencedRow<Guid> row,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        // As for a time job: the handler never started, so an open attempt closes and none is inserted.
        return _EndInterruptedCronOccurrenceAsync(
            row,
            NodeDeathPolicy.Retry,
            reason: null,
            closeAttempt: _ => _StoreAttemptEnd(JobAttemptOutcome.Released, reason: null),
            insertAttemptWhenMissing: false
        );
    }

    public Task<int> SettleInterruptedCronJobOccurrenceAsync(
        FencedRow<Guid> row,
        string reason,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(reason);
        cancellationToken.ThrowIfCancellationRequested();

        return _EndInterruptedCronOccurrenceAsync(
            row,
            policy: null,
            reason,
            closeAttempt: settled => _SettledAttemptEnd(settled, reason),
            insertAttemptWhenMissing: true
        );
    }

    // The cron counterpart of the time-job ending, without a due instant to move.
    private Task<int> _EndInterruptedCronOccurrenceAsync(
        FencedRow<Guid> row,
        NodeDeathPolicy? policy,
        string? reason,
        Func<JobStatus, JobAttemptEnd> closeAttempt,
        bool insertAttemptWhenMissing
    )
    {
        return _runner.TransactionAsync(
            "jobs.end-cron-occurrence-run",
            async (session, ct) =>
            {
                var table = Tables.CronJobOccurrences;
                (NodeDeathPolicy OnNodeDeath, string? Holder) running;

                await using (
                    var query = session.Command(
                        $"""
                        SELECT {table.OnNodeDeath}, {table.LeaseHolder}
                        FROM {table.Sql}
                        WHERE {table.Id} = @id AND {table.LeaseGeneration} = @generation
                            AND {table.Status} = {_Literal(JobStatus.InProgress)}
                        """
                    )
                )
                {
                    var found = await query
                        .Guid("id", row.Key)
                        .Int64("generation", row.Generation)
                        .ReadAsync(
                            static reader =>
                            {
                                var values = new JobsRowReader(reader);

                                return (values.Enum<NodeDeathPolicy>(), values.NullableString());
                            },
                            ct
                        )
                        .ConfigureAwait(false);

                    if (found.Count == 0)
                    {
                        return 0;
                    }

                    running = found[0];
                }

                var effective = policy ?? running.OnNodeDeath;
                var set = JobsRowSet.For(Tables, table);

                if (effective == NodeDeathPolicy.Skip)
                {
                    // A skipped row still accounts for its instant, so recovery never materializes a second
                    // occurrence at the same time.
                    set.Value(table.Disposition, static (command, name) =>
                        command.Enum(name, CronOccurrenceDisposition.Accounted)
                    );
                }
                else if (effective == NodeDeathPolicy.MarkFailed)
                {
                    set.Value(table.FailureFingerprint, static (command, name) =>
                        command.Text(name, JobFailureFingerprints.InterruptedByShutdown)
                    );
                }

                var actual = await JobsClaimedWrite
                    .EndInterruptedAsync(
                        session,
                        table,
                        row,
                        effective,
                        set,
                        reason ?? string.Empty,
                        retryAfter: null,
                        settleCancelledWorkflowOrGroup: false,
                        ct
                    )
                    .ConfigureAwait(false);

                if (actual is not { } settled)
                {
                    return 0;
                }

                await JobsAttemptLedger
                    .CloseAsync(
                        session,
                        Tables.CronJobOccurrenceAttempts,
                        [(row.Key, running.Holder)],
                        closeAttempt(settled),
                        insertAttemptWhenMissing,
                        ct
                    )
                    .ConfigureAwait(false);

                return 1;
            },
            CancellationToken.None
        );
    }

    public async Task<int> UpdateCronJobOccurrenceAsync(
        JobExecutionState functionContext,
        CancellationToken cancellationToken = default
    )
    {
        // Completion fence, as for a time job.
        if (functionContext.ClaimedRow is not { } row)
        {
            return 0;
        }

        var endedAttempt = _EndedAttempt(functionContext);
        var isSuccess =
            functionContext.PropertiesToUpdate.Contains(nameof(JobExecutionState.Status))
            && functionContext.Status is JobStatus.Succeeded or JobStatus.DueDone;

        Task<ClaimedWriteOutcome> write(JobsSession session, CancellationToken ct) =>
            JobsClaimedWrite.ApplyAsync(
                session,
                Tables.CronJobOccurrences,
                row,
                functionContext,
                JobsExecutionWrites.CronOccurrence(Tables, functionContext, _SqliteStoreNow()),
                ct
            );

        if (endedAttempt is null && !isSuccess)
        {
            return await _runner
                .StatementAsync(
                    "jobs.update-cron-occurrence",
                    async (session, ct) =>
                        await write(session, ct).ConfigureAwait(false) != ClaimedWriteOutcome.Rejected ? 1 : 0,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return await _runner
            .TransactionAsync(
                "jobs.settle-cron-occurrence",
                async (session, ct) =>
                {
                    var outcome = await write(session, ct).ConfigureAwait(false);

                    if (outcome == ClaimedWriteOutcome.Applied)
                    {
                        await _ApplySettlementAsync(
                                session,
                                Tables.CronJobOccurrenceAttempts,
                                JobValueOwnerKind.CronJobOccurrence,
                                functionContext,
                                endedAttempt,
                                isSuccess,
                                ct
                            )
                            .ConfigureAwait(false);
                    }

                    return outcome != ClaimedWriteOutcome.Rejected ? 1 : 0;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public Task<Guid[]> UpdateCronJobOccurrencesWithUnifiedContextAsync(
        FencedRow<Guid>[] rows,
        JobExecutionState functionContext,
        CancellationToken cancellationToken = default
    )
    {
        return _ApplyClaimedWritesAsync(
            rows,
            functionContext,
            Tables.CronJobOccurrences,
            () => JobsExecutionWrites.CronOccurrence(Tables, functionContext, _SqliteStoreNow()),
            startGuard: _LockUnpausedDefinitionsAsync,
            onApplied: null,
            cancellationToken
        );
    }

    // A start fences every definition against a concurrent pause: it locks each definition that is not paused, and
    // refuses the whole start when one is, so the caller writes nothing.
    private async Task<bool> _LockUnpausedDefinitionsAsync(
        JobsSession session,
        Guid[] occurrenceIds,
        CancellationToken cancellationToken
    )
    {
        var occurrences = Tables.CronJobOccurrences;
        var definitions = Tables.CronJobs;
        List<Guid> definitionIds;

        await using (
            var query = session.Command(
                $"""
                SELECT DISTINCT {occurrences.CronJobId}
                FROM {occurrences.Sql}
                WHERE {Dialect.InList(occurrences.Id, "ids", SqlColumnType.Guid)}
                ORDER BY {occurrences.CronJobId}
                """
            )
        )
        {
            definitionIds = await query
                .Ids("ids", occurrenceIds)
                .ReadAsync(static reader => reader.GetGuid(0), cancellationToken)
                .ConfigureAwait(false);
        }

        foreach (var definitionId in definitionIds)
        {
            // Writes nothing: the statement only takes the definition's row lock, so no change marker moves.
            await using var guard = session.Command(
                $"""
                UPDATE {definitions.Sql} SET {definitions.ScheduleRevision} = {definitions.ScheduleRevision}
                WHERE {definitions.Id} = @id AND {definitions.IsPaused} = {Tables.False}
                """
            );

            if (await guard.Guid("id", definitionId).ExecuteAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                return false;
            }
        }

        return true;
    }

    public Task<byte[]> GetCronJobOccurrenceRequestAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        var table = Tables.CronJobOccurrences;

        return _ReadRequestAsync("jobs.get-cron-occurrence-request", table.Sql, table.Id, jobId, cancellationToken);
    }

    public Task<JobLeaseRenewalResult> RenewCronJobOccurrenceLeaseAsync(
        FencedRow<Guid> row,
        string claimOwner,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(claimOwner);

        if (!_IsLiveOwner(claimOwner))
        {
            return Task.FromResult(JobLeaseRenewalResult.Lost);
        }

        return _runner.StatementWithinAsync(
            "jobs.renew-cron-occurrence",
            LeaseRenewalInterval,
            async (session, ct) =>
                _IsLiveOwner(claimOwner)
                    ? await JobsClaimedWrite
                        .RenewRunningAsync(
                            session,
                            Tables.CronJobOccurrences,
                            row,
                            LeaseDuration,
                            readCancellation: false,
                            ct
                        )
                        .ConfigureAwait(false)
                    : JobLeaseRenewalResult.Lost,
            cancellationToken
        );
    }

    public Task<bool> UpdateCronJobOccurrenceProgressAsync(
        FencedRow<Guid> row,
        JobProgress progress,
        CancellationToken cancellationToken = default
    )
    {
        var table = Tables.CronJobOccurrences;

        return _WriteProgressAsync(
            table,
            row,
            progress,
            (table.ProgressPercent, table.ProgressMessage, table.ProgressUpdatedAt, table.UpdatedAt),
            cancellationToken
        );
    }
}
