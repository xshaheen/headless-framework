// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Linq.Expressions;
using Headless.Caching;
using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;
using Headless.Sql;
using Headless.UnitOfWork;
using Microsoft.Extensions.Logging;

namespace Headless.Jobs;

internal sealed partial class RelationalJobPersistenceProvider
{
    private const int _CronSeedMaxConflictRetries = 3;
    private const int _CronInsertMaxConflictRetries = 3;
    private static readonly CacheEntryOptions _CronExpressionsCacheOptions = TimeSpan.FromMinutes(10);

    #region Seeding

    public async Task MigrateDefinedCronJobsAsync(
        string seedOwner,
        CronSeedDefinition[] cronJobs,
        CancellationToken cancellationToken = default
    )
    {
        JobsSeedId.ValidateEntries(seedOwner, cronJobs);
        var ownerPrefix = JobsSeedId.OwnerMarkerPrefix(seedOwner);
        var ordered = cronJobs.OrderBy(x => x.Id).ToArray();

        for (var conflictAttempt = 0; ; conflictAttempt++)
        {
            var pass = new CronSeedPass();

            try
            {
                await _runner
                    .TransactionAsync(
                        "jobs.cron-seed",
                        (session, ct) => _CronSeedAsync(session, ownerPrefix, ordered, pass, ct),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                await InvalidateCronExpressionsCacheAsync().ConfigureAwait(false);

                return;
            }
            catch (Exception exception)
                when (pass.Inserted.Count != 0 && Dialect.Classify(exception) == SqlErrorKind.UniqueViolation)
            {
                // Another host seeded at the same time. The transaction rolled back, so see what it committed.
                var winners = await _runner
                    .ReadAsync(
                        "jobs.cron-seed-verify",
                        (session, ct) => _ClaimReadDefinitionsAsync(session, [.. pass.Inserted.Keys], ct),
                        CancellationToken.None
                    )
                    .ConfigureAwait(false);

                if (
                    winners.Count == 0
                    || winners.Any(pair =>
                    {
                        var expected = pass.Inserted[pair.Key];

                        return !string.Equals(pair.Value.InitIdentifier, expected.Marker, StringComparison.Ordinal)
                            && !JobsSeedId.IsRetiredMarkerOf(pair.Value.InitIdentifier, expected.Marker);
                    })
                )
                {
                    throw;
                }

                logger.CronSeedConflictDiscarded(exception);

                var needsReconcile =
                    pass.ChangedExisting
                    || winners.Count < pass.Inserted.Count
                    || winners.Any(pair => JobsSeedDrift.Differs(pair.Value, pass.Inserted[pair.Key]));

                if (!needsReconcile)
                {
                    await InvalidateCronExpressionsCacheAsync().ConfigureAwait(false);

                    return;
                }

                if (conflictAttempt >= _CronSeedMaxConflictRetries)
                {
                    throw;
                }
            }
        }
    }

    private async Task<bool> _CronSeedAsync(
        JobsSession session,
        string ownerPrefix,
        CronSeedDefinition[] entries,
        CronSeedPass pass,
        CancellationToken cancellationToken
    )
    {
        var definitions = Tables.CronJobs;
        var now = timeProvider.GetUtcNow();
        List<CronJobEntity> owned;

        await using (
            var query = session.Command(
                $"SELECT {definitions.ColumnList} FROM {definitions.Sql} WHERE {Dialect.StartsWithOrdinal(definitions.InitIdentifier, "JobsSeedPrefix")}"
            )
        )
        {
            owned = await query
                .Text("JobsSeedPrefix", ownerPrefix)
                .ReadAsync(JobsRows.CronJob, cancellationToken)
                .ConfigureAwait(false);
        }

        owned.RemoveAll(x => !x.InitIdentifier!.StartsWith(ownerPrefix, StringComparison.Ordinal));

        var declaredIds = entries.Select(x => x.Id).ToHashSet();
        var removedIds = owned.Where(x => !declaredIds.Contains(x.Id)).Select(x => x.Id).ToArray();
        var existingById = owned.Where(x => declaredIds.Contains(x.Id)).ToDictionary(x => x.Id);
        var driftedIds = entries
            .Where(entry => existingById.TryGetValue(entry.Id, out var cron) && JobsSeedDrift.Differs(cron, entry))
            .Select(entry => entry.Id)
            .ToArray();

        pass.ChangedExisting = removedIds.Length > 0 || driftedIds.Length > 0;
        pass.Inserted = entries.Where(x => !existingById.ContainsKey(x.Id)).ToDictionary(x => x.Id);

        foreach (var definitionId in removedIds.Concat(driftedIds).Distinct().Order())
        {
            await _CronHoldDefinitionAsync(session, definitionId, cancellationToken).ConfigureAwait(false);
        }

        if (removedIds.Length > 0)
        {
            await _CronRetireSeedsAsync(session, owned, removedIds, now, cancellationToken).ConfigureAwait(false);
        }

        var changedIds = new List<Guid>();
        var inserts = new List<CronJobEntity>();

        foreach (var entry in entries)
        {
            if (!existingById.TryGetValue(entry.Id, out var stored))
            {
                inserts.Add(_CronSeedEntity(entry, now));

                continue;
            }

            if (!JobsSeedDrift.Differs(stored, entry))
            {
                continue;
            }

            // Read again now that the definition is locked, so a change committed since the first read is kept.
            var cron = await _CronReadByIdAsync(session, entry.Id, cancellationToken).ConfigureAwait(false) ?? stored;
            var wasRetired = JobsSeedId.IsRetiredMarkerOf(cron.InitIdentifier, entry.Marker);
            var payloadDiffers = JobsSeedDrift.PayloadDiffers(cron, entry);

            if (JobsSeedDrift.ScheduleDiffers(cron, entry) || payloadDiffers || wasRetired)
            {
                cron.Expression = entry.Expression;
                cron.TimeZoneId = entry.TimeZoneId;
                cron.Culture = entry.Culture;
                cron.UICulture = entry.UICulture;

                if (wasRetired)
                {
                    cron.InitIdentifier = entry.Marker;
                    cron.IsPaused = false;
                }

                if (payloadDiffers)
                {
                    cron.Function = entry.Function;
                    cron.Request = entry.Request ?? [];
                    cron.ContractVersion = entry.ContractVersion;

                    // A workflow's retry columns mirror its root step, so they follow the declaration.
                    if (entry.WorkflowTemplate is not null)
                    {
                        cron.Retries = entry.Retries;
                        cron.RetryDelays = entry.RetryDelays?.ToArray();
                        cron.OnNodeDeath = entry.OnNodeDeath;
                    }

                    cron.WorkflowTemplate = entry.WorkflowTemplate?.ToArray();
                    cron.WorkflowTemplateHash = entry.WorkflowTemplateHash;
                }

                cron.SchedulePolicyName = entry.SchedulePolicyName;
                cron.SchedulePolicyVersion = 0;
                cron.ScheduleRevision++;
                cron.UpdatedAt = now;
                cron.ReconciledThrough = default;
                cron.NextDueAt = default;
                cron.EvaluationFingerprint = entry.EvaluationFingerprint;
                cron.FingerprintFailureCount = 0;
                cron.FingerprintRetryAfter = null;
                changedIds.Add(cron.Id);
            }
            else if (JobsSeedDrift.CultureDiffers(cron, entry))
            {
                cron.Culture = entry.Culture;
                cron.UICulture = entry.UICulture;
                cron.UpdatedAt = now;
            }
            else
            {
                continue;
            }

            await _CronOverwriteDefinitionAsync(session, cron, writeInitIdentifier: true, cancellationToken)
                .ConfigureAwait(false);
        }

        await session.InsertCronJobsAsync(inserts, cancellationToken).ConfigureAwait(false);

        foreach (var changedId in changedIds)
        {
            await _CronSkipPendingOccurrencesAsync(
                    session,
                    changedId,
                    now,
                    "Cron definition updated",
                    CronOccurrenceDisposition.ReplacementOwed,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return true;
    }

    // Removes the seeds this owner no longer declares. One with a running occurrence is paused and marked retired
    // instead, so the run keeps its definition.
    private async Task _CronRetireSeedsAsync(
        JobsSession session,
        List<CronJobEntity> owned,
        Guid[] removedIds,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var definitions = Tables.CronJobs;
        var occurrences = Tables.CronJobOccurrences;
        var removedDefinitions = Dialect.InList(occurrences.CronJobId, "JobsDefinitionIds", SqlColumnType.Guid);

        await using (
            var hold = session.Command(
                $"UPDATE {occurrences.Sql} SET {occurrences.Status} = {occurrences.Status} WHERE {removedDefinitions}"
            )
        )
        {
            await hold.Ids("JobsDefinitionIds", removedIds).ExecuteAsync(cancellationToken).ConfigureAwait(false);
        }

        var pending =
            $"{removedDefinitions} AND {occurrences.Status} IN ({_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)})";
        await _CronDeleteOccurrencesAsync(
                session,
                pending,
                command => command.Ids("JobsDefinitionIds", removedIds),
                cancellationToken
            )
            .ConfigureAwait(false);

        List<Guid> runningIds;

        await using (
            var query = session.Command(
                $"SELECT DISTINCT {occurrences.CronJobId} FROM {occurrences.Sql} WHERE {removedDefinitions} AND {occurrences.Status} = {_Literal(JobStatus.InProgress)}"
            )
        )
        {
            runningIds = await query
                .Ids("JobsDefinitionIds", removedIds)
                .ReadAsync(static reader => reader.GetGuid(0), cancellationToken)
                .ConfigureAwait(false);
        }

        foreach (var workflowOwner in owned.Where(x => x.WorkflowTemplate is not null && removedIds.Contains(x.Id)))
        {
            if (
                !runningIds.Contains(workflowOwner.Id)
                && await _HasUnfinishedRecurringWorkflowAsync(session, workflowOwner.Id, cancellationToken)
                    .ConfigureAwait(false)
            )
            {
                runningIds.Add(workflowOwner.Id);
            }
        }

        foreach (var retired in owned.Where(x => runningIds.Contains(x.Id)))
        {
            await using var retire = session.Command(
                $"""
                UPDATE {definitions.Sql}
                SET {definitions.IsPaused} = {Tables.True}, {definitions.InitIdentifier} = @marker,
                    {definitions.UpdatedAt} = @updatedAt,
                    {definitions.ChangedAt} = {Dialect.NextChangeMarker(definitions.ChangedAt)}
                WHERE {definitions.Id} = @id
                """
            );
            await retire
                .Text("marker", JobsSeedId.RetiredMarker(retired.InitIdentifier!))
                .Instant("updatedAt", now)
                .Guid("id", retired.Id)
                .ExecuteAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        var deletedIds = removedIds.Except(runningIds).ToArray();

        if (deletedIds.Length == 0)
        {
            return;
        }

        await _CronDeleteOccurrencesAsync(
                session,
                removedDefinitions,
                command => command.Ids("JobsDefinitionIds", deletedIds),
                cancellationToken
            )
            .ConfigureAwait(false);
        await _CronDeleteDefinitionsAsync(session, deletedIds, cancellationToken).ConfigureAwait(false);
    }

    private static CronJobEntity _CronSeedEntity(in CronSeedDefinition entry, DateTimeOffset now)
    {
        return new CronJobEntity
        {
            Id = entry.Id,
            Function = entry.Function,
            ContractVersion = entry.ContractVersion,
            Expression = entry.Expression,
            TimeZoneId = entry.TimeZoneId,
            Culture = entry.Culture,
            UICulture = entry.UICulture,
            InitIdentifier = entry.Marker,
            CreatedAt = now,
            UpdatedAt = now,
            Request = entry.Request ?? [],
            CorrelationId = entry.CorrelationId,
            CausationId = entry.CausationId,
            OnMissedRun = entry.OnMissedRun,
            MissedRunGraceSeconds = entry.MissedRunGraceSeconds,
            OnOverlap = entry.OnOverlap,
            Retries = entry.Retries,
            RetryDelays = entry.RetryDelays?.ToArray(),
            OnNodeDeath = entry.OnNodeDeath,
            Description = entry.Description,
            EvaluationFingerprint = entry.EvaluationFingerprint,
            WorkflowTemplate = entry.WorkflowTemplate?.ToArray(),
            WorkflowTemplateHash = entry.WorkflowTemplateHash,
            SchedulePolicyName = entry.SchedulePolicyName,
        };
    }

    #endregion

    #region Scheduling

    public async Task<CronJobEntity[]> GetAllCronJobExpressionsAsync(CancellationToken cancellationToken = default)
    {
        if (cache is null)
        {
            return await _CronLoadExpressionsAsync(cancellationToken).ConfigureAwait(false);
        }

        CronJobEntity[]? loaded = null;
        var factoryFailed = false;

        try
        {
            var result = await cache
                .GetOrAddAsync(
                    _CronCache,
                    _CronExpressionsKey,
                    async ct =>
                    {
                        try
                        {
                            loaded = await _CronLoadExpressionsAsync(ct).ConfigureAwait(false);

                            return loaded;
                        }
                        catch
                        {
                            factoryFailed = true;

                            throw;
                        }
                    },
                    _CronExpressionsCacheOptions,
                    cancellationToken
                )
                .ConfigureAwait(false);

            return result.HasValue ? result.Value ?? [] : [];
        }
#pragma warning disable CA1031 // The cache is fail-open: a fault of the cache itself falls back to the database.
        catch (Exception exception) when (!factoryFailed && !_CronIsCallerCancellation(exception, cancellationToken))
#pragma warning restore CA1031
        {
            if (loaded is not null)
            {
                return loaded;
            }

            cancellationToken.ThrowIfCancellationRequested();

            return await _CronLoadExpressionsAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool _CronIsCallerCancellation(Exception exception, CancellationToken cancellationToken)
    {
        if (exception is not OperationCanceledException operationCanceled)
        {
            return false;
        }

        return cancellationToken.IsCancellationRequested
            || (cancellationToken.CanBeCanceled && operationCanceled.CancellationToken == cancellationToken);
    }

    private Task<CronJobEntity[]> _CronLoadExpressionsAsync(CancellationToken cancellationToken)
    {
        var table = Tables.CronJobs;
        var sql = $"""
            SELECT {table.Id}, {table.Expression}, {table.Function}, {table.ContractVersion}, {table.CorrelationId},
                   {table.CausationId}, {table.Culture}, {table.UICulture}, {table.TimeZoneId}, {table.IsPaused},
                   {table.ScheduleRevision}, {table.CreatedAt}, {table.UpdatedAt}, {table.RetryDelays}, {table.Retries},
                   {table.SchedulePolicyName}, {table.SchedulePolicyVersion}
            FROM {table.Sql}
            """;

        return _runner.ReadAsync(
            "jobs.cron-expressions",
            async (session, ct) =>
            {
                await using var command = session.Command(sql);
                var rows = await command
                    .ReadAsync(
                        static reader =>
                        {
                            var row = new JobsRowReader(reader);

                            return new CronJobEntity
                            {
                                Id = row.Guid(),
                                Expression = row.String(),
                                Function = row.String(),
                                ContractVersion = row.String(),
                                CorrelationId = row.NullableString(),
                                CausationId = row.NullableString(),
                                Culture = row.NullableString(),
                                UICulture = row.NullableString(),
                                TimeZoneId = row.NullableString(),
                                IsPaused = row.Boolean(),
                                ScheduleRevision = row.Int64(),
                                CreatedAt = row.Instant(),
                                UpdatedAt = row.Instant(),
                                RetryDelays = JobsStoreJson.DeserializeDelays(row.NullableString()),
                                Retries = row.Int32(),
                                SchedulePolicyName = row.NullableString(),
                                SchedulePolicyVersion = row.Int64(),
                            };
                        },
                        ct
                    )
                    .ConfigureAwait(false);

                return rows.ToArray();
            },
            cancellationToken
        );
    }

    public Task<CronFingerprintSweepPage> GetStaleFingerprintDefinitionsAsync(
        CronFingerprintSweepRequest request,
        CancellationToken cancellationToken = default
    )
    {
        var known = request.CurrentFingerprints.ToArray();
        var table = Tables.CronJobs;
        var knownType = SqlColumnType.LookupText(JobsColumnLengths.Name, known);
        var stale =
            $"{table.IsPaused} = {Tables.False} AND ({table.EvaluationFingerprint} IS NULL OR NOT ({Dialect.InList(table.EvaluationFingerprint, "JobsKnown", knownType)}))";

        return _runner.ReadAsync(
            "jobs.cron-fingerprint-sweep",
            async (session, ct) =>
            {
                void BindKnown(JobsCommand command) =>
                    Dialect.AddListParameter(command.DbCommand, "JobsKnown", knownType, known);

                var highWatermark = request.ThroughId;

                if (highWatermark is null)
                {
                    await using var top = session.Command(
                        $"SELECT {table.Id} FROM {table.Sql} WHERE {stale} ORDER BY {table.Id} DESC {Dialect.Limit("JobsLimit")}"
                    );
                    BindKnown(top);
                    var ids = await top.Int32("JobsLimit", 1)
                        .ReadAsync(static reader => reader.GetGuid(0), ct)
                        .ConfigureAwait(false);
                    highWatermark = ids.Count == 0 ? null : ids[0];
                }

                var sqliteNow = _SqliteStoreNow();
                var eligible =
                    $"{stale} AND ({table.FingerprintRetryAfter} IS NULL OR {table.FingerprintRetryAfter} <= {_CronClock(sqliteNow)})"
                    + (highWatermark is null ? string.Empty : $" AND {table.Id} <= @JobsThroughId");

                async Task<List<(CronDispatchCandidate Candidate, DateTimeOffset StoreNow)>> ReadPageAsync(
                    string bound,
                    int take
                )
                {
                    await using var command = session.Command(
                        $"""
                        SELECT {_CronCandidateColumns()}, {table.FingerprintFailureCount}, {table.FingerprintRetryAfter}, {_CronNowColumn()}
                        FROM {table.Sql}
                        WHERE {eligible} {bound}
                        ORDER BY {table.Id}
                        {Dialect.Limit("JobsLimit")}
                        """
                    );
                    BindKnown(command);
                    _CronBindClock(command, sqliteNow);
                    command.Int32("JobsLimit", take);

                    if (highWatermark is { } through)
                    {
                        command.Guid("JobsThroughId", through);
                    }

                    if (request.AfterId is { } after)
                    {
                        command.Guid("JobsAfterId", after);
                    }

                    return await command
                        .ReadAsync(reader => _CronReadCandidate(reader, withFailureState: true), ct)
                        .ConfigureAwait(false);
                }

                var rows = await ReadPageAsync(
                        request.AfterId is null ? string.Empty : $"AND {table.Id} > @JobsAfterId",
                        request.Limit + 1
                    )
                    .ConfigureAwait(false);
                var hasMore = rows.Count > request.Limit;
                var wrappedPage = false;

                if (hasMore)
                {
                    rows.RemoveRange(request.Limit, rows.Count - request.Limit);
                }
                else if (request.AllowWrap && request.AfterId is not null)
                {
                    var remaining = request.Limit - rows.Count;
                    var wrapped = await ReadPageAsync($"AND {table.Id} <= @JobsAfterId", remaining + 1)
                        .ConfigureAwait(false);
                    hasMore = wrapped.Count > remaining;
                    rows.AddRange(wrapped.Take(remaining));
                    wrappedPage = remaining > 0;
                }

                var storeNow =
                    rows.Count > 0 ? rows[0].StoreNow : await _StoreNowAsync(session, ct).ConfigureAwait(false);

                return new CronFingerprintSweepPage
                {
                    StoreNow = storeNow,
                    SnapshotHighWatermarkId = highWatermark,
                    HasMore = hasMore,
                    Wrapped = wrappedPage,
                    Candidates = [.. rows.Select(static x => x.Candidate)],
                };
            },
            cancellationToken
        );
    }

    public async Task<bool> DeferStaleFingerprintDefinitionAsync(
        CronFingerprintDeferRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(request.InitialDelay);
        Argument.IsGreaterThanOrEqualTo(request.MaximumDelay, request.InitialDelay);

        var table = Tables.CronJobs;
        var fingerprint = request.ObservedEvaluationFingerprint is null
            ? $"{table.EvaluationFingerprint} IS NULL"
            : $"{table.EvaluationFingerprint} = @fingerprint";
        var fence =
            $"{table.Id} = @id AND {table.IsPaused} = {Tables.False} AND {table.ScheduleRevision} = @revision "
            + $"AND {table.ReconciledThrough} = @observed AND {fingerprint}";

        void Bind(JobsCommand command)
        {
            command
                .Guid("id", request.CronJobId)
                .Int64("revision", request.ExpectedScheduleRevision)
                .Instant("observed", request.ObservedReconciledThrough);

            if (request.ObservedEvaluationFingerprint is { } observed)
            {
                command.Text("fingerprint", observed);
            }
        }

        var current = await _runner
            .ReadAsync(
                "jobs.cron-fingerprint-read",
                async (session, ct) =>
                {
                    await using var command = session.Command(
                        $"SELECT {table.FingerprintFailureCount}, {_CronNowColumn()} FROM {table.Sql} WHERE {fence}"
                    );
                    Bind(command);
                    var rows = await command
                        .ReadAsync(
                            reader =>
                            {
                                var row = new JobsRowReader(reader);

                                return (
                                    FailureCount: row.Int32(),
                                    StoreNow: row.NullableInstant() ?? timeProvider.GetUtcNow()
                                );
                            },
                            ct
                        )
                        .ConfigureAwait(false);

                    return rows.Count == 0 ? ((int FailureCount, DateTimeOffset StoreNow)?)null : rows[0];
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (current is not { } observedState)
        {
            return false;
        }

        var nextFailureCount = checked(observedState.FailureCount + 1);
        var shift = Math.Min(nextFailureCount - 1, 30);
        var maxTicks = request.MaximumDelay.Ticks;
        var initialTicks = request.InitialDelay.Ticks;
        var delayTicks = initialTicks > (maxTicks >> shift) ? maxTicks : initialTicks << shift;
        var latest = new DateTimeOffset(9999, 12, 31, 23, 59, 59, 999, 999, TimeSpan.Zero);
        var remainingTicks = Math.Max(0L, (latest - observedState.StoreNow).Ticks);
        var retryAfter = observedState.StoreNow.AddTicks(Math.Min(delayTicks, remainingTicks));

        var affected = await _runner
            .StatementAsync(
                "jobs.cron-fingerprint-defer",
                async (session, ct) =>
                {
                    await using var command = session.Command(
                        $"""
                        UPDATE {table.Sql}
                        SET {table.FingerprintFailureCount} = @nextCount, {table.FingerprintRetryAfter} = @retryAfter,
                            {table.ChangedAt} = {Dialect.NextChangeMarker(table.ChangedAt)}
                        WHERE {fence} AND {table.FingerprintFailureCount} = @observedCount
                        """
                    );
                    Bind(command);

                    return await command
                        .Int32("nextCount", nextFailureCount)
                        .Instant("retryAfter", retryAfter)
                        .Int32("observedCount", observedState.FailureCount)
                        .ExecuteAsync(ct)
                        .ConfigureAwait(false);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return affected == 1;
    }

    public Task<CronDispatchCandidates?> GetEarliestCronDispatchCandidatesAsync(
        int limit,
        CronDispatchCandidateCursor? after = null,
        CancellationToken cancellationToken = default
    )
    {
        var table = Tables.CronJobs;
        var keyset = after is null
            ? string.Empty
            : $"AND ({table.NextDueAt} > @cursorDue OR ({table.NextDueAt} = @cursorDue AND {table.Id} > @cursorId))";

        return _runner.ReadAsync(
            "jobs.cron-dispatch-candidates",
            async (session, ct) =>
            {
                await using var command = session.Command(
                    $"""
                    SELECT {_CronCandidateColumns()}, {_CronNowColumn()}
                    FROM {table.Sql}
                    WHERE {table.IsPaused} = {Tables.False} AND {table.FingerprintRetryAfter} IS NULL
                      {_ClaimRunnable(table.Function)} {keyset}
                    ORDER BY {table.NextDueAt}, {table.Id}
                    {Dialect.Limit("JobsLimit")}
                    """
                );
                command.Int32("JobsLimit", limit).Bind(_ClaimBindRunnable);

                if (after is { } cursor)
                {
                    command.Instant("cursorDue", cursor.NextDueAt).Guid("cursorId", cursor.CronJobId);
                }

                var rows = await command
                    .ReadAsync(reader => _CronReadCandidate(reader, withFailureState: false), ct)
                    .ConfigureAwait(false);

                return rows.Count == 0
                    ? null
                    : new CronDispatchCandidates
                    {
                        StoreNow = rows[0].StoreNow,
                        Candidates = [.. rows.Select(static x => x.Candidate)],
                    };
            },
            cancellationToken
        );
    }

    public Task<CronScheduleAdvanceResult?> AdvanceCronScheduleAsync(
        CronScheduleAdvance advance,
        CancellationToken cancellationToken = default
    )
    {
        return _runner.StatementAsync(
            "jobs.cron-advance",
            (session, ct) => _CronAdvanceAsync(session, advance, advance.RequireProjectionDue, ct),
            cancellationToken
        );
    }

    // Moves the schedule position when the caller still observes the stored one, and reports what was committed.
    private async Task<CronScheduleAdvanceResult?> _CronAdvanceAsync(
        JobsSession session,
        CronScheduleAdvance advance,
        bool requireDue,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.CronJobs;
        var set =
            $"{table.ReconciledThrough} = @reconciledThrough, {table.NextDueAt} = @nextDueAt, "
            + $"{table.ChangedAt} = {Dialect.NextChangeMarker(table.ChangedAt)}";

        if (advance.EvaluationFingerprint is not null)
        {
            set +=
                $", {table.EvaluationFingerprint} = @fingerprint, {table.FingerprintFailureCount} = 0, {table.FingerprintRetryAfter} = NULL";
        }

        var sqliteNow = _SqliteStoreNow();
        var due = requireDue ? $"AND {table.NextDueAt} <= {_CronClock(sqliteNow)}" : string.Empty;
        var output = Tables.IsSqlServer
            ? $"OUTPUT inserted.{table.ReconciledThrough}, inserted.{table.NextDueAt}, {_CronNowColumn()}"
            : string.Empty;
        var returning = Tables.IsSqlServer
            ? string.Empty
            : $"RETURNING {table.ReconciledThrough}, {table.NextDueAt}, {_CronNowColumn()}";

        if (advance.SchedulePolicyVersion is not null)
        {
            set += $", {table.SchedulePolicyVersion} = @policyVersion";
        }

        await using var command = session.Command(
            $"""
            UPDATE {table.Sql}
            SET {set}
            {output}
            WHERE {_CronFence()} {due}
            {returning}
            """
        );
        _CronBindFence(command, advance);
        command.Instant("reconciledThrough", advance.ReconciledThrough).Instant("nextDueAt", advance.NextDueAt);

        if (requireDue)
        {
            _CronBindClock(command, sqliteNow);
        }

        if (advance.EvaluationFingerprint is { } fingerprint)
        {
            command.Text("fingerprint", fingerprint);
        }

        if (advance.SchedulePolicyVersion is { } policyVersion)
        {
            command.Int64("policyVersion", policyVersion);
        }

        var rows = await command
            .ReadAsync(
                reader =>
                {
                    var row = new JobsRowReader(reader);

                    return new CronScheduleAdvanceResult
                    {
                        ReconciledThrough = row.Instant(),
                        NextDueAt = row.Instant(),
                        StoreNow = row.NullableInstant() ?? sqliteNow!.Value,
                    };
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<CronScheduleMaterializationResult> MaterializeCronScheduleOccurrenceAsync(
        CronScheduleMaterialization materialization,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var advance = materialization.Advance;

        Argument.IsTrue(
            materialization.ScheduledAt == advance.ReconciledThrough,
            "The occurrence instant must equal the schedule position's reconciled-through instant.",
            nameof(materialization)
        );
        Argument.IsTrue(
            materialization.ScheduledAt == advance.ObservedNextDueAt,
            "The occurrence instant must equal the observed projection it materializes.",
            nameof(materialization)
        );

        var table = Tables.CronJobs;
        var eligibility = await _runner
            .ReadAsync(
                "jobs.cron-materialize-check",
                async (session, ct) =>
                {
                    // The verdict and the reported instant come from one reading.
                    var sqliteNow = _SqliteStoreNow();
                    await using var command = session.Command(
                        $"SELECT CASE WHEN {table.NextDueAt} <= {_CronClock(sqliteNow)} THEN 1 ELSE 0 END, {_CronNowColumn()} FROM {table.Sql} WHERE {_CronFence()}"
                    );
                    _CronBindFence(command, advance);
                    _CronBindClock(command, sqliteNow);
                    var rows = await command
                        .ReadAsync(
                            reader =>
                            {
                                var row = new JobsRowReader(reader);

                                return (IsDue: row.Int32() == 1, StoreNow: row.NullableInstant() ?? sqliteNow!.Value);
                            },
                            ct
                        )
                        .ConfigureAwait(false);

                    return rows.Count == 0 ? ((bool IsDue, DateTimeOffset StoreNow)?)null : rows[0];
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (eligibility is not { } state)
        {
            return new CronScheduleMaterializationResult { Outcome = CronScheduleMaterializationOutcome.LostFence };
        }

        if (!state.IsDue)
        {
            return new CronScheduleMaterializationResult { Outcome = CronScheduleMaterializationOutcome.NotDue };
        }

        var write = materialization.Workflow is { } workflow ? _PrepareRecurringWorkflowWrite(workflow) : null;

        return await _runner
            .TransactionAsync(
                "jobs.cron-materialize",
                (session, ct) => _CronMaterializeAsync(session, materialization, write, state.StoreNow, ct),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<CronScheduleMaterializationResult> _CronMaterializeAsync(
        JobsSession session,
        CronScheduleMaterialization materialization,
        WorkflowWrite? write,
        DateTimeOffset storeNow,
        CancellationToken cancellationToken
    )
    {
        var advance = materialization.Advance;
        var position = await _CronAdvanceAsync(session, advance, requireDue: false, cancellationToken)
            .ConfigureAwait(false);

        if (position is null)
        {
            return new CronScheduleMaterializationResult { Outcome = CronScheduleMaterializationOutcome.LostFence };
        }

        var definition = await _CronReadByIdAsync(session, advance.CronJobId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The advanced cron definition no longer exists.");
        var workflow = materialization.Workflow;
        RecurringWorkflowRun.EnsureMatches(definition, workflow);
        var forbidsOverlap = CronOverlapRule.ForbidsOverlap(definition.OnOverlap);
        var rowsAtInstant = await _CronReadInstantAsync(
                session,
                advance.CronJobId,
                materialization.ScheduledAt,
                cancellationToken
            )
            .ConfigureAwait(false);

        CronScheduleMaterializationResult Result(
            CronScheduleMaterializationOutcome outcome,
            Guid occurrenceId,
            DateTimeOffset createdAt
        )
        {
            return new CronScheduleMaterializationResult
            {
                Outcome = outcome,
                SchedulePosition = position with { StoreNow = storeNow },
                OccurrenceId = occurrenceId,
                OccurrenceCreatedAt = createdAt,
                OnNodeDeath = definition.OnNodeDeath,
            };
        }

        if (!CronOccurrenceAccounting.IsInstantAccountedFor(rowsAtInstant))
        {
            var skipForOverlap =
                forbidsOverlap
                && (
                    await _CronHasUnfinishedAsync(session, advance.CronJobId, except: null, cancellationToken)
                        .ConfigureAwait(false)
                    || (
                        workflow is not null
                        && await _HasUnfinishedRecurringWorkflowAsync(session, advance.CronJobId, cancellationToken)
                            .ConfigureAwait(false)
                    )
                );
            var now = timeProvider.GetUtcNow();
            var created = new CronJobOccurrenceEntity
            {
                Id = guidGenerator.Create(),
                CronJobId = advance.CronJobId,
                ScheduledAt = materialization.ScheduledAt,
                Status = skipForOverlap ? JobStatus.Skipped : JobStatus.Idle,
                OnNodeDeath = definition.OnNodeDeath,
                CreatedAt = now,
                UpdatedAt = now,
            };

            if (skipForOverlap)
            {
                created.ExecutedAt = now;
                created.SkippedReason = CronOverlapRule.SkippedReason;
                created.Disposition = CronOccurrenceDisposition.Accounted;
            }

            created.SnapshotContract(definition);
            created.IsWorkflowOccurrence = workflow is not null;

            if (!skipForOverlap && workflow is not null)
            {
                workflow!.MarkReceipt(created, storeNow);
            }

            if (
                await JobsCronOccurrenceInsert
                    .TryInsertAsync(
                        session,
                        created,
                        rejectAccountedInstant: true,
                        stampDatabaseTimes: false,
                        cancellationToken
                    )
                    .ConfigureAwait(false)
            )
            {
                if (!skipForOverlap && write is not null)
                {
                    await _StartRecurringWorkflowAsync(session, write, cancellationToken).ConfigureAwait(false);
                }

                return Result(
                    skipForOverlap
                        ? CronScheduleMaterializationOutcome.OccurrenceSkippedForOverlap
                        : CronScheduleMaterializationOutcome.OccurrenceCreated,
                    created.Id,
                    created.CreatedAt
                ) with
                {
                    WorkflowInstanceId = created.WorkflowInstanceId,
                };
            }

            // Another writer took the instant between the read and the insert, so judge its row instead.
            rowsAtInstant = await _CronReadInstantAsync(
                    session,
                    advance.CronJobId,
                    materialization.ScheduledAt,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        var existing = rowsAtInstant
            .OrderBy(CronOccurrenceAccounting.LiveFirstRank)
            .ThenBy(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .First();
        var existingOutcome = existing.IsLive
            ? CronScheduleMaterializationOutcome.OccurrenceExists
            : CronScheduleMaterializationOutcome.OccurrenceAlreadyTerminal;

        if (
            existing.IsLive
            && forbidsOverlap
            && await _CronHasUnfinishedAsync(session, advance.CronJobId, existing.Id, cancellationToken)
                .ConfigureAwait(false)
        )
        {
            var skippedAt = timeProvider.GetUtcNow();
            var set = _CronSkipSet(skippedAt, CronOverlapRule.SkippedReason, CronOccurrenceDisposition.Accounted);
            var occurrences = Tables.CronJobOccurrences;

            await using var retire = session.Command(
                $"UPDATE {occurrences.Sql} SET {set.Assignments()} WHERE {occurrences.Id} = @id AND {occurrences.Status} = {_Literal(JobStatus.Idle)}"
            );
            set.Bind(retire);

            if (await retire.Guid("id", existing.Id).ExecuteAsync(cancellationToken).ConfigureAwait(false) > 0)
            {
                existingOutcome = CronScheduleMaterializationOutcome.OccurrenceSkippedForOverlap;
            }
        }

        return Result(existingOutcome, existing.Id, existing.CreatedAt);
    }

    public Task<CronRecoveryResult?> ApplyCronRecoveryAsync(
        CronRecoveryRequest request,
        CancellationToken cancellationToken = default
    )
    {
        var write = request.Workflow is { } workflow ? _PrepareRecurringWorkflowWrite(workflow) : null;

        return _runner.TransactionAsync(
            "jobs.cron-recovery",
            (session, ct) => _CronRecoverAsync(session, request, write, ct),
            cancellationToken
        );
    }

    private async Task<CronRecoveryResult?> _CronRecoverAsync(
        JobsSession session,
        CronRecoveryRequest request,
        WorkflowWrite? write,
        CancellationToken cancellationToken
    )
    {
        var cronJobId = request.CronJobId;
        var advanced = await _CronAdvanceAsync(
                session,
                new CronScheduleAdvance
                {
                    CronJobId = cronJobId,
                    ObservedReconciledThrough = request.ObservedReconciledThrough,
                    ObservedNextDueAt = request.ObservedNextDueAt,
                    ExpectedScheduleRevision = request.ExpectedScheduleRevision,
                    ReconciledThrough = request.RecoveredThrough,
                    NextDueAt = request.NextDueAt,
                    EvaluationFingerprint = request.EvaluationFingerprint,
                },
                requireDue: false,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (advanced is null)
        {
            return null;
        }

        var table = Tables.CronJobOccurrences;
        var window = CronRecoveryPlanner.GetInspectionWindow(request);
        CronRecoveryPlan plan;
        CronJobOccurrenceEntity? coalescedRun = null;
        var preservedId = Guid.Empty;
        var maxPlanAttempts = Math.Max(1, request.MissedInstants.Count + 1);

        for (var planAttempt = 1; ; planAttempt++)
        {
            CronOccurrenceInstantView[] inWindow;

            await using (
                var query = session.Command(
                    $"""
                    SELECT {_CronInstantColumns()} FROM {table.Sql}
                    WHERE {table.CronJobId} = @cronJobId AND {table.ScheduledAt} > @from AND {table.ScheduledAt} <= @through
                    """
                )
            )
            {
                var rows = await query
                    .Guid("cronJobId", cronJobId)
                    .Instant("from", window.StartExclusive)
                    .Instant("through", window.EndInclusive)
                    .ReadAsync(_CronReadInstantView, cancellationToken)
                    .ConfigureAwait(false);
                inWindow = [.. rows];
            }

            plan = CronRecoveryPlanner.CreatePlan(request, inWindow);
            var createRefused = false;

            foreach (var step in plan.RunSteps)
            {
                if (step.Kind is CronRecoveryRunStepKind.Create)
                {
                    var run = new CronJobOccurrenceEntity
                    {
                        Id = step.OccurrenceId,
                        CronJobId = cronJobId,
                        Status = JobStatus.Idle,
                        ScheduledAt = step.ScheduledAt,
                        RecoveredFrom = step.ScheduledAt,
                        OnNodeDeath = request.OnNodeDeath,
                        CreatedAt = request.AuditAt,
                        UpdatedAt = request.AuditAt,
                    };
                    var definition = await _CronReadByIdAsync(session, cronJobId, cancellationToken)
                        .ConfigureAwait(false)
                        ?? throw new InvalidOperationException("The recovered cron definition no longer exists.");
                    run.SnapshotContract(definition);

                    if (
                        await JobsCronOccurrenceInsert
                            .TryInsertAsync(
                                session,
                                run,
                                rejectAccountedInstant: false,
                                stampDatabaseTimes: false,
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                    )
                    {
                        coalescedRun = run;
                        preservedId = run.Id;
                    }
                    else
                    {
                        createRefused = true;
                    }

                    break;
                }

                var set = JobsRowSet
                    .For(Tables, table)
                    .Expression(table.Status, _Literal(JobStatus.Idle))
                    .EndLease(table, RowLeaseState.Revoked)
                    .Value(table.RecoveredFrom, (command, name) => command.Instant(name, step.ScheduledAt))
                    .Value(table.UpdatedAt, (command, name) => command.Instant(name, request.AuditAt));

                await using var repurpose = session.Command(
                    $"UPDATE {table.Sql} SET {set.Assignments()} WHERE {table.Id} = @id AND {table.Status} IN ({_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)})"
                );
                set.Bind(repurpose);

                if (
                    await repurpose.Guid("id", step.OccurrenceId).ExecuteAsync(cancellationToken).ConfigureAwait(false)
                    == 0
                )
                {
                    continue;
                }

                preservedId = step.OccurrenceId;
                var repurposed = await _CronReadOccurrencesAsync(
                        session,
                        $"WHERE o.{table.Id} = @id",
                        command => command.Guid("id", step.OccurrenceId),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                coalescedRun = repurposed[0];

                break;
            }

            // A run-now or an occurrence insert can commit a row at the planned instant after the unlocked window read.
            // Create is the plan's last step, so only a fresh plan can repurpose that row or move to a later instant;
            // retiring the backlog on this one would leave the recovery without a run.
            if (!createRefused || planAttempt >= maxPlanAttempts)
            {
                break;
            }
        }

        var resolution = coalescedRun is null ? plan.WhenNoRunEstablished : plan.WhenRunEstablished;
        var retired = _CronSkipSet(
            request.AuditAt,
            "Cron occurrence missed and resolved by recovery",
            CronOccurrenceDisposition.Accounted
        );
        int skippedCount;

        await using (
            var retire = session.Command(
                $"""
                UPDATE {table.Sql} SET {retired.Assignments()}
                WHERE {table.CronJobId} = @cronJobId AND {table.ScheduledAt} > @from AND {table.ScheduledAt} <= @through
                  AND {table.Id} <> @preserved AND {table.Status} IN ({_Literal(JobStatus.Idle)}, {_Literal(
                    JobStatus.Queued
                )})
                """
            )
        )
        {
            retired.Bind(retire);
            skippedCount = await retire
                .Guid("cronJobId", cronJobId)
                .Instant("from", resolution.RetireFromExclusive)
                .Instant("through", resolution.RetireThroughInclusive)
                .Guid("preserved", preservedId)
                .ExecuteAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        CronJobOccurrenceEntity? overlapSkippedRun = null;

        if (coalescedRun is not null)
        {
            var definition = await _CronReadByIdAsync(session, cronJobId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The recovered cron definition no longer exists.");
            var workflow = request.Workflow;
            RecurringWorkflowRun.EnsureMatches(definition, workflow);

            if (
                CronOverlapRule.ForbidsOverlap(definition.OnOverlap)
                && (
                    await _CronHasUnfinishedAsync(session, cronJobId, coalescedRun.Id, cancellationToken)
                        .ConfigureAwait(false)
                    || (
                        workflow is not null
                        && await _HasUnfinishedRecurringWorkflowAsync(session, cronJobId, cancellationToken)
                            .ConfigureAwait(false)
                    )
                )
            )
            {
                var set = JobsRowSet
                    .For(Tables, table)
                    .Expression(table.Status, _Literal(JobStatus.Skipped))
                    .Value(table.ExecutedAt, (command, name) => command.Instant(name, request.AuditAt))
                    .Value(table.UpdatedAt, (command, name) => command.Instant(name, request.AuditAt))
                    .Value(table.SkippedReason, (command, name) => command.Text(name, CronOverlapRule.SkippedReason))
                    .Value(table.IsWorkflowOccurrence, (command, name) => command.Bool(name, workflow is not null))
                    .Value(table.Disposition, (command, name) =>
                        command.Enum(name, CronOccurrenceDisposition.Accounted)
                    );

                await using var skip = session.Command(
                    $"UPDATE {table.Sql} SET {set.Assignments()} WHERE {table.Id} = @id AND {table.Status} = {_Literal(JobStatus.Idle)}"
                );
                set.Bind(skip);

                if (await skip.Guid("id", coalescedRun.Id).ExecuteAsync(cancellationToken).ConfigureAwait(false) > 0)
                {
                    coalescedRun.IsWorkflowOccurrence = workflow is not null;
                    overlapSkippedRun = coalescedRun;
                    coalescedRun = null;
                }
            }
            else if (workflow is not null)
            {
                // Started last: a workflow cannot be taken back, so the backlog and the overlap rule are settled first.
                var now = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);
                workflow!.MarkReceipt(coalescedRun, now);
                var receipt = coalescedRun;
                const bool isWorkflowReceipt = true;

                var set = JobsRowSet
                    .For(Tables, table)
                    .Expression(table.Status, _Literal(JobStatus.Succeeded))
                    .Value(table.ExecutedAt, (command, name) => command.Instant(name, now))
                    .Value(table.UpdatedAt, (command, name) => command.Instant(name, now))
                    .Value(table.CorrelationId, (command, name) => command.Text(name, receipt.CorrelationId))
                    .Value(table.IsWorkflowOccurrence, (command, name) => command.Bool(name, isWorkflowReceipt))
                    .Value(table.WorkflowInstanceId, (command, name) => command.Guid(name, workflow.Instance.Id));

                await using var start = session.Command(
                    $"UPDATE {table.Sql} SET {set.Assignments()} WHERE {table.Id} = @id AND {table.Status} = {_Literal(JobStatus.Idle)}"
                );
                set.Bind(start);

                if (await start.Guid("id", receipt.Id).ExecuteAsync(cancellationToken).ConfigureAwait(false) > 0)
                {
                    await _StartRecurringWorkflowAsync(session, write!, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    coalescedRun = null;
                }
            }
        }

        if (resolution.ReconciledThrough != request.RecoveredThrough || resolution.NextDueAt != request.NextDueAt)
        {
            await _CronWritePositionAsync(
                    session,
                    cronJobId,
                    resolution.ReconciledThrough,
                    resolution.NextDueAt,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return new CronRecoveryResult
        {
            CoalescedRun = coalescedRun,
            SkippedOccurrenceCount = skippedCount,
            OverlapSkippedRun = overlapSkippedRun,
            ReconciledThrough = resolution.ReconciledThrough,
            NextDueAt = resolution.NextDueAt,
        };
    }

    #endregion

    #region Definitions

    public Task<CronJobEntity?> GetCronJobByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return _runner.ReadAsync(
            "jobs.cron-get",
            (session, ct) => _CronReadByIdAsync(session, id, ct),
            cancellationToken
        );
    }

    public async Task<CronJobEntity?> PauseCronJobAsync(
        Guid cronJobId,
        DateTimeOffset auditAt,
        CancellationToken cancellationToken = default
    )
    {
        var table = Tables.CronJobs;
        var result = await _runner
            .TransactionAsync(
                "jobs.cron-pause",
                async (session, ct) =>
                {
                    await using (
                        var pause = session.Command(
                            $"""
                            UPDATE {table.Sql}
                            SET {table.IsPaused} = {Tables.True}, {table.ScheduleRevision} = {table.ScheduleRevision} + 1,
                                {table.UpdatedAt} = @auditAt,
                                {table.ChangedAt} = {Dialect.NextChangeMarker(table.ChangedAt)}
                            WHERE {table.Id} = @id AND {table.IsPaused} = {Tables.False}
                            """
                        )
                    )
                    {
                        if (
                            await pause
                                .Guid("id", cronJobId)
                                .Instant("auditAt", auditAt)
                                .ExecuteAsync(ct)
                                .ConfigureAwait(false) == 0
                        )
                        {
                            return null;
                        }
                    }

                    await _CronSkipPendingOccurrencesAsync(
                            session,
                            cronJobId,
                            auditAt,
                            "Cron definition paused",
                            CronOccurrenceDisposition.Accounted,
                            ct
                        )
                        .ConfigureAwait(false);

                    return await _CronReadByIdAsync(session, cronJobId, ct).ConfigureAwait(false);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (result is not null)
        {
            await InvalidateCronExpressionsCacheAsync().ConfigureAwait(false);
        }

        return result;
    }

    public async Task<CronJobEntity?> ResumeCronJobAsync(
        Guid cronJobId,
        long expectedScheduleRevision,
        Func<DateTimeOffset, CronJobOccurrenceEntity?> nextOccurrenceFactory,
        DateTimeOffset auditAt,
        CancellationToken cancellationToken = default
    )
    {
        var table = Tables.CronJobs;
        var result = await _runner
            .TransactionAsync(
                "jobs.cron-resume",
                async (session, ct) =>
                {
                    // Locking first gives the schedule anchor without writing, so a refused factory changes nothing.
                    var anchor = await _CronHoldDefinitionAsync(
                            session,
                            cronJobId,
                            ct,
                            $"AND {table.IsPaused} = {Tables.True} AND {table.ScheduleRevision} = @revision",
                            command => command.Int64("revision", expectedScheduleRevision)
                        )
                        .ConfigureAwait(false);

                    if (anchor is not { } reconciledThrough)
                    {
                        return null;
                    }

                    var next = nextOccurrenceFactory(reconciledThrough);

                    if (next is null || next.CronJobId != cronJobId)
                    {
                        return null;
                    }

                    await using (
                        var resume = session.Command(
                            $"""
                            UPDATE {table.Sql}
                            SET {table.IsPaused} = {Tables.False}, {table.ScheduleRevision} = {table.ScheduleRevision} + 1,
                                {table.ReconciledThrough} = @anchor, {table.NextDueAt} = @nextDueAt,
                                {table.EvaluationFingerprint} = @fingerprint, {table.FingerprintFailureCount} = 0,
                                {table.SchedulePolicyVersion} = @policyVersion,
                                {table.FingerprintRetryAfter} = NULL, {table.UpdatedAt} = @auditAt,
                                {table.ChangedAt} = {Dialect.NextChangeMarker(table.ChangedAt)}
                            WHERE {table.Id} = @id
                            """
                        )
                    )
                    {
                        await resume
                            .Guid("id", cronJobId)
                            .Instant("anchor", reconciledThrough)
                            .Instant("nextDueAt", next.ScheduledAt)
                            .Text("fingerprint", next.CronJob?.EvaluationFingerprint)
                            .Int64("policyVersion", next.CronJob?.SchedulePolicyVersion ?? 0)
                            .Instant("auditAt", auditAt)
                            .ExecuteAsync(ct)
                            .ConfigureAwait(false);
                    }

                    var definition = await _CronReadByIdAsync(session, cronJobId, ct).ConfigureAwait(false)
                        ?? throw new InvalidOperationException("The resumed cron definition no longer exists.");

                    // An unfinished run of a definition that forbids overlap leaves the replacement to the scheduler. A
                    // workflow definition owes no row at all: an ordinary one would run the root step alone.
                    if (
                        definition.WorkflowTemplate is null
                        && (
                            !CronOverlapRule.ForbidsOverlap(definition.OnOverlap)
                            || !await _CronHasUnfinishedAsync(session, cronJobId, except: null, ct)
                                .ConfigureAwait(false)
                        )
                    )
                    {
                        next.SnapshotContract(definition);
                        next.CronJob = null!;
                        await JobsCronOccurrenceInsert
                            .TryInsertAsync(session, next, rejectAccountedInstant: false, stampDatabaseTimes: false, ct)
                            .ConfigureAwait(false);
                    }

                    return definition;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (result is not null)
        {
            await InvalidateCronExpressionsCacheAsync().ConfigureAwait(false);
        }

        return result;
    }

    public async Task<CronJobEntity[]?> UpdateCronJobsAtomicallyAsync(
        CronJobAtomicUpdate[] updates,
        DateTimeOffset auditAt,
        CancellationToken cancellationToken = default
    )
    {
        if (updates.Select(x => x.Definition.Id).ToHashSet().Count != updates.Length)
        {
            return null;
        }

        var results = await _runner
            .TransactionAsync(
                "jobs.cron-update",
                (session, ct) => _CronUpdateAtomicallyAsync(session, updates, auditAt, ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (results is not null)
        {
            await InvalidateCronExpressionsCacheAsync().ConfigureAwait(false);
        }

        return results;
    }

    private async Task<CronJobEntity[]?> _CronUpdateAtomicallyAsync(
        JobsSession session,
        CronJobAtomicUpdate[] updates,
        DateTimeOffset auditAt,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.CronJobs;
        var ordered = Enumerable.Range(0, updates.Length).OrderBy(i => updates[i].Definition.Id).ToArray();
        var plans = new CronUpdatePlan[updates.Length];

        // Every definition is locked and every update judged before the first write, so a refused batch writes nothing.
        foreach (var index in ordered)
        {
            var update = updates[index];
            var anchor = await _CronHoldDefinitionAsync(
                    session,
                    update.Definition.Id,
                    cancellationToken,
                    $"AND {table.ScheduleRevision} = @revision",
                    command => command.Int64("revision", update.ExpectedScheduleRevision)
                )
                .ConfigureAwait(false);

            if (anchor is not { } reconciledThrough)
            {
                return null;
            }

            var current = await _CronReadByIdAsync(session, update.Definition.Id, cancellationToken)
                .ConfigureAwait(false);

            if (current is null)
            {
                return null;
            }

            var scheduleChanged =
                !string.Equals(current.Expression, update.Definition.Expression, StringComparison.Ordinal)
                || !string.Equals(current.TimeZoneId, update.Definition.TimeZoneId, StringComparison.Ordinal)
                || !string.Equals(
                    current.SchedulePolicyName,
                    update.Definition.SchedulePolicyName,
                    StringComparison.Ordinal
                );
            var recoveryChanged =
                current.OnMissedRun != update.Definition.OnMissedRun
                || current.MissedRunGraceSeconds != update.Definition.MissedRunGraceSeconds;
            CronJobOccurrenceEntity? replacement = null;

            if (scheduleChanged && !current.IsPaused)
            {
                replacement = update.NextOccurrenceFactory?.Invoke(reconciledThrough);

                if (replacement is null || replacement.CronJobId != current.Id)
                {
                    return null;
                }
            }

            plans[index] = new CronUpdatePlan(
                current,
                scheduleChanged,
                scheduleChanged || recoveryChanged,
                reconciledThrough,
                replacement
            );
        }

        var results = new CronJobEntity[updates.Length];

        foreach (var index in ordered)
        {
            var definition = updates[index].Definition;
            var (current, scheduleChanged, revisionChanged, anchor, replacement) = plans[index];

            definition.CorrelationId = current.CorrelationId;
            definition.CausationId = current.CausationId;
            definition.IsPaused = current.IsPaused;
            definition.ScheduleRevision = revisionChanged ? current.ScheduleRevision + 1 : current.ScheduleRevision;
            definition.EvaluationFingerprint = revisionChanged
                ? definition.EvaluationFingerprint ?? current.EvaluationFingerprint
                : current.EvaluationFingerprint;
            definition.FingerprintFailureCount = revisionChanged ? 0 : current.FingerprintFailureCount;
            definition.FingerprintRetryAfter = revisionChanged ? null : current.FingerprintRetryAfter;
            definition.CreatedAt = current.CreatedAt;
            definition.UpdatedAt = auditAt;
            definition.ReconciledThrough = replacement is null ? current.ReconciledThrough : anchor;
            definition.NextDueAt = replacement?.ScheduledAt ?? current.NextDueAt;

            // Ownership columns stay as stored: an edit never moves a definition between seed owners or tenants.
            await using (
                var write = session.Command(
                    $"""
                    UPDATE {table.Sql}
                    SET {table.Function} = @function, {table.ContractVersion} = @contractVersion,
                        {table.Description} = @description, {table.Expression} = @expression,
                        {table.TimeZoneId} = @timeZoneId, {table.Culture} = @culture, {table.UICulture} = @uiCulture,
                        {table.Request} = @request, {table.Retries} = @retries, {table.RetryDelays} = @retryDelays,
                        {table.OnNodeDeath} = @onNodeDeath, {table.OnMissedRun} = @onMissedRun,
                        {table.MissedRunGraceSeconds} = @grace, {table.OnOverlap} = @onOverlap,
                        {table.ScheduleRevision} = @revision, {table.EvaluationFingerprint} = @fingerprint,
                        {table.FingerprintFailureCount} = @failureCount, {table.FingerprintRetryAfter} = @retryAfter,
                        {table.ReconciledThrough} = @reconciledThrough, {table.NextDueAt} = @nextDueAt,
                        {table.UpdatedAt} = @updatedAt, {table.SchedulePolicyName} = @policyName,
                        {table.SchedulePolicyVersion} = @policyVersion,
                        {table.ChangedAt} = {Dialect.NextChangeMarker(table.ChangedAt)}
                    WHERE {table.Id} = @id
                    """
                )
            )
            {
                _CronBindDefinition(write, definition);
                await write.ExecuteAsync(cancellationToken).ConfigureAwait(false);
            }

            results[index] = definition;

            if (!scheduleChanged)
            {
                continue;
            }

            await _CronSkipPendingOccurrencesAsync(
                    session,
                    current.Id,
                    auditAt,
                    "Cron definition updated",
                    CronOccurrenceDisposition.Superseded,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (
                replacement is null
                || current.WorkflowTemplate is not null
                || (
                    CronOverlapRule.ForbidsOverlap(definition.OnOverlap)
                    && await _CronHasUnfinishedAsync(session, current.Id, except: null, cancellationToken)
                        .ConfigureAwait(false)
                )
            )
            {
                continue;
            }

            var committed = await _CronReadByIdAsync(session, current.Id, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The updated cron definition no longer exists.");
            replacement.SnapshotContract(committed);
            replacement.CronJob = null!;
            await JobsCronOccurrenceInsert
                .TryInsertAsync(
                    session,
                    replacement,
                    rejectAccountedInstant: false,
                    stampDatabaseTimes: false,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return results;
    }

    public async Task<CronJobEntity[]> GetCronJobsAsync(
        Expression<Func<CronJobEntity, bool>>? predicate,
        CancellationToken cancellationToken = default
    )
    {
        var table = Tables.CronJobs;
        var rows = await _runner
            .ReadAsync(
                "jobs.cron-list",
                async (session, ct) =>
                {
                    await using var command = session.Command(
                        $"SELECT {table.ColumnList} FROM {table.Sql} ORDER BY {table.CreatedAt} DESC"
                    );

                    return await command.ReadAsync(JobsRows.CronJob, ct).ConfigureAwait(false);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        // Without a query translator the predicate runs in the host.
        return predicate is null ? [.. rows] : [.. rows.Where(predicate.Compile())];
    }

    public Task<PaginationResult<CronJobEntity>> GetCronJobsPaginatedAsync(
        Expression<Func<CronJobEntity, bool>>? predicate,
        int pageNumber,
        int pageSize,
        CancellationToken cancellationToken = default
    )
    {
        var table = Tables.CronJobs;

        return _CronReadPageAsync(
            "jobs.cron-page",
            $"SELECT COUNT(*) FROM {table.Sql}",
            $"SELECT {table.ColumnList} FROM {table.Sql} ORDER BY {table.CreatedAt} DESC, {table.Id} DESC",
            JobsRows.CronJob,
            predicate?.Compile(),
            pageNumber,
            pageSize,
            cancellationToken
        );
    }

    public async Task<int> InsertCronJobsAsync(CronJobEntity[] jobs, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(jobs);

        if (jobs.Length == 0)
        {
            return 0;
        }

        var result = await _CronInsertDefinitionsAsync(jobs, seeder: null, cancellationToken).ConfigureAwait(false);

        return result.AffectedRows;
    }

    public async Task<CronSchedulePositionSeedResult> InsertCronJobsAsync(
        CronJobEntity[] jobs,
        CronSchedulePositionSeeder seeder,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(jobs);
        Argument.IsNotNull(seeder);

        if (jobs.Length == 0)
        {
            return CronSchedulePositionSeedResult.Empty;
        }

        return await _CronInsertDefinitionsAsync(jobs, seeder, cancellationToken).ConfigureAwait(false);
    }

    // Inserts the definitions whose ids are free. A concurrent writer of the same id rolls the attempt back, and the
    // next one leaves that id out.
    private async Task<CronSchedulePositionSeedResult> _CronInsertDefinitionsAsync(
        CronJobEntity[] jobs,
        CronSchedulePositionSeeder? seeder,
        CancellationToken cancellationToken
    )
    {
        var remaining = jobs.DistinctBy(x => x.Id).ToArray();
        var authored = remaining.ToDictionary(
            x => x.Id,
            x => (x.ReconciledThrough, x.NextDueAt, x.EvaluationFingerprint)
        );

        void Restore()
        {
            foreach (var job in jobs.DistinctBy(x => x.Id))
            {
                (job.ReconciledThrough, job.NextDueAt, job.EvaluationFingerprint) = authored[job.Id];
            }
        }

        CronSchedulePositionSeedResult result;

        for (var raceAttempt = 0; ; raceAttempt++)
        {
            Restore();

            try
            {
                result = await _runner
                    .TransactionAsync(
                        "jobs.cron-insert",
                        async (session, ct) =>
                        {
                            // A transient fault replays this body, and the seeder must see the caller's position.
                            Restore();
                            var storeNow = seeder is null
                                ? (DateTimeOffset?)null
                                : await _StoreNowAsync(session, ct).ConfigureAwait(false);
                            var existing = await _ClaimReadDefinitionsAsync(
                                    session,
                                    [.. remaining.Select(static x => x.Id)],
                                    ct
                                )
                                .ConfigureAwait(false);
                            var inserts = remaining.Where(x => !existing.ContainsKey(x.Id)).ToArray();
                            var earliest = seeder is null ? null : _CronApplySeed(inserts, seeder, storeNow!.Value);

                            await session.InsertCronJobsAsync(inserts, ct).ConfigureAwait(false);

                            return new CronSchedulePositionSeedResult
                            {
                                StoreNow = storeNow,
                                AffectedRows = inserts.Length,
                                EarliestNextDueAt = earliest,
                            };
                        },
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                break;
            }
            catch (Exception exception)
                when (raceAttempt < _CronInsertMaxConflictRetries
                    && Dialect.Classify(exception) == SqlErrorKind.UniqueViolation
                )
            {
                var existing = await _runner
                    .ReadAsync(
                        "jobs.cron-insert-verify",
                        (session, ct) =>
                            _ClaimReadDefinitionsAsync(session, [.. remaining.Select(static x => x.Id)], ct),
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                if (existing.Count == 0)
                {
                    throw;
                }

                remaining = [.. remaining.Where(x => !existing.ContainsKey(x.Id))];
            }
        }

        if (result.AffectedRows > 0)
        {
            await InvalidateCronExpressionsCacheAsync().ConfigureAwait(false);
        }

        return result;
    }

    public async Task<CronSchedulePositionSeedResult> WriteCronJobsAsync(
        CronJobEntity[] jobs,
        CronSchedulePositionSeeder seeder,
        IRelationalUnitOfWorkResource relationalResource,
        CancellationToken cancellationToken = default
    )
    {
        _ValidateResource(relationalResource);
        var session = _runner.Session(relationalResource.Connection, relationalResource.Transaction);
        var storeNow = await _StoreNowAsync(session, cancellationToken).ConfigureAwait(false);
        var earliest = _CronApplySeed(jobs, seeder, storeNow);

        await session.InsertCronJobsAsync(jobs, cancellationToken).ConfigureAwait(false);

        return new CronSchedulePositionSeedResult
        {
            StoreNow = storeNow,
            AffectedRows = jobs.Length,
            EarliestNextDueAt = earliest,
        };
    }

    private static DateTimeOffset? _CronApplySeed(
        CronJobEntity[] jobs,
        CronSchedulePositionSeeder seeder,
        DateTimeOffset storeNow
    )
    {
        DateTimeOffset? earliest = null;

        foreach (var job in jobs)
        {
            var seed = seeder(job, storeNow);
            job.ReconciledThrough = seed.ReconciledThrough;
            job.NextDueAt = seed.NextDueAt;
            job.EvaluationFingerprint = seed.EvaluationFingerprint;

            if (earliest is null || seed.NextDueAt < earliest.Value)
            {
                earliest = seed.NextDueAt;
            }
        }

        return earliest;
    }

    public async Task<int> UpdateCronJobsAsync(CronJobEntity[] cronJob, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(cronJob);

        if (cronJob.Length == 0)
        {
            return 0;
        }

        // The last entry of an id wins, and ids are written in order so two batches cannot deadlock each other.
        var distinct = cronJob.GroupBy(x => x.Id).Select(x => x.Last()).OrderBy(x => x.Id).ToArray();
        var result = await _runner
            .TransactionAsync(
                "jobs.cron-overwrite",
                async (session, ct) =>
                {
                    var updated = 0;

                    foreach (var job in distinct)
                    {
                        updated += await _CronOverwriteDefinitionAsync(session, job, writeInitIdentifier: false, ct)
                            .ConfigureAwait(false);
                    }

                    return updated;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (result > 0)
        {
            await InvalidateCronExpressionsCacheAsync().ConfigureAwait(false);
        }

        return result;
    }

    public async Task<int> RemoveCronJobsAsync(Guid[] cronJobIds, CancellationToken cancellationToken = default)
    {
        if (cronJobIds.Length == 0)
        {
            return 0;
        }

        var orderedIds = cronJobIds.Distinct().Order().ToArray();
        var result = await _runner
            .TransactionAsync(
                "jobs.cron-remove",
                async (session, ct) =>
                {
                    foreach (var id in orderedIds)
                    {
                        await _CronHoldDefinitionAsync(session, id, ct).ConfigureAwait(false);
                    }

                    var occurrenceIds = await _CronReadOccurrenceIdsAsync(session, orderedIds, ct)
                        .ConfigureAwait(false);
                    var deleted = await _CronDeleteDefinitionsAsync(session, orderedIds, ct).ConfigureAwait(false);
                    await _DeleteOwnerValuesAsync(session, JobValueOwnerKind.CronJobOccurrence, occurrenceIds, ct)
                        .ConfigureAwait(false);

                    return deleted;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        await InvalidateCronExpressionsCacheAsync().ConfigureAwait(false);

        return result;
    }

    public async Task<int?> RemoveIdleCronJobAsync(Guid cronJobId, CancellationToken cancellationToken = default)
    {
        var table = Tables.CronJobOccurrences;
        var removed = await _runner
            .TransactionAsync<int?>(
                "jobs.cron-remove-idle",
                async (session, ct) =>
                {
                    if (await _CronHoldDefinitionAsync(session, cronJobId, ct).ConfigureAwait(false) is null)
                    {
                        return null;
                    }

                    int stored;

                    // Locking the occurrences first keeps a claim from starting one between the check and the delete.
                    await using (
                        var hold = session.Command(
                            $"UPDATE {table.Sql} SET {table.Status} = {table.Status} WHERE {table.CronJobId} = @id"
                        )
                    )
                    {
                        stored = await hold.Guid("id", cronJobId).ExecuteAsync(ct).ConfigureAwait(false);
                    }

                    if (
                        await _CronAnyOccurrenceAsync(
                                session,
                                $"{table.CronJobId} = @id AND {table.Status} = {_Literal(JobStatus.InProgress)}",
                                command => command.Guid("id", cronJobId),
                                ct
                            )
                            .ConfigureAwait(false)
                        || await _HasUnfinishedRecurringWorkflowAsync(session, cronJobId, ct).ConfigureAwait(false)
                    )
                    {
                        return null;
                    }

                    if (stored > 0)
                    {
                        var occurrenceIds = await _CronReadOccurrenceIdsAsync(session, [cronJobId], ct)
                            .ConfigureAwait(false);
                        await _DeleteOwnerValuesAsync(session, JobValueOwnerKind.CronJobOccurrence, occurrenceIds, ct)
                            .ConfigureAwait(false);
                    }

                    await _CronDeleteDefinitionsAsync(session, [cronJobId], ct).ConfigureAwait(false);

                    return stored;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (removed is not null)
        {
            await InvalidateCronExpressionsCacheAsync().ConfigureAwait(false);
        }

        return removed;
    }

    #endregion

    #region Occurrence administration

    public async Task<CronJobOccurrenceEntity[]> GetAllCronJobOccurrencesAsync(
        Expression<Func<CronJobOccurrenceEntity, bool>>? predicate,
        CancellationToken cancellationToken = default
    )
    {
        var table = Tables.CronJobOccurrences;
        var rows = await _runner
            .ReadAsync(
                "jobs.cron-occurrence-list",
                (session, ct) =>
                    _CronReadOccurrencesAsync(session, $"ORDER BY o.{table.ScheduledAt} DESC", bind: null, ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        return predicate is null ? [.. rows] : [.. rows.Where(predicate.Compile())];
    }

    public Task<PaginationResult<CronJobOccurrenceEntity>> GetAllCronJobOccurrencesPaginatedAsync(
        Expression<Func<CronJobOccurrenceEntity, bool>>? predicate,
        int pageNumber,
        int pageSize,
        CancellationToken cancellationToken = default
    )
    {
        var table = Tables.CronJobOccurrences;

        return _CronReadPageAsync(
            "jobs.cron-occurrence-page",
            $"SELECT COUNT(*) FROM {table.Sql}",
            $"{_CronOccurrenceSelect()} ORDER BY o.{table.ScheduledAt} DESC, o.{table.Id} DESC",
            JobsRows.CronJobOccurrenceWithDefinition,
            predicate?.Compile(),
            pageNumber,
            pageSize,
            cancellationToken
        );
    }

    public Task<int> InsertCronJobOccurrencesAsync(
        CronJobOccurrenceEntity[] cronJobOccurrences,
        CancellationToken cancellationToken = default
    )
    {
        return _CronInsertOccurrencesAsync(cronJobOccurrences, stampRunNow: false, cancellationToken);
    }

    public async Task<DateTimeOffset> InsertRunNowCronJobOccurrenceAsync(
        CronJobOccurrenceEntity occurrence,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(occurrence);
        await _CronInsertOccurrencesAsync([occurrence], stampRunNow: true, cancellationToken).ConfigureAwait(false);

        return occurrence.ScheduledAt;
    }

    private async Task<int> _CronInsertOccurrencesAsync(
        CronJobOccurrenceEntity[] occurrences,
        bool stampRunNow,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(occurrences);

        if (occurrences.Length == 0)
        {
            return 0;
        }

        var authored = occurrences.Select(CronOccurrenceIntent.Capture).ToArray();
        var inserted = new bool[occurrences.Length];

        void Restore(bool keepInserted)
        {
            for (var index = authored.Length - 1; index >= 0; index--)
            {
                if (!keepInserted || !inserted[index])
                {
                    authored[index].Restore();
                }
            }

            // A row repeated in the batch shares its object with the copy that went in.
            if (keepInserted)
            {
                for (var index = 0; index < occurrences.Length; index++)
                {
                    occurrences[index].CronJob = null!;
                }
            }
        }

        int count;

        try
        {
            count = await _runner
                .TransactionAsync(
                    "jobs.cron-occurrence-insert",
                    async (session, ct) =>
                    {
                        Restore(keepInserted: false);
                        Array.Clear(inserted);

                        var definitionIds = occurrences.Select(x => x.CronJobId).Distinct().Order().ToArray();

                        foreach (var definitionId in definitionIds)
                        {
                            if (await _CronHoldDefinitionAsync(session, definitionId, ct).ConfigureAwait(false) is null)
                            {
                                throw new InvalidOperationException(
                                    "A cron occurrence requires an existing definition."
                                );
                            }
                        }

                        var definitions = await _ClaimReadDefinitionsAsync(session, definitionIds, ct)
                            .ConfigureAwait(false);
                        var seen = await _CronReadExistingOccurrenceIdsAsync(
                                session,
                                [.. occurrences.Select(static x => x.Id).Distinct()],
                                ct
                            )
                            .ConfigureAwait(false);
                        var storeNow = stampRunNow ? await _StoreNowAsync(session, ct).ConfigureAwait(false) : default;
                        var written = 0;

                        for (var index = 0; index < occurrences.Length; index++)
                        {
                            var occurrence = occurrences[index];

                            if (!seen.Add(occurrence.Id))
                            {
                                continue;
                            }

                            occurrence.SnapshotContract(definitions[occurrence.CronJobId]);

                            if (stampRunNow)
                            {
                                occurrence.ScheduledAt = storeNow;
                            }

                            inserted[index] = await JobsCronOccurrenceInsert
                                .TryInsertAsync(
                                    session,
                                    occurrence,
                                    rejectAccountedInstant: false,
                                    stampDatabaseTimes: false,
                                    ct
                                )
                                .ConfigureAwait(false);
                            written += inserted[index] ? 1 : 0;
                        }

                        return written;
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch
        {
            // Nothing is known to be stored, so the caller's entities go back as they came.
            Restore(keepInserted: false);

            throw;
        }

        Restore(keepInserted: true);

        return count;
    }

    public async Task<int> RemoveCronJobOccurrencesAsync(
        Guid[] cronJobOccurrences,
        CancellationToken cancellationToken = default
    )
    {
        if (cronJobOccurrences.Length == 0)
        {
            return 0;
        }

        var table = Tables.CronJobOccurrences;

        return await _runner
            .TransactionAsync(
                "jobs.cron-occurrence-remove",
                async (session, ct) =>
                {
                    var deleted = await _CronDeleteOccurrencesAsync(
                            session,
                            Dialect.InList(table.Id, "JobsOccurrenceIds", SqlColumnType.Guid),
                            command => command.Ids("JobsOccurrenceIds", cronJobOccurrences),
                            ct
                        )
                        .ConfigureAwait(false);

                    return deleted;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    #endregion

    #region Cron helpers

    private string _CronNowColumn()
    {
        // SQLite's clock is the host's, read through the registered provider instead of the statement.
        return Tables.IsSqlite ? "NULL" : SqlDialectTokens.Now;
    }

    // The "now" a cron predicate compares with: the statement's clock, or the instant SQLite binds.
    private static string _CronClock(DateTimeOffset? sqliteNow)
    {
        return sqliteNow is null ? SqlDialectTokens.Now : "@JobsStoreNow";
    }

    private static void _CronBindClock(JobsCommand command, DateTimeOffset? sqliteNow)
    {
        if (sqliteNow is { } now)
        {
            command.Instant("JobsStoreNow", now);
        }
    }

    private string _CronCandidateColumns()
    {
        var table = Tables.CronJobs;

        return $"{table.Id}, {table.Function}, {table.Expression}, {table.TimeZoneId}, {table.ScheduleRevision}, "
            + $"{table.ReconciledThrough}, {table.NextDueAt}, {table.Retries}, {table.RetryDelays}, "
            + $"{table.OnNodeDeath}, {table.MissedRunGraceSeconds}, {table.OnMissedRun}, {table.EvaluationFingerprint}, "
            + $"{table.WorkflowTemplateHash}, {table.SchedulePolicyName}, {table.SchedulePolicyVersion}";
    }

    private (CronDispatchCandidate Candidate, DateTimeOffset StoreNow) _CronReadCandidate(
        DbDataReader reader,
        bool withFailureState
    )
    {
        var row = new JobsRowReader(reader);
        var id = row.Guid();
        var function = row.String();
        var expression = row.String();
        var timeZoneId = row.NullableString();
        var revision = row.Int64();
        var reconciledThrough = row.Instant();
        var nextDueAt = row.Instant();
        var retries = row.Int32();
        var retryDelays = JobsStoreJson.DeserializeDelays(row.NullableString());
        var onNodeDeath = row.Enum<NodeDeathPolicy>();
        var grace = row.Int32();
        var onMissedRun = row.Enum<MissedRunPolicy>();
        var fingerprint = row.NullableString();
        var workflowHash = row.NullableString();
        var policyName = row.NullableString();
        var policyVersion = row.Int64();
        var failureCount = withFailureState ? row.Int32() : 0;
        var retryAfter = withFailureState ? row.NullableInstant() : null;

        var candidate = new CronDispatchCandidate
        {
            CronJobId = id,
            FunctionName = function,
            Expression = expression,
            TimeZoneId = timeZoneId,
            ScheduleRevision = revision,
            ReconciledThrough = reconciledThrough,
            NextDueAt = nextDueAt,
            Retries = retries,
            RetryDelays = retryDelays,
            OnNodeDeath = onNodeDeath,
            MissedRunGraceSeconds = grace,
            OnMissedRun = onMissedRun,
            EvaluationFingerprint = fingerprint,
            IsWorkflow = workflowHash is not null,
            SchedulePolicyName = policyName,
            SchedulePolicyVersion = policyVersion,
            FingerprintFailureCount = failureCount,
            FingerprintRetryAfter = retryAfter,
        };

        return (candidate, row.NullableInstant() ?? timeProvider.GetUtcNow());
    }

    private string _CronFence()
    {
        var table = Tables.CronJobs;

        return $"{table.Id} = @id AND {table.IsPaused} = {Tables.False} AND {table.ScheduleRevision} = @revision "
            + $"AND {table.ReconciledThrough} = @observedThrough AND {table.NextDueAt} = @observedDue";
    }

    private static void _CronBindFence(JobsCommand command, CronScheduleAdvance advance)
    {
        command
            .Guid("id", advance.CronJobId)
            .Int64("revision", advance.ExpectedScheduleRevision)
            .Instant("observedThrough", advance.ObservedReconciledThrough)
            .Instant("observedDue", advance.ObservedNextDueAt);
    }

    private async Task _CronWritePositionAsync(
        JobsSession session,
        Guid cronJobId,
        DateTimeOffset reconciledThrough,
        DateTimeOffset nextDueAt,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.CronJobs;
        await using var command = session.Command(
            $"""
            UPDATE {table.Sql}
            SET {table.ReconciledThrough} = @reconciledThrough, {table.NextDueAt} = @nextDueAt,
                {table.ChangedAt} = {Dialect.NextChangeMarker(table.ChangedAt)}
            WHERE {table.Id} = @id
            """
        );
        await command
            .Guid("id", cronJobId)
            .Instant("reconciledThrough", reconciledThrough)
            .Instant("nextDueAt", nextDueAt)
            .ExecuteAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    // Locks a definition for the rest of the transaction and reads the database clock, or returns null when no row
    // satisfies the condition. The write changes nothing; it is the one row lock every engine shares.
    private async Task<DateTimeOffset?> _CronHoldDefinitionAsync(
        JobsSession session,
        Guid cronJobId,
        CancellationToken cancellationToken,
        string condition = "",
        Action<JobsCommand>? bind = null
    )
    {
        var table = Tables.CronJobs;
        var output = Tables.IsSqlServer ? $"OUTPUT {_CronNowColumn()}" : string.Empty;
        var returning = Tables.IsSqlServer ? string.Empty : $"RETURNING {_CronNowColumn()}";

        await using var command = session.Command(
            $"""
            UPDATE {table.Sql} SET {table.ScheduleRevision} = {table.ScheduleRevision}
            {output}
            WHERE {table.Id} = @id {condition}
            {returning}
            """
        );
        var rows = await command
            .Guid("id", cronJobId)
            .Bind(bind)
            .ReadAsync(
                reader => new JobsRowReader(reader).NullableInstant() ?? timeProvider.GetUtcNow(),
                cancellationToken
            )
            .ConfigureAwait(false);

        return rows.Count == 0 ? null : rows[0];
    }

    private async Task<CronJobEntity?> _CronReadByIdAsync(
        JobsSession session,
        Guid cronJobId,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.CronJobs;
        await using var command = session.Command($"SELECT {table.ColumnList} FROM {table.Sql} WHERE {table.Id} = @id");

        return await command
            .Guid("id", cronJobId)
            .ReadFirstAsync(JobsRows.CronJob, cancellationToken)
            .ConfigureAwait(false);
    }

    private static void _CronBindDefinition(JobsCommand command, CronJobEntity job)
    {
        command
            .Guid("id", job.Id)
            .Text("function", JobContract.ValidateName(job.Function))
            .Text("contractVersion", JobContract.ValidateVersion(job.ContractVersion))
            .Text("description", job.Description)
            .Text("expression", job.Expression)
            .Text("timeZoneId", job.TimeZoneId)
            .Text("culture", job.Culture)
            .Text("uiCulture", job.UICulture)
            .Binary("request", job.Request)
            .Int32("retries", job.Retries)
            .Delays("retryDelays", job.RetryDelays)
            .Enum("onNodeDeath", job.OnNodeDeath)
            .Enum("onMissedRun", job.OnMissedRun)
            .Int32("grace", job.MissedRunGraceSeconds)
            .Enum("onOverlap", job.OnOverlap)
            .Int64("revision", job.ScheduleRevision)
            .Text("fingerprint", job.EvaluationFingerprint)
            .Int32("failureCount", job.FingerprintFailureCount)
            .Instant("retryAfter", job.FingerprintRetryAfter)
            .Instant("reconciledThrough", job.ReconciledThrough)
            .Instant("nextDueAt", job.NextDueAt)
            .Instant("updatedAt", job.UpdatedAt)
            .Text("policyName", job.SchedulePolicyName)
            .Int64("policyVersion", job.SchedulePolicyVersion);
    }

    // Writes every column a caller's entity carries. Correlation and causation are fixed at creation, and only seeding
    // moves the owner marker.
    private async Task<int> _CronOverwriteDefinitionAsync(
        JobsSession session,
        CronJobEntity job,
        bool writeInitIdentifier,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.CronJobs;
        // Only seeding rewrites the columns that say what a definition is: its owner marker and its workflow.
        var seeded = writeInitIdentifier
            ? $"{table.InitIdentifier} = @marker, {table.WorkflowTemplate} = @template, {table.WorkflowTemplateHash} = @templateHash,"
            : string.Empty;

        await using var command = session.Command(
            $"""
            UPDATE {table.Sql}
            SET {seeded}
                {table.Function} = @function, {table.ContractVersion} = @contractVersion,
                {table.Description} = @description, {table.TenantId} = @tenantId, {table.Expression} = @expression,
                {table.TimeZoneId} = @timeZoneId, {table.Culture} = @culture, {table.UICulture} = @uiCulture,
                {table.IsPaused} = @isPaused, {table.Request} = @request, {table.Retries} = @retries,
                {table.RetryDelays} = @retryDelays, {table.OnNodeDeath} = @onNodeDeath,
                {table.OnMissedRun} = @onMissedRun, {table.MissedRunGraceSeconds} = @grace,
                {table.OnOverlap} = @onOverlap, {table.ScheduleRevision} = @revision,
                {table.EvaluationFingerprint} = @fingerprint, {table.FingerprintFailureCount} = @failureCount,
                {table.FingerprintRetryAfter} = @retryAfter, {table.ReconciledThrough} = @reconciledThrough,
                {table.NextDueAt} = @nextDueAt, {table.CreatedAt} = @createdAt, {table.UpdatedAt} = @updatedAt,
                {table.SchedulePolicyName} = @policyName, {table.SchedulePolicyVersion} = @policyVersion,
                {table.ChangedAt} = {Dialect.NextChangeMarker(table.ChangedAt)}
            WHERE {table.Id} = @id
            """
        );
        _CronBindDefinition(command, job);
        command.Text("tenantId", job.TenantId).Bool("isPaused", job.IsPaused).Instant("createdAt", job.CreatedAt);

        if (writeInitIdentifier)
        {
            command
                .Text("marker", job.InitIdentifier)
                .Binary("template", job.WorkflowTemplate)
                .Text("templateHash", job.WorkflowTemplateHash);
        }

        return await command.ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }

    private JobsRowSet _CronSkipSet(DateTimeOffset at, string reason, CronOccurrenceDisposition disposition)
    {
        var table = Tables.CronJobOccurrences;

        return JobsRowSet
            .For(Tables, table)
            .Expression(table.Status, _Literal(JobStatus.Skipped))
            .EndLease(table, RowLeaseState.Revoked)
            .Value(table.ExecutedAt, (command, name) => command.Instant(name, at))
            .Value(table.UpdatedAt, (command, name) => command.Instant(name, at))
            .Value(table.SkippedReason, (command, name) => command.Text(name, reason))
            .Value(table.Disposition, (command, name) => command.Enum(name, disposition));
    }

    private async Task _CronSkipPendingOccurrencesAsync(
        JobsSession session,
        Guid cronJobId,
        DateTimeOffset at,
        string reason,
        CronOccurrenceDisposition disposition,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.CronJobOccurrences;
        var set = _CronSkipSet(at, reason, disposition);

        await using var command = session.Command(
            $"UPDATE {table.Sql} SET {set.Assignments()} WHERE {table.CronJobId} = @cronJobId AND {table.Status} IN ({_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)})"
        );
        set.Bind(command);
        await command.Guid("cronJobId", cronJobId).ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }

    private Task<bool> _CronHasUnfinishedAsync(
        JobsSession session,
        Guid cronJobId,
        Guid? except,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.CronJobOccurrences;
        var other = except is null ? string.Empty : $"AND {table.Id} <> @except";

        return _CronAnyOccurrenceAsync(
            session,
            $"{table.CronJobId} = @cronJobId AND {table.Status} IN ({_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)}, {_Literal(JobStatus.InProgress)}) {other}",
            command =>
            {
                command.Guid("cronJobId", cronJobId);

                if (except is { } excluded)
                {
                    command.Guid("except", excluded);
                }
            },
            cancellationToken
        );
    }

    private Task<bool> _CronAnyOccurrenceAsync(
        JobsSession session,
        string condition,
        Action<JobsCommand> bind,
        CancellationToken cancellationToken
    )
    {
        return _AnyAsync(
            session,
            $"SELECT 1 WHERE EXISTS (SELECT 1 FROM {Tables.CronJobOccurrences.Sql} WHERE {condition})",
            bind,
            cancellationToken
        );
    }

    private string _CronInstantColumns()
    {
        var table = Tables.CronJobOccurrences;

        return $"{table.Id}, {table.CronJobId}, {table.ScheduledAt}, {table.CreatedAt}, {table.RecoveredFrom}, "
            + $"{table.Status}, {table.Disposition}";
    }

    private static CronOccurrenceInstantView _CronReadInstantView(DbDataReader reader)
    {
        var row = new JobsRowReader(reader);
        var id = row.Guid();
        var cronJobId = row.Guid();
        var scheduledAt = row.Instant();
        var createdAt = row.Instant();
        var recoveredFrom = row.NullableInstant();
        // A newer build sharing this store can write a status this one does not declare. The row is neither live nor
        // repurposable here, but it still accounts for its instant, so this build neither throws nor fires it again.
        var status = row.KnownEnum<JobStatus>();
        var disposition = row.NullableEnum<CronOccurrenceDisposition>();

        return new CronOccurrenceInstantView
        {
            Id = id,
            CronJobId = cronJobId,
            ScheduledAt = scheduledAt,
            CreatedAt = createdAt,
            RecoveredFrom = recoveredFrom,
            IsLive = status is { } known && CronOverlapRule.IsUnfinished(known),
            IsRepurposable = status is JobStatus.Idle or JobStatus.Queued,
            AccountsForInstant =
                status != CronOccurrenceAccounting.UnaccountedStatus
                || disposition != CronOccurrenceAccounting.UnaccountedDisposition,
        };
    }

    private async Task<List<CronOccurrenceInstantView>> _CronReadInstantAsync(
        JobsSession session,
        Guid cronJobId,
        DateTimeOffset scheduledAt,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.CronJobOccurrences;
        await using var command = session.Command(
            $"SELECT {_CronInstantColumns()} FROM {table.Sql} WHERE {table.CronJobId} = @cronJobId AND {table.ScheduledAt} = @scheduledAt"
        );

        return await command
            .Guid("cronJobId", cronJobId)
            .Instant("scheduledAt", scheduledAt)
            .ReadAsync(_CronReadInstantView, cancellationToken)
            .ConfigureAwait(false);
    }

    private string _CronOccurrenceSelect()
    {
        var table = Tables.CronJobOccurrences;
        var definitions = Tables.CronJobs;

        return $"SELECT {table.ColumnsOf("o")}, {definitions.ColumnsOf("d")} FROM {table.Sql} AS o "
            + $"INNER JOIN {definitions.Sql} AS d ON d.{definitions.Id} = o.{table.CronJobId}";
    }

    private async Task<List<CronJobOccurrenceEntity>> _CronReadOccurrencesAsync(
        JobsSession session,
        string clause,
        Action<JobsCommand>? bind,
        CancellationToken cancellationToken
    )
    {
        await using var command = session.Command($"{_CronOccurrenceSelect()} {clause}");

        return await command
            .Bind(bind)
            .ReadAsync(JobsRows.CronJobOccurrenceWithDefinition, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<Guid[]> _CronReadOccurrenceIdsAsync(
        JobsSession session,
        Guid[] cronJobIds,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.CronJobOccurrences;
        await using var command = session.Command(
            $"SELECT {table.Id} FROM {table.Sql} WHERE {Dialect.InList(table.CronJobId, "JobsDefinitionIds", SqlColumnType.Guid)}"
        );
        var ids = await command
            .Ids("JobsDefinitionIds", cronJobIds)
            .ReadAsync(static reader => reader.GetGuid(0), cancellationToken)
            .ConfigureAwait(false);

        return [.. ids];
    }

    private async Task<HashSet<Guid>> _CronReadExistingOccurrenceIdsAsync(
        JobsSession session,
        Guid[] ids,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.CronJobOccurrences;
        await using var command = session.Command(
            $"SELECT {table.Id} FROM {table.Sql} WHERE {Dialect.InList(table.Id, "JobsOccurrenceIds", SqlColumnType.Guid)}"
        );
        var existing = await command
            .Ids("JobsOccurrenceIds", ids)
            .ReadAsync(static reader => reader.GetGuid(0), cancellationToken)
            .ConfigureAwait(false);

        return [.. existing];
    }

    // Deletes occurrences along with the values they own, and returns how many went.
    private async Task<int> _CronDeleteOccurrencesAsync(
        JobsSession session,
        string condition,
        Action<JobsCommand> bind,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.CronJobOccurrences;
        var output = Tables.IsSqlServer ? $"OUTPUT deleted.{table.Id}" : string.Empty;
        var returning = Tables.IsSqlServer ? string.Empty : $"RETURNING {table.Id}";
        List<Guid> ids;

        await using (var command = session.Command($"DELETE FROM {table.Sql} {output} WHERE {condition} {returning}"))
        {
            ids = await command
                .Bind(bind)
                .ReadAsync(static reader => reader.GetGuid(0), cancellationToken)
                .ConfigureAwait(false);
        }

        await _DeleteOwnerValuesAsync(session, JobValueOwnerKind.CronJobOccurrence, ids, cancellationToken)
            .ConfigureAwait(false);

        return ids.Count;
    }

    private async Task<int> _CronDeleteDefinitionsAsync(
        JobsSession session,
        Guid[] ids,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.CronJobs;
        await using var command = session.Command(
            $"DELETE FROM {table.Sql} WHERE {Dialect.InList(table.Id, "JobsDefinitionIds", SqlColumnType.Guid)}"
        );

        return await command.Ids("JobsDefinitionIds", ids).ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<PaginationResult<T>> _CronReadPageAsync<T>(
        string operation,
        string countSql,
        string selectSql,
        Func<DbDataReader, T> read,
        Func<T, bool>? predicate,
        int pageNumber,
        int pageSize,
        CancellationToken cancellationToken
    )
    {
        pageNumber = Math.Max(1, pageNumber);
        pageSize = Math.Clamp(pageSize, 1, 1000);
        var offset = (long)(pageNumber - 1) * pageSize;

        var (items, total) = await _runner
            .ReadAsync(
                operation,
                async (session, ct) =>
                {
                    if (predicate is not null)
                    {
                        // Without a query translator the predicate runs in the host, over every row.
                        await using var all = session.Command(selectSql);
                        var rows = await all.ReadAsync(read, ct).ConfigureAwait(false);
                        var matches = rows.Where(predicate).ToList();

                        return (
                            matches.Skip((int)Math.Min(offset, int.MaxValue)).Take(pageSize).ToList(),
                            matches.Count
                        );
                    }

                    int count;

                    await using (var counting = session.Command(countSql))
                    {
                        count = await counting
                            .ReadFirstAsync(
                                static reader => Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture),
                                ct
                            )
                            .ConfigureAwait(false);
                    }

                    if (offset >= count)
                    {
                        return (new List<T>(), count);
                    }

                    await using var page = session.Command($"{selectSql} {Dialect.Limit("JobsLimit", "JobsOffset")}");
                    var items = await page.Int32("JobsLimit", pageSize)
                        .Int32("JobsOffset", (int)offset)
                        .ReadAsync(read, ct)
                        .ConfigureAwait(false);

                    return (items, count);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return new PaginationResult<T>
        {
            Items = items,
            TotalCount = total,
            PageNumber = pageNumber,
            PageSize = pageSize,
        };
    }

    #endregion

    private sealed class CronSeedPass
    {
        public Dictionary<Guid, CronSeedDefinition> Inserted { get; set; } = [];

        public bool ChangedExisting { get; set; }
    }

    private sealed record CronUpdatePlan(
        CronJobEntity Current,
        bool ScheduleChanged,
        bool RevisionChanged,
        DateTimeOffset Anchor,
        CronJobOccurrenceEntity? Replacement
    );

    // What inserting an occurrence overwrites, kept so a retried or refused row is handed back as it was authored.
    private sealed record CronOccurrenceIntent(
        CronJobOccurrenceEntity Occurrence,
        CronJobEntity Definition,
        string Function,
        string ContractVersion,
        byte[]? Request,
        string? CorrelationId,
        string? CausationId,
        string? TenantId,
        string? Culture,
        string? UICulture,
        DateTimeOffset ScheduledAt
    )
    {
        public static CronOccurrenceIntent Capture(CronJobOccurrenceEntity occurrence)
        {
            return new CronOccurrenceIntent(
                occurrence,
                occurrence.CronJob,
                occurrence.Function,
                occurrence.ContractVersion,
                occurrence.Request,
                occurrence.CorrelationId,
                occurrence.CausationId,
                occurrence.TenantId,
                occurrence.Culture,
                occurrence.UICulture,
                occurrence.ScheduledAt
            );
        }

        public void Restore()
        {
            Occurrence.CronJob = Definition;
            Occurrence.Function = Function;
            Occurrence.ContractVersion = ContractVersion;
            Occurrence.Request = Request;
            Occurrence.CorrelationId = CorrelationId;
            Occurrence.CausationId = CausationId;
            Occurrence.TenantId = TenantId;
            Occurrence.Culture = Culture;
            Occurrence.UICulture = UICulture;
            Occurrence.ScheduledAt = ScheduledAt;
        }
    }
}

internal static partial class RelationalJobPersistenceProviderCronLog
{
    [LoggerMessage(
        EventId = 3006,
        EventName = "CronSeedConflictDiscarded",
        Level = LogLevel.Debug,
        Message = "Another host seeded the same cron definitions first; this pass's inserts were rolled back."
    )]
    public static partial void CronSeedConflictDiscarded(this ILogger logger, Exception exception);
}
