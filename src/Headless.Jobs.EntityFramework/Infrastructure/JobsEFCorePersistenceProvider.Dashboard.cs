// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Headless.Checks;
using Headless.Fencing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace Headless.Jobs.Infrastructure;

// Dashboard reads and Operation scope reads. Each is one query per table; the members that span both tables are the
// interface's default methods, which merge these. Eligibility comes from JobRequeueRules, the same predicates the
// requeue writes use.
internal sealed partial class JobsEfCorePersistenceProvider<TDbContext, TTimeJob, TCronJob>
    where TDbContext : DbContext
    where TTimeJob : TimeJobEntity<TTimeJob>, new()
    where TCronJob : CronJobEntity, new()
{
    private const int _CorrelationBatchSize = 100;

    private static readonly MethodInfo _GuidCompareTo = typeof(Guid).GetMethod(nameof(Guid.CompareTo), [typeof(Guid)])!;

    private static readonly MethodInfo _StringCompare = typeof(string).GetMethod(
        nameof(string.Compare),
        [typeof(string), typeof(string)]
    )!;

    // The correlation filter compares with ==, so a column collation that ignores case or trailing spaces answers a
    // superset. The consumer's model owns the collation, so the superset is confirmed ordinally here, and the read
    // pages until it holds maxCount confirmed rows or the table runs out.
    public async Task<IReadOnlyList<JobRunSummary>> ReadJobRunRowsAsync(
        JobRunKind kind,
        JobRunQuery query,
        JobRunPosition? after,
        int maxCount,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(query);
        Argument.IsPositive(maxCount);

        if (query.CorrelationId is not { } correlationId)
        {
            return await _ReadJobRunBatchAsync(kind, query, after, maxCount, cancellationToken).ConfigureAwait(false);
        }

        var batchSize = Math.Max(maxCount, _CorrelationBatchSize);
        var confirmed = new List<JobRunSummary>(maxCount);
        var position = after;

        while (true)
        {
            var batch = await _ReadJobRunBatchAsync(kind, query, position, batchSize, cancellationToken)
                .ConfigureAwait(false);

            foreach (var run in batch)
            {
                if (!string.Equals(run.CorrelationId, correlationId, StringComparison.Ordinal))
                {
                    continue;
                }

                confirmed.Add(run);

                if (confirmed.Count == maxCount)
                {
                    return confirmed;
                }
            }

            if (batch.Count < batchSize)
            {
                return confirmed;
            }

            position = JobRunPosition.Of(batch[^1]);
        }
    }

    private Task<IReadOnlyList<JobRunSummary>> _ReadJobRunBatchAsync(
        JobRunKind kind,
        JobRunQuery query,
        JobRunPosition? after,
        int maxCount,
        CancellationToken cancellationToken
    )
    {
        return ExecuteReadWithDeadlockRetryAsync<IReadOnlyList<JobRunSummary>>(
            async (dbContext, ct) =>
            {
                if (kind == JobRunKind.TimeJob)
                {
                    var rows = _Page(
                        _TimeJobRuns(dbContext, query),
                        query,
                        after,
                        static x => x.ScheduledAt ?? JobRunPosition.Unscheduled,
                        static x => x.Function,
                        static x => x.Status,
                        static x => x.Id
                    );

                    return await _ProjectTimeJobs(rows.Take(maxCount)).ToArrayAsync(ct).ConfigureAwait(false);
                }

                var occurrences = _Page(
                    _OccurrenceRuns(dbContext, query),
                    query,
                    after,
                    static x => x.ScheduledAt,
                    static x => x.Function,
                    static x => x.Status,
                    static x => x.Id
                );

                return await _ProjectOccurrences(occurrences.Take(maxCount)).ToArrayAsync(ct).ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    public async Task<int> CountJobRunRowsAsync(
        JobRunKind kind,
        JobRunQuery query,
        int limit,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(query);

        if (limit <= 0)
        {
            return 0;
        }

        if (query.CorrelationId is not null)
        {
            // The store's count would include rows its collation treats as equal, so confirmed rows are counted.
            return (
                await ReadJobRunRowsAsync(kind, query, after: null, limit, cancellationToken).ConfigureAwait(false)
            ).Count;
        }

        // Take before Count, so the store stops counting at the limit instead of counting every row.
        return await ExecuteReadWithDeadlockRetryAsync(
                (dbContext, ct) =>
                    kind == JobRunKind.TimeJob
                        ? _TimeJobRuns(dbContext, query).Take(limit).CountAsync(ct)
                        : _OccurrenceRuns(dbContext, query).Take(limit).CountAsync(ct),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public Task<JobRunSummary?> GetJobRunAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return ExecuteReadWithDeadlockRetryAsync(
            async (dbContext, ct) =>
                await _ProjectTimeJobs(
                        dbContext.Set<TTimeJob>().AsNoTracking().WhereVisibleTimeJob().Where(x => x.Id == id)
                    )
                    .SingleOrDefaultAsync(ct)
                    .ConfigureAwait(false)
                ?? await _ProjectOccurrences(
                        dbContext.Set<CronJobOccurrenceEntity<TCronJob>>().AsNoTracking().Where(x => x.Id == id)
                    )
                    .SingleOrDefaultAsync(ct)
                    .ConfigureAwait(false),
            cancellationToken
        );
    }

    public Task<IReadOnlyDictionary<Guid, JobRunSummary>> GetJobRunsAsync(
        JobRunKind kind,
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(ids);

        if (ids.Count == 0)
        {
            return Task.FromResult<IReadOnlyDictionary<Guid, JobRunSummary>>(new Dictionary<Guid, JobRunSummary>());
        }

        Guid[] distinctIds = [.. ids.Distinct()];

        return ExecuteReadWithDeadlockRetryAsync<IReadOnlyDictionary<Guid, JobRunSummary>>(
            async (dbContext, ct) =>
            {
                var result = new Dictionary<Guid, JobRunSummary>(distinctIds.Length);

                const int chunkSize = 500;
                for (var offset = 0; offset < distinctIds.Length; offset += chunkSize)
                {
                    var chunk =
                        offset == 0 && distinctIds.Length <= chunkSize
                            ? distinctIds
                            : distinctIds[offset..Math.Min(offset + chunkSize, distinctIds.Length)];

                    var rows =
                        kind == JobRunKind.TimeJob
                            ? await _ProjectTimeJobs(
                                    dbContext
                                        .Set<TTimeJob>()
                                        .AsNoTracking()
                                        .WhereVisibleTimeJob()
                                        .Where(x => chunk.Contains(x.Id))
                                )
                                .ToArrayAsync(ct)
                                .ConfigureAwait(false)
                            : await _ProjectOccurrences(
                                    dbContext
                                        .Set<CronJobOccurrenceEntity<TCronJob>>()
                                        .AsNoTracking()
                                        .Where(x => chunk.Contains(x.Id))
                                )
                                .ToArrayAsync(ct)
                                .ConfigureAwait(false);

                    foreach (var row in rows)
                    {
                        result[row.Id] = row;
                    }
                }

                return result;
            },
            cancellationToken
        );
    }

    public Task<CronJobOccurrenceEntity<TCronJob>?> GetCronJobOccurrenceByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default
    )
    {
        return ExecuteReadWithDeadlockRetryAsync(
            (dbContext, ct) =>
                dbContext
                    .Set<CronJobOccurrenceEntity<TCronJob>>()
                    .AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == id, ct),
            cancellationToken
        );
    }

    public Task<IReadOnlyList<JobFailureGroup>> ReadJobFailureGroupRowsAsync(
        JobRunKind kind,
        DateTimeOffset recentSince,
        string? function,
        CancellationToken cancellationToken = default
    )
    {
        var actionable = new JobRunQuery
        {
            ActionableFailuresOnly = true,
            Functions = function is null ? null : [function],
        };

        return ExecuteReadWithDeadlockRetryAsync<IReadOnlyList<JobFailureGroup>>(
            async (dbContext, ct) =>
            {
                // A run's failure time is when its last execution ended; UpdatedAt stands in for a row stored without it.
                if (kind == JobRunKind.TimeJob)
                {
                    return await _TimeJobRuns(dbContext, actionable)
                        .GroupBy(x => new { x.Function, x.FailureFingerprint })
                        .Select(group => new JobFailureGroup
                        {
                            Function = group.Key.Function,
                            FailureFingerprint = group.Key.FailureFingerprint,
                            Count = group.Count(),
                            FirstFailedAt = group.Min(x => x.ExecutedAt ?? x.UpdatedAt),
                            LastFailedAt = group.Max(x => x.ExecutedAt ?? x.UpdatedAt),
                            RecentCount = group.Count(x => (x.ExecutedAt ?? x.UpdatedAt) >= recentSince),
                        })
                        .ToArrayAsync(ct)
                        .ConfigureAwait(false);
                }

                return await _OccurrenceRuns(dbContext, actionable)
                    .GroupBy(x => new { x.Function, x.FailureFingerprint })
                    .Select(group => new JobFailureGroup
                    {
                        Function = group.Key.Function,
                        FailureFingerprint = group.Key.FailureFingerprint,
                        Count = group.Count(),
                        FirstFailedAt = group.Min(x => x.ExecutedAt ?? x.UpdatedAt),
                        LastFailedAt = group.Max(x => x.ExecutedAt ?? x.UpdatedAt),
                        RecentCount = group.Count(x => (x.ExecutedAt ?? x.UpdatedAt) >= recentSince),
                    })
                    .ToArrayAsync(ct)
                    .ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    public async Task<IReadOnlyList<JobOperationTarget>> ReadJobOperationTargetsAsync(
        JobRunKind kind,
        JobOperationScope scope,
        Guid? afterId,
        int maxCount,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(scope);
        Argument.IsPositive(maxCount);

        if (scope.Query.CorrelationId is { } correlationId)
        {
            return await _ReadConfirmedTargetsAsync(kind, scope, correlationId, afterId, maxCount, cancellationToken)
                .ConfigureAwait(false);
        }

        var targets = await _ReadTargetBatchAsync(kind, scope, afterId, maxCount, cancellationToken)
            .ConfigureAwait(false);

        return [.. targets.Select(static x => x.Target)];
    }

    private Task<IReadOnlyList<ScopedTarget>> _ReadTargetBatchAsync(
        JobRunKind kind,
        JobOperationScope scope,
        Guid? afterId,
        int maxCount,
        CancellationToken cancellationToken
    )
    {
        var hasPosition = afterId is not null;
        var position = afterId ?? Guid.Empty;

        return ExecuteReadWithDeadlockRetryAsync<IReadOnlyList<ScopedTarget>>(
            async (dbContext, ct) =>
            {
                if (kind == JobRunKind.TimeJob)
                {
                    var timeJobs = _TimeJobScope(dbContext, scope);

                    if (hasPosition)
                    {
                        timeJobs = timeJobs.Where(x => x.Id.CompareTo(position) > 0);
                    }

                    return await timeJobs
                        .OrderBy(x => x.Id)
                        .Take(maxCount)
                        .Select(x => new ScopedTarget
                        {
                            Kind = JobRunKind.TimeJob,
                            Id = x.Id,
                            ChangedAt = x.ChangedAt,
                            CorrelationId = x.CorrelationId,
                        })
                        .ToArrayAsync(ct)
                        .ConfigureAwait(false);
                }

                var occurrences = _OccurrenceScope(dbContext, scope);

                if (hasPosition)
                {
                    occurrences = occurrences.Where(x => x.Id.CompareTo(position) > 0);
                }

                return await occurrences
                    .OrderBy(x => x.Id)
                    .Take(maxCount)
                    .Select(x => new ScopedTarget
                    {
                        Kind = JobRunKind.CronJobOccurrence,
                        Id = x.Id,
                        ChangedAt = x.ChangedAt,
                        CorrelationId = x.CorrelationId,
                    })
                    .ToArrayAsync(ct)
                    .ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    // The scope's correlation filter compares with ==, so a case-insensitive collation answers a superset, and an
    // Operation applied to it would reach runs the operator never filtered to. Read by identifier until maxCount
    // confirmed targets are held or the scope runs out.
    private async Task<IReadOnlyList<JobOperationTarget>> _ReadConfirmedTargetsAsync(
        JobRunKind kind,
        JobOperationScope scope,
        string correlationId,
        Guid? afterId,
        int maxCount,
        CancellationToken cancellationToken
    )
    {
        var batchSize = Math.Max(maxCount, _CorrelationBatchSize);
        var confirmed = new List<JobOperationTarget>(Math.Min(maxCount, batchSize));
        var position = afterId;

        while (true)
        {
            var batch = await _ReadTargetBatchAsync(kind, scope, position, batchSize, cancellationToken)
                .ConfigureAwait(false);

            foreach (var row in batch)
            {
                if (!string.Equals(row.CorrelationId, correlationId, StringComparison.Ordinal))
                {
                    continue;
                }

                confirmed.Add(row.Target);

                if (confirmed.Count == maxCount)
                {
                    return confirmed;
                }
            }

            if (batch.Count < batchSize)
            {
                return confirmed;
            }

            position = batch[^1].Id;
        }
    }

    public async Task<int> CountJobOperationTargetsAsync(
        JobRunKind kind,
        JobOperationScope scope,
        int limit,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(scope);

        if (limit <= 0)
        {
            return 0;
        }

        if (scope.Query.CorrelationId is { } correlationId)
        {
            // The store's count would include rows its collation treats as equal, so confirmed targets are counted.
            return (
                await _ReadConfirmedTargetsAsync(kind, scope, correlationId, afterId: null, limit, cancellationToken)
                    .ConfigureAwait(false)
            ).Count;
        }

        return await ExecuteReadWithDeadlockRetryAsync(
                (dbContext, ct) =>
                    kind == JobRunKind.TimeJob
                        ? _TimeJobScope(dbContext, scope).Take(limit).CountAsync(ct)
                        : _OccurrenceScope(dbContext, scope).Take(limit).CountAsync(ct),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public Task<JobRunWindowFigures> CountJobRunWindowAsync(
        JobRunKind kind,
        DateTimeOffset from,
        DateTimeOffset to,
        TimeSpan lateAfter,
        CancellationToken cancellationToken = default
    )
    {
        // Normalize to UTC so subtracting lateAfter near DateTimeOffset.MinValue cannot underflow a negative-offset
        // local DateTime. A run with StartedAt < to can only exceed ScheduledAt + lateAfter when ScheduledAt < to - lateAfter.
        var toUtc = to.ToUniversalTime();
        var canHaveLate = lateAfter >= TimeSpan.Zero && lateAfter < toUtc - DateTimeOffset.MinValue;
        var latestDue = canHaveLate ? toUtc - lateAfter : DateTimeOffset.MinValue;

        return ExecuteReadWithDeadlockRetryAsync(
            async (dbContext, ct) =>
            {
                if (kind == JobRunKind.TimeJob)
                {
                    var jobs = dbContext.Set<TTimeJob>().AsNoTracking().WhereVisibleTimeJob();
                    var finished = jobs.Where(x => x.ExecutedAt >= from && x.ExecutedAt < to);
                    var succeeded = await finished
                        .CountAsync(x => x.Status == JobStatus.Succeeded || x.Status == JobStatus.DueDone, ct)
                        .ConfigureAwait(false);
                    var failed = await finished.CountAsync(x => x.Status == JobStatus.Failed, ct).ConfigureAwait(false);
                    var late = 0;

                    if (canHaveLate && JobsAttemptLedger.IsMapped<TimeJobAttemptEntity>(dbContext))
                    {
                        var attempts = dbContext.Set<TimeJobAttemptEntity>();
                        var started = jobs.Where(x => x.ScheduledAt != null && x.ScheduledAt < latestDue)
                            .Select(x => new StartedRun
                            {
                                ScheduledAt = x.ScheduledAt!.Value,
                                StartedAt = attempts.Where(a => a.RunId == x.Id).Min(a => a.StartedAt),
                            })
                            .Where(x => x.StartedAt >= from && x.StartedAt < to);
                        late = await _WhereLate(dbContext, started, lateAfter, latestDue)
                            .CountAsync(ct)
                            .ConfigureAwait(false);
                    }

                    return new JobRunWindowFigures(succeeded, failed, late);
                }

                var occurrences = dbContext.Set<CronJobOccurrenceEntity<TCronJob>>().AsNoTracking();
                var finishedOccurrences = occurrences.Where(x => x.ExecutedAt >= from && x.ExecutedAt < to);
                var occurrencesSucceeded = await finishedOccurrences
                    .CountAsync(x => x.Status == JobStatus.Succeeded || x.Status == JobStatus.DueDone, ct)
                    .ConfigureAwait(false);
                var occurrencesFailed = await finishedOccurrences
                    .CountAsync(x => x.Status == JobStatus.Failed, ct)
                    .ConfigureAwait(false);
                var occurrencesLate = 0;

                if (canHaveLate && JobsAttemptLedger.IsMapped<CronJobOccurrenceAttemptEntity>(dbContext))
                {
                    var attempts = dbContext.Set<CronJobOccurrenceAttemptEntity>();
                    var started = occurrences
                        .Where(x => x.ScheduledAt < latestDue)
                        .Select(x => new StartedRun
                        {
                            ScheduledAt = x.ScheduledAt,
                            StartedAt = attempts.Where(a => a.RunId == x.Id).Min(a => a.StartedAt),
                        })
                        .Where(x => x.StartedAt >= from && x.StartedAt < to);
                    occurrencesLate = await _WhereLate(dbContext, started, lateAfter, latestDue)
                        .CountAsync(ct)
                        .ConfigureAwait(false);
                }

                return new JobRunWindowFigures(occurrencesSucceeded, occurrencesFailed, occurrencesLate);
            },
            cancellationToken
        );
    }

    /// <summary>
    /// Keeps the runs that started more than <paramref name="lateAfter"/> after they were due. Splits large offsets
    /// into days, whole seconds, and milliseconds so SQL Server's 32-bit <c>DATEADD</c> never truncates fractional
    /// seconds or overflows, and guards the addition with a <c>CASE</c> on <paramref name="latestDue"/> so SQL Server
    /// cannot evaluate <c>DATEADD</c> on out-of-range rows before applying the <c>WHERE</c> filter.
    /// </summary>
    private static IQueryable<StartedRun> _WhereLate(
        TDbContext dbContext,
        IQueryable<StartedRun> runs,
        TimeSpan lateAfter,
        DateTimeOffset latestDue
    )
    {
        if (lateAfter == TimeSpan.Zero)
        {
            return runs.Where(x => x.StartedAt > x.ScheduledAt);
        }

        var days = lateAfter.Days;
        var subDayTicks = lateAfter.Ticks % TimeSpan.TicksPerDay;

        if (dbContext.Database.ProviderName is JobsSqlDialects.Sqlite)
        {
            var subDaySeconds = (double)subDayTicks / TimeSpan.TicksPerSecond;
            return days == 0
                ? runs.Where(x =>
                    x.ScheduledAt < latestDue
                    && (DateTime?)(object?)x.StartedAt > ((DateTime)(object)x.ScheduledAt).AddSeconds(subDaySeconds)
                )
                : runs.Where(x =>
                    x.ScheduledAt < latestDue
                    && (DateTime?)(object?)x.StartedAt
                        > ((DateTime)(object)x.ScheduledAt).AddDays(days).AddSeconds(subDaySeconds)
                );
        }

        var row = Expression.Parameter(typeof(StartedRun), "x");
        var scheduledAt = Expression.Property(row, nameof(StartedRun.ScheduledAt));
        var startedAt = Expression.Property(row, nameof(StartedRun.StartedAt));

        Expression threshold = scheduledAt;
        if (days != 0)
        {
            threshold = Expression.Call(
                threshold,
                typeof(DateTimeOffset).GetMethod(nameof(DateTimeOffset.AddDays), [typeof(double)])!,
                _Parameter((double)days)
            );
        }

        if (dbContext.Database.ProviderName is JobsSqlDialects.PostgreSql)
        {
            // PostgreSQL translates AddSeconds(double) to exact fractional intervals, keeping microsecond precision.
            if (subDayTicks != 0)
            {
                threshold = Expression.Call(
                    threshold,
                    typeof(DateTimeOffset).GetMethod(nameof(DateTimeOffset.AddSeconds), [typeof(double)])!,
                    _Parameter((double)subDayTicks / TimeSpan.TicksPerSecond)
                );
            }
        }
        else
        {
            var wholeSeconds = (int)(subDayTicks / TimeSpan.TicksPerSecond);
            var milliseconds = (int)(subDayTicks % TimeSpan.TicksPerSecond / TimeSpan.TicksPerMillisecond);

            if (wholeSeconds != 0)
            {
                threshold = Expression.Call(
                    threshold,
                    typeof(DateTimeOffset).GetMethod(nameof(DateTimeOffset.AddSeconds), [typeof(double)])!,
                    _Parameter((double)wholeSeconds)
                );
            }

            if (milliseconds != 0)
            {
                threshold = Expression.Call(
                    threshold,
                    typeof(DateTimeOffset).GetMethod(nameof(DateTimeOffset.AddMilliseconds), [typeof(double)])!,
                    _Parameter((double)milliseconds)
                );
            }
        }

        var inBounds = Expression.LessThan(scheduledAt, _Parameter(latestDue));
        var guardedThreshold = Expression.Condition(inBounds, threshold, scheduledAt);
        var isLate = Expression.GreaterThan(startedAt, Expression.Convert(guardedThreshold, typeof(DateTimeOffset?)));
        var predicate = Expression.Lambda<Func<StartedRun, bool>>(Expression.AndAlso(inBounds, isLate), row);

        return runs.Where(predicate);
    }

    public Task<IReadOnlyList<JobFunctionStats>> ReadJobFunctionStatsRowsAsync(
        JobRunKind kind,
        DateTimeOffset since,
        CancellationToken cancellationToken = default
    )
    {
        return ExecuteReadWithDeadlockRetryAsync<IReadOnlyList<JobFunctionStats>>(
            async (dbContext, ct) =>
            {
                if (kind == JobRunKind.TimeJob)
                {
                    return await dbContext
                        .Set<TTimeJob>()
                        .AsNoTracking()
                        .WhereVisibleTimeJob()
                        .GroupBy(x => x.Function)
                        .Select(group => new JobFunctionStats
                        {
                            Function = group.Key,
                            Succeeded = group.Count(x =>
                                x.ExecutedAt >= since
                                && (x.Status == JobStatus.Succeeded || x.Status == JobStatus.DueDone)
                            ),
                            Failed = group.Count(x => x.ExecutedAt >= since && x.Status == JobStatus.Failed),
                            Running = group.Count(x => x.Status == JobStatus.InProgress),
                            Waiting = group.Count(x => x.Status == JobStatus.Idle || x.Status == JobStatus.Queued),
                            LastExecutedAt = group.Max(x => x.ExecutedAt),
                        })
                        .ToArrayAsync(ct)
                        .ConfigureAwait(false);
                }

                return await dbContext
                    .Set<CronJobOccurrenceEntity<TCronJob>>()
                    .AsNoTracking()
                    .GroupBy(x => x.Function)
                    .Select(group => new JobFunctionStats
                    {
                        Function = group.Key,
                        Succeeded = group.Count(x =>
                            x.ExecutedAt >= since && (x.Status == JobStatus.Succeeded || x.Status == JobStatus.DueDone)
                        ),
                        Failed = group.Count(x => x.ExecutedAt >= since && x.Status == JobStatus.Failed),
                        Running = group.Count(x => x.Status == JobStatus.InProgress),
                        Waiting = group.Count(x => x.Status == JobStatus.Idle || x.Status == JobStatus.Queued),
                        LastExecutedAt = group.Max(x => x.ExecutedAt),
                    })
                    .ToArrayAsync(ct)
                    .ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    public Task<IReadOnlyList<CronJobLastRun>> ReadCronJobLastRunRowsAsync(
        CancellationToken cancellationToken = default
    )
    {
        return ExecuteReadWithDeadlockRetryAsync<IReadOnlyList<CronJobLastRun>>(
            async (dbContext, ct) =>
            {
                var occurrences = dbContext.Set<CronJobOccurrenceEntity<TCronJob>>().AsNoTracking();

                // One query: each cron job takes the first of its started or ended occurrences in the run list's
                // descending order, scheduled time and then identifier, so a cron job with none yields no row.
                return await dbContext
                    .Set<TCronJob>()
                    .AsNoTracking()
                    .SelectMany(cronJob =>
                        occurrences
                            .Where(x =>
                                x.CronJobId == cronJob.Id && x.Status != JobStatus.Idle && x.Status != JobStatus.Queued
                            )
                            .OrderByDescending(x => x.ScheduledAt)
                            .ThenByDescending(x => x.Id)
                            .Take(1)
                    )
                    .Select(x => new CronJobLastRun
                    {
                        CronJobId = x.CronJobId,
                        OccurrenceId = x.Id,
                        Status = x.Status,
                        ExecutedAt = x.ExecutedAt,
                    })
                    .ToArrayAsync(ct)
                    .ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    private static IQueryable<TTimeJob> _TimeJobRuns(TDbContext dbContext, JobRunQuery query)
    {
        var jobs = dbContext.Set<TTimeJob>();
        var rows = jobs.AsNoTracking().WhereVisibleTimeJob();

        if (!query.IncludesTimeJobs)
        {
            return rows.Where(_ => false);
        }

        if (query.Functions is { Count: > 0 } functions)
        {
            var names = functions.ToArray();
            rows = rows.Where(x => names.Contains(x.Function));
        }

        if (query.Statuses is { Count: > 0 } statuses)
        {
            // Literals, because SQL Server uses the filtered (Status, ScheduledAt) index only for values it can read.
            var values = statuses.ToArray();
            rows = rows.Where(x => EF.Constant(values).Contains(x.Status));
        }

        if (query.ScheduledFrom is { } from)
        {
            rows = rows.Where(x => x.ScheduledAt >= from);
        }

        if (query.ScheduledBefore is { } before)
        {
            rows = rows.Where(x => x.ScheduledAt < before);
        }

        if (query.CorrelationId is { } correlationId)
        {
            rows = rows.Where(x => x.CorrelationId == correlationId);
        }

        if (query.FailureFingerprint is { } fingerprint)
        {
            rows = rows.Where(x => x.FailureFingerprint == fingerprint);
        }

        if (_TextPattern(query) is { } pattern)
        {
#pragma warning disable MA0011 // False positive: ToLower runs in the store as LOWER, where no .NET culture applies.
            rows = rows.Where(x =>
                EF.Functions.Like(x.Function.ToLower(), pattern, SqlLikePattern.EscapeCharacter)
                || EF.Functions.Like(x.Id.ToString().ToLower(), pattern, SqlLikePattern.EscapeCharacter)
                || (
                    x.BusinessKey != null
                    && EF.Functions.Like(x.BusinessKey.ToLower(), pattern, SqlLikePattern.EscapeCharacter)
                )
                || (
                    x.Description != null
                    && EF.Functions.Like(x.Description.ToLower(), pattern, SqlLikePattern.EscapeCharacter)
                )
            );
#pragma warning restore MA0011
        }

        if (query.ActionableFailuresOnly)
        {
            rows = rows.Where(JobRequeueRules.ActionableTimeJobFailure(jobs));
        }

        return rows;
    }

    private static IQueryable<CronJobOccurrenceEntity<TCronJob>> _OccurrenceRuns(
        TDbContext dbContext,
        JobRunQuery query
    )
    {
        var occurrences = dbContext.Set<CronJobOccurrenceEntity<TCronJob>>();
        var rows = occurrences.AsNoTracking();

        if (!query.IncludesCronJobOccurrences)
        {
            return rows.Where(_ => false);
        }

        if (query.CronJobId is { } cronJobId)
        {
            rows = rows.Where(x => x.CronJobId == cronJobId);
        }

        if (query.Functions is { Count: > 0 } functions)
        {
            var names = functions.ToArray();
            rows = rows.Where(x => names.Contains(x.Function));
        }

        if (query.Statuses is { Count: > 0 } statuses)
        {
            // Literals, because SQL Server uses the filtered (Status, ScheduledAt) index only for values it can read.
            var values = statuses.ToArray();
            rows = rows.Where(x => EF.Constant(values).Contains(x.Status));
        }

        if (query.ScheduledFrom is { } from)
        {
            rows = rows.Where(x => x.ScheduledAt >= from);
        }

        if (query.ScheduledBefore is { } before)
        {
            rows = rows.Where(x => x.ScheduledAt < before);
        }

        if (query.CorrelationId is { } correlationId)
        {
            rows = rows.Where(x => x.CorrelationId == correlationId);
        }

        if (query.FailureFingerprint is { } fingerprint)
        {
            rows = rows.Where(x => x.FailureFingerprint == fingerprint);
        }

        if (_TextPattern(query) is { } pattern)
        {
#pragma warning disable MA0011 // False positive: ToLower runs in the store as LOWER, where no .NET culture applies.
            rows = rows.Where(x =>
                EF.Functions.Like(x.Function.ToLower(), pattern, SqlLikePattern.EscapeCharacter)
                || EF.Functions.Like(x.Id.ToString().ToLower(), pattern, SqlLikePattern.EscapeCharacter)
            );
#pragma warning restore MA0011
        }

        if (query.ActionableFailuresOnly)
        {
            rows = rows.Where(JobRequeueRules.ActionableCronJobOccurrenceFailure(occurrences));
        }

        return rows;
    }

    private static IQueryable<TTimeJob> _TimeJobScope(TDbContext dbContext, JobOperationScope scope)
    {
        var rows = _TimeJobRuns(dbContext, scope.Query);
        var highWater = scope.HighWaterMark;
        var confirmedAt = scope.ConfirmedAt;

        return scope.Kind switch
        {
            JobOperationKind.Requeue => rows.Where(x => x.ChangedAt <= highWater)
                .Where(JobRequeueRules.RequeueableTimeJob(dbContext.Set<TTimeJob>())),
            // A running job keeps advancing its marker as it reports progress, so cancel freezes on creation.
            // Undo jobs are immutable to individual operator cancel/delete commands.
            JobOperationKind.Cancel => rows.Where(x =>
                x.CreatedAt <= confirmedAt
                && (x.Status == JobStatus.Idle || x.Status == JobStatus.Queued || x.Status == JobStatus.InProgress)
                && !x.CancelRequested
                && x.CompensationForStepId == null
            ),
            // Keyed generations are retained, so a delete refuses them. A workflow deletes only through its root once
            // in a final status (never Running, Compensating, or CompensationFailed), and only when both the root and
            // the workflow instance changed at or before the high-water mark.
            JobOperationKind.Delete => _IsWorkflowInstanceMapped(dbContext)
                ? rows.Where(x =>
                    x.ChangedAt <= highWater
                    && x.Status != JobStatus.InProgress
                    && x.BusinessKey == null
                    && x.JoinId == null
                    && x.JoinPolicy == null
                    && x.CompensationForStepId == null
                    && (
                        x.WorkflowId == null
                        || (
                            x.ParentId == null
                            && dbContext
                                .Set<JobWorkflowInstanceEntity>()
                                .Any(instance =>
                                    instance.Id == x.WorkflowId
                                    && (
                                        instance.Status == JobWorkflowStatus.Succeeded
                                        || instance.Status == JobWorkflowStatus.Failed
                                        || instance.Status == JobWorkflowStatus.Cancelled
                                        || instance.Status == JobWorkflowStatus.Compensated
                                        || instance.Status == JobWorkflowStatus.Resolved
                                    )
                                    && instance.ChangedAt <= highWater
                                )
                        )
                    )
                )
                : rows.Where(x =>
                    x.ChangedAt <= highWater
                    && x.Status != JobStatus.InProgress
                    && x.BusinessKey == null
                    && x.JoinId == null
                    && x.JoinPolicy == null
                    && x.CompensationForStepId == null
                    && x.WorkflowId == null
                ),
            _ => throw new ArgumentOutOfRangeException(nameof(scope), scope.Kind, "Unknown operation kind."),
        };
    }

    private static IQueryable<CronJobOccurrenceEntity<TCronJob>> _OccurrenceScope(
        TDbContext dbContext,
        JobOperationScope scope
    )
    {
        var rows = _OccurrenceRuns(dbContext, scope.Query);
        var highWater = scope.HighWaterMark;

        return scope.Kind switch
        {
            JobOperationKind.Requeue => rows.Where(x => x.ChangedAt <= highWater)
                .Where(JobRequeueRules.RequeueableCronJobOccurrence<TCronJob>()),
            // Occurrences take no cancel request.
            JobOperationKind.Cancel => rows.Where(_ => false),
            JobOperationKind.Delete => rows.Where(x => x.ChangedAt <= highWater && x.Status != JobStatus.InProgress),
            _ => throw new ArgumentOutOfRangeException(nameof(scope), scope.Kind, "Unknown operation kind."),
        };
    }

    // The search is literal, so its % and _ are escaped, and case-insensitive on every collation, so both sides are
    // lowered: PostgreSQL's LIKE is case-sensitive, and SQL Server prints identifiers in upper case.
    private static string? _TextPattern(JobRunQuery query)
    {
        return string.IsNullOrEmpty(query.Text) ? null : SqlLikePattern.Contains(query.Text.ToLowerInvariant());
    }

    // Orders one table by the query's sort key and then the identifier, and starts after the cursor's position. The
    // keyset predicate compares the same expression the order sorts on, in the store's own collation and identifier
    // order, so a page boundary never repeats or skips a row. Values reach the store as parameters.
    private static IQueryable<TRow> _Page<TRow>(
        IQueryable<TRow> rows,
        JobRunQuery query,
        JobRunPosition? after,
        Expression<Func<TRow, DateTimeOffset>> scheduledAt,
        Expression<Func<TRow, string>> function,
        Expression<Func<TRow, JobStatus>> status,
        Expression<Func<TRow, Guid>> id
    )
    {
        var row = scheduledAt.Parameters[0];
        var key = query.SortBy switch
        {
            JobRunSortKey.ScheduledAt => scheduledAt.Body,
            JobRunSortKey.Function => _Rebind(function, row),
            JobRunSortKey.Status => _StatusRank(_Rebind(status, row)),
            _ => throw new ArgumentOutOfRangeException(nameof(query), query.SortBy, "Unknown sort key."),
        };
        var idKey = _Rebind(id, row);
        var descending = query.Descending;

        if (after is { } position)
        {
            var value = query.SortBy switch
            {
                JobRunSortKey.ScheduledAt => _Parameter(position.ScheduledAt),
                JobRunSortKey.Function => _Parameter(position.Function),
                _ => _Parameter((int)position.Status),
            };
            var idOrder = Expression.Call(idKey, _GuidCompareTo, _Parameter(position.Id));
            var past = Expression.OrElse(
                _Past(key, value, descending),
                Expression.AndAlso(Expression.Equal(key, value), _PastZero(idOrder, descending))
            );
            rows = rows.Where(Expression.Lambda<Func<TRow, bool>>(past, row));
        }

        return query.SortBy switch
        {
            JobRunSortKey.Function => _Order(rows, Expression.Lambda<Func<TRow, string>>(key, row), id, descending),
            JobRunSortKey.Status => _Order(rows, Expression.Lambda<Func<TRow, int>>(key, row), id, descending),
            _ => _Order(rows, Expression.Lambda<Func<TRow, DateTimeOffset>>(key, row), id, descending),
        };
    }

    private static IQueryable<TRow> _Order<TRow, TKey>(
        IQueryable<TRow> rows,
        Expression<Func<TRow, TKey>> key,
        Expression<Func<TRow, Guid>> id,
        bool descending
    )
    {
        return descending ? rows.OrderByDescending(key).ThenByDescending(id) : rows.OrderBy(key).ThenBy(id);
    }

    // Strings have no > operator in an expression tree. string.Compare against zero translates to a plain column
    // comparison in the store's collation, so the function keyset seeks the (Function, Id) index.
    private static BinaryExpression _Past(Expression key, Expression value, bool descending)
    {
        return key.Type == typeof(string) ? _PastZero(Expression.Call(_StringCompare, key, value), descending)
            : descending ? Expression.LessThan(key, value)
            : Expression.GreaterThan(key, value);
    }

    private static BinaryExpression _PastZero(Expression order, bool descending)
    {
        var zero = Expression.Constant(0);

        return descending ? Expression.LessThan(order, zero) : Expression.GreaterThan(order, zero);
    }

    // Status is stored by name, so the column's own order is alphabetical; a CASE over the values sorts it in the
    // lifecycle order the in-memory store and the merge use, on every provider alike.
    private static Expression _StatusRank(Expression status)
    {
        var asInt = Expression.Convert(status, typeof(int));
        Expression rank = Expression.Constant(-1);

        foreach (var value in Enum.GetValues<JobStatus>().Reverse())
        {
            var number = Expression.Constant((int)value);
            rank = Expression.Condition(Expression.Equal(asInt, number), number, rank);
        }

        return rank;
    }

    private static Expression _Rebind(LambdaExpression lambda, ParameterExpression row)
    {
        return ReplacingExpressionVisitor.Replace(lambda.Parameters[0], row, lambda.Body);
    }

    // A member of a captured object, which the store sends as a parameter, so one query plan serves every page.
    private static MemberExpression _Parameter<TValue>(TValue value)
    {
        return Expression.Field(Expression.Constant(new StrongBox<TValue>(value)), nameof(StrongBox<>.Value));
    }

    private static IQueryable<JobRunSummary> _ProjectTimeJobs(IQueryable<TTimeJob> rows)
    {
        return rows.Select(x => new JobRunSummary
        {
            Kind = JobRunKind.TimeJob,
            Id = x.Id,
            Function = x.Function,
            ContractVersion = x.ContractVersion,
            Status = x.Status,
            ScheduledAt = x.ScheduledAt,
            CreatedAt = x.CreatedAt,
            ChangedAt = x.ChangedAt,
            ExecutedAt = x.ExecutedAt,
            ElapsedMilliseconds = x.ElapsedMilliseconds,
            RetryCount = x.RetryCount,
            OwnerId = x.Lease.Holder,
            IsLeased = x.Lease.State == RowLeaseState.Active,
            ExceptionMessage = x.ExceptionMessage,
            FailureFingerprint = x.FailureFingerprint,
            SkippedReason = x.SkippedReason,
            ProgressPercent = x.ProgressPercent,
            ProgressMessage = x.ProgressMessage,
            ProgressUpdatedAt = x.ProgressUpdatedAt,
            Retries = x.Retries,
            RetryDelays = x.RetryDelays,
            CorrelationId = x.CorrelationId,
            CausationId = x.CausationId,
            TraceParent = x.TraceParent,
            TenantId = x.TenantId,
            Culture = x.Culture,
            UICulture = x.UICulture,
            Description = x.Description,
            ParentId = x.ParentId,
            WorkflowId = x.WorkflowId,
            JoinId = x.JoinId,
            JoinPolicy = x.JoinPolicy,
            DecisionPath = x.DecisionPath,
            SelectedDecisionPath = x.SelectedDecisionPath,
            SignalName = x.SignalName,
            SignalOccurrence = x.SignalOccurrence,
            WaitTimeoutTicks = x.WaitTimeoutTicks,
            WaitArmedAt = x.WaitArmedAt,
            CompensationForStepId = x.CompensationForStepId,
            CompensationOrdinal = x.CompensationOrdinal,
            CompensationRound = x.CompensationRound,
            BusinessKey = x.BusinessKey,
            CancelRequested = x.CancelRequested,
        });
    }

    private static IQueryable<JobRunSummary> _ProjectOccurrences(IQueryable<CronJobOccurrenceEntity<TCronJob>> rows)
    {
        return rows.Select(x => new JobRunSummary
        {
            Kind = JobRunKind.CronJobOccurrence,
            Id = x.Id,
            Function = x.Function,
            ContractVersion = x.ContractVersion,
            Status = x.Status,
            ScheduledAt = x.ScheduledAt,
            CreatedAt = x.CreatedAt,
            ChangedAt = x.ChangedAt,
            ExecutedAt = x.ExecutedAt,
            ElapsedMilliseconds = x.ElapsedMilliseconds,
            RetryCount = x.RetryCount,
            OwnerId = x.Lease.Holder,
            IsLeased = x.Lease.State == RowLeaseState.Active,
            ExceptionMessage = x.ExceptionMessage,
            FailureFingerprint = x.FailureFingerprint,
            SkippedReason = x.SkippedReason,
            ProgressPercent = x.ProgressPercent,
            ProgressMessage = x.ProgressMessage,
            ProgressUpdatedAt = x.ProgressUpdatedAt,
            // An occurrence retries on its cron job's settings; it stores none of its own.
            Retries = x.CronJob.Retries,
            RetryDelays = x.CronJob.RetryDelays,
            CorrelationId = x.CorrelationId,
            CausationId = x.CausationId,
            TraceParent = x.TraceParent,
            TenantId = x.TenantId,
            Culture = x.Culture,
            UICulture = x.UICulture,
            CronJobId = x.CronJobId,
        });
    }

    public Task<IReadOnlyList<JobRunBucket>> CountJobRunBucketRowsAsync(
        JobRunKind kind,
        JobRunQuery query,
        IReadOnlyList<DateTimeOffset> boundaries,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(query);
        Argument.IsNotNull(boundaries);

        if (boundaries.Count < 2)
        {
            throw new ArgumentException("A bucketed count needs at least two edges.", nameof(boundaries));
        }

        var edges = boundaries.ToArray();
        for (var index = 1; index < edges.Length; index++)
        {
            if (edges[index] <= edges[index - 1])
            {
                throw new ArgumentException("The bucket edges must be strictly ascending.", nameof(boundaries));
            }
        }

        return ExecuteReadWithDeadlockRetryAsync<IReadOnlyList<JobRunBucket>>(
            async (dbContext, ct) =>
            {
                var rows =
                    kind == JobRunKind.TimeJob
                        ? await _CountBucketsAsync(
                                _TimeJobRuns(dbContext, query),
                                static x => x.ScheduledAt,
                                static x => x.Status,
                                static x => x.CorrelationId,
                                query.CorrelationId,
                                edges,
                                ct
                            )
                            .ConfigureAwait(false)
                        : await _CountBucketsAsync(
                                _OccurrenceRuns(dbContext, query),
                                static x => (DateTimeOffset?)x.ScheduledAt,
                                static x => x.Status,
                                static x => x.CorrelationId,
                                query.CorrelationId,
                                edges,
                                ct
                            )
                            .ConfigureAwait(false);

                var counts = new Dictionary<JobStatus, int>[edges.Length - 1];

                for (var index = 0; index < counts.Length; index++)
                {
                    counts[index] = [];
                }

                foreach (var row in rows)
                {
                    counts[row.Bucket][row.Status] = row.Count;
                }

                return
                [
                    .. counts.Select(
                        (bucket, index) =>
                            new JobRunBucket
                            {
                                Start = edges[index],
                                End = edges[index + 1],
                                Counts = bucket,
                            }
                    ),
                ];
            },
            cancellationToken
        );
    }

    public Task<IReadOnlyDictionary<string, int>> CountInProgressJobRunRowsByOwnerAsync(
        JobRunKind kind,
        CancellationToken cancellationToken = default
    )
    {
        return ExecuteReadWithDeadlockRetryAsync<IReadOnlyDictionary<string, int>>(
            async (dbContext, ct) =>
            {
                var rows =
                    kind == JobRunKind.TimeJob
                        ? await dbContext
                            .Set<TTimeJob>()
                            .AsNoTracking()
                            .WhereVisibleTimeJob()
                            .Where(x => x.Status == JobStatus.InProgress && x.Lease.Holder != null)
                            .GroupBy(x => x.Lease.Holder!)
                            .Select(group => new OwnerCount { Owner = group.Key, Count = group.Count() })
                            .ToArrayAsync(ct)
                            .ConfigureAwait(false)
                        : await dbContext
                            .Set<CronJobOccurrenceEntity<TCronJob>>()
                            .AsNoTracking()
                            .Where(x => x.Status == JobStatus.InProgress && x.Lease.Holder != null)
                            .GroupBy(x => x.Lease.Holder!)
                            .Select(group => new OwnerCount { Owner = group.Key, Count = group.Count() })
                            .ToArrayAsync(ct)
                            .ConfigureAwait(false);

                return rows.ToDictionary(static row => row.Owner, static row => row.Count, StringComparer.Ordinal);
            },
            cancellationToken
        );
    }

    // One grouped read per table: each row's bucket is a CASE over the edges, computed in an inner projection so the
    // store groups by the projected column instead of repeating the parameterized expression in GROUP BY.
    private static async Task<BucketCount[]> _CountBucketsAsync<TRow>(
        IQueryable<TRow> rows,
        Expression<Func<TRow, DateTimeOffset?>> scheduledAt,
        Expression<Func<TRow, JobStatus>> status,
        Expression<Func<TRow, string?>> correlationId,
        string? exactCorrelationId,
        DateTimeOffset[] edges,
        CancellationToken cancellationToken
    )
    {
        var row = Expression.Parameter(typeof(TRow), "x");
        var at = _Rebind(scheduledAt, row);
        var inRange = Expression.Lambda<Func<TRow, bool>>(
            Expression.AndAlso(
                Expression.GreaterThanOrEqual(at, _Parameter<DateTimeOffset?>(edges[0])),
                Expression.LessThan(at, _Parameter<DateTimeOffset?>(edges[^1]))
            ),
            row
        );

        Expression bucket = Expression.Constant(edges.Length - 2);

        for (var index = edges.Length - 2; index >= 1; index--)
        {
            bucket = Expression.Condition(
                Expression.LessThan(at, _Parameter<DateTimeOffset?>(edges[index])),
                Expression.Constant(index - 1),
                bucket
            );
        }

        var bindings = new List<MemberBinding>
        {
            Expression.Bind(
                typeof(BucketedRun).GetProperty(
                    nameof(BucketedRun.Bucket),
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
                )!,
                bucket
            ),
            Expression.Bind(
                typeof(BucketedRun).GetProperty(
                    nameof(BucketedRun.Status),
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
                )!,
                _Rebind(status, row)
            ),
        };

        if (exactCorrelationId is not null)
        {
            bindings.Add(
                Expression.Bind(
                    typeof(BucketedRun).GetProperty(
                        nameof(BucketedRun.CorrelationId),
                        BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
                    )!,
                    _Rebind(correlationId, row)
                )
            );
        }

        var bucketed = Expression.Lambda<Func<TRow, BucketedRun>>(
            Expression.MemberInit(Expression.New(typeof(BucketedRun)), bindings),
            row
        );

        if (exactCorrelationId is not null)
        {
            // The correlation filter compares with ==, so a collation that ignores case answers a superset. Its runs
            // are read with their correlation id and grouped here, after the ordinal confirmation.
            var candidates = await rows.Where(inRange)
                .Select(bucketed)
                .ToArrayAsync(cancellationToken)
                .ConfigureAwait(false);

            return
            [
                .. candidates
                    .Where(x => string.Equals(x.CorrelationId, exactCorrelationId, StringComparison.Ordinal))
                    .GroupBy(x => (x.Bucket, x.Status))
                    .Select(group => new BucketCount
                    {
                        Bucket = group.Key.Bucket,
                        Status = group.Key.Status,
                        Count = group.Count(),
                    }),
            ];
        }

        return await rows.Where(inRange)
            .Select(bucketed)
            .GroupBy(x => new { x.Bucket, x.Status })
            .Select(group => new BucketCount
            {
                Bucket = group.Key.Bucket,
                Status = group.Key.Status,
                Count = group.Count(),
            })
            .ToArrayAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private sealed class StartedRun
    {
        public DateTimeOffset ScheduledAt { get; init; }

        public DateTimeOffset? StartedAt { get; init; }
    }

    private sealed class BucketedRun
    {
        public int Bucket { get; init; }

        public JobStatus Status { get; init; }

        // Read only when the query filters on a correlation id, so the store's superset can be confirmed in code.
        public string? CorrelationId { get; init; }
    }

    private sealed class ScopedTarget
    {
        public JobRunKind Kind { get; init; }

        public Guid Id { get; init; }

        public DateTimeOffset ChangedAt { get; init; }

        public string? CorrelationId { get; init; }

        public JobOperationTarget Target => new(Kind, Id, ChangedAt);
    }

    private sealed class BucketCount
    {
        public int Bucket { get; init; }

        public JobStatus Status { get; init; }

        public int Count { get; init; }
    }

    private sealed class OwnerCount
    {
        public required string Owner { get; init; }

        public int Count { get; init; }
    }
}
