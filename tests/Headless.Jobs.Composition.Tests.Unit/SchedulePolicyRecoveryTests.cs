// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>Coalesced misfire recovery of a cron definition whose schedule policy is closed when the outage ends.</summary>
public sealed class SchedulePolicyRecoveryTests : TestBase
{
    [Fact]
    public async Task should_run_the_coalesced_catch_up_once_when_the_blackout_ends()
    {
        // given an hourly definition whose node is away from Thursday noon into an excluded Friday
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(time);
        services.AddHeadlessJobs(jobs =>
        {
            jobs.DisableBackgroundServices();
            JobsSchedulePolicyScenarios.Configure(jobs);
        });
        await using var provider = services.BuildServiceProvider();
        var scheduler = provider.GetRequiredService<IJobScheduler>();
        var store = provider.GetRequiredService<IJobPersistenceProvider>();
        var manager = provider.GetRequiredService<IInternalJobManager>();
        await scheduler.UpsertSchedulePolicyAsync(
            new SchedulePolicyBuilder("not-friday").ExcludeDate(new DateOnly(2026, 11, 6)).Build(),
            AbortToken
        );
        var id = await scheduler.ScheduleRecurringAsync(
            new PolicyArgs("recovery"),
            "0 0 * * * *",
            new RecurringJobOptions { SchedulePolicyName = "not-friday", OnMissedRun = MissedRunPolicy.Coalesce },
            AbortToken
        );
        var reconciled = (await store.GetCronJobByIdAsync(id, AbortToken))!.ReconciledThrough;
        var reopening = new DateTimeOffset(2026, 11, 7, 0, 0, 0, TimeSpan.Zero);

        // when it comes back inside the blackout
        time.SetUtcNow(new DateTimeOffset(2026, 11, 6, 10, 30, 0, TimeSpan.Zero));
        await manager.GetNextJobs(AbortToken);

        // then nothing runs, and only the projection moves
        var deferred = (await store.GetCronJobByIdAsync(id, AbortToken))!;
        deferred.NextDueAt.Should().Be(reopening);
        deferred.ReconciledThrough.Should().Be(reconciled);
        (await store.GetAllCronJobOccurrencesAsync(x => x.CronJobId == id, AbortToken)).Should().BeEmpty();

        // when the calendar reopens
        time.SetUtcNow(reopening.AddSeconds(1));
        await manager.GetNextJobs(AbortToken);

        // then exactly one run, due at the reopening
        (await store.GetAllCronJobOccurrencesAsync(x => x.CronJobId == id, AbortToken))
            .Should()
            .ContainSingle()
            .Which.ScheduledAt.Should()
            .Be(reopening);
    }
}
