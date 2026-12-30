// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>What a policy change, a seed retirement, and an unreadable policy do to the definitions around them.</summary>
public sealed class SchedulePolicyChangeTests : TestBase
{
    private static readonly DateTimeOffset _Now = new(2026, 12, 27, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void should_keep_the_provider_dates_that_already_passed_when_a_policy_is_rewritten()
    {
        // given a stored policy whose provider once supplied a date that has since passed
        var declared = new SchedulePolicyBuilder("holidays").ExcludeDatesFrom("calendar").Build();
        var stored = declared with
        {
            ProvidedExcludedDates = [new DateOnly(2026, 12, 25), new DateOnly(2027, 1, 7)],
            Version = 1,
        };

        // when the provider, read from yesterday on, no longer returns it
        var change = SchedulePolicyPlanner.Upsert(
            _State([stored], []),
            [declared with { ProvidedExcludedDates = [new DateOnly(2027, 1, 7)] }],
            seedOwner: null,
            _Cron()
        );

        // then nothing changes, so the run it excluded does not become owed
        change.Upserts.Should().BeEmpty();
    }

    [Fact]
    public void should_keep_a_retired_policy_while_a_retired_seeded_definition_names_it()
    {
        var office = new SchedulePolicyBuilder("office").Require("weekdays").Build();
        var weekdays = new SchedulePolicyBuilder("weekdays").Build();
        var unused = new SchedulePolicyBuilder("unused").Build();
        var retiredRow = _Cron("office", "headless.jobs.seed:app:retired:decl:nightly");

        var change = SchedulePolicyPlanner.Retire(
            _State([office, weekdays, unused], [retiredRow]),
            ["office", "weekdays", "unused"]
        );

        change.Deletes.Should().Equal("unused");
    }

    [Fact]
    public void should_refuse_to_retire_a_policy_a_live_definition_names()
    {
        var office = new SchedulePolicyBuilder("office").Build();

        var retire = () =>
            SchedulePolicyPlanner.Retire(_State([office], [_Cron("office", initIdentifier: null)]), ["office"]);

        retire.Should().Throw<JobSchedulePolicyInUseException>().Which.CronJobCount.Should().Be(1);
    }

    [Fact]
    public async Task should_keep_materializing_other_definitions_when_one_names_an_unreadable_policy()
    {
        // given an earlier-due definition whose policy does not exist, and a healthy one after it
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 5, 11, 59, 0, TimeSpan.Zero));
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
        var healthy = await scheduler.ScheduleRecurringAsync(
            new PolicyArgs("healthy"),
            "0 30 * * * *",
            options: null,
            AbortToken
        );
        var broken = await scheduler.ScheduleRecurringAsync(
            new PolicyArgs("broken"),
            "0 0 * * * *",
            options: null,
            AbortToken
        );
        await manager.GetNextJobs(AbortToken);
        var row = (await store.GetCronJobByIdAsync(broken, AbortToken))!;
        row.SchedulePolicyName = "missing";
        await store.UpdateCronJobsAsync([row], AbortToken);

        // when both have come due
        time.SetUtcNow(new DateTimeOffset(2026, 11, 5, 12, 30, 1, TimeSpan.Zero));
        await manager.GetNextJobs(AbortToken);
        await manager.GetNextJobs(AbortToken);
        var (wake, _) = await manager.GetNextJobs(AbortToken);

        // then the healthy one is materialized and the broken one is not, and the sleep ends in time to retry it
        wake.Remaining.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(30));
        (await store.GetAllCronJobOccurrencesAsync(x => x.CronJobId == healthy, AbortToken)).Should().NotBeEmpty();
        (await store.GetAllCronJobOccurrencesAsync(x => x.CronJobId == broken, AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public void should_retire_only_the_future_runs_the_new_calendar_excludes()
    {
        // given a run already due, one inside the coming blackout, and one past it
        var cron = _Cron("office", initIdentifier: null);
        var due = new CronPendingOccurrence(Guid.NewGuid(), cron.Id, _Now);
        var excluded = new CronPendingOccurrence(Guid.NewGuid(), cron.Id, _Now.AddDays(1));
        var admitted = new CronPendingOccurrence(Guid.NewGuid(), cron.Id, _Now.AddDays(2));
        var today = DateOnly.FromDateTime(_Now.UtcDateTime);
        var closed = new SchedulePolicyBuilder("office").ExcludeDate(today).ExcludeDate(today.AddDays(1)).Build();

        // when
        var change = SchedulePolicyPlanner.Upsert(
            _State([], [cron], [due, excluded, admitted]),
            [closed],
            seedOwner: null,
            _Cron()
        );

        // then
        change.RetiredOccurrenceIds.Should().Equal(excluded.Id);
    }

    private static SchedulePolicyState _State(
        SchedulePolicy[] policies,
        CronJobEntity[] cronJobs,
        CronPendingOccurrence[]? pending = null
    )
    {
        return new SchedulePolicyState
        {
            Policies = policies,
            CronJobs = cronJobs,
            PendingOccurrences = pending ?? [],
            StoreNow = _Now,
        };
    }

    private static CronScheduleCache _Cron() => new(TimeZoneInfo.Utc);

    private static CronJobEntity _Cron(string policy, string? initIdentifier)
    {
        return new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = SchedulePolicyTestModule.Function,
            Expression = "0 0 * * * *",
            SchedulePolicyName = policy,
            InitIdentifier = initIdentifier,
        };
    }
}
