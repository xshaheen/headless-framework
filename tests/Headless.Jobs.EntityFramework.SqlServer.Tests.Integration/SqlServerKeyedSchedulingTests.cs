// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerKeyedSchedulingTests(SqlServerJobsCoordinationFixture fixture)
    : JobsKeyedSchedulingConformanceTests<SqlServerJobsCoordinationFixture>(fixture)
{
    protected override void ConfigureRetry(DbContextOptionsBuilder options) =>
        options.UseSqlServer(
            Fixture.ConnectionString,
            provider => provider.EnableRetryOnFailure(1, TimeSpan.Zero, null)
        );

    [Fact]
    public async Task ordinary_chain_add_retries_known_rollback_without_accepting_the_graph()
    {
        await Fixture.ResetDatabaseAsync(AbortToken);
        var commits = new FailFirstCommit();
        using var host = Fixture.BuildCoordinatedEnqueueHost<JobsDbContext>(
            "ordinary-chain-retry",
            db =>
                db.UseSqlServer(
                        Fixture.ConnectionString,
                        sql => sql.EnableRetryOnFailure(1, TimeSpan.Zero, errorNumbersToAdd: null)
                    )
                    .AddInterceptors(commits)
        );
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host, AbortToken);
        var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var parent = JobsKeyedSchedulingScenarios.Candidate();
        var child = JobsKeyedSchedulingScenarios.Candidate();
        parent.Children.Add(child);
        commits.Armed = true;

        (await store.AddTimeJobsAsync([parent], AbortToken)).Should().Be(2);
        commits.Attempts.Should().Be(2);
        await using var context = await host
            .Services.GetRequiredService<IDbContextFactory<JobsDbContext>>()
            .CreateDbContextAsync(AbortToken);
        (await context.Set<TimeJobEntity>().CountAsync(AbortToken)).Should().Be(2);
        (await context.Set<TimeJobEntity>().SingleAsync(row => row.Id == child.Id, AbortToken))
            .ParentId.Should()
            .Be(parent.Id);
    }

    private sealed class FailFirstCommit : DbTransactionInterceptor
    {
        public bool Armed { get; set; }

        public int Attempts { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            if (Armed && ++Attempts == 1)
            {
                throw new TimeoutException("Injected before commit; disposal rolls back this attempt.");
            }

            return ValueTask.FromResult(result);
        }
    }
}
