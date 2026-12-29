// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data.Common;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Sql;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// The peek and the claims read the not-yet-started rows in (ScheduledAt, Id) order. Once the table holds a long
/// history of finished rows, each database must serve those reads from the filtered claimable index rather than walk
/// past the history. The dashboard's last-run read goes the other way, over the finished history itself, and must take
/// it from the last-run index already in order rather than sort it.
/// </summary>
public abstract class JobsClaimIndexConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    protected TFixture Fixture => fixture;

    private const int _FinishedRows = 5000;
    private const int _DueRows = 5;

    /// <summary>Refreshes the planner's statistics for <paramref name="qualifiedTable"/>.</summary>
    protected abstract Task AnalyzeAsync(DbConnection connection, string qualifiedTable, CancellationToken ct);

    /// <summary>Returns the estimated plan of <paramref name="command"/> as text, without running it.</summary>
    protected abstract Task<string> ExplainAsync(DbCommand command, CancellationToken ct);

    /// <summary>
    /// Steers <paramref name="connection"/> toward an index when a plan test's table is too small for the planner to
    /// prefer one over a full read it can sort in memory; a database that already picks the index leaves it alone.
    /// </summary>
    protected virtual Task PreferIndexAsync(DbConnection connection, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Whether <paramref name="plan"/>, as <see cref="ExplainAsync" /> returned it, holds a sort step.</summary>
    protected abstract bool Sorts(string plan);

    /// <summary>Whether <paramref name="plan"/>, as <see cref="ExplainAsync" /> returned it, reads a whole table.</summary>
    protected abstract bool ScansTable(string plan);

    /// <summary>Whether <paramref name="plan"/> reads rows through <paramref name="indexName"/>.</summary>
    protected virtual bool ReadsIndex(string plan, string indexName) =>
        plan.Contains(indexName, StringComparison.Ordinal);

    [Fact]
    public virtual async Task time_job_peek_reads_the_claimable_index()
    {
        var ct = AbortToken;
        var capture = new ParameterizedSqlCapture();
        await using var host = await fixture.StartHostAsync(
            "claim-index-peek",
            interceptor: capture,
            cancellationToken: ct
        );
        var indexName = await _SeedHistoryAsync(host, ct);
        capture.Clear();

        var peek = await host.Persistence.GetEarliestTimeJobsAsync(ct);
        peek.Jobs.Should().HaveCount(_DueRows);

        // The windowed read is the one that pages the due rows in (ScheduledAt, Id) order.
        var windowed = capture.Statements.Last(x => x.Text.Contains("ORDER BY", StringComparison.Ordinal));

        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = windowed.CreateCommand(connection);

        (await ExplainAsync(command, ct)).Should().Contain(indexName);
    }

    [Fact]
    public virtual async Task fallback_claim_reads_the_unsucceeded_rows_alone()
    {
        var ct = AbortToken;
        var capture = new ParameterizedSqlCapture();
        await using var host = await fixture.StartHostAsync(
            "claim-index-fallback",
            waitForStampOwner: true,
            stopBackgroundRecovery: true,
            interceptor: capture,
            cancellationToken: ct
        );
        await _SeedHistoryAsync(host, ct);

        _AssertReadsUnsucceededRowsAlone(
            await _ExplainFallbackClaimAsync(host, capture, ct),
            _LiveTimeJobIndexes(_Tables(host))
        );
    }

    [Fact]
    public virtual async Task fallback_claim_gates_a_due_chained_child_without_reading_the_finished_history()
    {
        var ct = AbortToken;
        var capture = new ParameterizedSqlCapture();
        await using var host = await fixture.StartHostAsync(
            "claim-index-gate",
            waitForStampOwner: true,
            stopBackgroundRecovery: true,
            interceptor: capture,
            cancellationToken: ct
        );
        await _SeedHistoryAsync(host, ct);

        await using var db = await _CreateDbContextAsync(host, ct);

        // A finished parent and its due timed child: the child is a fallback candidate only through the gate.
        // Any instant before the statement's clock makes the child due; the plan does not depend on which.
        var past = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var parent = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "claim-index",
            Status = JobStatus.Succeeded,
            CreatedAt = past,
            UpdatedAt = past,
        };
        var child = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "claim-index",
            Status = JobStatus.Idle,
            ScheduledAt = past,
            ParentId = parent.Id,
            RunCondition = RunCondition.OnSuccess,
            CreatedAt = past,
            UpdatedAt = past,
        };
        db.Set<TimeJobEntity>().AddRange(parent, child);
        await db.SaveChangesAsync(ct);

        await _AnalyzeTableAsync(fixture.QualifiedTimeJobsTable, ct);
        var plan = await _ExplainFallbackClaimAsync(host, capture, ct);

        ScansTable(plan)
            .Should()
            .BeFalse("the gate reads the candidate's own parent by key, not every finished row; plan:\n{0}", plan);
    }

    [Theory]
    [InlineData(JobRunKind.TimeJob)]
    [InlineData(JobRunKind.CronJobOccurrence)]
    public virtual async Task status_count_reads_the_unsucceeded_rows_alone(JobRunKind kind)
    {
        var ct = AbortToken;
        var capture = new ParameterizedSqlCapture();
        await using var host = await fixture.StartHostAsync(
            "claim-index-status-count",
            start: false,
            interceptor: capture,
            cancellationToken: ct
        );
        var isTimeJob = kind == JobRunKind.TimeJob;
        _ = isTimeJob ? await _SeedHistoryAsync(host, ct) : await SeedOccurrenceHistoryAsync(host, ct);
        var tables = _Tables(host);
        var liveRowIndexes = isTimeJob
            ? _LiveTimeJobIndexes(tables)
            :
            [
                tables.CronJobOccurrences.ClaimableIndex,
                tables.CronJobOccurrences.StatusScheduledAtIndex,
                tables.CronJobOccurrences.LiveInstantIndex,
            ];
        capture.Clear();

        var idle = await host.Persistence.CountJobRunRowsAsync(
            kind,
            new JobRunQuery { Kind = kind, Statuses = [JobStatus.Idle] },
            limit: 100,
            ct
        );
        idle.Should().Be(isTimeJob ? _DueRows : _CronJobs);

        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = capture.Statements[^1].CreateCommand(connection);
        var plan = await ExplainAsync(command, ct);

        _AssertReadsUnsucceededRowsAlone(plan, liveRowIndexes);
    }

    [Fact]
    public virtual async Task time_job_page_reads_its_rows_in_order_from_the_scheduled_time_index()
    {
        var ct = AbortToken;
        var capture = new ParameterizedSqlCapture();
        await using var host = await fixture.StartHostAsync(
            "claim-index-page",
            start: false,
            interceptor: capture,
            cancellationToken: ct
        );
        await _SeedHistoryAsync(host, ct);
        var indexName = _Tables(host).TimeJobs.ScheduledAtIndex;
        capture.Clear();

        var page = await host.Persistence.GetTimeJobsPaginatedAsync(null, pageNumber: 1, pageSize: 10, ct);
        page.Items.Should().HaveCount(10);

        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync(ct);
        await PreferIndexAsync(connection, ct);
        var read = capture.Statements.Last(x => x.Text.Contains("ORDER BY", StringComparison.Ordinal));
        await using var command = read.CreateCommand(connection);
        var plan = await ExplainAsync(command, ct);

        plan.Should().Contain(indexName);
        ScansTable(plan).Should().BeFalse("the index hands the page its newest rows; {0}", plan);
    }

    [Fact]
    public virtual async Task cron_job_last_run_read_takes_the_finished_history_in_order_from_the_last_run_index()
    {
        var ct = AbortToken;
        var capture = new ParameterizedSqlCapture();
        // The read runs through the store's services alone, so the host's background loops never start.
        await using var host = await fixture.StartHostAsync(
            "claim-index-last-run",
            start: false,
            interceptor: capture,
            cancellationToken: ct
        );
        var indexName = await SeedOccurrenceHistoryAsync(host, ct);
        capture.Clear();

        var lastRuns = await host.Persistence.GetCronJobLastRunsAsync(ct);
        lastRuns.Should().HaveCount(_CronJobs);

        var occurrences = fixture.JobsTable("CronJobOccurrences");
        var read = capture.Statements.Last(x => x.Text.Contains(occurrences, StringComparison.Ordinal));

        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync(ct);
        await PreferIndexAsync(connection, ct);
        await using var command = read.CreateCommand(connection);
        var plan = await ExplainAsync(command, ct);

        plan.Should().Contain(indexName);
        Sorts(plan).Should().BeFalse("the index hands the window each cron job's occurrences newest first");
    }

    [Fact]
    public virtual async Task retention_purge_reads_expired_runs_oldest_first_from_the_retention_indexes()
    {
        var ct = AbortToken;
        var capture = new ParameterizedSqlCapture();
        await using var host = await fixture.StartHostAsync(
            "claim-index-retention",
            start: false,
            interceptor: capture,
            cancellationToken: ct
        );
        await SeedOccurrenceHistoryAsync(host, ct);
        await _SeedFinishedJobsAsync(host, ct);
        capture.Clear();

        await host.Persistence.PurgeFinishedJobsAsync(
            new FinishedJobPurgeRequest
            {
                SucceededRetention = TimeSpan.FromDays(1),
                MaxBatchSize = 10,
                MaxBatches = 1,
            },
            ct
        );

        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync(ct);
        await PreferIndexAsync(connection, ct);

        // Both occurrence and job reads are ordered; the job read is the one that does not name the occurrence table.
        var ordered = capture.Statements.Where(x => x.Text.Contains("ORDER BY", StringComparison.Ordinal)).ToArray();
        var occurrences = fixture.JobsTable("CronJobOccurrences");
        var occurrenceRead = ordered.First(x => x.Text.Contains(occurrences, StringComparison.Ordinal));
        var jobRead = ordered.First(x => !x.Text.Contains(occurrences, StringComparison.Ordinal));

        await using var occurrenceCommand = occurrenceRead.CreateCommand(connection);
        var occurrencePlan = await ExplainAsync(occurrenceCommand, ct);
        occurrencePlan.Should().Contain(_Tables(host).CronJobOccurrences.RetentionIndex);
        Sorts(occurrencePlan).Should().BeFalse("the index returns the oldest occurrences first; {0}", occurrencePlan);

        await using var jobCommand = jobRead.CreateCommand(connection);
        var jobPlan = await ExplainAsync(jobCommand, ct);
        jobPlan.Should().Contain(_Tables(host).TimeJobs.RetentionIndex);
        Sorts(jobPlan).Should().BeFalse("the index returns the oldest jobs first; {0}", jobPlan);
    }

    [Fact]
    public virtual async Task workflow_retention_purge_reads_expired_workflows_oldest_first_from_the_filtered_index()
    {
        var ct = AbortToken;
        var capture = new ParameterizedSqlCapture();
        var failure = new FailFirstDelete();
        await using var host = await fixture.StartHostAsync(
            "claim-index-wf-retention",
            start: false,
            interceptor: new JobsCommandInterceptors(capture, failure),
            cancellationToken: ct
        );
        await using var db = await _CreateDbContextAsync(host, ct);

        var past = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var rows = new List<JobWorkflowInstanceEntity>(1500 + _FinishedRows);
        // Live and unretained workflows must stay outside the filtered index.
        for (var i = 0; i < 1500; i++)
        {
            rows.Add(
                new JobWorkflowInstanceEntity
                {
                    Id = Guid.NewGuid(),
                    Name = "live-wf",
                    RootFunction = "wf.live",
                    Status = i % 3 == 0 ? JobWorkflowStatus.Running : JobWorkflowStatus.Succeeded,
                    CreatedAt = past.AddMinutes(i),
                    PurgeAfter = null,
                    ChangedAt = past,
                }
            );
        }

        // Expired final workflows with PurgeAfter set (large enough that LIMIT 10 beats sorting the backlog).
        for (var i = 0; i < _FinishedRows; i++)
        {
            rows.Add(
                new JobWorkflowInstanceEntity
                {
                    Id = Guid.NewGuid(),
                    Name = "expired-wf",
                    RootFunction = "wf.expired",
                    Status = JobWorkflowStatus.Succeeded,
                    RetentionSeconds = 3600,
                    CreatedAt = past.AddSeconds(i),
                    CompletedAt = past.AddSeconds(i),
                    PurgeAfter = past.AddHours(1).AddSeconds(i),
                    ChangedAt = past,
                }
            );
        }

        db.Set<JobWorkflowInstanceEntity>().AddRange(rows);
        await db.SaveChangesAsync(ct);

        var tables = _Tables(host);
        await _AnalyzeTableAsync(tables.WorkflowInstances.Sql, ct);
        var indexName = tables.WorkflowInstances.PurgeAfterIndex;
        capture.Clear();
        failure.Armed = true;

        var persistence = (RelationalJobPersistenceProvider)host.Persistence;
        await persistence.PurgeExpiredWorkflowsAsync(maxBatchSize: 10, ct);

        var pages = capture
            .Statements.Where(x =>
                SqlStatementKind.Is(x.Text, "SELECT")
                && x.Text.Contains($"ORDER BY {tables.WorkflowInstances.PurgeAfter}", StringComparison.Ordinal)
            )
            .ToArray();
        pages.Should().HaveCountGreaterThanOrEqualTo(2, "the failed candidate leaves the batch short of one");

        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync(ct);
        await PreferIndexAsync(connection, ct);

        await using var command = pages[0].CreateCommand(connection);
        var plan = await ExplainAsync(command, ct);
        plan.Should().Contain(indexName);
        Sorts(plan).Should().BeFalse("the filtered index returns expired workflows oldest first; {0}", plan);
        ScansTable(plan).Should().BeFalse("the purge probe must not scan live workflows; {0}", plan);

        await using var pagedCommand = pages[1].CreateCommand(connection);
        var pagedPlan = await ExplainAsync(pagedCommand, ct);
        pagedPlan.Should().Contain(indexName);
        Sorts(pagedPlan).Should().BeFalse("the paged read stays ordered by the filtered index; {0}", pagedPlan);
        ScansTable(pagedPlan).Should().BeFalse("the paged read must not scan live workflows; {0}", pagedPlan);
    }

    /// <summary>
    /// Asserts that <paramref name="plan"/> reads an index whose filter leaves the succeeded rows out. With a handful of
    /// live rows several such indexes cost the same, so which one the planner takes is its own choice.
    /// </summary>
    private void _AssertReadsUnsucceededRowsAlone(string plan, string[] liveRowIndexes)
    {
        liveRowIndexes.Should().Contain(name => ReadsIndex(plan, name), "of the plan {0}", plan);
        ScansTable(plan).Should().BeFalse("the read must not walk the succeeded history; {0}", plan);
    }

    private static string[] _LiveTimeJobIndexes(JobsRelationalTables tables) =>
        [tables.TimeJobs.ClaimableIndex, tables.TimeJobs.StatusScheduledAtIndex];

    private static JobsRelationalTables _Tables(StartedJobsHost host) =>
        host.Services.GetRequiredService<RelationalJobsStorage>().Tables;

    private async Task _SeedFinishedJobsAsync(StartedJobsHost host, CancellationToken ct)
    {
        var past = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await using var db = await _CreateDbContextAsync(host, ct);
        db.Set<TimeJobEntity>()
            .AddRange(
                Enumerable
                    .Range(0, _FinishedRows)
                    .Select(i => new TimeJobEntity
                    {
                        Id = Guid.NewGuid(),
                        Function = "retention-index",
                        Status = JobStatus.Succeeded,
                        ScheduledAt = past,
                        ExecutedAt = past.AddMinutes(i),
                        CreatedAt = past,
                        UpdatedAt = past,
                    })
            );
        await db.SaveChangesAsync(ct);
        await _AnalyzeTableAsync(fixture.QualifiedTimeJobsTable, ct);
    }

    private const int _CronJobs = 10;
    private const int _OccurrencesPerCronJob = 500;

    private static Task<JobsTestDb> _CreateDbContextAsync(StartedJobsHost host, CancellationToken ct) =>
        host.Services.GetRequiredService<JobsTestDbFactory>().CreateDbContextAsync(ct);

    private async Task _AnalyzeTableAsync(string qualifiedTable, CancellationToken ct)
    {
        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync(ct);
        await AnalyzeAsync(connection, qualifiedTable, ct);
    }

    // The claim statement is the one that skips the rows another claimant holds.
    private async Task<string> _ExplainFallbackClaimAsync(
        StartedJobsHost host,
        ParameterizedSqlCapture capture,
        CancellationToken ct
    )
    {
        var table = _Tables(host).TimeJobs.Sql;
        capture.Clear();
        await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);
        var claim = capture.Statements.First(x =>
            x.Text.Contains(table, StringComparison.Ordinal)
            && (
                x.Text.Contains("SKIP LOCKED", StringComparison.Ordinal)
                || x.Text.Contains("READPAST", StringComparison.Ordinal)
            )
        );

        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = claim.CreateCommand(connection);

        return await ExplainAsync(command, ct);
    }

    // Seeds a long finished history for several cron jobs, each with one occurrence still due, refreshes statistics, and
    // returns the last-run index's name.
    protected async Task<string> SeedOccurrenceHistoryAsync(StartedJobsHost host, CancellationToken ct)
    {
        var past = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        List<Guid> cronJobs = [];
        for (var i = 0; i < _CronJobs; i++)
        {
            var id = Guid.NewGuid();
            await fixture.SeedCronJobAsync(id, "last-run-index", "0 0 * * * *", NodeDeathPolicy.Retry, ct);
            cronJobs.Add(id);
        }

        await using var db = await _CreateDbContextAsync(host, ct);

        List<Guid> firstRuns = [];
        foreach (var cronJobId in cronJobs)
        {
            foreach (var finished in new[] { true, false })
            {
                var occurrence = new CronJobOccurrenceEntity
                {
                    Id = Guid.NewGuid(),
                    CronJobId = cronJobId,
                    Function = "last-run-index",
                    Status = finished ? JobStatus.Succeeded : JobStatus.Idle,
                    ScheduledAt = finished ? past : past.AddMinutes(_OccurrencesPerCronJob),
                    ExecutedAt = finished ? past : null,
                    CreatedAt = past,
                    UpdatedAt = past,
                };
                db.Set<CronJobOccurrenceEntity>().Add(occurrence);
                if (finished)
                {
                    firstRuns.Add(occurrence.Id);
                }
            }
        }

        await db.SaveChangesAsync(ct);
        foreach (var firstRun in firstRuns)
        {
            await fixture.CopyRowAsync<CronJobOccurrenceEntity>(
                firstRun,
                Enumerable.Range(1, _OccurrencesPerCronJob - 1).Select(i => past.AddMinutes(i)),
                ct
            );
        }

        await _AnalyzeTableAsync(fixture.QualifiedCronJobOccurrencesTable, ct);

        return _Tables(host).CronJobOccurrences.CronJobScheduledAtIndex;
    }

    // Seeds a long finished history and a few due rows, refreshes statistics, and returns the claimable index's name.
    private async Task<string> _SeedHistoryAsync(StartedJobsHost host, CancellationToken ct)
    {
        await using var db = await _CreateDbContextAsync(host, ct);

        // Finished rows sit in the past; the due rows share one whole second an hour ahead, because the peek pages a single
        // second of rows and reaches back only one, and a busy machine can take over a minute to seed this history.
        var now = await fixture.ReadStoreUtcNowAsync(ct);
        var past = now.AddHours(-1);
        var dueSecond = new DateTimeOffset(
            now.Year,
            now.Month,
            now.Day,
            now.Hour,
            now.Minute,
            now.Second,
            TimeSpan.Zero
        ).AddHours(1);
        var finished = job(JobStatus.Succeeded, past);
        db.Set<TimeJobEntity>().Add(finished);
        db.Set<TimeJobEntity>()
            .AddRange(Enumerable.Range(0, _DueRows).Select(i => job(JobStatus.Idle, dueSecond.AddMilliseconds(i))));
        await db.SaveChangesAsync(ct);
        await fixture.CopyRowAsync<TimeJobEntity>(
            finished.Id,
            Enumerable.Range(1, _FinishedRows - 1).Select(i => past.AddMilliseconds(i)),
            ct
        );
        await _AnalyzeTableAsync(fixture.QualifiedTimeJobsTable, ct);

        return _Tables(host).TimeJobs.ClaimableIndex;

        TimeJobEntity job(JobStatus status, DateTimeOffset scheduledAt) =>
            new()
            {
                Id = Guid.NewGuid(),
                Function = "claim-index",
                Status = status,
                ScheduledAt = scheduledAt,
                CreatedAt = past,
                UpdatedAt = past,
            };
    }

    /// <summary>Records each statement the store runs with its parameters, so a test can replay it under EXPLAIN.</summary>
    private sealed class ParameterizedSqlCapture : JobsCommandInterceptor
    {
        private readonly ConcurrentQueue<CapturedCommand> _statements = new();

        public CapturedCommand[] Statements => [.. _statements];

        public void Clear() => _statements.Clear();

        public override void CommandExecuting(DbCommand command) => _statements.Enqueue(CapturedCommand.From(command));
    }

    private sealed record CapturedCommand(string Text, IReadOnlyList<object> Parameters)
    {
        // Both drivers' parameters clone with their type, which a copy of name and value would lose for a list.
        public static CapturedCommand From(DbCommand command) =>
            new(command.CommandText, [.. command.Parameters.Cast<ICloneable>().Select(p => p.Clone())]);

        public DbCommand CreateCommand(DbConnection connection)
        {
            var command = connection.CreateCommand();
            command.CommandText = Text;

            foreach (var parameter in Parameters)
            {
                command.Parameters.Add(((ICloneable)parameter).Clone());
            }

            return command;
        }
    }

    /// <summary>Fails the first delete in the armed window, so the purge keeps that workflow and reads on.</summary>
    private sealed class FailFirstDelete : JobsCommandInterceptor
    {
        private int _failed;

        public bool Armed { get; set; }

        public override void CommandExecuting(DbCommand command)
        {
            if (
                Armed
                && SqlStatementKind.Is(command.CommandText, "DELETE")
                && Interlocked.Exchange(ref _failed, 1) == 0
            )
            {
                throw new InvalidOperationException("The injected delete failure.");
            }
        }
    }
}
