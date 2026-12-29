// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Headless.Jobs;
using Headless.Jobs.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>Runs the claimable-index plan suite against SQL Server.</summary>
[Collection<SqlServerJobsKeyedCollection>]
public sealed class SqlServerClaimIndexTests(SqlServerJobsCoordinationFixture fixture)
    : JobsClaimIndexConformanceTests<SqlServerJobsCoordinationFixture>(fixture)
{
    private static readonly XNamespace _ShowPlanNs = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    // A share of due occurrences large enough for SQL Server to prefer reading in time order, beside a history long enough
    // that scanning the whole table is never the cheaper plan.
    private const int _DueBacklog = 2_000;
    private const int _FinishedHistory = 20_000;

    // The fixture keeps its tables between tests and deletes their rows, which leaves emptied pages behind for a while.
    // The optimizer counts pages, so each plan here is checked on rebuilt tables.
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await Fixture.ResetDatabaseAsync(AbortToken);
    }

    [Fact]
    public async Task direct_and_fallback_claims_seek_without_scanning_time_jobs()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync("claim-index-descendants", ct);

        // Seed 101 three-level trees (303 rows, 202 idle descendants) so the optimizer sees the same multi-tree
        // cardinality where an unpinned direct claim scans IX_TimeJobs_ScheduledAt_Id_Claimable from
        // ScheduledAt IS NULL under UPDLOCK and an unpinned fallback claim can scan PK_TimeJobs.
        var roots = Enumerable
            .Range(0, 101)
            .Select(_ =>
            {
                var grandchild = new TimeJobEntity
                {
                    Id = Guid.NewGuid(),
                    Function = "desc-plan-gc",
                    RunCondition = RunCondition.OnSuccess,
                };
                var child = new TimeJobEntity
                {
                    Id = Guid.NewGuid(),
                    Function = "desc-plan-child",
                    RunCondition = RunCondition.OnSuccess,
                    Children = [grandchild],
                };
                return new TimeJobEntity
                {
                    Id = Guid.NewGuid(),
                    Function = "desc-plan-root",
                    ScheduledAt = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero),
                    Children = [child],
                };
            })
            .ToArray();
        await host.Persistence.AddTimeJobsAsync(roots, ct);

        var candidates = (await host.Persistence.GetEarliestTimeJobsAsync(ct)).Jobs;
        candidates.Should().HaveCount(roots.Length);

        await Fixture.ExecuteSqlAsync(
            $"UPDATE {Fixture.QualifiedTimeJobsTable} SET [ScheduledAt] = {Fixture.UtcNowOffsetSqlExpression(-10)} WHERE [ScheduledAt] IS NOT NULL;",
            ct
        );

        // Claim half the roots so the remaining half stay Idle for the small-table fallback sweep below.
        var half = candidates.Take(50).ToArray();
        var claimed = await host.Persistence.QueueTimeJobsAsync(half, ct).ToArrayAsync(ct);
        claimed.Should().HaveCount(half.Length);

        await using var db = await host
            .Services.GetRequiredService<IDbContextFactory<JobsDbContext>>()
            .CreateDbContextAsync(ct);
        var entityType = db.Model.FindEntityType(typeof(TimeJobEntity))!;
        var parentIndexName = entityType
            .GetIndexes()
            .Single(index =>
                index.GetFilter() is null
                && index.Properties.Count == 1
                && string.Equals(index.Properties[0].Name, nameof(TimeJobEntity.ParentId), StringComparison.Ordinal)
            )
            .GetDatabaseName()!;
        var primaryKeyName = entityType.FindPrimaryKey()!.GetName()!;
        var workflowPrimaryKeyName = db
            .Model.FindEntityType(typeof(JobWorkflowInstanceEntity))!
            .FindPrimaryKey()!
            .GetName()!;
        var joinIdIndexName = entityType
            .GetIndexes()
            .Single(index =>
                index.Properties.Count == 1
                && string.Equals(index.Properties[0].Name, nameof(TimeJobEntity.JoinId), StringComparison.Ordinal)
            )
            .GetDatabaseName()!;
        var workflowIdIndexName = entityType
            .GetIndexes()
            .Single(index =>
                index.Properties.Count == 1
                && string.Equals(index.Properties[0].Name, nameof(TimeJobEntity.WorkflowId), StringComparison.Ordinal)
            )
            .GetDatabaseName()!;
        var claimableIndexName = entityType
            .GetIndexes()
            .Single(index =>
                index.GetFilter() is not null
                && index
                    .Properties.Select(p => p.Name)
                    .SequenceEqual([nameof(TimeJobEntity.ScheduledAt), nameof(TimeJobEntity.Id)])
            )
            .GetDatabaseName()!;

        var stampPlan = await _ReadLatestCachedPlanForCurrentDatabaseAsync(
            "%descendants (node_id, depth,%OPTION (MAXRECURSION%",
            ct
        );
        stampPlan
            .Should()
            .NotBeNullOrWhiteSpace("the descendant stamp statement must produce a cached SQL Server plan");
        ScansTable(stampPlan!)
            .Should()
            .BeFalse("scanning TimeJobs blocks on concurrent claimers' root locks; plan:\n{0}", stampPlan);

        var stampReads = _ReadTimeJobsOperators(stampPlan!);
        stampReads
            .Count(x =>
                string.Equals(x.Op, "Index Seek", StringComparison.Ordinal)
                && string.Equals(x.Index, $"[{parentIndexName}]", StringComparison.OrdinalIgnoreCase)
            )
            .Should()
            .BeGreaterThanOrEqualTo(
                2,
                "both the anchor and recursive CTE branches must seek {0}; ops: [{1}]; plan:\n{2}",
                parentIndexName,
                string.Join(", ", stampReads.Select(x => $"{x.Op}({x.Index})")),
                stampPlan
            );
        stampReads
            .Should()
            .OnlyContain(
                x =>
                    (
                        x.Op == "Index Seek"
                        && string.Equals(x.Index, $"[{parentIndexName}]", StringComparison.OrdinalIgnoreCase)
                    )
                    || (
                        x.Op == "Clustered Index Seek"
                        && (
                            string.Equals(x.Index, $"[{primaryKeyName}]", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(x.Index, $"[{workflowPrimaryKeyName}]", StringComparison.OrdinalIgnoreCase)
                        )
                    ),
                "every read in _StampDescendantsAsync must seek {0}, {1}, or {2}; ops: [{3}]; plan:\n{4}",
                parentIndexName,
                primaryKeyName,
                workflowPrimaryKeyName,
                string.Join(", ", stampReads.Select(x => $"{x.Op}({x.Index})")),
                stampPlan
            );

        // Direct root claims must seek PK_TimeJobs for @requested rather than walking the filtered claimable index
        // from ScheduledAt IS NULL (which holds transaction-duration UPDLOCKs on non-matching descendants).
        var directRootClaimPlan = await _ReadLatestCachedPlanForCurrentDatabaseAsync(
            "%OPENJSON(@requested)%UPDATE candidate%",
            ct
        );
        directRootClaimPlan
            .Should()
            .NotBeNullOrWhiteSpace("the direct root claim must produce a cached SQL Server plan");
        ScansTable(directRootClaimPlan!)
            .Should()
            .BeFalse("direct root claims must not scan TimeJobs; plan:\n{0}", directRootClaimPlan);

        var directReads = _ReadTimeJobsOperators(directRootClaimPlan!);
        directReads
            .Should()
            .Contain(
                x =>
                    x.Op == "Clustered Index Seek"
                    && string.Equals(x.Index, $"[{primaryKeyName}]", StringComparison.OrdinalIgnoreCase),
                "the direct root claim must seek {0} for @requested; ops: [{1}]; plan:\n{2}",
                primaryKeyName,
                string.Join(", ", directReads.Select(x => $"{x.Op}({x.Index})")),
                directRootClaimPlan
            );
        directReads
            .Should()
            .OnlyContain(
                x =>
                    (
                        x.Op == "Clustered Index Seek"
                        && (
                            string.Equals(x.Index, $"[{primaryKeyName}]", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(x.Index, $"[{workflowPrimaryKeyName}]", StringComparison.OrdinalIgnoreCase)
                        )
                    )
                    || (
                        x.Op == "Index Seek"
                        && (
                            string.Equals(x.Index, $"[{joinIdIndexName}]", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(x.Index, $"[{workflowIdIndexName}]", StringComparison.OrdinalIgnoreCase)
                        )
                    ),
                "every read in the direct root claim must seek {0}, {1}, {2}, or {3} — never scan or seek the claimable or status indexes; ops: [{4}]; plan:\n{5}",
                primaryKeyName,
                workflowPrimaryKeyName,
                joinIdIndexName,
                workflowIdIndexName,
                string.Join(", ", directReads.Select(x => $"{x.Op}({x.Index})")),
                directRootClaimPlan
            );

        // Small-table fallback sweeps must seek the filtered claimable index past ScheduledAt IS NULL descendants
        // rather than scanning PK_TimeJobs under UPDLOCK.
        var fallbackClaimed = await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);
        fallbackClaimed.Should().NotBeEmpty();

        var fallbackPlan = await _ReadLatestCachedPlanForCurrentDatabaseAsync(
            "%IN ('Idle', 'Queued')%UPDATE candidate%",
            ct
        );
        fallbackPlan
            .Should()
            .NotBeNullOrWhiteSpace("the small-table fallback claim must produce a cached SQL Server plan");
        ScansTable(fallbackPlan!)
            .Should()
            .BeFalse("fallback claims must not scan TimeJobs even on small tables; plan:\n{0}", fallbackPlan);

        var fallbackReads = _ReadTimeJobsOperators(fallbackPlan!);
        fallbackReads
            .Should()
            .Contain(
                x =>
                    x.Op == "Index Seek"
                    && string.Equals(x.Index, $"[{claimableIndexName}]", StringComparison.OrdinalIgnoreCase),
                "small-table fallback claims must seek {0} past ScheduledAt IS NULL descendants; ops: [{1}]; plan:\n{2}",
                claimableIndexName,
                string.Join(", ", fallbackReads.Select(x => $"{x.Op}({x.Index})")),
                fallbackPlan
            );
        fallbackReads
            .Should()
            .OnlyContain(
                x =>
                    (
                        x.Op == "Index Seek"
                        && (
                            string.Equals(x.Index, $"[{claimableIndexName}]", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(x.Index, $"[{joinIdIndexName}]", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(x.Index, $"[{workflowIdIndexName}]", StringComparison.OrdinalIgnoreCase)
                        )
                    )
                    || (
                        x.Op == "Clustered Index Seek"
                        && (
                            string.Equals(x.Index, $"[{primaryKeyName}]", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(x.Index, $"[{workflowPrimaryKeyName}]", StringComparison.OrdinalIgnoreCase)
                        )
                    ),
                "small-table fallback claims must only seek {0}, {1}, {2}, {3}, or {4}; ops: [{5}]; plan:\n{6}",
                claimableIndexName,
                joinIdIndexName,
                workflowIdIndexName,
                primaryKeyName,
                workflowPrimaryKeyName,
                string.Join(", ", fallbackReads.Select(x => $"{x.Op}({x.Index})")),
                fallbackPlan
            );
    }

    /// <summary>
    /// With a backlog of due occurrences, SQL Server expects to meet one soon in time order. Unless the claim states the
    /// claimable index's filter, it walks the finished history from its oldest row, with a lookup for each.
    /// </summary>
    [Fact]
    public async Task cron_fallback_claim_reads_the_claimable_index_and_not_the_finished_history()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync("claim-index-cron-fallback", ct);
        await SeedOccurrenceHistoryAsync(host, ct);

        await using var db = await host
            .Services.GetRequiredService<IDbContextFactory<JobsDbContext>>()
            .CreateDbContextAsync(ct);
        var occurrences = db.Set<CronJobOccurrenceEntity<CronJobEntity>>()
            .Select(x => new
            {
                x.Id,
                x.Status,
                x.ScheduledAt,
            });
        var finished = await occurrences
            .Where(x => x.Status == JobStatus.Succeeded)
            .OrderBy(x => x.ScheduledAt)
            .FirstAsync(ct);
        var due = await occurrences.OrderByDescending(x => x.ScheduledAt).FirstAsync(ct);
        await Fixture.CopyRowAsync<CronJobOccurrenceEntity<CronJobEntity>>(
            host,
            finished.Id,
            Enumerable.Range(1, _FinishedHistory).Select(i => finished.ScheduledAt.AddSeconds(-i)),
            ct
        );
        await Fixture.CopyRowAsync<CronJobOccurrenceEntity<CronJobEntity>>(
            host,
            due.Id,
            Enumerable.Range(1, _DueBacklog).Select(i => due.ScheduledAt.AddMinutes(i)),
            ct
        );
        await using (var connection = Fixture.CreateConnection())
        {
            await connection.OpenAsync(ct);
            await AnalyzeAsync(connection, Fixture.QualifiedCronJobOccurrencesTable, ct);
        }

        // The new statistics retire the plan of any earlier sweep. The host's own sweep may run first; it runs the same
        // statement, so either run leaves the plan.
        _ = await host.Persistence.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct);

        var claimableIndexName = db
            .Model.FindEntityType(typeof(CronJobOccurrenceEntity<CronJobEntity>))!
            .GetIndexes()
            .Single(index =>
                index.GetFilter() is not null
                && index
                    .Properties.Select(p => p.Name)
                    .SequenceEqual([
                        nameof(CronJobOccurrenceEntity<>.ScheduledAt),
                        nameof(CronJobOccurrenceEntity<>.Id),
                    ])
            )
            .GetDatabaseName()!;

        var plan = await _ReadLatestCachedPlanForCurrentDatabaseAsync(
            "%candidate AS (%CronJobOccurrences%IsPaused%",
            ct
        );

        plan.Should().NotBeNullOrWhiteSpace("the claim must produce a cached SQL Server plan");
        ReadsIndex(plan!, claimableIndexName)
            .Should()
            .BeTrue("the claim must find its rows in the claimable index; plan:\n{0}", plan);
    }

    [Fact]
    public async Task descendant_lease_slide_seeks_the_parent_index()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync("claim-index-slide", ct);

        // Three-level chain so SlideClaimedDescendantsAsync executes both depth 1 (with jobs_root_fn) and depth 2.
        var grandchild = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "slide-plan-gc",
            RunCondition = RunCondition.OnSuccess,
        };
        var child = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "slide-plan-child",
            RunCondition = RunCondition.OnSuccess,
            Children = [grandchild],
        };
        var root = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "slide-plan-root",
            Children = [child],
        };
        await host.Persistence.AddTimeJobsAsync([root], ct);
        var acquired = (await host.Persistence.AcquireImmediateTimeJobsAsync([root.Id], ct)).Single();

        var renewed = await host.Persistence.RenewTimeJobLeaseAsync(
            JobsLeaseTables.TimeJob(acquired.Id, acquired.Lease.Generation),
            acquired.Lease.Holder!,
            slideDescendants: true,
            ct
        );
        renewed.Should().Be(JobLeaseRenewalResult.Active);

        await using var db = await host
            .Services.GetRequiredService<IDbContextFactory<JobsDbContext>>()
            .CreateDbContextAsync(ct);
        var parentIndexName = db
            .Model.FindEntityType(typeof(TimeJobEntity))!
            .GetIndexes()
            .Single(index =>
                index.GetFilter() is null
                && index.Properties.Count == 1
                && string.Equals(index.Properties[0].Name, nameof(TimeJobEntity.ParentId), StringComparison.Ordinal)
            )
            .GetDatabaseName()!;

        var depth1Plan = await _ReadLatestCachedPlanForCurrentDatabaseAsync(
            "%jobs_deadline%jobs_root_fn%jobs_node%",
            excludePattern: null,
            ct
        );
        var depth2Plan = await _ReadLatestCachedPlanForCurrentDatabaseAsync(
            "%jobs_deadline%jobs_node%",
            excludePattern: "%jobs_root_fn%",
            ct
        );

        _AssertPlanSeeksIndex(depth1Plan, parentIndexName, "depth-1 descendant lease slide");
        _AssertPlanSeeksIndex(depth2Plan, parentIndexName, "depth-2 descendant lease slide");
    }

    /// <summary>
    /// Finding a claimed tree's children seeks at every level width. Past a few hundred parents the optimizer prefers to
    /// read whole indexes, which waits for rows another transaction holds while the root's lease runs down.
    /// </summary>
    [Fact]
    public async Task descendant_lease_discovery_seeks_the_parent_index()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync("claim-index-discovery", ct);

        // EF Core sends level 2's parents as one parameter each, and as JSON once SQL Server cannot bind that many.
        foreach (var childCount in (int[])[300, 2200])
        {
            var root = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "discovery-plan-root",
                Children =
                [
                    .. Enumerable
                        .Range(0, childCount)
                        .Select(_ => new TimeJobEntity
                        {
                            Id = Guid.NewGuid(),
                            Function = "discovery-plan-child",
                            RunCondition = RunCondition.OnSuccess,
                        }),
                ],
            };
            await host.Persistence.AddTimeJobsAsync([root], ct);

            var acquired = (await host.Persistence.AcquireImmediateTimeJobsAsync([root.Id], ct)).Single();
            acquired.Children.Should().HaveCount(childCount);
        }

        await using var db = await host
            .Services.GetRequiredService<IDbContextFactory<JobsDbContext>>()
            .CreateDbContextAsync(ct);
        var parentIndexName = db
            .Model.FindEntityType(typeof(TimeJobEntity))!
            .GetIndexes()
            .Single(index =>
                index.GetFilter() is null
                && index.Properties.Count == 1
                && string.Equals(index.Properties[0].Name, nameof(TimeJobEntity.ParentId), StringComparison.Ordinal)
            )
            .GetDatabaseName()!;

        // Of the statements an acquire sends, only discovery selects exactly these two columns. Each "_" stands for a delimiter or the table alias.
        const string discovery = "%SELECT ___._Id_, ___._ParentId_%FROM%";
        var depth1Plan = await _ReadLatestCachedPlanForCurrentDatabaseAsync(discovery + " JOIN %", ct);
        var parameterListPlan = await _ReadLatestCachedPlanForCurrentDatabaseAsync(
            discovery + "IN (@%",
            excludePattern: "% JOIN %",
            ct
        );
        var jsonListPlan = await _ReadLatestCachedPlanForCurrentDatabaseAsync(discovery + "OPENJSON%", ct);

        _AssertPlanSeeksIndex(depth1Plan, parentIndexName, "depth-1 descendant lease discovery");
        _AssertPlanSeeksIndex(parameterListPlan, parentIndexName, "depth-2 discovery over a parameter list");
        _AssertPlanSeeksIndex(jsonListPlan, parentIndexName, "depth-2 discovery over a JSON list");
    }

    /// <summary>
    /// The scheduler's read of the next workflow deadline names the index it finds a workflow's jobs by. The optimizer picks
    /// that index on most tables by itself, but on some statistics it scans the jobs instead, and a scan waits for every job
    /// row an open transaction has written. So the check is that both statements leave it no choice, not which plan it chose.
    /// </summary>
    [Fact]
    public async Task workflow_deadline_read_is_pinned_to_the_workflow_index()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "claim-index-deadline",
            configureJobs: static jobs => jobs.AddModule<CompensationTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );
        var deadline = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var workflow = JobWorkflow
            .Named("deadline-plan")
            .Deadline(deadline)
            .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"), new JobOptions { Retries = 0 });
        await host.Services.GetRequiredService<IJobScheduler>().EnqueueAsync(workflow.Build(), ct);

        var peek = await host.Persistence.GetNextWorkflowDeadlineAsync(ct);
        peek.NextWakeAt.Should().Be(deadline);

        var plan = await _ReadLatestCachedPlanForCurrentDatabaseAsync(
            "%SELECT TOP (1) @readyDue = %@backedOffDue%",
            ct
        );

        // The due and the backed-off statement each look a workflow up.
        await _AssertPlanForcesGroupSeeksAsync(host, plan, expectedCount: 2, "deadline read", ct);
    }

    /// <summary>
    /// The scheduler's look for the next due job leaves out a join or a workflow's end while another job of its group is
    /// unfinished, and the optimizer likes to find that job through the index on the status. The start of a job locks the row
    /// and then that index's entry, so a look that reads them the other way round deadlocks with it. The check is that both
    /// statements leave the optimizer no choice, not which plan it chose.
    /// </summary>
    [Fact]
    public async Task time_job_peek_group_checks_are_pinned_to_the_group_indexes()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "claim-index-peek-groups",
            runBackgroundServices: false,
            cancellationToken: ct
        );
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "peek-plan",
            ScheduledAt = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero),
        };
        await host.Persistence.AddTimeJobsAsync([job], ct);

        (await host.Persistence.GetEarliestTimeJobsAsync(ct)).Jobs.Should().ContainSingle();

        // Each "_" stands for a delimiter. The first statement finds the earliest due time, the second the rows due then.
        const string skipping = "%FROM%WITH (READPAST%";
        var earliestPlan = await _ReadLatestCachedPlanForCurrentDatabaseAsync(
            "%SELECT TOP(1)%_StoreNow_" + skipping,
            ct
        );
        var windowPlan = await _ReadLatestCachedPlanForCurrentDatabaseAsync("%SELECT TOP(@%._Culture_" + skipping, ct);

        foreach (var (plan, label) in new[] { (earliestPlan, "earliest due time"), (windowPlan, "rows due then") })
        {
            await _AssertPlanForcesGroupSeeksAsync(host, plan, expectedCount: 1, label, ct);
            await _AssertPlanForcesGroupSeeksAsync(
                host,
                plan,
                expectedCount: 1,
                label,
                ct,
                groupColumn: nameof(TimeJobEntity.JoinId)
            );
        }
    }

    /// <summary>
    /// Reading a workflow counts its steps by status, and the optimizer likes to answer that from the index on the status.
    /// A status write locks the job row and then that index's entry, so a count that reads them the other way round
    /// deadlocks with it. The check is that both counts leave the optimizer no choice, not which plan it chose.
    /// </summary>
    [Fact]
    public async Task workflow_status_counts_are_pinned_to_the_workflow_index()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "claim-index-counts",
            configureJobs: static jobs => jobs.AddModule<CompensationTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );
        var workflow = JobWorkflow
            .Named("counts-plan")
            .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"), new JobOptions { Retries = 0 });
        var workflowId = await host.Services.GetRequiredService<IJobScheduler>().EnqueueAsync(workflow.Build(), ct);

        var run = await host.Persistence.GetWorkflowAsync(workflowId, ct);
        run.Should().NotBeNull();

        // Each "_" stands for a delimiter.
        const string counts = "%_Status_, COUNT(*) AS _Count_%_CompensationForStepId_ ";
        var stepsPlan = await _ReadLatestCachedPlanForCurrentDatabaseAsync(counts + "IS NULL%", ct);
        var undoPlan = await _ReadLatestCachedPlanForCurrentDatabaseAsync(counts + "IS NOT NULL%", ct);

        await _AssertPlanForcesGroupSeeksAsync(host, stepsPlan, expectedCount: 1, "step count", ct);
        await _AssertPlanForcesGroupSeeksAsync(host, undoPlan, expectedCount: 1, "undo step count", ct);
    }

    [Fact]
    public async Task idempotency_sweep_seeks_the_expiry_index()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync("claim-index-sweeps", start: false, cancellationToken: ct);
        await using var db = await host
            .Services.GetRequiredService<IDbContextFactory<JobsDbContext>>()
            .CreateDbContextAsync(ct);
        var past = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var future = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);
        const int kept = 3_000;
        const int expired = 5;
        db.AddRange(
            Enumerable
                .Range(0, kept + expired)
                .Select(i => new JobIdempotencyReservationEntity
                {
                    ScopeKey = "sweep-plan",
                    Function = "sweep-plan",
                    ContractVersion = "1",
                    IdempotencyKey = i.ToString(CultureInfo.InvariantCulture),
                    JobId = Guid.NewGuid(),
                    ExpiresAt = i < expired ? past : future,
                    CreatedAt = past,
                    UpdatedAt = past,
                })
        );
        await db.SaveChangesAsync(ct);

        await using var connection = Fixture.CreateConnection();
        await connection.OpenAsync(ct);
        await AnalyzeAsync(connection, JobsEntityTable.For<JobIdempotencyReservationEntity>(db).Name, ct);

        (await host.Persistence.DeleteExpiredIdempotencyReservationsAsync(ct)).Should().Be(expired);
        var reservationPlan = await _ReadLatestCachedPlanForCurrentDatabaseAsync(
            "%DELETE reservation%IdempotencyReservations%",
            ct
        );
        reservationPlan.Should().NotBeNullOrWhiteSpace("the sweep must leave a cached SQL Server plan");

        // The table has two indexes, and the delete looks up nothing in the clustered one but the rows it found.
        reservationPlan.Should().Contain("PhysicalOp=\"Index Seek\"", "the expiry index finds the expired rows");
        ScansTable(reservationPlan!).Should().BeFalse("the sweep must not walk the live rows; {0}", reservationPlan);
    }

    private static async Task _AssertPlanForcesGroupSeeksAsync(
        StartedJobsHost host,
        string? plan,
        int expectedCount,
        string label,
        CancellationToken ct,
        string groupColumn = nameof(TimeJobEntity.WorkflowId)
    )
    {
        await using var db = await host
            .Services.GetRequiredService<IDbContextFactory<JobsDbContext>>()
            .CreateDbContextAsync(ct);
        var indexName = db
            .Model.FindEntityType(typeof(TimeJobEntity))!
            .GetIndexes()
            .Single(index =>
                index.Properties.Count == 1
                && string.Equals(index.Properties[0].Name, groupColumn, StringComparison.Ordinal)
            )
            .GetDatabaseName()!;

        plan.Should().NotBeNullOrWhiteSpace("the {0} must produce a cached SQL Server plan", label);
        var reads = XDocument
            .Parse(plan!)
            .Descendants(_ShowPlanNs + "IndexScan")
            .Where(x =>
                string.Equals(
                    x.Element(_ShowPlanNs + "Object")?.Attribute("Index")?.Value,
                    $"[{indexName}]",
                    StringComparison.OrdinalIgnoreCase
                )
            )
            .ToArray();
        reads.Should().HaveCount(expectedCount, "the {0} must look its group up by index; plan:\n{1}", label, plan);
        reads
            .Should()
            .OnlyContain(
                x => (bool?)x.Attribute("ForcedIndex") == true && (bool?)x.Attribute("ForceSeek") == true,
                "the {0} must force a seek on {1}; plan:\n{2}",
                label,
                indexName,
                plan
            );
        // A seek on "is not null" is reported as a seek but reads the jobs of every group.
        reads
            .Descendants(_ShowPlanNs + "SeekKeys")
            .Should()
            .OnlyContain(
                x => x.Elements(_ShowPlanNs + "Prefix").Any(p => (string?)p.Attribute("ScanType") == "EQ"),
                "the {0} must seek one group at a time; plan:\n{1}",
                label,
                plan
            );
    }

    private static (string Op, string Index)[] _ReadTimeJobsOperators(string plan)
    {
        var doc = XDocument.Parse(plan);
        return
        [
            .. doc.Descendants(_ShowPlanNs + "RelOp")
                .Where(rel =>
                    rel.Attribute("PhysicalOp")?.Value
                        is "Index Seek"
                            or "Index Scan"
                            or "Clustered Index Seek"
                            or "Clustered Index Scan"
                            or "Table Scan"
                            or "Key Lookup"
                )
                .Select(rel =>
                    (
                        Op: rel.Attribute("PhysicalOp")?.Value ?? string.Empty,
                        Index: rel.Element(_ShowPlanNs + "IndexScan")
                            ?.Element(_ShowPlanNs + "Object")
                            ?.Attribute("Index")
                            ?.Value
                            ?? string.Empty
                    )
                )
                .Where(x => !string.IsNullOrEmpty(x.Index)),
        ];
    }

    private void _AssertPlanSeeksIndex(string? plan, string indexName, string label)
    {
        plan.Should().NotBeNullOrWhiteSpace("the {0} must produce a cached SQL Server plan", label);
        ScansTable(plan!).Should().BeFalse("the {0} must not scan TimeJobs; plan:\n{1}", label, plan);

        var reads = _ReadTimeJobsOperators(plan!);
        reads
            .Count(x =>
                string.Equals(x.Op, "Index Seek", StringComparison.Ordinal)
                && string.Equals(x.Index, $"[{indexName}]", StringComparison.OrdinalIgnoreCase)
            )
            .Should()
            .BeGreaterThanOrEqualTo(
                1,
                "the {0} must seek {1}; ops: [{2}]; plan:\n{3}",
                label,
                indexName,
                string.Join(", ", reads.Select(x => $"{x.Op}({x.Index})")),
                plan
            );
        // A seek on "is not null" is reported as a seek but reads every child in the table. A long parameter list seeks
        // merged ranges, which are closed at both ends, instead of one equal key at a time.
        XDocument
            .Parse(plan!)
            .Descendants(_ShowPlanNs + "SeekKeys")
            .Should()
            .OnlyContain(
                x =>
                    x.Elements(_ShowPlanNs + "Prefix").Any(p => (string?)p.Attribute("ScanType") == "EQ")
                    || (x.Element(_ShowPlanNs + "StartRange") != null && x.Element(_ShowPlanNs + "EndRange") != null),
                "every seek in the {0} must be bounded by its keys; plan:\n{1}",
                label,
                plan
            );
        reads
            .Should()
            .NotContain(
                x => x.Op == "Index Scan" || x.Op == "Clustered Index Scan" || x.Op == "Table Scan",
                "the {0} must not scan any index; ops: [{1}]; plan:\n{2}",
                label,
                string.Join(", ", reads.Select(x => $"{x.Op}({x.Index})")),
                plan
            );
    }

    private async Task<string?> _ReadLatestCachedPlanForCurrentDatabaseAsync(
        string sqlLikePattern,
        string? excludePattern,
        CancellationToken ct
    )
    {
        await using var connection = Fixture.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT TOP (1) CAST(qp.query_plan AS nvarchar(max))
            FROM sys.dm_exec_query_stats AS qs
            CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS st
            CROSS APPLY sys.dm_exec_query_plan(qs.plan_handle) AS qp
            CROSS APPLY sys.dm_exec_plan_attributes(qs.plan_handle) AS pa
            WHERE pa.attribute = 'dbid'
              AND TRY_CAST(pa.value AS int) = DB_ID()
              AND st.text LIKE @pattern
              AND (@excludePattern IS NULL OR st.text NOT LIKE @excludePattern)
              AND st.text NOT LIKE '%sys.dm_exec_query_stats%'
            ORDER BY qs.last_execution_time DESC;
            """;
        var param = command.CreateParameter();
        param.ParameterName = "@pattern";
        param.Value = sqlLikePattern;
        command.Parameters.Add(param);

        var excludeParam = command.CreateParameter();
        excludeParam.ParameterName = "@excludePattern";
        excludeParam.Value = (object?)excludePattern ?? DBNull.Value;
        command.Parameters.Add(excludeParam);

        return await command.ExecuteScalarAsync(ct) as string;
    }

    private Task<string?> _ReadLatestCachedPlanForCurrentDatabaseAsync(string sqlLikePattern, CancellationToken ct) =>
        _ReadLatestCachedPlanForCurrentDatabaseAsync(sqlLikePattern, excludePattern: null, ct);

    // An UPDATE's plan also names every index it maintains, so only the operators that read rows count.
    protected override bool ReadsIndex(string plan, string indexName) =>
        _ReadTimeJobsOperators(plan)
            .Any(x => string.Equals(x.Index, $"[{indexName}]", StringComparison.OrdinalIgnoreCase));

    protected override bool Sorts(string plan) => plan.Contains("PhysicalOp=\"Sort\"", StringComparison.Ordinal);

    protected override bool ScansTable(string plan) =>
        plan.Contains("PhysicalOp=\"Table Scan\"", StringComparison.Ordinal)
        || plan.Contains("PhysicalOp=\"Clustered Index Scan\"", StringComparison.Ordinal);

    protected override async Task AnalyzeAsync(DbConnection connection, string qualifiedTable, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE STATISTICS {qualifiedTable} WITH FULLSCAN;";
        await command.ExecuteNonQueryAsync(ct);
    }

    protected override async Task<string> ExplainAsync(DbCommand command, CancellationToken ct)
    {
        // STATISTICS XML runs the statement and appends its actual plan as an extra result set; the transaction is
        // rolled back so a claim statement leaves no trace.
        var connection = command.Connection!;
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using (var on = connection.CreateCommand())
        {
            on.Transaction = transaction;
            on.CommandText = "SET STATISTICS XML ON;";
            await on.ExecuteNonQueryAsync(ct);
        }

        command.Transaction = transaction;
        var plans = new StringBuilder();
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            do
            {
                while (await reader.ReadAsync(ct))
                {
                    for (var i = 0; i < reader.FieldCount; i++)
                    {
                        if (
                            reader.GetValue(i) is string text
                            && text.StartsWith("<ShowPlanXML", StringComparison.Ordinal)
                        )
                        {
                            plans.AppendLine(text);
                        }
                    }
                }
            } while (await reader.NextResultAsync(ct));
        }

        await transaction.RollbackAsync(ct);
        return plans.ToString();
    }
}
