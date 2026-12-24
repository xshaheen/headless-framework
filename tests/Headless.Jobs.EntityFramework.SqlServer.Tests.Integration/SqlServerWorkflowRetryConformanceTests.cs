// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Globalization;
using System.Xml.Linq;
using Headless.Jobs;
using Headless.Jobs.Infrastructure;
using Headless.Testing;
using Headless.Testing.Testcontainers;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Shared SQL Server workflow retry conformance base, adding a two-workflow stale-sweep vs uncommitted-retry race
/// test that proves the skip guard reads the committed parent row rather than a pre-retry snapshot under both
/// READ COMMITTED and READ_COMMITTED_SNAPSHOT.
/// </summary>
public abstract class SqlServerWorkflowRetryConformanceTestsBase<TFixture>(TFixture fixture)
    : JobsWorkflowRetryConformanceTests<TFixture>(fixture)
    where TFixture : SqlServerJobsCoordinationFixture
{
    [Fact]
    public async Task stale_sweep_blocking_on_uncommitted_retry_reads_committed_parent_under_rcsi()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "sql-retry-rcsi-sweep",
            configureJobs: static jobs => jobs.AddModule<WorkflowRetryTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );

        var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var provider = (JobsEfCorePersistenceProvider<JobsDbContext, TimeJobEntity, CronJobEntity>)store;
        var dbFactory = host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        var now = new DateTimeOffset(
            DateTime.SpecifyKind((await store.GetNextWorkflowDeadlineAsync(ct)).StoreUtcNow!.Value, DateTimeKind.Utc)
        );

        // Guarantee childAId sorts strictly before childBId in SQL Server's uniqueidentifier order (byte 10 is most
        // significant) so the skip UPDATE processes workflow A first, captures its statement snapshot, and then blocks
        // on workflow B's uncommitted retry lock.
        var baseBytes = Guid.NewGuid().ToByteArray();
        var bytesA = (byte[])baseBytes.Clone();
        var bytesB = (byte[])baseBytes.Clone();
        bytesA[10] = (byte)(bytesA[10] & 0x7F);
        bytesB[10] = (byte)(bytesA[10] | 0x80);
        var childAId = new Guid(bytesA);
        var childBId = new Guid(bytesB);

        var wfAId = Guid.NewGuid();
        var compAId = Guid.NewGuid();
        var wfBId = Guid.NewGuid();
        var compBId = Guid.NewGuid();

        await _SeedFailedRootWithIdleOnSuccessChildAsync(store, wfAId, childAId, compAId, "rcsi-sweep-a", now, ct);
        await _SeedFailedRootWithIdleOnSuccessChildAsync(store, wfBId, childBId, compBId, "rcsi-sweep-b", now, ct);

        var retryHoldingLocks = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetryCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<WorkflowRepairResult>? retryTask = null;

        provider.OnRetryWorkflowBeforeCommit = async _ =>
        {
            retryHoldingLocks.TrySetResult();
            await releaseRetryCommit.Task.WaitAsync(ct);
        };

        provider.OnBeforeReconcileMismatchSkipAsync = async () =>
        {
            // Another node settles workflow B, then an operator starts RetryWorkflowAsync on B and holds locks
            // right before commit so the sweep UPDATE starts while B's retry is uncommitted.
            await _SettleFailedWorkflowWithSkippedChildAsync(dbFactory, wfBId, childBId, now, ct);

            var rev = (await store.GetWorkflowAsync(wfBId, ct))!.Revision;
            retryTask = store.RetryWorkflowAsync(
                wfBId,
                new JobWorkflowRepair
                {
                    ExpectedRevision = rev,
                    Actor = "ops",
                    Reason = "retry-rcsi-sweep-race",
                },
                null,
                false,
                ct
            );

            await retryHoldingLocks.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        };

        try
        {
            var sweepTask = store.SkipStrandedTimedChildrenAsync(ct);

            await retryHoldingLocks.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);

            // Wait until THIS database's sweep UPDATE blocks on B's child row lock (after having updated A's child and
            // established its RCSI statement snapshot), then commit the retry.
            await Eventually.UntilAsync(
                async probeCt =>
                {
                    await using var checkConn = (SqlConnection)Fixture.CreateConnection();
                    await checkConn.OpenAsync(probeCt);
                    await using var checkCmd = checkConn.CreateCommand();
                    checkCmd.CommandText = """
                        SELECT COUNT(*)
                        FROM sys.dm_exec_requests
                        WHERE blocking_session_id <> 0
                          AND database_id = DB_ID();
                        """;
                    return Convert.ToInt32(await checkCmd.ExecuteScalarAsync(probeCt), CultureInfo.InvariantCulture)
                        > 0;
                },
                static blocked => blocked,
                timeout: TimeSpan.FromSeconds(10),
                interval: TimeSpan.FromMilliseconds(20),
                cancellationToken: ct
            );

            releaseRetryCommit.TrySetResult();

            var skipped = await sweepTask;
            var retryResult = await retryTask!;

            retryResult.Accepted.Should().BeTrue();
            skipped
                .Should()
                .Be(1, "only workflow A's child should be skipped; retried workflow B's child must remain Idle");
            (await store.GetTimeJobByIdAsync(childAId, ct))!.Status.Should().Be(JobStatus.Skipped);
            (await store.GetTimeJobByIdAsync(wfBId, ct))!.Status.Should().Be(JobStatus.Idle);
            (await store.GetTimeJobByIdAsync(childBId, ct))!
                .Status.Should()
                .Be(
                    JobStatus.Idle,
                    "RCSI skip guard must read the committed parent row instead of a pre-retry snapshot"
                );
        }
        finally
        {
            releaseRetryCommit.TrySetResult();
            provider.OnBeforeReconcileMismatchSkipAsync = null;
            provider.OnRetryWorkflowBeforeCommit = null;
        }
    }
}

