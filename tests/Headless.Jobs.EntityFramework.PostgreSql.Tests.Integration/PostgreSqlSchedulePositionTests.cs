// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests;

/// <summary>Runs the cron schedule-position advance conformance suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlSchedulePositionTests(PostgreSqlJobsCoordinationFixture fixture)
    : PostgreSqlSchedulePositionTestsBase<PostgreSqlJobsCoordinationFixture>(fixture);

/// <summary>The PostgreSql overrides of the shared suite, run on both the default and the retrying-strategy fixture.</summary>
public abstract class PostgreSqlSchedulePositionTestsBase<TFixture>(TFixture fixture)
    : JobsSchedulePositionConformanceTests<TFixture>(fixture)
    where TFixture : PostgreSqlJobsCoordinationFixture
{
    private readonly PostgreSqlJobsCoordinationFixture _fixture = fixture;

    [Fact]
    public async Task materialization_authorizes_due_ness_before_its_transaction_waits_on_the_definition_lock()
    {
        var ct = AbortToken;
        await _fixture.ResetDatabaseAsync(ct);
        var capture = new LeaseSqlCapture();
        using var host = _fixture.BuildInterceptedHost("materialize-pg-lock", capture);
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host, ct);
        var persistence = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var cronId = Guid.NewGuid();
        await _fixture.SeedCronJobAsync(
            cronId,
            "materialize-pg-lock",
            "* * * * *",
            NodeDeathPolicy.Retry,
            ct,
            reconciledThroughOffsetSeconds: -60,
            nextDueOffsetSeconds: 1
        );
        var seeded = await _fixture.ReadCronSchedulePositionAsync(cronId, ct);

        await using var blocker = new NpgsqlConnection(_fixture.ConnectionString);
        await blocker.OpenAsync(ct);
        await using var blockerTransaction = await blocker.BeginTransactionAsync(ct);
        await using (
            var command = new NpgsqlCommand(
                "SELECT id FROM headless.cron_jobs WHERE id = @id FOR UPDATE;",
                blocker,
                blockerTransaction
            )
        )
        {
            command.Parameters.AddWithValue("id", cronId);
            await command.ExecuteScalarAsync(ct);
        }

        capture.Clear();
        var untilDue = seeded.NextDueUtc - DateTime.UtcNow + TimeSpan.FromMilliseconds(250);
        if (untilDue > TimeSpan.Zero)
        {
            // real-wait: the definition's next due instant is judged by the database's clock when the materialization runs, which no host fake moves
            await Task.Delay(untilDue, ct);
        }

        var materialization = new CronScheduleMaterialization
        {
            Advance = new CronScheduleAdvance
            {
                CronJobId = cronId,
                ObservedReconciledThroughUtc = seeded.ReconciledThroughUtc,
                ObservedNextDueUtc = seeded.NextDueUtc,
                ExpectedScheduleRevision = 0,
                ReconciledThroughUtc = seeded.NextDueUtc,
                NextDueUtc = seeded.NextDueUtc.AddMinutes(1),
                RequireProjectionDue = true,
            },
            ExecutionTimeUtc = seeded.NextDueUtc,
        };
        var materializationTask = persistence.MaterializeCronScheduleOccurrenceAsync(materialization, ct);
        var materializationUpdateReachedTheHeldRowLock = capture.WaitForStatementAsync(statement =>
            statement.InExplicitTransaction
            && statement.Sql.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
            && statement.Sql.Contains("next_due_utc", StringComparison.Ordinal)
        );
        await materializationUpdateReachedTheHeldRowLock.Bounded(TimeSpan.FromSeconds(5));
        var waitedForDefinitionLock = !materializationTask.IsCompleted;

        await blockerTransaction.CommitAsync(ct);
        var result = await materializationTask;

        waitedForDefinitionLock.Should().BeTrue("the materialization transaction must wait for the definition lock");
        result.Outcome.Should().Be(CronScheduleMaterializationOutcome.OccurrenceCreated);
        capture
            .Statements.Should()
            .Contain(statement =>
                !statement.InExplicitTransaction
                && statement.Sql.Contains("next_due_utc", StringComparison.Ordinal)
                && statement.Sql.Contains("now()", StringComparison.OrdinalIgnoreCase)
            );
    }
}
