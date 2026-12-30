// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using System.Data.Common;
using System.Globalization;
using System.Linq.Expressions;
using Headless.Checks;
using Headless.Fencing;
using Headless.Jobs.Internal;
using Headless.Sql;

namespace Headless.Jobs;

/// <summary>
/// Dashboard reads and Operation scope reads. A list or a figure never waits on an open transaction, so on SQL Server
/// it skips a row another writer holds. A read that answers about a named run waits instead, because a skipped row reads
/// as a run that does not exist. So does an Operation scope read: it pages by identifier, so a skipped row would drop
/// out of the Operation.
/// </summary>
internal sealed partial class RelationalJobPersistenceProvider
{
    private static readonly string _DashboardFinalWorkflowStatuses = string.Join(
        ", ",
        Enum.GetValues<JobWorkflowStatus>().Where(static status => status.IsFinal()).Select(_Literal)
    );

    private static readonly string _DashboardUndoneStatuses =
        $"{_Literal(JobStatus.Failed)}, {_Literal(JobStatus.Cancelled)}, {_Literal(JobStatus.Skipped)}";

    private static readonly string _DashboardLiveStatuses =
        $"{_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)}, {_Literal(JobStatus.InProgress)}";

    #region Time job trees

    public Task<TimeJobEntity[]> GetTimeJobsAsync(
        Expression<Func<TimeJobEntity, bool>>? predicate,
        CancellationToken cancellationToken = default
    )
    {
        var matches = predicate?.Compile();

        return _runner.ReadAsync(
            "jobs.get-time-job-trees",
            async (session, ct) =>
            {
                // Callers act on the rows this returns, so a row an open write holds is waited for, not left out.
                var roots = await _DashboardReadRootsAsync(session, limit: null, offset: 0, withoutWaiting: false, ct)
                    .ConfigureAwait(false);
                await _DashboardAttachDescendantsAsync(session, roots, withoutWaiting: false, ct).ConfigureAwait(false);

                TimeJobEntity[] trees = matches is null ? [.. roots] : [.. roots.Where(matches)];

                return trees;
            },
            cancellationToken
        );
    }

    public Task<PaginationResult<TimeJobEntity>> GetTimeJobsPaginatedAsync(
        Expression<Func<TimeJobEntity, bool>>? predicate,
        int pageNumber,
        int pageSize,
        CancellationToken cancellationToken = default
    )
    {
        pageNumber = Math.Max(1, pageNumber);
        pageSize = Math.Clamp(pageSize, 1, 1000);
        var offset = (long)(pageNumber - 1) * pageSize;
        var matches = predicate?.Compile();

        return _runner.ReadAsync(
            "jobs.get-time-job-tree-page",
            async (session, ct) =>
            {
                TimeJobEntity[] items;
                int total;

                if (matches is not null)
                {
                    // Without a query translator the predicate runs in the host, over every tree.
                    var roots = await _DashboardReadRootsAsync(
                            session,
                            limit: null,
                            offset: 0,
                            withoutWaiting: true,
                            ct
                        )
                        .ConfigureAwait(false);
                    await _DashboardAttachDescendantsAsync(session, roots, withoutWaiting: true, ct)
                        .ConfigureAwait(false);
                    var selected = roots.Where(matches).ToList();
                    total = selected.Count;
                    items = [.. selected.Skip((int)Math.Min(offset, int.MaxValue)).Take(pageSize)];
                }
                else
                {
                    var table = Tables.TimeJobs;

                    await using (
                        var count = session.Command(
                            $"SELECT COUNT(*) FROM {_DashboardSource(table, "r", withoutWaiting: true)} "
                                + $"WHERE {_DashboardRoot()}"
                        )
                    )
                    {
                        total = await count
                            .ReadFirstAsync(static reader => _DashboardInt(reader, 0), ct)
                            .ConfigureAwait(false);
                    }

                    var page =
                        offset >= total
                            ? []
                            : await _DashboardReadRootsAsync(session, pageSize, (int)offset, withoutWaiting: true, ct)
                                .ConfigureAwait(false);
                    await _DashboardAttachDescendantsAsync(session, page, withoutWaiting: true, ct)
                        .ConfigureAwait(false);
                    items = [.. page];
                }

                return new PaginationResult<TimeJobEntity>
                {
                    Items = items,
                    TotalCount = total,
                    PageNumber = pageNumber,
                    PageSize = pageSize,
                };
            },
            cancellationToken
        );
    }

    private string _DashboardRoot()
    {
        var table = Tables.TimeJobs;

        return $"r.{table.ParentId} IS NULL AND r.{table.Function} <> '{JobContract.WorkflowCompletionFunction}'";
    }

    private async Task<List<TimeJobEntity>> _DashboardReadRootsAsync(
        JobsSession session,
        int? limit,
        int offset,
        bool withoutWaiting,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var page = limit is null ? "" : $" {Dialect.Limit("dashLimit", "dashOffset")}";
        await using var command = session.Command(
            $"SELECT {table.ColumnsOf("r")} FROM {_DashboardSource(table, "r", withoutWaiting)} "
                + $"WHERE {_DashboardRoot()} ORDER BY r.{table.ScheduledAt} DESC, r.{table.Id} DESC{page}"
        );

        if (limit is { } size)
        {
            command.Int32("dashLimit", size).Int32("dashOffset", offset);
        }

        return await command.ReadAsync(JobsRows.TimeJob, cancellationToken).ConfigureAwait(false);
    }

    // A tree is read two levels deep, the depth the dashboard shows.
    private async Task _DashboardAttachDescendantsAsync(
        JobsSession session,
        List<TimeJobEntity> roots,
        bool withoutWaiting,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;
        var level = roots;

        for (var depth = 0; depth < 2 && level.Count > 0; depth++)
        {
            var parents = level.ToDictionary(x => x.Id);
            var next = new List<TimeJobEntity>();

            foreach (var chunk in parents.Keys.Chunk(_IdChunkSize))
            {
                await using var command = session.Command(
                    $"SELECT {table.ColumnsOf("r")} FROM {_DashboardSource(table, "r", withoutWaiting)} "
                        + $"WHERE {Dialect.InList($"r.{table.ParentId}", "ids", SqlColumnType.Guid)}"
                );
                var children = await command
                    .Ids("ids", chunk)
                    .ReadAsync(JobsRows.TimeJob, cancellationToken)
                    .ConfigureAwait(false);

                foreach (var child in children)
                {
                    var parent = parents[child.ParentId!.Value];
                    child.Parent = parent;
                    parent.Children.Add(child);
                    next.Add(child);
                }
            }

            level = next;
        }
    }

    #endregion

    #region Status counts

    public Task<IList<(JobStatus Status, int Count)>> GetTimeJobStatusCountsAsync(
        CancellationToken cancellationToken = default
    )
    {
        var table = Tables.TimeJobs;

        return _DashboardRecentCountsAsync(
            "jobs.time-job-status-counts",
            $"r.{table.Status}",
            $"{_DashboardSource(table, "r", withoutWaiting: true)} WHERE {_DashboardRoot()}",
            $"r.{table.ScheduledAt}",
            static reader => Enum.Parse<JobStatus>(reader.GetString(0)),
            cancellationToken
        );
    }

    public Task<IList<(JobStatus Status, int Count)>> GetCronOccurrenceStatusCountsAsync(
        CancellationToken cancellationToken = default
    )
    {
        var table = Tables.CronJobOccurrences;

        return _DashboardRecentCountsAsync(
            "jobs.cron-occurrence-status-counts",
            $"r.{table.Status}",
            _DashboardSource(table, "r", withoutWaiting: true),
            $"r.{table.ScheduledAt}",
            static reader => Enum.Parse<JobStatus>(reader.GetString(0)),
            cancellationToken
        );
    }

    public Task<IList<(string OwnerId, int Count)>> GetTimeJobLockedOwnerCountsAsync(
        CancellationToken cancellationToken = default
    )
    {
        var table = Tables.TimeJobs;

        return _DashboardRecentCountsAsync(
            "jobs.time-job-owner-counts",
            $"r.{table.LeaseHolder}",
            $"{_DashboardSource(table, "r", withoutWaiting: true)} WHERE {_DashboardRoot()} "
                + $"AND r.{table.LeaseState} = {_ActiveLease} AND r.{table.LeaseHolder} IS NOT NULL",
            $"r.{table.ScheduledAt}",
            static reader => reader.GetString(0),
            cancellationToken
        );
    }

    public Task<IList<(string OwnerId, int Count)>> GetCronOccurrenceLockedOwnerCountsAsync(
        CancellationToken cancellationToken = default
    )
    {
        var table = Tables.CronJobOccurrences;

        return _DashboardRecentCountsAsync(
            "jobs.cron-occurrence-owner-counts",
            $"r.{table.LeaseHolder}",
            $"{_DashboardSource(table, "r", withoutWaiting: true)} "
                + $"WHERE r.{table.LeaseState} = {_ActiveLease} AND r.{table.LeaseHolder} IS NOT NULL",
            $"r.{table.ScheduledAt}",
            static reader => reader.GetString(0),
            cancellationToken
        );
    }

