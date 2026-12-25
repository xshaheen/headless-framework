// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing;
using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class PostgreSqlTestClockTests(ClockedJobsFixture fixture) : TestBase, IClassFixture<ClockedJobsFixture>
{
    [Fact]
    public async Task should_execute_a_scheduled_job_and_its_persisted_retry_on_the_test_clock()
    {
        var fake = new TimerSignalingFakeTimeProvider();
        var clock = await PostgreSqlTestClock.CreateAsync(fixture, fake, AbortToken);
        fixture.StoreConnectionString = clock.ConnectionString;
        using var host = fixture.BuildHost(
            "test-clock",
            timeProvider: fake,
            configureJobs: jobs => jobs.AddModule<AlwaysFailingJobsModule>(),
            runBackgroundServices: true
        );
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host, AbortToken);
        var store = host.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        var delay = TimeSpan.FromSeconds(17);
        var retry = TimeSpan.FromSeconds(23);
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = AlwaysFailingJobsModule.FunctionName,
            ExecutionTime = fake.GetUtcNow().UtcDateTime + delay,
            Retries = 1,
            RetryDelays = [TimeSpan.FromSeconds(23)],
        };

        // Seed before the scheduler starts so the only restart request comes from the persisted retry.
        await store.AddTimeJobsAsync([job], AbortToken);
        await host.StartAsync(AbortToken);
        try
        {
            await fake.WaitForTimerAsync(delay, AbortToken);
            AlwaysFailingJobsModule.Invocations(job.Id).Should().Be(0);
            await dispatchAsync(delay);

            // Rescheduling requests a debounced restart. The scheduler then pauses before it reads the new due time.
            var debounce = TimeSpan.FromMilliseconds(50);
            var pause = TimeSpan.FromMilliseconds(100);
            await fake.WaitForTimerAsync(debounce, AbortToken);
            AlwaysFailingJobsModule.Invocations(job.Id).Should().Be(1);
            var pending = await store.GetTimeJobByIdAsync(job.Id, AbortToken);
            pending!.ExecutionTime.Should().Be(fake.GetUtcNow().UtcDateTime + retry);
            await clock.AdvanceAsync(debounce, AbortToken);
            await fake.WaitForTimerAsync(pause, AbortToken);
            await clock.AdvanceAsync(pause, AbortToken);

            var remaining = retry - debounce - pause;
            await fake.WaitForTimerAsync(remaining, AbortToken);
            await dispatchAsync(remaining);
            await Eventually.UntilAsync(
                token => store.GetTimeJobByIdAsync(job.Id, token),
                row => row is { Status: JobStatus.Failed, RetryCount: 1 },
                cancellationToken: AbortToken
            );
            AlwaysFailingJobsModule.Invocations(job.Id).Should().Be(2);
        }
        finally
        {
            await host.StopAsync(AbortToken);
        }

        async Task dispatchAsync(TimeSpan untilDue)
        {
            await clock.AdvanceAsync(untilDue, AbortToken);
            // The scheduler claims at the due instant, then dispatches the claim on its next tick.
            var tick = TimeSpan.FromMilliseconds(1);
            await fake.WaitForTimerAsync(tick, AbortToken);
            await clock.AdvanceAsync(tick, AbortToken);
        }
    }
}

public sealed class ClockedJobsFixture : PostgreSqlJobsCoordinationFixture
{
    public string StoreConnectionString { get; set; } = null!;

    public override void ConfigureStore(DbContextOptionsBuilder db) => db.UseNpgsql(StoreConnectionString);
}
