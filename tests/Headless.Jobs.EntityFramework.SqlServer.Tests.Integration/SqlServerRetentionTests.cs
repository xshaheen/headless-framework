// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Jobs;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>Runs the retention conformance suite against SqlServer.</summary>
[Collection<SqlServerJobsReadsCollection>]
public sealed class SqlServerRetentionTests(SqlServerJobsCoordinationFixture fixture)
    : JobsRetentionConformanceTests<SqlServerJobsCoordinationFixture>(fixture)
{
    [Fact]
    public async Task a_sql_server_command_timeout_aborts_the_workflow_purge_pass_on_the_first_candidate()
    {
        var timeoutInterceptor = new TimeoutOnWorkflowInstanceDelete();
        await using var host = await Fixture.StartHostAsync(
            "wf-retention-timeout",
            start: false,
            interceptor: timeoutInterceptor,
            cancellationToken: AbortToken
        );
        var dbFactory = host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        // wall-clock: the database server's clock decides what expired, and seeded ages are hours away from every window.
        var now = DateTimeOffset.UtcNow;
        var wf1Id = Guid.NewGuid();
        var wf2Id = Guid.NewGuid();

        await using (var db = await dbFactory.CreateDbContextAsync(AbortToken))
        {
            db.Set<JobWorkflowInstanceEntity>()
                .AddRange(
                    new JobWorkflowInstanceEntity
                    {
                        Id = wf1Id,
                        Name = "wf-timeout-1",
                        RootFunction = "orders.start",
                        Status = JobWorkflowStatus.Succeeded,
                        RetentionSeconds = 3600,
                        CreatedAt = now.AddHours(-3),
                        CompletedAt = now.AddHours(-3),
                        PurgeAfter = now.AddHours(-2),
                        ChangedAt = now.UtcDateTime,
                    },
                    new JobWorkflowInstanceEntity
                    {
                        Id = wf2Id,
                        Name = "wf-timeout-2",
                        RootFunction = "orders.start",
                        Status = JobWorkflowStatus.Succeeded,
                        RetentionSeconds = 3600,
                        CreatedAt = now.AddHours(-2),
                        CompletedAt = now.AddHours(-2),
                        PurgeAfter = now.AddHours(-1),
                        ChangedAt = now.UtcDateTime,
                    }
                );
            await db.SaveChangesAsync(AbortToken);
        }

        var act = () => host.Persistence.PurgeExpiredWorkflowsAsync(maxBatchSize: 10, AbortToken);

        var sqlException = (await act.Should().ThrowAsync<SqlException>()).Which;
        sqlException.Number.Should().Be(-2, "SqlClient reports a command timeout as error -2");
        timeoutInterceptor
            .InterceptedDeletes.Should()
            .Be(1, "a SQL Server command timeout must abort the pass instead of retrying every remaining candidate");
    }

    private sealed class TimeoutOnWorkflowInstanceDelete : DbCommandInterceptor
    {
        public int InterceptedDeletes { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                SqlStatementKind.Is(command.CommandText, "DELETE")
                && command.CommandText.Contains("WorkflowInstances", StringComparison.OrdinalIgnoreCase)
            )
            {
                InterceptedDeletes++;
                command.CommandTimeout = 1;
                // The server can end one WAITFOR early, so the loop leaves the client's timeout as the only way out.
                command.CommandText = "WHILE 1 = 1 WAITFOR DELAY '00:00:05';";
            }

            return ValueTask.FromResult(result);
        }
    }
}
