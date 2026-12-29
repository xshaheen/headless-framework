// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Sql.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>Runs the saga compensation conformance suite against SQL Server (READ COMMITTED) plus SQL Server precision and SNAPSHOT isolation checks.</summary>
[Collection<SqlServerJobsSignalsCollection>]
public sealed class SqlServerCompensationConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : JobsCompensationConformanceTests<SqlServerJobsCoordinationFixture>(fixture)
{
    [Fact]
    public async Task sqlserver_clamped_undo_deadline_preserves_submillisecond_ticks()
    {
        var ct = AbortToken;
        var baseInstant = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var tables = new JobsRelationalTables(SqlServerDialect.Instance, HeadlessStorageDefaults.Schema);
        var expr = AcquirePredicateSql
            .ClampedUndoDeadline(tables, "DATEADD(minute, 5, @fixedNow)")
            .Replace(Headless.Sql.SqlDialectTokens.Now, "@fixedNow", StringComparison.Ordinal);
        // The expression reads the undo job's two columns, so one row stands in for the job.
        var job =
            $"(SELECT @compStep AS {tables.TimeJobs.CompensationForStepId}, "
            + $"@timeoutTicks AS {tables.TimeJobs.CompensationAttemptTimeoutTicks}) AS job";

        await using var conn = new SqlConnection(Fixture.ConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand($"SELECT {expr} FROM {job};", conn);
        cmd.Parameters.AddWithValue("@compStep", Guid.NewGuid());
        cmd.Parameters.AddWithValue("@timeoutTicks", 5_000L); // 0.5 ms = 500,000 ns
        cmd.Parameters.Add(new SqlParameter("@fixedNow", SqlDbType.DateTimeOffset) { Value = baseInstant });

        var result = (DateTimeOffset)(await cmd.ExecuteScalarAsync(ct))!;
        (result - baseInstant).Ticks.Should().Be(5_000L);
    }

    [Fact]
    public async Task sqlserver_snapshot_isolation_raises_update_conflict_on_concurrent_workflow_touch()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "sql-comp-snap",
            configureJobs: static jobs => jobs.AddModule<CompensationTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );

        var scheduler = host.Services.GetRequiredService<IJobScheduler>();
        var correlation = Guid.NewGuid().ToString("N");
        var wfId = await scheduler.EnqueueAsync(
            JobWorkflow
                .Named("sql-snap-conflict")
                .Start(new CompStepArgs(correlation, "root", "ok"), new JobOptions { Retries = 0 })
                .Build(),
            ct
        );

        await using var adminConn = new SqlConnection(Fixture.ConnectionString);
        await adminConn.OpenAsync(ct);
        await using (
            var enableSnap = new SqlCommand("ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON;", adminConn)
        )
        {
            await enableSnap.ExecuteNonQueryAsync(ct);
        }

        await using var connA = new SqlConnection(Fixture.ConnectionString);
        await using var connB = new SqlConnection(Fixture.ConnectionString);
        await connA.OpenAsync(ct);
        await connB.OpenAsync(ct);
        await using var txA = await connA.BeginTransactionAsync(IsolationLevel.Snapshot, ct);
        await using var txB = await connB.BeginTransactionAsync(IsolationLevel.Snapshot, ct);

        await using (
            var snapA = new SqlCommand(
                "SELECT COUNT(*) FROM [headless].[JobCompensationDescriptors] WHERE [WorkflowId] = @wf;",
                connA,
                (SqlTransaction)txA
            )
        )
        {
            snapA.Parameters.AddWithValue("@wf", wfId);
            (await snapA.ExecuteScalarAsync(ct)).Should().Be(0);
        }

        await using (
            var snapB = new SqlCommand(
                "SELECT COUNT(*) FROM [headless].[JobCompensationDescriptors] WHERE [WorkflowId] = @wf;",
                connB,
                (SqlTransaction)txB
            )
        )
        {
            snapB.Parameters.AddWithValue("@wf", wfId);
            (await snapB.ExecuteScalarAsync(ct)).Should().Be(0);
        }

        await using (
            var touchA = new SqlCommand(
                "UPDATE [headless].[WorkflowInstances] SET [ChangedAt] = SYSUTCDATETIME() WHERE [Id] = @wf;",
                connA,
                (SqlTransaction)txA
            )
        )
        {
            touchA.Parameters.AddWithValue("@wf", wfId);
            (await touchA.ExecuteNonQueryAsync(ct)).Should().Be(1);
        }
        await txA.CommitAsync(ct);

        await using (
            var touchB = new SqlCommand(
                "UPDATE [headless].[WorkflowInstances] SET [ChangedAt] = SYSUTCDATETIME() WHERE [Id] = @wf;",
                connB,
                (SqlTransaction)txB
            )
        )
        {
            touchB.Parameters.AddWithValue("@wf", wfId);
            var act = () => touchB.ExecuteNonQueryAsync(ct);
            var ex = await act.Should().ThrowAsync<SqlException>();
            ex.Which.Number.Should().Be(3960); // SQL Server snapshot update conflict
        }
        await txB.RollbackAsync(ct);
    }
}
