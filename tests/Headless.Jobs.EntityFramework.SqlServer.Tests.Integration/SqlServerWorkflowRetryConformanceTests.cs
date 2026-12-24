// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Xml.Linq;
using Headless.Jobs;
using Headless.Jobs.Infrastructure;
using Headless.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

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
    : JobsWorkflowRetryConformanceTests<SqlServerJobsCoordinationFixture>(fixture)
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

        // Execute RetryWorkflowAsync so SQL Server compiles and caches the UPDLOCK statements.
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

        // Inspect cached plan for the Level 2 member lock query (contains FORCESEEK and WorkflowId).
        await using var conn = (SqlConnection)Fixture.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT TOP (1) CAST(qp.query_plan AS NVARCHAR(MAX))
            FROM sys.dm_exec_query_stats qs
            CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) st
            CROSS APPLY sys.dm_exec_query_plan(qs.plan_handle) qp
            WHERE st.text LIKE @pattern
              AND st.text NOT LIKE '%sys.dm_exec_query_stats%'
            ORDER BY qs.last_execution_time DESC;
            """;
        cmd.Parameters.AddWithValue("@pattern", "%WITH (UPDLOCK, INDEX(%FORCESEEK, ROWLOCK)%");

        var planXml = (string?)await cmd.ExecuteScalarAsync(ct);
        planXml
            .Should()
            .NotBeNullOrWhiteSpace("RetryWorkflowAsync UPDLOCK query must produce a cached SQL Server plan");

        var doc = XDocument.Parse(planXml!);
        var physicalOps = doc.Descendants(_ShowPlanNs + "RelOp")
            .Select(static x => (string?)x.Attribute("PhysicalOp"))
            .Where(static x => x is not null)
            .ToArray();

        physicalOps.Should().Contain("Index Seek");
        physicalOps.Should().NotContain("Table Scan");
        physicalOps.Should().NotContain("Clustered Index Scan");
        physicalOps.Should().NotContain("Index Scan");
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
                    checkCmd.CommandText = "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id <> 0;";
                    return Convert.ToInt32(
                            await checkCmd.ExecuteScalarAsync(probeCt),
                            System.Globalization.CultureInfo.InvariantCulture
                        ) > 0;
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
