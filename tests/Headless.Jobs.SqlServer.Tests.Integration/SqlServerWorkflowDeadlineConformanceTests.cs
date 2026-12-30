// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text;
using Headless.Jobs;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// The workflow deadline conformance suite on SQL Server, reporting blocked requests and held locks when a wait for a
/// workflow times out.
/// </summary>
public abstract class SqlServerWorkflowDeadlineConformanceTestsBase<TFixture>(TFixture fixture)
    : JobsServerWorkflowDeadlineConformanceTests<TFixture>(fixture)
    where TFixture : SqlServerJobsCoordinationFixture
{
    // The lock timeout keeps metadata lookups such as OBJECT_NAME from blocking behind a schema lock.
    private const string _BlockedRequestsSql = """
        SET LOCK_TIMEOUT 2000;
        SELECT TOP (50) CONCAT(
            'spid=', r.session_id, ' blockedBy=', r.blocking_session_id, ' wait=', w.wait_type,
            ' waitMs=', w.wait_duration_ms, ' on=', w.resource_description, ' command=', r.command,
            ' sql=', LEFT(t.text, 500))
        FROM sys.dm_exec_requests AS r
        LEFT JOIN sys.dm_os_waiting_tasks AS w ON w.session_id = r.session_id
        OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) AS t
        WHERE r.database_id = DB_ID() AND r.session_id <> @@SPID
            AND (w.session_id IS NOT NULL OR r.blocking_session_id <> 0
                OR EXISTS (SELECT 1 FROM sys.dm_exec_requests AS b WHERE b.blocking_session_id = r.session_id))
        ORDER BY r.session_id;
        """;

    // Distinct rows, so one session holding many key locks cannot crowd the others out of the report.
    // A lock holder that is idle between statements has no request, so the list above cannot show what it last ran.
    private const string _HeldLocksSql = """
        SET LOCK_TIMEOUT 2000;
        SELECT DISTINCT TOP (50) CONCAT(
            'spid=', s.session_id, ' session=', s.status, ' openTransactions=', s.open_transaction_count,
            ' object=', OBJECT_NAME(COALESCE(p.object_id,
                CASE WHEN l.resource_type = 'OBJECT' THEN l.resource_associated_entity_id END)),
            ' resource=', l.resource_type, ' mode=', l.request_mode, ' sql=', LEFT(t.text, 500))
        FROM sys.dm_tran_locks AS l
        INNER JOIN sys.dm_exec_sessions AS s ON s.session_id = l.request_session_id
        LEFT JOIN sys.dm_exec_connections AS c ON c.session_id = s.session_id AND c.parent_connection_id IS NULL
        OUTER APPLY sys.dm_exec_sql_text(c.most_recent_sql_handle) AS t
        LEFT JOIN sys.partitions AS p WITH (NOLOCK) ON p.hobt_id = l.resource_associated_entity_id
        WHERE l.resource_database_id = DB_ID() AND l.resource_type <> 'DATABASE' AND l.request_status = 'GRANT'
            AND l.request_mode NOT IN ('S', 'IS', 'Sch-S') AND s.open_transaction_count > 0 AND s.session_id <> @@SPID
        ORDER BY 1;
        """;

    protected override async Task<string?> DiagnoseTimeoutAsync(
        IServiceProvider services,
        Guid workflowId,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new SqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        var report = new StringBuilder();
        await _AppendRowsAsync(report, connection, "blocked requests", _BlockedRequestsSql, cancellationToken);
        await _AppendRowsAsync(report, connection, "held locks", _HeldLocksSql, cancellationToken);

        return report.ToString();
    }

    [Fact]
    public async Task sqlserver_timed_out_workflow_wait_reports_the_lock_holder_and_the_completion_job()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "sql-dl-diag",
            configureJobs: static jobs => jobs.AddModule<CompensationTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );

        var scheduler = host.Services.GetRequiredService<IJobScheduler>();
        var workflow = JobWorkflow
            .Named("sql-dl-diag")
            .Deadline(TimeSpan.FromMinutes(10))
            .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"), new JobOptions { Retries = 0 });
        var workflowId = await scheduler.EnqueueAsync(workflow.Build(), ct);

        // Hold the instance row in a transaction that then sits idle, as a leaked transaction would.
        await using var holder = new SqlConnection(Fixture.ConnectionString);
        await holder.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await holder.BeginTransactionAsync(ct);
        await using var lockRow = _TouchWorkflowInstance(holder, workflowId);
        lockRow.Transaction = transaction;
        var holderSpid = (short)(await lockRow.ExecuteScalarAsync(ct))!;

        // Under READ_COMMITTED_SNAPSHOT the workflow read passes the lock, so only a writer can block on it.
        var readsBlock = Fixture is not SqlServerReadCommittedSnapshotFixture;
        await using var writer = new SqlConnection(Fixture.ConnectionString);
        await writer.OpenAsync(ct);
        await using var blockedWrite = _TouchWorkflowInstance(writer, workflowId);
        var writing = readsBlock ? Task.CompletedTask : blockedWrite.ExecuteScalarAsync(ct);

        var wait = () =>
            UntilWorkflowAsync(
                host.Services,
                workflowId,
                static run => run is { Status: JobWorkflowStatus.Failed },
                timeout: TimeSpan.FromSeconds(5),
                sampleAfter: TimeSpan.Zero,
                describeContext: null,
                ct
            );

        var message = (await wait.Should().ThrowAsync<TimeoutException>()).Which.Message;
        await transaction.RollbackAsync(ct);
        await writing;

        var liveSample = _Section(message, "[diag:live-sample]", "[diag:rows]");
        var blockedStatement = readsBlock ? "SELECT" : "UPDATE";
        liveSample
            .Split('\n')
            .Should()
            .Contain(line =>
                line.Contains($"blockedBy={holderSpid} ", StringComparison.Ordinal)
                && line.Contains(blockedStatement, StringComparison.Ordinal)
                && line.Contains("WorkflowInstances", StringComparison.Ordinal)
            );
        liveSample
            .Split('\n')
            .Should()
            .Contain(line =>
                line.Contains($"spid={holderSpid} session=sleeping", StringComparison.Ordinal)
                && line.Contains("object=WorkflowInstances", StringComparison.Ordinal)
                && line.Contains("UPDATE", StringComparison.Ordinal)
            );
        _Section(message, "[diag:at-timeout]", "[diag:live-sample]").Should().Contain($"spid={holderSpid} session=");
        message.Should().Contain("instance=(status=Running").And.Contain("completion=(status=Idle");
        message.Should().NotContain("unavailable (");

        if (readsBlock)
        {
            message.Should().Contain("did not return");
        }
    }

    private static SqlCommand _TouchWorkflowInstance(SqlConnection connection, Guid workflowId)
    {
        // The value has to change: SQL Server may let a read pass the lock of an update that changes nothing.
        var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE [headless].[WorkflowInstances] SET [Revision] = [Revision] + 1 WHERE [Id] = @id;
            SELECT @@SPID;
            """;
        command.Parameters.AddWithValue("@id", workflowId);

        return command;
    }

    private static string _Section(string message, string from, string to)
    {
        var start = message.IndexOf(from, StringComparison.Ordinal);
        var end = message.IndexOf(to, start, StringComparison.Ordinal);

        return message[start..end];
    }

    private static async Task _AppendRowsAsync(
        StringBuilder report,
        SqlConnection connection,
        string title,
        string sql,
        CancellationToken cancellationToken
    )
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            // One row per line: statement text carries its own line breaks.
            var row = reader.GetString(0).ReplaceLineEndings(" ");
            report.Append(CultureInfo.InvariantCulture, $"\n  {title}: {row}");
        }
    }
}

/// <summary>Runs the workflow deadline conformance suite against SQL Server (READ COMMITTED) plus sub-millisecond precision checks.</summary>
[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerWorkflowDeadlineConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : SqlServerWorkflowDeadlineConformanceTestsBase<SqlServerJobsCoordinationFixture>(fixture)
{
    [Fact]
    public async Task sqlserver_preserves_submillisecond_workflow_deadline_precision()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "sql-dl-precision",
            configureJobs: static jobs => jobs.AddModule<CompensationTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );

        var scheduler = host.Services.GetRequiredService<IJobScheduler>();
        // Explicit sub-millisecond instant (123,456.7 microseconds -> 1,234,567 ticks = 123.4567 ms).
        var preciseDeadline = new DateTimeOffset(2030, 6, 15, 12, 30, 45, TimeSpan.Zero).AddTicks(1_234_567);

        var wf = JobWorkflow
            .Named("sql-dl-subms")
            .Deadline(preciseDeadline)
            .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"), new JobOptions { Retries = 0 });

        var wfId = await scheduler.EnqueueAsync(wf.Build(), ct);
        var run = await scheduler.GetWorkflowAsync(wfId, ct);

        run.Should().NotBeNull();
        run!.DeadlineAt.Should().Be(preciseDeadline);
    }

    [Fact]
    public async Task sqlserver_deadline_peek_does_not_block_behind_uncommitted_enqueue_transaction()
    {
        var ct = AbortToken;
        await using var host = await Fixture.StartHostAsync(
            "sql-dl-readpast",
            configureJobs: static jobs => jobs.AddModule<CompensationTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );

        var scheduler = host.Services.GetRequiredService<IJobScheduler>();
        var store = host.Services.GetRequiredService<IJobPersistenceProvider>();
        var uowFactory = host.Services.GetRequiredService<IUnitOfWorkFactory>();

        var committedDeadline = new DateTimeOffset(2030, 6, 15, 12, 30, 0, TimeSpan.Zero);
        var committedWf = JobWorkflow
            .Named("sql-dl-committed")
            .Deadline(committedDeadline)
            .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"), new JobOptions { Retries = 0 });
        await scheduler.EnqueueAsync(committedWf.Build(), ct);

        // Hold an uncommitted transaction inserting an EARLIER deadline so WorkflowInstances + TimeJobs carry X-locks.
        var uncommittedWf = JobWorkflow
            .Named("sql-dl-uncommitted")
            .Deadline(committedDeadline.AddMinutes(-5))
            .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"), new JobOptions { Retries = 0 });

        await using var connection = new SqlConnection(Fixture.ConnectionString);
        await uowFactory.RunAsync(
            connection,
            async (unit, _) =>
            {
                await unit.Jobs.EnqueueAsync(uncommittedWf.Build(), ct);

                // Peek must skip the uncommitted row via READPAST on WorkflowInstances and return the committed deadline fast.
                using var peekTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                peekTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                var peek = await store.GetNextWorkflowDeadlineAsync(peekTimeout.Token);
                peek.NextWakeAt.Should().Be(committedDeadline);

                await unit.RollbackAsync();
            },
            cancellationToken: ct
        );
    }
}
