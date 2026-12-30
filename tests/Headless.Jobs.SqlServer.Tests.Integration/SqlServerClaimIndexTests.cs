// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Sql.SqlServer;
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

    private static readonly JobsRelationalTables _Tables = new(
        SqlServerDialect.Instance,
        HeadlessStorageDefaults.Schema
    );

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
        var recorder = new JobsCommandRecorder();
        await using var host = await Fixture.StartHostAsync(
            "claim-index-descendants",
            interceptor: recorder,
            cancellationToken: ct
        );

        // Seed 101 three-level trees (303 rows, 202 idle descendants) so the optimizer sees the multi-tree cardinality
        // at which an unpinned claim scans the claimable index from its ScheduledAt IS NULL end under UPDLOCK.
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
        recorder.Clear();
        var claimed = await host.Persistence.QueueTimeJobsAsync(half, ct).ToArrayAsync(ct);
        claimed.Should().HaveCount(half.Length);
        var directStatements = _TimeJobStatements(recorder);

        var parentIndexName = _Tables.TimeJobs.ParentIdIndex;
        var claimableIndexName = _Tables.TimeJobs.ClaimableIndex;
        var discoveries = 0;

        foreach (var statement in directStatements)
        {
            var plan = await _ReadCachedPlanAsync(statement, ct);
            ScansTable(plan)
                .Should()
                .BeFalse("a direct claim must not scan; statement:\n{0}\nplan:\n{1}", statement, plan);

            // Walking the claimable index from its ScheduledAt IS NULL end holds update locks on other trees'
            // descendants for the whole transaction.
            ReadsIndex(plan, claimableIndexName)
                .Should()
                .BeFalse("a direct claim reads rows by id; statement:\n{0}\nplan:\n{1}", statement, plan);

            if (statement.Contains("AS child", StringComparison.Ordinal))
            {
                _AssertPlanSeeksIndex(plan, parentIndexName, "descendant discovery");
                discoveries++;
            }
        }

        discoveries.Should().BeGreaterThanOrEqualTo(2, "the claim walks both levels below its roots");

        // Small-table fallback sweeps must seek the filtered claimable index past ScheduledAt IS NULL descendants
        // rather than scanning the primary key under UPDLOCK.
        recorder.Clear();
        var fallbackClaimed = await host.Persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);
        fallbackClaimed.Should().NotBeEmpty();
        var fallbackStatement = _TimeJobStatements(recorder)
            .First(statement => statement.Contains("READPAST", StringComparison.Ordinal));
        var fallbackPlan = await _ReadCachedPlanAsync(fallbackStatement, ct);

        ScansTable(fallbackPlan)
            .Should()
            .BeFalse("fallback claims must not scan TimeJobs even on small tables; plan:\n{0}", fallbackPlan);
        // The claimable index has no lower bound to seek from, so only the index and the join gates' reads are pinned.
        string[] seekableIndexes = [claimableIndexName, _Tables.TimeJobs.JoinIdIndex, _Tables.TimeJobs.WorkflowIdIndex];
        string[] primaryKeys = [_Tables.TimeJobs.PrimaryKey, _Tables.WorkflowInstances.PrimaryKey];
        var fallbackReads = _ReadTimeJobsOperators(fallbackPlan);
        fallbackReads
            .Should()
            .Contain(
                x =>
                    x.Op == "Index Seek"
                    && x.Index.Equals($"[{claimableIndexName}]", StringComparison.OrdinalIgnoreCase),
                "the small-table fallback claim must seek {0}; plan:\n{1}",
                claimableIndexName,
                fallbackPlan
            );
        fallbackReads
            .Should()
            .OnlyContain(
                x =>
                    (x.Op == "Index Seek" && seekableIndexes.Any(name => x.Index == $"[{name}]"))
                    || (x.Op == "Clustered Index Seek" && primaryKeys.Any(name => x.Index == $"[{name}]")),
                "the small-table fallback claim must only seek its own indexes; plan:\n{0}",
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
        var recorder = new JobsCommandRecorder();
        await using var host = await Fixture.StartHostAsync(
            "claim-index-cron-fallback",
            interceptor: recorder,
            cancellationToken: ct
        );
        await SeedOccurrenceHistoryAsync(host, ct);

        await using var db = JobsTestDb.For(host.Services);
        var occurrences = await db.Set<CronJobOccurrenceEntity>().AsNoTracking().ToListAsync(ct);
        var finished = occurrences.Where(x => x.Status == JobStatus.Succeeded).OrderBy(x => x.ScheduledAt).First();
        var due = occurrences.OrderByDescending(x => x.ScheduledAt).First();
        await Fixture.CopyRowAsync<CronJobOccurrenceEntity>(
            finished.Id,
            Enumerable.Range(1, _FinishedHistory).Select(i => finished.ScheduledAt.AddSeconds(-i)),
            ct
        );
        await Fixture.CopyRowAsync<CronJobOccurrenceEntity>(
            due.Id,
            Enumerable.Range(1, _DueBacklog).Select(i => due.ScheduledAt.AddMinutes(i)),
            ct
        );
        await using (var connection = Fixture.CreateConnection())
        {
            await connection.OpenAsync(ct);
            await AnalyzeAsync(connection, Fixture.QualifiedCronJobOccurrencesTable, ct);
        }

        // The new statistics retire the plan of any earlier sweep.
        recorder.Clear();
        _ = await host.Persistence.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct);
        var statement = recorder.Statements.First(text =>
            text.Contains(_Tables.CronJobOccurrences.TableName, StringComparison.Ordinal)
            && text.Contains("READPAST", StringComparison.Ordinal)
        );
        var plan = await _ReadCachedPlanAsync(statement, ct);

        ReadsIndex(plan, _Tables.CronJobOccurrences.ClaimableIndex)
            .Should()
            .BeTrue("the claim must find its rows in the claimable index; plan:\n{0}", plan);
    }

    [Fact]
    public async Task descendant_lease_slide_seeks_the_parent_index()
    {
        var ct = AbortToken;
        var recorder = new JobsCommandRecorder();
        await using var host = await Fixture.StartHostAsync(
            "claim-index-slide",
            interceptor: recorder,
            cancellationToken: ct
        );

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

        recorder.Clear();
        var renewed = await host.Persistence.RenewTimeJobLeaseAsync(
            JobsLeaseTables.TimeJob(acquired.Id, acquired.Lease.Generation),
            acquired.Lease.Holder!,
            slideDescendants: true,
            ct
        );
        renewed.Should().Be(JobLeaseRenewalResult.Active);

        var slides = recorder.Statements.Where(text => text.Contains("jobs_node", StringComparison.Ordinal)).ToArray();
        slides.Should().HaveCountGreaterThanOrEqualTo(2, "the slide walks both levels below the root");

        foreach (var slide in slides)
        {
            _AssertPlanSeeksIndex(
                await _ReadCachedPlanAsync(slide, ct),
                _Tables.TimeJobs.ParentIdIndex,
                "descendant lease slide"
            );
        }
    }

    /// <summary>
    /// Finding a claimed tree's children seeks at every level width. Past a few hundred parents the optimizer prefers to
    /// read whole indexes, which waits for rows another transaction holds while the root's lease runs down.
    /// </summary>
    [Fact]
    public async Task descendant_lease_discovery_seeks_the_parent_index()
    {
        var ct = AbortToken;
        var recorder = new JobsCommandRecorder();
        await using var host = await Fixture.StartHostAsync(
            "claim-index-discovery",
            interceptor: recorder,
            cancellationToken: ct
        );

        // Both a level narrower and one wider than the optimizer's preference for whole-index reads.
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

            recorder.Clear();
            var acquired = (await host.Persistence.AcquireImmediateTimeJobsAsync([root.Id], ct)).Single();
            acquired.Children.Should().HaveCount(childCount);

            // The walk that leases the children and the load that returns them both find them by parent.
            var discoveries = recorder
                .Statements.Where(text =>
                    text.Contains("AS child", StringComparison.Ordinal)
                    || text.Contains(
                        $"WITH (INDEX({_Tables.TimeJobs.ParentIdIndex}), FORCESEEK)",
                        StringComparison.Ordinal
                    )
                )
                .Distinct()
                .ToArray();
            discoveries.Should().HaveCountGreaterThanOrEqualTo(2);

            foreach (var discovery in discoveries)
            {
                _AssertPlanSeeksIndex(
                    await _ReadCachedPlanAsync(discovery, ct),
                    _Tables.TimeJobs.ParentIdIndex,
                    $"descendant discovery over {childCount} children"
                );
            }
        }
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
        var recorder = new JobsCommandRecorder();
        await using var host = await Fixture.StartHostAsync(
            "claim-index-deadline",
            interceptor: recorder,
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

        recorder.Clear();
        var peek = await host.Persistence.GetNextWorkflowDeadlineAsync(ct);
        peek.NextWakeAt.Should().Be(deadline);

        var plan = await _ReadCachedPlanAsync(
            recorder.Statements.Single(text => text.Contains("@readyDue", StringComparison.Ordinal)),
            ct
        );

        // The due and the backed-off statement each look a workflow up.
        _AssertPlanForcesGroupSeeks(plan, expectedCount: 2, _Tables.TimeJobs.WorkflowIdIndex, "deadline read");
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
        var recorder = new JobsCommandRecorder();
        await using var host = await Fixture.StartHostAsync(
            "claim-index-peek-groups",
            interceptor: recorder,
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

        recorder.Clear();
        (await host.Persistence.GetEarliestTimeJobsAsync(ct)).Jobs.Should().ContainSingle();

        // The first statement finds the earliest due time, the second the rows due then.
        var peeks = recorder
            .Statements.Where(text =>
                text.Contains("READPAST", StringComparison.Ordinal)
                && text.Contains(_Tables.TimeJobs.JoinId, StringComparison.Ordinal)
            )
            .ToArray();
        peeks.Should().HaveCount(2);

        foreach (var (statement, label) in new[] { (peeks[0], "earliest due time"), (peeks[1], "rows due then") })
        {
            var plan = await _ReadCachedPlanAsync(statement, ct);
            _AssertPlanForcesGroupSeeks(plan, expectedCount: 1, _Tables.TimeJobs.WorkflowIdIndex, label);
            _AssertPlanForcesGroupSeeks(plan, expectedCount: 1, _Tables.TimeJobs.JoinIdIndex, label);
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
        var recorder = new JobsCommandRecorder();
        await using var host = await Fixture.StartHostAsync(
            "claim-index-counts",
            interceptor: recorder,
            configureJobs: static jobs => jobs.AddModule<CompensationTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );
        var workflow = JobWorkflow
            .Named("counts-plan")
            .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"), new JobOptions { Retries = 0 });
        var workflowId = await host.Services.GetRequiredService<IJobScheduler>().EnqueueAsync(workflow.Build(), ct);

        recorder.Clear();
        var run = await host.Persistence.GetWorkflowAsync(workflowId, ct);
        run.Should().NotBeNull();

        var counts = recorder.Statements.Where(text => text.Contains("COUNT(*)", StringComparison.Ordinal)).ToArray();
        counts.Should().HaveCount(2, "the steps and their undo jobs are counted apart");

        foreach (var (statement, label) in new[] { (counts[0], "step count"), (counts[1], "undo step count") })
        {
            _AssertPlanForcesGroupSeeks(
                await _ReadCachedPlanAsync(statement, ct),
                expectedCount: 1,
                _Tables.TimeJobs.WorkflowIdIndex,
                label
            );
        }
    }

    [Fact]
    public async Task idempotency_sweep_seeks_the_expiry_index()
    {
        var ct = AbortToken;
        var recorder = new JobsCommandRecorder();
        await using var host = await Fixture.StartHostAsync(
            "claim-index-sweeps",
            start: false,
            interceptor: recorder,
            cancellationToken: ct
        );
        await using var db = JobsTestDb.For(host.Services);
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
        await AnalyzeAsync(connection, _Tables.IdempotencyReservations.Sql, ct);

        recorder.Clear();
        (await host.Persistence.DeleteExpiredIdempotencyReservationsAsync(ct)).Should().Be(expired);
        var reservationPlan = await _ReadCachedPlanAsync(
            recorder.Statements.First(text => text.Contains("DELETE", StringComparison.Ordinal)),
            ct
        );

        // The table has two indexes, and the delete looks up nothing in the clustered one but the rows it found.
        reservationPlan.Should().Contain("PhysicalOp=\"Index Seek\"", "the expiry index finds the expired rows");
        ScansTable(reservationPlan).Should().BeFalse("the sweep must not walk the live rows; {0}", reservationPlan);
    }

    private static void _AssertPlanForcesGroupSeeks(string plan, int expectedCount, string indexName, string label)
    {
        var reads = XDocument
            .Parse(plan)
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

    private void _AssertPlanSeeksIndex(string plan, string indexName, string label)
    {
        ScansTable(plan).Should().BeFalse("the {0} must not scan TimeJobs; plan:\n{1}", label, plan);

        var reads = _ReadTimeJobsOperators(plan);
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
            .Parse(plan)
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

    private static string[] _TimeJobStatements(JobsCommandRecorder recorder) =>
        [
            .. recorder
                .Statements.Where(text => text.Contains(_Tables.TimeJobs.TableName, StringComparison.Ordinal))
                .Distinct(),
        ];

    /// <summary>The newest cached plan of a statement, found by the exact text the store sent.</summary>
    private async Task<string> _ReadCachedPlanAsync(string statement, CancellationToken ct)
    {
        await using var connection = Fixture.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        // A parameterized statement is cached behind its parameter declarations, so it is matched by its end.
        // The plan is read only for the chosen handle: reading it for another test's database while that database is
        // being dropped fails with "in transition".
        command.CommandText = """
            SELECT CAST(qp.query_plan AS nvarchar(max))
            FROM (
                SELECT TOP (1) qs.plan_handle
                FROM sys.dm_exec_query_stats AS qs
                CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS st
                CROSS APPLY sys.dm_exec_plan_attributes(qs.plan_handle) AS pa
                WHERE pa.attribute = 'dbid'
                  AND TRY_CAST(pa.value AS int) = DB_ID()
                  AND DATALENGTH(st.text) >= DATALENGTH(@statement)
                  AND SUBSTRING(st.text, (DATALENGTH(st.text) - DATALENGTH(@statement)) / 2 + 1, DATALENGTH(@statement) / 2)
                      = @statement
                ORDER BY qs.last_execution_time DESC
            ) AS latest
            CROSS APPLY sys.dm_exec_query_plan(latest.plan_handle) AS qp;
            """;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@statement";
        parameter.DbType = DbType.String;
        parameter.Size = -1;
        parameter.Value = statement;
        command.Parameters.Add(parameter);

        var plan = await command.ExecuteScalarAsync(ct) as string;
        plan.Should().NotBeNullOrWhiteSpace("the statement must leave a cached SQL Server plan:\n{0}", statement);

        return plan!;
    }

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