    // Groups come out most recently scheduled first, so merged multi-source counts keep a stable order.
    private Task<IList<(TKey Key, int Count)>> _DashboardRecentCountsAsync<TKey>(
        string operation,
        string key,
        string from,
        string recency,
        Func<DbDataReader, TKey> readKey,
        CancellationToken cancellationToken
    )
    {
        return _runner.ReadAsync<IList<(TKey Key, int Count)>>(
            operation,
            async (session, ct) =>
            {
                await using var command = session.Command(
                    $"SELECT {key}, COUNT(*), MAX({recency}) FROM {from} GROUP BY {key}"
                );
                var rows = await command
                    .ReadAsync(
                        reader =>
                            (
                                Key: readKey(reader),
                                Count: _DashboardInt(reader, 1),
                                LastSeen: reader.IsDBNull(2)
                                    ? DateTimeOffset.MinValue
                                    : reader.GetFieldValue<DateTimeOffset>(2)
                            ),
                        ct
                    )
                    .ConfigureAwait(false);

                return [.. rows.OrderByDescending(x => x.LastSeen).Select(x => (x.Key, x.Count))];
            },
            cancellationToken
        );
    }

    public Task<IList<(DateTime Date, JobStatus Status, int Count)>> GetTimeJobDailyStatusCountsAsync(
        DateTime startDate,
        DateTime endDate,
        CancellationToken cancellationToken = default
    )
    {
        var table = Tables.TimeJobs;
        var filter = new JobsDashboardFilter().Where(_DashboardRoot());
        _DashboardWhereDays(filter, $"r.{table.ScheduledAt}", startDate, endDate);

        return _runner.ReadAsync<IList<(DateTime Date, JobStatus Status, int Count)>>(
            "jobs.time-job-daily-counts",
            async (session, ct) =>
                await _DashboardReadDailyAsync(
                        session,
                        _DashboardSource(table, "r", withoutWaiting: true),
                        $"r.{table.ScheduledAt}",
                        $"r.{table.Status}",
                        filter,
                        ct
                    )
                    .ConfigureAwait(false),
            cancellationToken
        );
    }

    public Task<IList<(DateTime Date, JobStatus Status, int Count)>> GetCronOccurrenceDailyStatusCountsAsync(
        DateTime startDate,
        DateTime endDate,
        CancellationToken cancellationToken = default
    )
    {
        return _DashboardOccurrenceDailyAsync(cronJobId: null, startDate, endDate, cancellationToken);
    }

    public Task<IList<(DateTime Date, JobStatus Status, int Count)>> GetCronOccurrenceDailyStatusCountsAsync(
        Guid cronJobId,
        DateTime startDate,
        DateTime endDate,
        CancellationToken cancellationToken = default
    )
    {
        return _DashboardOccurrenceDailyAsync(cronJobId, startDate, endDate, cancellationToken);
    }

    public Task<CronOccurrenceStatusCount[]> GetCronOccurrenceGraphStatusCountsAsync(
        Guid cronJobId,
        DateTime today,
        CancellationToken cancellationToken = default
    )
    {
        var table = Tables.CronJobOccurrences;
        var source = _DashboardSource(table, "r", withoutWaiting: true);
        var day = _DashboardUtcDay($"r.{table.ScheduledAt}");

        return _runner.ReadAsync(
            "jobs.cron-occurrence-graph-counts",
            async (session, ct) =>
            {
                List<DateTime> days;

                await using (
                    var command = session.Command(
                        $"SELECT DISTINCT {day} FROM {source} WHERE r.{table.CronJobId} = @cronJobId"
                    )
                )
                {
                    days = await command
                        .Guid("cronJobId", cronJobId)
                        .ReadAsync(static reader => _DashboardDay(reader, 0), ct)
                        .ConfigureAwait(false);
                }

                var range = CronOccurrenceGraphRangeSelector.Select(days, today);
                var filter = new JobsDashboardFilter();
                filter.Where($"r.{table.CronJobId} = {filter.Parameter((c, name) => c.Guid(name, cronJobId))}");
                _DashboardWhereDays(filter, $"r.{table.ScheduledAt}", range.StartDate, range.EndDate);
                var rows = await _DashboardReadDailyAsync(
                        session,
                        source,
                        $"r.{table.ScheduledAt}",
                        $"r.{table.Status}",
                        filter,
                        ct
                    )
                    .ConfigureAwait(false);
                var counts = rows.Select(static x => new CronOccurrenceStatusCount
                {
                    Date = x.Date,
                    Status = x.Status,
                    Count = x.Count,
                });

                return CronOccurrenceGraphRangeSelector.AddRangeBoundaries(counts, range);
            },
            cancellationToken
        );
    }

    private Task<IList<(DateTime Date, JobStatus Status, int Count)>> _DashboardOccurrenceDailyAsync(
        Guid? cronJobId,
        DateTime startDate,
        DateTime endDate,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.CronJobOccurrences;
        var filter = new JobsDashboardFilter();

        if (cronJobId is { } definitionId)
        {
            filter.Where($"r.{table.CronJobId} = {filter.Parameter((c, name) => c.Guid(name, definitionId))}");
        }

        _DashboardWhereDays(filter, $"r.{table.ScheduledAt}", startDate, endDate);

        return _runner.ReadAsync<IList<(DateTime Date, JobStatus Status, int Count)>>(
            "jobs.cron-occurrence-daily-counts",
            async (session, ct) =>
                await _DashboardReadDailyAsync(
                        session,
                        _DashboardSource(table, "r", withoutWaiting: true),
                        $"r.{table.ScheduledAt}",
                        $"r.{table.Status}",
                        filter,
                        ct
                    )
                    .ConfigureAwait(false),
            cancellationToken
        );
    }

    // Both ends are whole days; the half-open upper bound keeps the range seekable.
    private static void _DashboardWhereDays(
        JobsDashboardFilter filter,
        string column,
        DateTime startDate,
        DateTime endDate
    )
    {
        var start = _DashboardMidnight(startDate);
        filter.Where($"{column} >= {filter.Parameter((c, name) => c.Instant(name, start))}");

        if (endDate.Date < DateTime.MaxValue.Date)
        {
            var end = _DashboardMidnight(endDate.Date.AddDays(1));
            filter.Where($"{column} < {filter.Parameter((c, name) => c.Instant(name, end))}");
        }
    }

    private static DateTimeOffset _DashboardMidnight(DateTime day)
    {
        return new DateTimeOffset(DateTime.SpecifyKind(day.Date, DateTimeKind.Utc), TimeSpan.Zero);
    }

    private string _DashboardUtcDay(string column)
    {
        if (Tables.IsSqlite)
        {
            return $"substr({column}, 1, 10)";
        }

        return Tables.IsPostgreSql
            ? $"to_char({column} AT TIME ZONE 'UTC', 'YYYY-MM-DD')"
            : $"CONVERT(char(10), SWITCHOFFSET({column}, '+00:00'), 23)";
    }

    private static DateTime _DashboardDay(DbDataReader reader, int ordinal)
    {
        return DateOnly
            .ParseExact(reader.GetString(ordinal), "yyyy-MM-dd", CultureInfo.InvariantCulture)
            .ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
    }

