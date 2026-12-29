// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Jobs;
using Headless.Sql.Sqlite;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Provider;

/// <summary>
/// Runs a claimed job on a SQLite file in rollback-journal mode while another connection reads the file. The job
/// starts only after the store confirms its lease, and in that mode SQLite stores nothing until the read ends.
/// </summary>
public sealed class JobsSqliteRunDuringReadTests : TestBase
{
    [Fact]
    public async Task should_run_a_claimed_job_when_another_connection_is_reading()
    {
        // given
        await using var file = new SqliteFileBeingRead();
        await using var services = await _BuildServicesAsync(file);
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var job = new TimeJobEntity { Id = Guid.NewGuid(), Function = "f" };
        await store.AddTimeJobsAsync([job], AbortToken);
        var claimed = await store.AcquireImmediateTimeJobsAsync([job.Id], AbortToken);
        await file.StartReadAsync(AbortToken);
        var runs = 0;
        var run = new JobExecutionState
        {
            JobId = job.Id,
            FunctionName = job.Function,
            Type = JobType.TimeJob,
            Status = claimed[0].Status,
            ClaimOwner = claimed[0].Lease.Holder,
            ClaimGeneration = claimed[0].Lease.Generation,
            CachedDelegate = (_, _, _) =>
            {
                runs++;

                return Task.CompletedTask;
            },
        };

        // when
        await services.GetRequiredService<JobsExecutionTaskHandler>().ExecuteTaskAsync(run, isDue: false, AbortToken);

        // then
        runs.Should().Be(1);
        var stored = await store.GetTimeJobByIdAsync(job.Id, AbortToken);
        stored!.Status.Should().Be(JobStatus.Succeeded);
    }

    private static async Task<ServiceProvider> _BuildServicesAsync(SqliteFileBeingRead file)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<INodeMembership>());
        services.AddHeadlessJobs(jobs =>
            jobs.UseEntityFramework(ef =>
                ef.UsePortableClaims(SqliteDialect.Instance)
                    .UseJobsDbContext<JobsDbContext>(db => db.UseSqlite(file.ConnectionString).AddInterceptors(file))
            )
        );
        var owner = Substitute.For<IJobsOwnerIdentity>();
        owner.DisplayOwner.Returns("node-a");
        owner
            .TryGetStampOwner(out Arg.Any<string?>())
            .Returns(call =>
            {
                call[0] = "node-a";

                return true;
            });
        // Replaces the coordination-backed identity, so claims do not need a joined cluster.
        services.AddSingleton(owner);
        var provider = services.BuildServiceProvider();
        await using var db = await provider
            .GetRequiredService<IDbContextFactory<JobsDbContext>>()
            .CreateDbContextAsync(AbortToken);
        await db.Database.EnsureCreatedAsync(AbortToken);

        return provider;
    }
}
