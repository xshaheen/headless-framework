// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Tests;

/// <summary>
/// Schedules a job on a SQLite file in rollback-journal mode while another connection reads the file. In that mode
/// SQLite commits nothing until the read ends.
/// </summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteScheduleDuringReadTests(SqliteJobsCoordinationFixture fixture) : TestBase
{
    [Fact]
    public async Task should_store_the_job_when_another_connection_is_reading()
    {
        // given
        await using var other = new SqliteConnection(fixture.ConnectionString);
        await other.OpenAsync(AbortToken);
        await using var command = other.CreateCommand();
        command.CommandText = "PRAGMA journal_mode = DELETE";
        (await command.ExecuteScalarAsync(AbortToken)).Should().Be("delete");
        var beforeCommit = new BeforeCommit();
        await using var host = await fixture.StartHostAsync(
            "sqlite-schedule-during-read",
            interceptor: beforeCommit,
            cancellationToken: AbortToken
        );
        await using var read = other.BeginTransaction(deferred: true);
        command.Transaction = read;
        command.CommandText = "SELECT COUNT(*) FROM \"TimeJobs\"";
        await command.ExecuteScalarAsync(AbortToken);
        // The commit would wait for the read. Ending the read right before it keeps the test from waiting too. The host
        // runs no background services, so the next commit is the one that stores the job.
        beforeCommit.Action = () => read.RollbackAsync(AbortToken);

        // when
        var id = await host.Scheduler.ScheduleAsync(
            new CoordinatedFacadeRequest(Guid.NewGuid(), "during a read"),
            FixedInstants.FarFuture,
            AbortToken
        );

        // then
        (await host.Persistence.GetTimeJobByIdAsync(id, AbortToken)).Should().NotBeNull();
    }

    /// <summary>Runs an action once, right before the next transaction commits.</summary>
    private sealed class BeforeCommit : DbTransactionInterceptor
    {
        public Func<Task>? Action { get; set; }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            if (Action is { } action)
            {
                Action = null;
                await action();
            }

            return result;
        }
    }
}