/// <summary>
/// Runs the forward workflow retry conformance suite against SQL Server (READ COMMITTED), plus:
/// <list type="bullet">
/// <item>a cached Showplan XML check proving the UPDLOCK member, completion, compensation, and signal locks seek their
/// indexes without scanning;</item>
/// <item>a real SQL Server error 1205 deadlock-retry check proving revision and <see cref="JobWorkflowEventKind.WorkflowRetried"/>
/// advance exactly once.</item>
/// </list>
/// </summary>
[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerWorkflowRetryConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : SqlServerWorkflowRetryConformanceTestsBase<SqlServerJobsCoordinationFixture>(fixture)
{
    private static readonly XNamespace _ShowPlanNs = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    [Fact]
    public async Task sqlserver_retry_updlock_queries_seek_workflow_indexes_without_scanning()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "sql-retry-plan",
            configureJobs: static jobs => jobs.AddModule<WorkflowRetryTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );

        var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

        // Seed 60 workflows with wait + compensation descriptor so the SQL Server optimizer has multi-workflow cardinality.
        Guid targetWfId = default;
        for (var i = 0; i < 60; i++)
        {
            var wfId = await JobsWorkflowRetryScenarios.SeedFailedWorkflowForRetryTestAsync(
                store,
                (id, reason, innerCt) => _SetWorkflowEndReasonAsync(host.Services, id, reason, innerCt),
                includeWaitAndDescriptor: true,
                waitOccurrence: $"sql-plan-{i}",
                ct
            );
            if (i == 30)
            {
                targetWfId = wfId;
            }
        }

        var targetRevision = (await store.GetWorkflowAsync(targetWfId, ct))!.Revision;

        // Capture all four FORCESEEK/UPDLOCK query plans in this database's Query Store rather than the server-wide
        // plan cache DMVs so concurrent database drops or memory pressure cannot evict or hide them.
        await using var conn = (SqlConnection)Fixture.CreateConnection();
        await conn.OpenAsync(ct);

        IReadOnlyList<SqlServerQueryStorePlan> capturedPlans;
        await SqlServerQueryStore.EnableAsync(conn, ct);
        try
        {
            var res = await store.RetryWorkflowAsync(
                targetWfId,
                new JobWorkflowRepair
                {
                    ExpectedRevision = targetRevision,
                    Actor = "ops",
                    Reason = "plan-check",
                },
                null,
                false,
                ct
            );
            res.Accepted.Should().BeTrue();

            capturedPlans = await SqlServerQueryStore.ReadAsync(conn, "WITH (UPDLOCK, INDEX(", ct);
        }
        finally
        {
            await SqlServerQueryStore.DisableAsync(conn, CancellationToken.None);
        }

        var lockQueries = new (string Label, Func<string, bool> Match)[]
        {
            ("Level 2 member lock", static text =>
                text.Contains("FORCESEEK, ROWLOCK)", StringComparison.OrdinalIgnoreCase)
                && text.Contains("<> @completionFunction", StringComparison.OrdinalIgnoreCase)
            ),
            ("Level 3 completion lock", static text =>
                text.Contains("FORCESEEK, ROWLOCK)", StringComparison.OrdinalIgnoreCase)
                && text.Contains("= @completionFunction", StringComparison.OrdinalIgnoreCase)
                && !text.Contains("<> @completionFunction", StringComparison.OrdinalIgnoreCase)
            ),
            ("Level 4 compensation descriptor lock", static text =>
                text.Contains("JobCompensationDescriptors", StringComparison.OrdinalIgnoreCase)
                && text.Contains("FORCESEEK, ROWLOCK)", StringComparison.OrdinalIgnoreCase)
            ),
            ("Level 4 signal key lock", static text =>
                text.Contains("JobSignalKeys", StringComparison.OrdinalIgnoreCase)
                && text.Contains("FORCESEEK, ROWLOCK)", StringComparison.OrdinalIgnoreCase)
            ),
        };

        foreach (var (label, match) in lockQueries)
        {
            var matchedPlan = capturedPlans.FirstOrDefault(p => match(p.QueryText));
            matchedPlan.Should().NotBeNull($"{label} must be captured by SQL Server Query Store");

            var doc = XDocument.Parse(matchedPlan!.Plan);
            var physicalOps = doc.Descendants(_ShowPlanNs + "RelOp")
                .Select(static x => (string?)x.Attribute("PhysicalOp"))
                .Where(static x => x is not null)
                .ToArray();

            physicalOps.Should().Contain("Index Seek", $"{label} must seek its workflow index");
            physicalOps.Should().NotContain("Table Scan", $"{label} must not table-scan under UPDLOCK");
            physicalOps.Should().NotContain("Clustered Index Scan", $"{label} must not clustered-scan under UPDLOCK");
            physicalOps.Should().NotContain("Index Scan", $"{label} must not index-scan under UPDLOCK");
        }
    }

    [Fact]
    public async Task sqlserver_retry_deadlock_retries_cleanly_with_single_revision_and_single_event()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "sql-retry-deadlock",
            configureJobs: static jobs => jobs.AddModule<WorkflowRetryTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );

        var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var provider = (JobsEfCorePersistenceProvider<JobsDbContext, TimeJobEntity, CronJobEntity>)store;
        var wfId = await JobsWorkflowRetryScenarios.SeedFailedWorkflowForRetryTestAsync(
            store,
            (id, reason, innerCt) => _SetWorkflowEndReasonAsync(host.Services, id, reason, innerCt),
            includeWaitAndDescriptor: false,
            waitOccurrence: null,
            ct
        );
        var initialRevision = (await store.GetWorkflowAsync(wfId, ct))!.Revision;

        await using var competitor = (SqlConnection)Fixture.CreateConnection();
        await competitor.OpenAsync(ct);
        await using (var prio = competitor.CreateCommand())
        {
            prio.CommandText = "SET DEADLOCK_PRIORITY HIGH;";
            await prio.ExecuteNonQueryAsync(ct);
        }

        await using var tx = (SqlTransaction)await competitor.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        // Competitor locks TimeJobs row (Level 2) BEFORE RetryWorkflowAsync locks it, creating a classic AB/BA cycle
        // once RetryWorkflowAsync locks WorkflowInstances (Level 1) and enters OnRetryWorkflowBeforeMemberLock.
        await using (var lockMember = competitor.CreateCommand())
        {
            lockMember.Transaction = tx;
            lockMember.CommandText =
                $"SELECT [Status] FROM {Fixture.QualifiedTimeJobsTable} WITH (XLOCK, HOLDLOCK, ROWLOCK) WHERE [Id] = @id;";
            lockMember.Parameters.AddWithValue("@id", wfId);
            await lockMember.ExecuteScalarAsync(ct);
        }

        var retryAtBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;

        provider.OnRetryWorkflowBeforeMemberLock = async attempt =>
        {
            attempts = attempt + 1;
            if (attempt == 0)
            {
                retryAtBarrier.TrySetResult();
                await releaseRetry.Task.WaitAsync(ct);
            }
        };

        try
        {
            var retryTask = store.RetryWorkflowAsync(
                wfId,
                new JobWorkflowRepair
                {
                    ExpectedRevision = initialRevision,
                    Actor = "ops",
                    Reason = "deadlock-test",
                },
                null,
                false,
                ct
            );

            await retryAtBarrier.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            releaseRetry.TrySetResult();

            // Wait until RetryWorkflowAsync blocks on TimeJobs, then request WorkflowInstances to close the 1205 cycle.
            await Eventually.UntilAsync(
                async probeCt =>
                {
                    await using var checkConn = (SqlConnection)Fixture.CreateConnection();
                    await checkConn.OpenAsync(probeCt);
                    await using var checkCmd = checkConn.CreateCommand();
                    checkCmd.CommandText = """
                        SELECT COUNT(*)
                        FROM sys.dm_exec_requests
                        WHERE blocking_session_id <> 0
                          AND database_id = DB_ID();
                        """;
                    return Convert.ToInt32(await checkCmd.ExecuteScalarAsync(probeCt), CultureInfo.InvariantCulture)
                        > 0;
                },
                static blocked => blocked,
                timeout: TimeSpan.FromSeconds(10),
                interval: TimeSpan.FromMilliseconds(20),
                cancellationToken: ct
            );

            await using (var lockInst = competitor.CreateCommand())
            {
                lockInst.Transaction = tx;
                lockInst.CommandText =
                    "SELECT [Status] FROM [headless].[WorkflowInstances] WITH (XLOCK, HOLDLOCK, ROWLOCK) WHERE [Id] = @id;";
                lockInst.Parameters.AddWithValue("@id", wfId);
                await lockInst.ExecuteScalarAsync(ct);
            }

            await tx.CommitAsync(ct);

            var result = await retryTask;
            result.Accepted.Should().BeTrue();
            attempts.Should().BeGreaterThanOrEqualTo(2, "deadlock victim must retry on attempt 2");

            var after = (await store.GetWorkflowAsync(wfId, ct))!;
            after.Status.Should().Be(JobWorkflowStatus.Running);
            after
                .Revision.Should()
                .Be(initialRevision + 1, "revision must advance exactly once across the deadlock retry");

            var events = (await store.GetWorkflowEventsAsync(wfId, null, 20, null, false, ct))!;
            events
                .Count(static e => e.Kind == JobWorkflowEventKind.WorkflowRetried)
                .Should()
                .Be(1, "WorkflowRetried event must be written exactly once across the deadlock retry");
        }
        finally
        {
            provider.OnRetryWorkflowBeforeMemberLock = null;
        }
    }
}
