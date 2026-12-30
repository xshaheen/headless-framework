// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>
/// SqlClient reports a cancel that interrupts a running statement as a <see cref="SqlException" /> or a bare
/// <see cref="InvalidOperationException" />, where Npgsql and Microsoft.Data.Sqlite throw
/// <see cref="OperationCanceledException" />. The Jobs store reports it as the cancel on its EF queries and its own
/// ADO.NET commands alike, and a stopping host reports no store fault for the statement it cancelled. Each test holds
/// the lock the statement needs, so the cancel always lands while that statement waits on the server.
/// </summary>
[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerCancellationTests(SqlServerJobsCoordinationFixture fixture) : TestBase
{
    [Fact]
    public async Task should_throw_operation_canceled_when_a_delete_is_cancelled_while_it_waits_on_the_run_lock()
    {
        var ct = AbortToken;
        await fixture.ResetDatabaseAsync(ct);
        using var host = fixture.BuildHost("cancel-delete");
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host, ct);
        await host.StartAsync(ct);

        try
        {
            var persistence = host.Services.GetRequiredService<IJobPersistenceProvider>();
            var id = Guid.NewGuid();
            await fixture.SeedTimeJobAsync(id, "cancel-delete", (int)JobStatus.Idle, null, ct);

            await using var holder = new SqlConnection(fixture.ConnectionString);
            await holder.OpenAsync(ct);
            await using var transaction = (SqlTransaction)await holder.BeginTransactionAsync(ct);
            var holderSession = await _HoldRunLockAsync(holder, transaction, id, ct);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var call = persistence.RemoveTimeJobsAsync([id], cts.Token);

            await _WaitUntilBlockedAsync(holderSession, ct);
            await cts.CancelAsync();

            var thrown = await FluentActions.Awaiting(() => call).Should().ThrowAsync<OperationCanceledException>();
            thrown.Which.InnerException.Should().BeOfType<SqlException>();

            await transaction.RollbackAsync(ct);
            (await persistence.RemoveTimeJobsAsync([id], ct)).Should().Be(1);
        }
        finally
        {
            await host.StopAsync(ct);
        }
    }

    [Fact]
    public async Task should_report_nothing_when_the_host_stops_while_a_poll_waits_on_a_lock()
    {
        await _StopWhileBlockedAsync("stop-mid-poll", fallbackPeriod: TimeSpan.FromMinutes(1), async (host, ct) =>
        {
            // Only the poll may reach the locked table, and it runs again when it is asked to restart.
            await host.Services.GetRequiredService<JobsFallbackBackgroundService>().StopAsync(ct);

            return () => host.Services.GetRequiredService<IJobsHostScheduler>().Restart();
        });
    }

    [Fact]
    public async Task should_report_nothing_when_the_host_stops_while_a_fallback_pass_waits_on_a_lock()
    {
        // The scheduler has nothing due and sleeps, so the statement that reaches the locked table is a fallback pass.
        await _StopWhileBlockedAsync("stop-mid-fallback", fallbackPeriod: TimeSpan.FromMilliseconds(200), (_, _) =>
            Task.FromResult<Action>(static () => { })
        );
    }

    private async Task _StopWhileBlockedAsync(
        string nodeId,
        TimeSpan fallbackPeriod,
        Func<IHost, CancellationToken, Task<Action>> prepare
    )
    {
        var ct = AbortToken;
        await fixture.ResetDatabaseAsync(ct);
        using var logs = new RecordingLoggerProvider("Headless.Jobs", LogLevel.Warning);
        using var host = fixture.BuildHost(
            nodeId,
            configureJobs: jobs =>
                jobs.ConfigureScheduler(scheduler => scheduler.FallbackIntervalChecker = fallbackPeriod),
            runBackgroundServices: true,
            configureServices: services => services.AddLogging(logging => logging.AddProvider(logs))
        );
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host, ct);

        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentQueue<object?> hostExceptions = [];
        host.Services.GetRequiredService<JobsExecutionContext>().NotifyCoreAction += (value, type) =>
        {
            if (type == CoreNotifyActionType.NotifyNextOccurence)
            {
                polled.TrySetResult();
            }
            else if (type == CoreNotifyActionType.NotifyHostExceptionMessage)
            {
                hostExceptions.Enqueue(value);
            }
        };

        await host.StartAsync(ct);
        await polled.Task.WaitAsync(ct);
        var run = await prepare(host, ct);

        await using var holder = new SqlConnection(fixture.ConnectionString);
        await holder.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await holder.BeginTransactionAsync(ct);
        var holderSession = await _LockTimeJobsAsync(holder, transaction, ct);
        run();
        var blocked = await _WaitUntilBlockedAsync(holderSession, ct);

        var stop = host.StopAsync(ct);
        // The lock stays until the cancel ended the blocked statement; the stop writes its releases after that.
        await _WaitUntilUnblockedAsync(blocked, holderSession, ct);
        await transaction.RollbackAsync(ct);
        await stop;

        hostExceptions.Should().BeEmpty();
        logs.Entries.Should().BeEmpty();
    }

    private static async Task<short> _LockTimeJobsAsync(
        SqlConnection holder,
        SqlTransaction transaction,
        CancellationToken cancellationToken
    )
    {
        await using var command = new SqlCommand(
            """
            DECLARE @rows int;
            SELECT @rows = COUNT(*) FROM [headless].[TimeJobs] WITH (TABLOCKX, HOLDLOCK);
            SELECT CAST(@@SPID AS smallint);
            """,
            holder,
            transaction
        );

        return (short)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private async Task _WaitUntilUnblockedAsync(
        short blockedSession,
        short holderSession,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            WHILE EXISTS (SELECT 1 FROM sys.dm_exec_requests
                          WHERE session_id = @blocked AND blocking_session_id = @holder)
                WAITFOR DELAY '00:00:00.010';
            """,
            connection
        );
        command.Parameters.AddWithValue("blocked", blockedSession);
        command.Parameters.AddWithValue("holder", holderSession);
        command.CommandTimeout = 0;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // The resource the Jobs store's run lock takes for a time job: the SHA-256 of its run identity.
    private static async Task<short> _HoldRunLockAsync(
        SqlConnection holder,
        SqlTransaction transaction,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes("jobs:run:" + id.ToString("D")));
        await using var command = new SqlCommand(
            """
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction';
            SELECT CAST(@@SPID AS smallint) WHERE @result >= 0;
            """,
            holder,
            transaction
        );
        command.Parameters.AddWithValue("resource", "jobs:key:" + Convert.ToHexStringLower(digest));

        var session = await command.ExecuteScalarAsync(cancellationToken);
        session.Should().NotBeNull("the holder must own the run lock before the delete asks for it");

        return (short)session!;
    }

    // The server waits until the call's statement queues on the held lock, so the cancel cannot reach the call before
    // its command does.
    private async Task<short> _WaitUntilBlockedAsync(short holderSession, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            WHILE NOT EXISTS (SELECT 1 FROM sys.dm_exec_requests WHERE blocking_session_id = @holder)
                WAITFOR DELAY '00:00:00.010';
            SELECT TOP (1) session_id FROM sys.dm_exec_requests WHERE blocking_session_id = @holder;
            """,
            connection
        );
        command.Parameters.AddWithValue("holder", holderSession);
        command.CommandTimeout = 0;

        return (short)(await command.ExecuteScalarAsync(cancellationToken))!;
    }
}