    private async Task<List<(DateTime Date, JobStatus Status, int Count)>> _DashboardReadDailyAsync(
        JobsSession session,
        string source,
        string scheduledAt,
        string status,
        JobsDashboardFilter filter,
        CancellationToken cancellationToken
    )
    {
        var day = _DashboardUtcDay(scheduledAt);
        await using var command = session.Command(
            $"SELECT {day}, {status}, COUNT(*) FROM {source} {filter.Clause} GROUP BY {day}, {status}"
        );

        return await filter
            .Bind(command)
            .ReadAsync(
                static reader =>
                    (
                        Date: _DashboardDay(reader, 0),
                        Status: Enum.Parse<JobStatus>(reader.GetString(1)),
                        Count: _DashboardInt(reader, 2)
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    #endregion

    #region Runs

    public Task<IReadOnlyList<JobRunSummary>> ReadJobRunRowsAsync(
        JobRunKind kind,
        JobRunQuery query,
        JobRunPosition? after,
        int maxCount,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(query);
        Argument.IsPositive(maxCount);

        return _runner.ReadAsync<IReadOnlyList<JobRunSummary>>(
            "jobs.run-page",
            async (session, ct) =>
                await _DashboardReadRunsAsync(session, kind, query, after, maxCount, withoutWaiting: true, ct)
                    .ConfigureAwait(false),
            cancellationToken
        );
    }

    public Task<int> CountJobRunRowsAsync(
        JobRunKind kind,
        JobRunQuery query,
        int limit,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(query);

        return limit <= 0
            ? Task.FromResult(0)
            : _runner.ReadAsync(
                "jobs.run-count",
                (session, ct) => _DashboardCountRunsAsync(session, kind, query, limit, withoutWaiting: true, ct),
                cancellationToken
            );
    }

    public Task<JobRunSummary?> GetJobRunAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return _runner.ReadAsync(
            "jobs.get-run",
            (session, ct) => _DashboardReadRunAsync(session, id, withoutWaiting: false, ct),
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

        Guid[] distinct = [.. ids.Distinct()];

        return _runner.ReadAsync<IReadOnlyDictionary<Guid, JobRunSummary>>(
            "jobs.get-runs",
            async (session, ct) =>
            {
                var result = new Dictionary<Guid, JobRunSummary>(distinct.Length);

                foreach (var chunk in distinct.Chunk(_IdChunkSize))
                {
                    var filter = new JobsDashboardFilter();
                    filter.Where(
                        Dialect.InList("r.Id", filter.Name((c, name) => c.Ids(name, chunk)), SqlColumnType.Guid)
                    );

                    if (kind == JobRunKind.TimeJob)
                    {
                        filter.Where($"r.{Tables.TimeJobs.Function} <> '{JobContract.WorkflowCompletionFunction}'");
                    }

                    await using var command = session.Command(
                        $"{_DashboardRunSelect(kind, withoutWaiting: false)} {filter.Clause}"
                    );
                    var rows = await filter
                        .Bind(command)
                        .ReadAsync(_DashboardRunReader(kind), ct)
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

    public Task<CronJobOccurrenceEntity?> GetCronJobOccurrenceByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default
    )
    {
        var table = Tables.CronJobOccurrences;

        return _runner.ReadAsync(
            "jobs.get-cron-occurrence",
            async (session, ct) =>
            {
                await using var command = session.Command(
                    $"SELECT {table.ColumnsOf("r")} FROM {table.Sql} AS r WHERE r.{table.Id} = @id"
                );

                return await command
                    .Guid("id", id)
                    .ReadFirstAsync(JobsRows.CronJobOccurrence, ct)
                    .ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    private async Task<List<JobRunSummary>> _DashboardReadRunsAsync(
        JobsSession session,
        JobRunKind kind,
        JobRunQuery query,
        JobRunPosition? after,
        int maxCount,
        bool withoutWaiting,
        CancellationToken cancellationToken
    )
    {
        var filter = _DashboardRunFilter(kind, query, withoutWaiting);
        var id = $"r.{(kind == JobRunKind.TimeJob ? Tables.TimeJobs.Id : Tables.CronJobOccurrences.Id)}";
        var key = _DashboardSortKey(kind, query, filter);
        var descending = query.SortDirection == ListSortDirection.Descending;

        if (after is { } position)
        {
            var value = query.SortBy switch
            {
                JobRunSortKey.ScheduledAt => filter.Parameter((c, name) => c.Instant(name, position.ScheduledAt)),
                JobRunSortKey.Function => filter.Parameter(
                    (c, name) => c.Text(name, position.Function, JobsColumnLengths.Name)
                ),
                _ => filter.Parameter((c, name) => c.Int32(name, (int)position.Status)),
            };
            var past = descending ? "<" : ">";
            var lastId = filter.Parameter((c, name) => c.Guid(name, position.Id));
            filter.Where($"({key} {past} {value} OR ({key} = {value} AND {id} {past} {lastId}))");
        }

        var direction = descending ? "DESC" : "ASC";
        var limit = filter.Name((c, name) => c.Int32(name, maxCount));
        await using var command = session.Command(
            $"{_DashboardRunSelect(kind, withoutWaiting)} {filter.Clause} "
                + $"ORDER BY {key} {direction}, {id} {direction} {Dialect.Limit(limit)}"
        );

        return await filter.Bind(command).ReadAsync(_DashboardRunReader(kind), cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> _DashboardCountRunsAsync(
        JobsSession session,
        JobRunKind kind,
        JobRunQuery query,
        int limit,
        bool withoutWaiting,
        CancellationToken cancellationToken
    )
    {
        var filter = _DashboardRunFilter(kind, query, withoutWaiting);

        return await _DashboardCountUpToAsync(session, kind, filter, limit, withoutWaiting, cancellationToken)
            .ConfigureAwait(false);
    }

    // The store stops counting at the limit instead of counting every row.
    private async Task<int> _DashboardCountUpToAsync(
        JobsSession session,
        JobRunKind kind,
        JobsDashboardFilter filter,
        int limit,
        bool withoutWaiting,
        CancellationToken cancellationToken
    )
    {
        var bound = filter.Name((c, name) => c.Int32(name, limit));
        await using var command = session.Command(
            $"SELECT COUNT(*) FROM (SELECT 1 AS JobsOne FROM {_DashboardRunSource(kind, withoutWaiting)} "
                + $"{filter.Clause} ORDER BY (SELECT NULL) {Dialect.Limit(bound)}) AS counted"
        );

        return await filter
            .Bind(command)
            .ReadFirstAsync(static reader => _DashboardInt(reader, 0), cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<JobRunSummary?> _DashboardReadRunAsync(
        JobsSession session,
        Guid id,
        bool withoutWaiting,
        CancellationToken cancellationToken
    )
    {
        var table = Tables.TimeJobs;

        await using (
            var command = session.Command(
                $"{_DashboardRunSelect(JobRunKind.TimeJob, withoutWaiting)} "
                    + $"WHERE r.{table.Id} = @id AND r.{table.Function} <> '{JobContract.WorkflowCompletionFunction}'"
            )
        )
        {
            var job = await command
                .Guid("id", id)
                .ReadFirstAsync(_DashboardRunReader(JobRunKind.TimeJob), cancellationToken)
                .ConfigureAwait(false);

            if (job is not null)
            {
                return job;
            }
        }

        await using var occurrence = session.Command(
            $"{_DashboardRunSelect(JobRunKind.CronJobOccurrence, withoutWaiting)} "
                + $"WHERE r.{Tables.CronJobOccurrences.Id} = @id"
        );

        return await occurrence
            .Guid("id", id)
            .ReadFirstAsync(_DashboardRunReader(JobRunKind.CronJobOccurrence), cancellationToken)
            .ConfigureAwait(false);
    }

    private string _DashboardSource(JobsTable table, string alias, bool withoutWaiting)
    {
        var reference = $"{table.Sql} AS {alias}";

        return withoutWaiting ? Dialect.ReadWithoutWaiting(reference) : reference;
    }

    private string _DashboardRunSource(JobRunKind kind, bool withoutWaiting)
    {
        return kind == JobRunKind.TimeJob
            ? _DashboardSource(Tables.TimeJobs, "r", withoutWaiting)
            : _DashboardSource(Tables.CronJobOccurrences, "r", withoutWaiting);
    }

    private string _DashboardRunSelect(JobRunKind kind, bool withoutWaiting)
    {
        if (kind == JobRunKind.TimeJob)
        {
            var t = Tables.TimeJobs;

            return $"""
                SELECT r.{t.Id}, r.{t.Function}, r.{t.ContractVersion}, r.{t.Status}, r.{t.ScheduledAt}, r.{t.CreatedAt},
                    r.{t.ChangedAt}, r.{t.ExecutedAt}, r.{t.ElapsedMilliseconds}, r.{t.RetryCount}, r.{t.LeaseHolder},
                    r.{t.LeaseState}, r.{t.ExceptionMessage}, r.{t.FailureFingerprint}, r.{t.SkippedReason},
                    r.{t.ProgressPercent}, r.{t.ProgressMessage}, r.{t.ProgressUpdatedAt}, r.{t.Retries},
                    r.{t.RetryDelays}, r.{t.CorrelationId}, r.{t.CausationId}, r.{t.TraceParent}, r.{t.TenantId},
                    r.{t.Culture}, r.{t.UICulture}, r.{t.Description}, r.{t.ParentId}, r.{t.WorkflowId}, r.{t.JoinId},
                    r.{t.JoinPolicy}, r.{t.DecisionPath}, r.{t.SelectedDecisionPath}, r.{t.SignalName},
                    r.{t.SignalOccurrence}, r.{t.WaitTimeoutTicks}, r.{t.WaitArmedAt}, r.{t.CompensationForStepId},
                    r.{t.CompensationOrdinal}, r.{t.CompensationRound}, r.{t.BusinessKey}, r.{t.CancelRequested},
                    r.{t.SchedulePolicyName}, r.{t.RequestedScheduledAt}
                FROM {_DashboardSource(t, "r", withoutWaiting)}
                """;
        }

        var o = Tables.CronJobOccurrences;
        var d = Tables.CronJobs;
        var w = Tables.WorkflowInstances;

        // An occurrence retries on its cron job's settings; it stores none of its own. The join is outer so that a
        // definition another writer holds never removes its occurrences from the page.
        return $"""
            SELECT r.{o.Id}, r.{o.Function}, r.{o.ContractVersion}, r.{o.Status}, r.{o.ScheduledAt}, r.{o.CreatedAt},
                r.{o.ChangedAt}, r.{o.ExecutedAt}, r.{o.ElapsedMilliseconds}, r.{o.RetryCount}, r.{o.LeaseHolder},
                r.{o.LeaseState}, r.{o.ExceptionMessage}, r.{o.FailureFingerprint}, r.{o.SkippedReason},
                r.{o.ProgressPercent}, r.{o.ProgressMessage}, r.{o.ProgressUpdatedAt}, COALESCE(d.{d.Retries}, 0),
                d.{d.RetryDelays}, r.{o.CorrelationId}, r.{o.CausationId}, r.{o.TraceParent}, r.{o.TenantId},
                r.{o.Culture}, r.{o.UICulture}, r.{o.CronJobId}, r.{o.IsWorkflowOccurrence}, r.{o.WorkflowInstanceId},
                w.{w.Status}
            FROM {_DashboardSource(o, "r", withoutWaiting)}
            LEFT JOIN {_DashboardSource(d, "d", withoutWaiting)} ON d.{d.Id} = r.{o.CronJobId}
            LEFT JOIN {_DashboardSource(w, "w", withoutWaiting)} ON w.{w.Id} = r.{o.WorkflowInstanceId}
            """;
    }

    private static Func<DbDataReader, JobRunSummary> _DashboardRunReader(JobRunKind kind)
    {
        return kind == JobRunKind.TimeJob ? _DashboardReadTimeJobRun : _DashboardReadOccurrenceRun;
    }

    private static JobRunSummary _DashboardReadTimeJobRun(DbDataReader reader)
    {
        var row = new JobsRowReader(reader);
        var run = _DashboardReadCommonRun(ref row, JobRunKind.TimeJob);

        return run with
        {
            Description = row.NullableString(),
            ParentId = row.NullableGuid(),
            WorkflowId = row.NullableGuid(),
            JoinId = row.NullableGuid(),
            JoinPolicy = row.NullableEnum<JoinPolicy>(),
            DecisionPath = row.NullableString(),
            SelectedDecisionPath = row.NullableString(),
            SignalName = row.NullableString(),
            SignalOccurrence = row.NullableString(),
            WaitTimeoutTicks = row.NullableInt64(),
            WaitArmedAt = row.NullableInstant(),
            CompensationForStepId = row.NullableGuid(),
            CompensationOrdinal = row.NullableInt32(),
            CompensationRound = row.NullableInt32(),
            BusinessKey = row.NullableString(),
            CancelRequested = row.Boolean(),
            SchedulePolicyName = row.NullableString(),
            RequestedScheduledAt = row.NullableInstant(),
        };
    }

    private static JobRunSummary _DashboardReadOccurrenceRun(DbDataReader reader)
    {
        var row = new JobsRowReader(reader);
        var run = _DashboardReadCommonRun(ref row, JobRunKind.CronJobOccurrence);

        return run with
        {
            CronJobId = row.Guid(),
            IsWorkflowOccurrence = row.Boolean(),
            WorkflowInstanceId = row.NullableGuid(),
            WorkflowStatus = row.NullableEnum<JobWorkflowStatus>(),
        };
    }

    private static JobRunSummary _DashboardReadCommonRun(ref JobsRowReader row, JobRunKind kind)
    {
        // Initializers run in source order, which is the column order.
        return new JobRunSummary
        {
            Kind = kind,
            Id = row.Guid(),
            Function = row.String(),
            ContractVersion = row.String(),
            Status = row.Enum<JobStatus>(),
            ScheduledAt = row.NullableInstant(),
            CreatedAt = row.Instant(),
            ChangedAt = row.Instant(),
            ExecutedAt = row.NullableInstant(),
            ElapsedMilliseconds = row.Int64(),
            RetryCount = row.Int32(),
            OwnerId = row.NullableString(),
            IsLeased = row.Int16() == (short)RowLeaseState.Active,
            ExceptionMessage = row.NullableString(),
            FailureFingerprint = row.NullableString(),
            SkippedReason = row.NullableString(),
            ProgressPercent = row.NullableDouble(),
            ProgressMessage = row.NullableString(),
            ProgressUpdatedAt = row.NullableInstant(),
            Retries = row.Int32(),
            RetryDelays = JobsStoreJson.DeserializeDelays(row.NullableString()),
            CorrelationId = row.NullableString(),
            CausationId = row.NullableString(),
            TraceParent = row.NullableString(),
            TenantId = row.NullableString(),
            Culture = row.NullableString(),
            UICulture = row.NullableString(),
        };
    }

    private JobsDashboardFilter _DashboardRunFilter(JobRunKind kind, JobRunQuery query, bool withoutWaiting)
    {
        var filter = new JobsDashboardFilter();
        var timeJobs = Tables.TimeJobs;
        var occurrences = Tables.CronJobOccurrences;
        var isTimeJob = kind == JobRunKind.TimeJob;

        if (isTimeJob)
        {
            filter.Where($"r.{timeJobs.Function} <> '{JobContract.WorkflowCompletionFunction}'");
        }

        if (isTimeJob ? !query.IncludesTimeJobs : !query.IncludesCronJobOccurrences)
        {
            return filter.Where("1 = 0");
        }

        if (!isTimeJob && query.CronJobId is { } cronJobId)
        {
            filter.Where($"r.{occurrences.CronJobId} = {filter.Parameter((c, name) => c.Guid(name, cronJobId))}");
        }

        if (query.Tenant is { } tenant)
        {
            _DashboardWhereTenant(filter, $"r.{(isTimeJob ? timeJobs.TenantId : occurrences.TenantId)}", tenant);
        }

        if (query.Functions is { Count: > 0 } functions)
        {
            string[] names = [.. functions.Distinct(StringComparer.Ordinal)];
            var column = $"r.{(isTimeJob ? timeJobs.Function : occurrences.Function)}";
            var parameter = filter.Name((c, name) => c.Texts(name, names, JobsColumnLengths.Name));
            filter.Where(Dialect.InList(column, parameter, SqlColumnType.LookupText(JobsColumnLengths.Name, names)));
        }

        var status = $"r.{(isTimeJob ? timeJobs.Status : occurrences.Status)}";

        if (query.Statuses is { Count: > 0 } statuses)
        {
            // Literals, because a filtered index is matched only for values the planner can read.
            filter.Where($"{status} IN ({string.Join(", ", statuses.Distinct().Select(_Literal))})");
        }

        var scheduledAt = $"r.{(isTimeJob ? timeJobs.ScheduledAt : occurrences.ScheduledAt)}";

        if (query.ScheduledFrom is { } from)
        {
            filter.Where($"{scheduledAt} >= {filter.Parameter((c, name) => c.Instant(name, from))}");
        }

        if (query.ScheduledBefore is { } before)
        {
            filter.Where($"{scheduledAt} < {filter.Parameter((c, name) => c.Instant(name, before))}");
        }

        if (query.CorrelationId is { } correlationId)
        {
            var column = $"r.{(isTimeJob ? timeJobs.CorrelationId : occurrences.CorrelationId)}";
            var parameter = filter.Parameter((c, name) => c.Text(name, correlationId));
            filter.Where(_DashboardOrdinalEquals(column, parameter));
        }

        if (query.FailureFingerprint is { } fingerprint)
        {
            var column = $"r.{(isTimeJob ? timeJobs.FailureFingerprint : occurrences.FailureFingerprint)}";
            filter.Where($"{column} = {filter.Parameter((c, name) => c.Text(name, fingerprint))}");
        }

        if (!string.IsNullOrEmpty(query.Text))
        {
            _DashboardWhereText(filter, kind, query.Text);
        }

        if (query.ActionableFailuresOnly)
        {
            filter.Where($"{status} = {_Literal(JobStatus.Failed)}");

            if (isTimeJob)
            {
                _DashboardWhereStandalone(filter, withoutWaiting);
            }
            else
            {
                // A failed occurrence stops asking for attention once a later one of its cron job succeeded.
                filter.Where(
                    $"NOT EXISTS (SELECT 1 FROM {_DashboardSource(occurrences, "l", withoutWaiting)} "
                        + $"WHERE l.{occurrences.CronJobId} = r.{occurrences.CronJobId} "
                        + $"AND l.{occurrences.ScheduledAt} > r.{occurrences.ScheduledAt} "
                        + $"AND l.{occurrences.Status} IN ({JobsTerminalStatuses.Succeeded}))"
                );
            }
        }

        return filter;
    }

    private void _DashboardWhereTenant(JobsDashboardFilter filter, string column, JobTenantFilter tenant)
    {
        if (tenant.IncludeAll)
        {
            return;
        }

        if (tenant.TenantId is not { } tenantId)
        {
            filter.Where($"{column} IS NULL");

            return;
        }

        var parameter = filter.Parameter((c, name) => c.Text(name, tenantId));
        filter.Where(_DashboardOrdinalEquals(column, parameter));
    }

    // The schema's collations may ignore case or trailing spaces, so identity is also compared byte for byte.
    private string _DashboardOrdinalEquals(string column, string parameter)
    {
        if (Tables.IsSqlite)
        {
            return $"{column} = {parameter} COLLATE BINARY";
        }

        if (Tables.IsPostgreSql)
        {
            return $"{column} = {parameter}";
        }

        // The plain equality comes first because it can seek an index.
        return $"{column} = {parameter} AND CAST(CAST({column} AS nvarchar(max)) AS varbinary(max)) = "
            + $"CAST(CAST({parameter} AS nvarchar(max)) AS varbinary(max))";
    }

    // The search is literal and ignores case on every collation, so both sides are lowered.
    private void _DashboardWhereText(JobsDashboardFilter filter, JobRunKind kind, string text)
    {
#pragma warning disable CA1308 // Both sides are lowered: the column by the store's LOWER, the pattern here.
        var pattern = SqlLikePattern.Contains(text.ToLowerInvariant());
#pragma warning restore CA1308
        var parameter = filter.Name((c, name) => c.Text(name, pattern));

        string[] columns =
            kind == JobRunKind.TimeJob
                ?
                [
                    $"r.{Tables.TimeJobs.Function}",
                    $"CAST(r.{Tables.TimeJobs.Id} AS varchar(36))",
                    $"r.{Tables.TimeJobs.BusinessKey}",
                    $"r.{Tables.TimeJobs.Description}",
                ]
                : [$"r.{Tables.CronJobOccurrences.Function}", $"CAST(r.{Tables.CronJobOccurrences.Id} AS varchar(36))"];

        var matches = columns.Select(column => Dialect.LikeIgnoringCase($"LOWER({column})", parameter));
        filter.Where($"({string.Join(" OR ", matches)})");
    }

    // A time job that is not a chain or workflow member, and is its key's current generation when keyed.
    private void _DashboardWhereStandalone(JobsDashboardFilter filter, bool withoutWaiting)
    {
        var table = Tables.TimeJobs;
        filter.Where(
            $"r.{table.WorkflowId} IS NULL AND r.{table.ParentId} IS NULL "
                + $"AND NOT EXISTS (SELECT 1 FROM {_DashboardSource(table, "child", withoutWaiting)} "
                + $"WHERE child.{table.ParentId} = r.{table.Id}) "
                + $"AND (r.{table.BusinessKey} IS NULL OR r.{table.IsCurrentGeneration} = {Tables.True})"
        );
    }

    private string _DashboardSortKey(JobRunKind kind, JobRunQuery query, JobsDashboardFilter filter)
    {
        var isTimeJob = kind == JobRunKind.TimeJob;
        var sortBy = query.SortBy;

        switch (sortBy)
        {
            case JobRunSortKey.ScheduledAt:
                if (!isTimeJob)
                {
                    return $"r.{Tables.CronJobOccurrences.ScheduledAt}";
                }

                // A schedule bound drops every unscheduled row, and the bare column is what an index can order by.
                if (query.ScheduledFrom is not null || query.ScheduledBefore is not null)
                {
                    return $"r.{Tables.TimeJobs.ScheduledAt}";
                }

                var unscheduled = filter.Parameter((c, name) => c.Instant(name, JobRunPosition.Unscheduled));

                return $"COALESCE(r.{Tables.TimeJobs.ScheduledAt}, {unscheduled})";

            case JobRunSortKey.Function:
                return $"r.{(isTimeJob ? Tables.TimeJobs.Function : Tables.CronJobOccurrences.Function)}";

            case JobRunSortKey.Status:
                // Status is stored by name, so the column's own order is alphabetical; this is the lifecycle order.
                var column = $"r.{(isTimeJob ? Tables.TimeJobs.Status : Tables.CronJobOccurrences.Status)}";
                var ranks = Enum.GetValues<JobStatus>()
                    .Select(static value =>
                        string.Create(CultureInfo.InvariantCulture, $"WHEN {_Literal(value)} THEN {(int)value}")
                    );

                return $"(CASE {column} {string.Join(' ', ranks)} ELSE -1 END)";

            default:
                throw new ArgumentOutOfRangeException(nameof(query), query.SortBy, "Unknown sort key.");
        }
    }

    private static int _DashboardInt(DbDataReader reader, int ordinal)
    {
        // Engines disagree on the type of COUNT and SUM, and SUM of no rows is null.
        return reader.IsDBNull(ordinal) ? 0 : Convert.ToInt32(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
    }

    #endregion

    #region Figures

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
        var filter = _DashboardRunFilter(kind, actionable, withoutWaiting: true);
        var since = filter.Parameter((c, name) => c.Instant(name, recentSince));
        var isTimeJob = kind == JobRunKind.TimeJob;
        var functionColumn = $"r.{(isTimeJob ? Tables.TimeJobs.Function : Tables.CronJobOccurrences.Function)}";
        var fingerprint =
            $"r.{(isTimeJob ? Tables.TimeJobs.FailureFingerprint : Tables.CronJobOccurrences.FailureFingerprint)}";
        // A run's failure time is when its last execution ended; UpdatedAt stands in for a row stored without it.
        var failedAt = isTimeJob
            ? $"COALESCE(r.{Tables.TimeJobs.ExecutedAt}, r.{Tables.TimeJobs.UpdatedAt})"
            : $"COALESCE(r.{Tables.CronJobOccurrences.ExecutedAt}, r.{Tables.CronJobOccurrences.UpdatedAt})";

        return _runner.ReadAsync<IReadOnlyList<JobFailureGroup>>(
            "jobs.failure-groups",
            async (session, ct) =>
            {
                await using var command = session.Command(
                    $"SELECT {functionColumn}, {fingerprint}, COUNT(*), MIN({failedAt}), MAX({failedAt}), "
                        + $"SUM(CASE WHEN {failedAt} >= {since} THEN 1 ELSE 0 END) "
                        + $"FROM {_DashboardRunSource(kind, withoutWaiting: true)} {filter.Clause} "
                        + $"GROUP BY {functionColumn}, {fingerprint}"
                );

                return await filter
                    .Bind(command)
                    .ReadAsync(
                        static reader => new JobFailureGroup
                        {
                            Function = reader.GetString(0),
                            FailureFingerprint = reader.IsDBNull(1) ? null : reader.GetString(1),
                            Count = _DashboardInt(reader, 2),
                            FirstFailedAt = reader.GetFieldValue<DateTimeOffset>(3),
                            LastFailedAt = reader.GetFieldValue<DateTimeOffset>(4),
                            RecentCount = _DashboardInt(reader, 5),
                        },
                        ct
                    )
                    .ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    public Task<JobRunWindowFigures> CountJobRunWindowAsync(
        JobRunKind kind,
        DateTimeOffset from,
        DateTimeOffset to,
        TimeSpan lateAfter,
        CancellationToken cancellationToken = default
    )
    {
        // A run that started before `to` can be late only when it was due before `to - lateAfter`. UTC keeps that
        // subtraction from underflowing near the minimum instant.
        var toUtc = to.ToUniversalTime();
        var canHaveLate = lateAfter >= TimeSpan.Zero && lateAfter < toUtc - DateTimeOffset.MinValue;
        var latestDue = canHaveLate ? toUtc - lateAfter : DateTimeOffset.MinValue;
        var isTimeJob = kind == JobRunKind.TimeJob;
        var id = $"r.{(isTimeJob ? Tables.TimeJobs.Id : Tables.CronJobOccurrences.Id)}";
        var status = $"r.{(isTimeJob ? Tables.TimeJobs.Status : Tables.CronJobOccurrences.Status)}";
        var executedAt = $"r.{(isTimeJob ? Tables.TimeJobs.ExecutedAt : Tables.CronJobOccurrences.ExecutedAt)}";
        var scheduledAt = $"r.{(isTimeJob ? Tables.TimeJobs.ScheduledAt : Tables.CronJobOccurrences.ScheduledAt)}";
        var attempts = isTimeJob ? Tables.TimeJobAttempts : Tables.CronJobOccurrenceAttempts;

        return _runner.ReadAsync(
            "jobs.run-window",
            async (session, ct) =>
            {
                var finished = _DashboardRunFilter(kind, new JobRunQuery(), withoutWaiting: true);
                finished.Where($"{executedAt} >= {finished.Parameter((c, name) => c.Instant(name, from))}");
                finished.Where($"{executedAt} < {finished.Parameter((c, name) => c.Instant(name, to))}");
                (int Succeeded, int Failed) figures;

                await using (
                    var command = session.Command(
                        $"SELECT SUM(CASE WHEN {status} IN ({JobsTerminalStatuses.Succeeded}) THEN 1 ELSE 0 END), "
                            + $"SUM(CASE WHEN {status} = {_Literal(JobStatus.Failed)} THEN 1 ELSE 0 END) "
                            + $"FROM {_DashboardRunSource(kind, withoutWaiting: true)} {finished.Clause}"
                    )
                )
                {
                    figures = await finished
                        .Bind(command)
                        .ReadFirstAsync(static reader => (_DashboardInt(reader, 0), _DashboardInt(reader, 1)), ct)
                        .ConfigureAwait(false);
                }

                if (!canHaveLate)
                {
                    return new JobRunWindowFigures(figures.Succeeded, figures.Failed, Late: 0);
                }

                var due = _DashboardRunFilter(kind, new JobRunQuery(), withoutWaiting: true);
                var latest = due.Parameter((c, name) => c.Instant(name, latestDue));
                due.Where($"{scheduledAt} < {latest}");
                var startedFrom = due.Parameter((c, name) => c.Instant(name, from));
                var startedBefore = due.Parameter((c, name) => c.Instant(name, to));
                var threshold =
                    lateAfter == TimeSpan.Zero
                        ? "runs.JobsDue"
                        : Dialect.ShiftByDuration("runs.JobsDue", due.Name((c, name) => c.Duration(name, lateAfter)));

                // Drive from attempts whose StartedAt falls in [from, to) (all on the same StartedAt clock, avoiding
                // cross-clock ExecutedAt pruning), then compute each candidate run's first attempt across its history.
                // The CASE keeps an engine from shifting a row the range excludes, which could overflow.
                await using var late = session.Command(
                    $"""
                    SELECT COUNT(*)
                    FROM (
                        SELECT {scheduledAt} AS JobsDue, started.JobsStarted
                        FROM (
                            SELECT a.{attempts.RunId} AS JobsRunId, MIN(a.{attempts.StartedAt}) AS JobsStarted
                            FROM {_DashboardSource(attempts, "a", withoutWaiting: true)}
                            WHERE a.{attempts.RunId} IN (
                                SELECT e.{attempts.RunId}
                                FROM {_DashboardSource(attempts, "e", withoutWaiting: true)}
                                WHERE e.{attempts.StartedAt} >= {startedFrom} AND e.{attempts.StartedAt} < {startedBefore}
                            )
                            GROUP BY a.{attempts.RunId}
                        ) AS started
                        INNER JOIN {_DashboardRunSource(kind, withoutWaiting: true)} ON {id} = started.JobsRunId
                        {due.Clause}
                    ) AS runs
                    WHERE runs.JobsStarted >= {startedFrom} AND runs.JobsStarted < {startedBefore}
                      AND runs.JobsStarted > CASE WHEN runs.JobsDue < {latest} THEN {threshold} ELSE runs.JobsDue END
                    """
                );
                var lateCount = await due.Bind(late)
                    .ReadFirstAsync(static reader => _DashboardInt(reader, 0), ct)
                    .ConfigureAwait(false);

                return new JobRunWindowFigures(figures.Succeeded, figures.Failed, lateCount);
            },
            cancellationToken
        );
    }

    public Task<IReadOnlyList<JobFunctionStats>> ReadJobFunctionStatsRowsAsync(
        JobRunKind kind,
        DateTimeOffset since,
        CancellationToken cancellationToken = default
    )
    {
        var filter = _DashboardRunFilter(kind, new JobRunQuery(), withoutWaiting: true);
        var from = filter.Parameter((c, name) => c.Instant(name, since));
        var isTimeJob = kind == JobRunKind.TimeJob;
        var function = $"r.{(isTimeJob ? Tables.TimeJobs.Function : Tables.CronJobOccurrences.Function)}";
        var status = $"r.{(isTimeJob ? Tables.TimeJobs.Status : Tables.CronJobOccurrences.Status)}";
        var executedAt = $"r.{(isTimeJob ? Tables.TimeJobs.ExecutedAt : Tables.CronJobOccurrences.ExecutedAt)}";

        return _runner.ReadAsync<IReadOnlyList<JobFunctionStats>>(
            "jobs.function-stats",
            async (session, ct) =>
            {
                await using var command = session.Command(
                    $"""
                    SELECT {function},
                        SUM(CASE WHEN {executedAt} >= {from} AND {status} IN ({JobsTerminalStatuses.Succeeded})
                            THEN 1 ELSE 0 END),
                        SUM(CASE WHEN {executedAt} >= {from} AND {status} = {_Literal(JobStatus.Failed)}
                            THEN 1 ELSE 0 END),
                        SUM(CASE WHEN {status} = {_Literal(JobStatus.InProgress)} THEN 1 ELSE 0 END),
                        SUM(CASE WHEN {status} IN ({_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)})
                            THEN 1 ELSE 0 END),
                        MAX({executedAt})
                    FROM {_DashboardRunSource(kind, withoutWaiting: true)}
                    {filter.Clause}
                    GROUP BY {function}
                    """
                );

                return await filter
                    .Bind(command)
                    .ReadAsync(
                        static reader => new JobFunctionStats
                        {
                            Function = reader.GetString(0),
                            Succeeded = _DashboardInt(reader, 1),
                            Failed = _DashboardInt(reader, 2),
                            Running = _DashboardInt(reader, 3),
                            Waiting = _DashboardInt(reader, 4),
                            LastExecutedAt = reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
                        },
                        ct
                    )
                    .ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    public Task<IReadOnlyList<CronJobLastRun>> ReadCronJobLastRunRowsAsync(
        CancellationToken cancellationToken = default
    )
    {
        var definitions = Tables.CronJobs;
        var table = Tables.CronJobOccurrences;
        var instances = Tables.WorkflowInstances;

        return _runner.ReadAsync<IReadOnlyList<CronJobLastRun>>(
            "jobs.cron-last-runs",
            async (session, ct) =>
            {
                // Each cron job takes the first of its started or ended occurrences in the run list's descending
                // order, so a cron job with none yields no row.
                await using var command = session.Command(
                    $"""
                    SELECT o.{table.CronJobId}, o.{table.Id}, o.{table.Status}, o.{table.ExecutedAt},
                        o.{table.WorkflowInstanceId}, w.{instances.Status}
                    FROM {_DashboardSource(definitions, "d", withoutWaiting: true)}
                    JOIN {_DashboardSource(table, "o", withoutWaiting: true)} ON o.{table.Id} = (
                        SELECT i.{table.Id}
                        FROM {_DashboardSource(table, "i", withoutWaiting: true)}
                        WHERE i.{table.CronJobId} = d.{definitions.Id}
                          AND i.{table.Status} NOT IN ({_Literal(JobStatus.Idle)}, {_Literal(JobStatus.Queued)})
                        ORDER BY i.{table.ScheduledAt} DESC, i.{table.Id} DESC {Dialect.Limit("dashOne")})
                    LEFT JOIN {_DashboardSource(instances, "w", withoutWaiting: true)}
                        ON w.{instances.Id} = o.{table.WorkflowInstanceId}
                    """
                );

                return await command
                    .Int32("dashOne", 1)
                    .ReadAsync(
                        static reader =>
                        {
                            var row = new JobsRowReader(reader);

                            return new CronJobLastRun
                            {
                                CronJobId = row.Guid(),
                                OccurrenceId = row.Guid(),
                                Status = row.Enum<JobStatus>(),
                                ExecutedAt = row.NullableInstant(),
                                WorkflowInstanceId = row.NullableGuid(),
                                WorkflowStatus = row.NullableEnum<JobWorkflowStatus>(),
                            };
                        },
                        ct
                    )
                    .ConfigureAwait(false);
            },
            cancellationToken
        );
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

        var filter = _DashboardRunFilter(kind, query, withoutWaiting: true);
        var isTimeJob = kind == JobRunKind.TimeJob;
        var scheduledAt = $"r.{(isTimeJob ? Tables.TimeJobs.ScheduledAt : Tables.CronJobOccurrences.ScheduledAt)}";
        var status = $"r.{(isTimeJob ? Tables.TimeJobs.Status : Tables.CronJobOccurrences.Status)}";
        var placeholders = edges.Select(edge => filter.Parameter((c, name) => c.Instant(name, edge))).ToArray();
        filter.Where($"{scheduledAt} >= {placeholders[0]} AND {scheduledAt} < {placeholders[^1]}");

        // A CASE needs at least one WHEN, so a single bucket is a constant.
        var last = edges.Length - 2;
        var cases = Enumerable
            .Range(0, last)
            .Select(index =>
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"WHEN {scheduledAt} < {placeholders[index + 1]} THEN {index}"
                )
            );
        var bucket =
            last == 0
                ? "0"
                : string.Create(CultureInfo.InvariantCulture, $"CASE {string.Join(' ', cases)} ELSE {last} END");

        return _runner.ReadAsync<IReadOnlyList<JobRunBucket>>(
            "jobs.run-buckets",
            async (session, ct) =>
            {
                await using var command = session.Command(
                    $"SELECT JobsBucket, JobsStatus, COUNT(*) FROM (SELECT {bucket} AS JobsBucket, {status} AS JobsStatus "
                        + $"FROM {_DashboardRunSource(kind, withoutWaiting: true)} {filter.Clause}) AS bucketed "
                        + "GROUP BY JobsBucket, JobsStatus"
                );
                var rows = await filter
                    .Bind(command)
                    .ReadAsync(
                        static reader =>
                            (
                                Bucket: _DashboardInt(reader, 0),
                                Status: Enum.Parse<JobStatus>(reader.GetString(1)),
                                Count: _DashboardInt(reader, 2)
                            ),
                        ct
                    )
                    .ConfigureAwait(false);
                var counts = new Dictionary<JobStatus, int>[edges.Length - 1];

                for (var index = 0; index < counts.Length; index++)
                {
                    counts[index] = [];
                }

                foreach (var (position, state, count) in rows)
                {
                    counts[position][state] = count;
                }

                return
                [
                    .. counts.Select(
                        (values, index) =>
                            new JobRunBucket
                            {
                                Start = edges[index],
                                End = edges[index + 1],
                                Counts = values,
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
        var filter = _DashboardRunFilter(
            kind,
            new JobRunQuery { Statuses = [JobStatus.InProgress] },
            withoutWaiting: true
        );
        var owner =
            $"r.{(kind == JobRunKind.TimeJob ? Tables.TimeJobs.LeaseHolder : Tables.CronJobOccurrences.LeaseHolder)}";
        filter.Where($"{owner} IS NOT NULL");

        return _runner.ReadAsync<IReadOnlyDictionary<string, int>>(
            "jobs.in-progress-by-owner",
            async (session, ct) =>
            {
                await using var command = session.Command(
                    $"SELECT {owner}, COUNT(*) FROM {_DashboardRunSource(kind, withoutWaiting: true)} "
                        + $"{filter.Clause} GROUP BY {owner}"
                );
                var rows = await filter
                    .Bind(command)
                    .ReadAsync(static reader => (Owner: reader.GetString(0), Count: _DashboardInt(reader, 1)), ct)
                    .ConfigureAwait(false);

                return rows.ToDictionary(static row => row.Owner, static row => row.Count, StringComparer.Ordinal);
            },
            cancellationToken
        );
    }

    #endregion

    #region Operation scope

    public Task<IReadOnlyList<JobOperationTarget>> ReadJobOperationTargetsAsync(
        JobRunKind kind,
        JobOperationScope scope,
        Guid? afterId,
        int maxCount,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(scope);
        Argument.IsPositive(maxCount);

        var filter = _DashboardScopeFilter(kind, scope);
        var isTimeJob = kind == JobRunKind.TimeJob;
        var id = $"r.{(isTimeJob ? Tables.TimeJobs.Id : Tables.CronJobOccurrences.Id)}";
        var changedAt = $"r.{(isTimeJob ? Tables.TimeJobs.ChangedAt : Tables.CronJobOccurrences.ChangedAt)}";

        if (afterId is { } position)
        {
            filter.Where($"{id} > {filter.Parameter((c, name) => c.Guid(name, position))}");
        }

        var limit = filter.Name((c, name) => c.Int32(name, maxCount));

        return _runner.ReadAsync<IReadOnlyList<JobOperationTarget>>(
            "jobs.operation-targets",
            async (session, ct) =>
            {
                await using var command = session.Command(
                    $"SELECT {id}, {changedAt} FROM {_DashboardRunSource(kind, withoutWaiting: false)} "
                        + $"{filter.Clause} ORDER BY {id} {Dialect.Limit(limit)}"
                );

                return await filter
                    .Bind(command)
                    .ReadAsync(
                        reader => new JobOperationTarget(
                            kind,
                            reader.GetGuid(0),
                            reader.GetFieldValue<DateTimeOffset>(1)
                        ),
                        ct
                    )
                    .ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    public Task<int> CountJobOperationTargetsAsync(
        JobRunKind kind,
        JobOperationScope scope,
        int limit,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(scope);

        return limit <= 0
            ? Task.FromResult(0)
            : _runner.ReadAsync(
                "jobs.operation-target-count",
                (session, ct) =>
                    _DashboardCountUpToAsync(
                        session,
                        kind,
                        _DashboardScopeFilter(kind, scope),
                        limit,
                        withoutWaiting: false,
                        ct
                    ),
                cancellationToken
            );
    }

    private JobsDashboardFilter _DashboardScopeFilter(JobRunKind kind, JobOperationScope scope)
    {
        var filter = _DashboardRunFilter(kind, scope.Query, withoutWaiting: false);
        var isTimeJob = kind == JobRunKind.TimeJob;
        var timeJobs = Tables.TimeJobs;
        var occurrences = Tables.CronJobOccurrences;
        var status = $"r.{(isTimeJob ? timeJobs.Status : occurrences.Status)}";
        var changedAt = $"r.{(isTimeJob ? timeJobs.ChangedAt : occurrences.ChangedAt)}";
        var highWater = scope.HighWaterMark;
        var confirmedAt = scope.ConfirmedAt;

        switch (scope.Kind)
        {
            case JobOperationKind.Requeue:
                filter.Where($"{changedAt} <= {filter.Parameter((c, name) => c.Instant(name, highWater))}");
                filter.Where($"{status} IN ({_DashboardUndoneStatuses})");

                if (isTimeJob)
                {
                    _DashboardWhereStandalone(filter, withoutWaiting: false);
                }
                else
                {
                    filter.Where($"r.{occurrences.IsWorkflowOccurrence} = {Tables.False}");
                }

                break;

            case JobOperationKind.Cancel:
                // Occurrences take no cancel request. A running job keeps advancing its marker as it reports progress,
                // so cancel freezes on creation. Undo jobs refuse an operator's cancel.
                if (!isTimeJob)
                {
                    return filter.Where("1 = 0");
                }

                var confirmed = filter.Parameter((c, name) => c.Instant(name, confirmedAt));
                filter.Where(
                    $"r.{timeJobs.CreatedAt} <= {confirmed} AND {status} IN ({_DashboardLiveStatuses}) "
                        + $"AND r.{timeJobs.CancelRequested} = {Tables.False} "
                        + $"AND r.{timeJobs.CompensationForStepId} IS NULL"
                );

                break;

            case JobOperationKind.Delete:
                var frozen = filter.Parameter((c, name) => c.Instant(name, highWater));
                filter.Where($"{changedAt} <= {frozen} AND {status} <> {_Literal(JobStatus.InProgress)}");

                if (!isTimeJob)
                {
                    break;
                }

                // Keyed generations are retained. A workflow deletes only through its root, once it is final and both
                // the root and its instance stopped changing before the mark.
                var instances = Tables.WorkflowInstances;
                filter.Where(
                    $"r.{timeJobs.BusinessKey} IS NULL AND r.{timeJobs.JoinId} IS NULL "
                        + $"AND r.{timeJobs.JoinPolicy} IS NULL AND r.{timeJobs.CompensationForStepId} IS NULL "
                        + $"AND (r.{timeJobs.WorkflowId} IS NULL OR (r.{timeJobs.ParentId} IS NULL AND EXISTS ("
                        + $"SELECT 1 FROM {instances.Sql} AS w WHERE w.{instances.Id} = r.{timeJobs.WorkflowId} "
                        + $"AND w.{instances.Status} IN ({_DashboardFinalWorkflowStatuses}) "
                        + $"AND w.{instances.ChangedAt} <= {frozen})))"
                );

                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(scope), scope.Kind, "Unknown operation kind.");
        }

        return filter;
    }

    #endregion

    #region Workflows

    public Task<IReadOnlyList<JobWorkflowListItem>> GetWorkflowsAsync(
        JobWorkflowStatus? status,
        int limit,
        DateTimeOffset? afterCreatedAt = null,
        Guid? afterId = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(limit);

        var table = Tables.WorkflowInstances;
        var filter = new JobsDashboardFilter();

        if (status is { } wanted)
        {
            filter.Where($"r.{table.Status} = {_Literal(wanted)}");
        }

        if (afterCreatedAt is { } cursorCreatedAt && afterId is { } cursorId)
        {
            var created = filter.Parameter((c, name) => c.Instant(name, cursorCreatedAt));
            var id = filter.Parameter((c, name) => c.Guid(name, cursorId));
            filter.Where(
                $"(r.{table.CreatedAt} < {created} OR (r.{table.CreatedAt} = {created} AND r.{table.Id} < {id}))"
            );
        }

        var bound = filter.Name((c, name) => c.Int32(name, limit));

        return _runner.ReadAsync<IReadOnlyList<JobWorkflowListItem>>(
            "jobs.workflow-page",
            async (session, ct) =>
            {
                List<JobWorkflowInstanceEntity> instances;

                await using (
                    var command = session.Command(
                        $"SELECT {table.ColumnsOf("r")} FROM {_DashboardSource(table, "r", withoutWaiting: true)} "
                            + $"{filter.Clause} ORDER BY r.{table.CreatedAt} DESC, r.{table.Id} DESC "
                            + Dialect.Limit(bound)
                    )
                )
                {
                    instances = await filter
                        .Bind(command)
                        .ReadAsync(JobsRows.WorkflowInstance, ct)
                        .ConfigureAwait(false);
                }

                var failed = new Dictionary<Guid, int>();
                var waived = new Dictionary<Guid, int>();

                foreach (var chunk in instances.Select(static x => x.Id).Chunk(_IdChunkSize))
                {
                    await _DashboardCountCompensationsAsync(session, chunk, failed, waived, ct).ConfigureAwait(false);
                }

                return
                [
                    .. instances.Select(x => new JobWorkflowListItem
                    {
                        Id = x.Id,
                        Name = x.Name,
                        RootFunction = x.RootFunction,
                        Status = x.Status,
                        EndReason = x.EndReason,
                        DeadlineAt = x.DeadlineAt,
                        Revision = x.Revision,
                        TenantId = x.TenantId,
                        CorrelationId = x.CorrelationId,
                        CreatedAt = x.CreatedAt,
                        CompletedAt = x.CompletedAt,
                        ChangedAt = x.ChangedAt,
                        CurrentCompensationRound = x.CurrentCompensationRound,
                        FailedCompensationCount = failed.GetValueOrDefault(x.Id),
                        WaivedCompensationCount = waived.GetValueOrDefault(x.Id),
                    }),
                ];
            },
            cancellationToken
        );
    }

    private async Task _DashboardCountCompensationsAsync(
        JobsSession session,
        Guid[] workflowIds,
        Dictionary<Guid, int> failed,
        Dictionary<Guid, int> waived,
        CancellationToken cancellationToken
    )
    {
        var descriptors = Tables.CompensationDescriptors;
        var jobs = Tables.TimeJobs;
        var source = _DashboardSource(descriptors, "c", withoutWaiting: true);
        var selected = Dialect.InList($"c.{descriptors.WorkflowId}", "ids", SqlColumnType.Guid);

        static (Guid Id, int Count) read(DbDataReader reader) => (reader.GetGuid(0), _DashboardInt(reader, 1));

        await using (
            var command = session.Command(
                $"SELECT c.{descriptors.WorkflowId}, COUNT(*) FROM {source} WHERE {selected} "
                    + $"AND c.{descriptors.State} = {_Literal(JobCompensationDescriptorState.Skipped)} "
                    + $"GROUP BY c.{descriptors.WorkflowId}"
            )
        )
        {
            foreach (var (id, count) in await command.Ids("ids", workflowIds).ReadAsync(read, cancellationToken))
            {
                waived[id] = count;
            }
        }

        await using var undone = session.Command(
            $"SELECT j.{jobs.WorkflowId}, COUNT(DISTINCT j.{jobs.Id}) FROM {source} "
                + $"JOIN {_DashboardSource(jobs, "j", withoutWaiting: true)} "
                + $"ON j.{jobs.Id} = c.{descriptors.UndoJobId} WHERE {selected} "
                + $"AND c.{descriptors.State} = {_Literal(JobCompensationDescriptorState.Scheduled)} "
                + $"AND j.{jobs.WorkflowId} IS NOT NULL AND j.{jobs.Status} IN ({_DashboardUndoneStatuses}) "
                + $"GROUP BY j.{jobs.WorkflowId}"
        );

        foreach (var (id, count) in await undone.Ids("ids", workflowIds).ReadAsync(read, cancellationToken))
        {
            failed[id] = count;
        }
    }

    public Task<JobRunCount> CountWorkflowsByStatusAsync(
        JobWorkflowStatus status,
        int cap = JobRunCount.DefaultCap,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(cap);

        var table = Tables.WorkflowInstances;
        var from = $"{_DashboardSource(table, "r", withoutWaiting: true)} WHERE r.{table.Status} = {_Literal(status)}";
        var bounded = cap < int.MaxValue;

        return _runner.ReadAsync(
            "jobs.workflow-count",
            async (session, ct) =>
            {
                await using var command = session.Command(
                    bounded
                        ? $"SELECT COUNT(*) FROM (SELECT 1 AS JobsOne FROM {from} "
                            + $"ORDER BY (SELECT NULL) {Dialect.Limit("dashLimit")}) AS counted"
                        : $"SELECT COUNT(*) FROM {from}"
                );

                if (bounded)
                {
                    command.Int32("dashLimit", cap + 1);
                }

                var count = await command
                    .ReadFirstAsync(
                        static reader => Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture),
                        ct
                    )
                    .ConfigureAwait(false);

                return JobRunCount.Of(count, cap);
            },
            cancellationToken
        );
    }

    public Task<IReadOnlyList<JobWorkflowCompensationItem>> GetWorkflowCompensationsAsync(
        Guid workflowId,
        bool failedOnly,
        int limit,
        Guid? afterStepId = null,
        int? afterOrdinal = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsPositive(limit);

        var table = Tables.CompensationDescriptors;
        var jobs = Tables.TimeJobs;
        var filter = new JobsDashboardFilter();
        filter.Where($"r.{table.WorkflowId} = {filter.Parameter((c, name) => c.Guid(name, workflowId))}");

        if (failedOnly)
        {
            filter.Where(
                $"r.{table.State} = {_Literal(JobCompensationDescriptorState.Scheduled)} "
                    + $"AND r.{table.UndoJobId} IS NOT NULL AND EXISTS (SELECT 1 FROM "
                    + $"{_DashboardSource(jobs, "j", withoutWaiting: true)} WHERE j.{jobs.Id} = r.{table.UndoJobId} "
                    + $"AND j.{jobs.Status} IN ({_DashboardUndoneStatuses}))"
            );
        }

        if (afterStepId is { } cursorStep && afterOrdinal is { } cursorOrdinal)
        {
            var step = filter.Parameter((c, name) => c.Guid(name, cursorStep));
            var ordinal = filter.Parameter((c, name) => c.Int32(name, cursorOrdinal));
            filter.Where(
                $"(r.{table.StepId} > {step} OR (r.{table.StepId} = {step} AND r.{table.Ordinal} > {ordinal}))"
            );
        }

        var bound = filter.Name((c, name) => c.Int32(name, limit));

        return _runner.ReadAsync<IReadOnlyList<JobWorkflowCompensationItem>>(
            "jobs.workflow-compensations",
            async (session, ct) =>
            {
                List<JobCompensationDescriptorEntity> descriptors;

                await using (
                    var command = session.Command(
                        $"SELECT {table.ColumnsOf("r")} FROM {_DashboardSource(table, "r", withoutWaiting: true)} "
                            + $"{filter.Clause} ORDER BY r.{table.StepId}, r.{table.Ordinal} {Dialect.Limit(bound)}"
                    )
                )
                {
                    descriptors = await filter
                        .Bind(command)
                        .ReadAsync(JobsRows.CompensationDescriptor, ct)
                        .ConfigureAwait(false);
                }

                var needed = descriptors
                    .Select(static d => d.StepId)
                    .Concat(
                        descriptors.Where(static d => d.UndoJobId is not null).Select(static d => d.UndoJobId!.Value)
                    )
                    .Distinct();
                var steps = new Dictionary<Guid, DashboardStep>();

                foreach (var chunk in needed.Chunk(_IdChunkSize))
                {
                    await using var command = session.Command(
                        $"SELECT r.{jobs.Id}, r.{jobs.StepName}, r.{jobs.Status}, r.{jobs.RetryCount}, "
                            + $"r.{jobs.CompensationRound}, r.{jobs.FailureFingerprint}, r.{jobs.ExceptionMessage}, "
                            + $"r.{jobs.ExecutedAt} FROM {_DashboardSource(jobs, "r", withoutWaiting: true)} "
                            + $"WHERE {Dialect.InList($"r.{jobs.Id}", "ids", SqlColumnType.Guid)}"
                    );

                    foreach (var step in await command.Ids("ids", chunk).ReadAsync(_DashboardReadStep, ct))
                    {
                        steps[step.Id] = step;
                    }
                }

                return
                [
                    .. descriptors.Select(d =>
                    {
                        steps.TryGetValue(d.StepId, out var step);
                        var undo = d.UndoJobId is { } undoId && steps.TryGetValue(undoId, out var found) ? found : null;

                        return new JobWorkflowCompensationItem
                        {
                            DescriptorId = d.Id,
                            WorkflowId = d.WorkflowId,
                            StepId = d.StepId,
                            StepName = step?.StepName,
                            UndoJobId = d.UndoJobId,
                            Ordinal = d.Ordinal,
                            Round = undo?.CompensationRound,
                            IsStatic = d.IsStatic,
                            IsArmed = d.IsArmed,
                            Function = d.Function,
                            ContractVersion = d.ContractVersion,
                            State = d.State,
                            UndoStatus = undo?.Status,
                            Retries = d.Retries,
                            RetryCount = undo?.RetryCount ?? 0,
                            FailureFingerprint = undo?.FailureFingerprint,
                            ExceptionMessage = undo?.ExceptionMessage,
                            WaivedBy = d.WaivedBy,
                            WaivedReason = d.WaivedReason,
                            WaivedAt = d.WaivedAt,
                            CreatedAt = d.CreatedAt,
                            ExecutedAt = undo?.ExecutedAt,
                        };
                    }),
                ];
            },
            cancellationToken
        );
    }

    private static DashboardStep _DashboardReadStep(DbDataReader reader)
    {
        var row = new JobsRowReader(reader);

        return new DashboardStep(
            row.Guid(),
            row.NullableString(),
            row.Enum<JobStatus>(),
            row.Int32(),
            row.NullableInt32(),
            row.NullableString(),
            row.NullableString(),
            row.NullableInstant()
        );
    }

    #endregion

    private sealed record DashboardStep(
        Guid Id,
        string? StepName,
        JobStatus Status,
        int RetryCount,
        int? CompensationRound,
        string? FailureFingerprint,
        string? ExceptionMessage,
        DateTimeOffset? ExecutedAt
    );
}
