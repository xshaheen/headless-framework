// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Provider;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Provider;

/// <summary>Runs the shared instant scenarios on the in-memory store.</summary>
public sealed class JobsInMemoryInstantTests : TestBase
{
    private static readonly DateTimeOffset _Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity> _store;

    public JobsInMemoryInstantTests()
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(_Now));
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = "node-a" });
        _store = new JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>(services.BuildServiceProvider());
    }

    [Fact]
    public Task every_stored_time_reads_back_as_the_same_instant() =>
        JobsInstantScenarios.KeepsEveryStoredTimeAsTheSameInstantAsync(_store, AbortToken);

    [Fact]
    public Task both_occurrences_of_a_repeated_hour_are_kept() =>
        JobsInstantScenarios.KeepsBothOccurrencesOfARepeatedHourAsync(_store, AbortToken);

    [Fact]
    public Task a_job_is_claimed_at_its_instant() =>
        JobsInstantScenarios.ClaimsAJobAtItsInstantAsync(_store, _Now, AbortToken);

    [Fact]
    public Task a_released_run_is_claimed_again() =>
        JobsInstantScenarios.ClaimsAReleasedRunAgainAsync(_store, _Now, AbortToken);

    [Fact]
    public Task runs_filter_and_sort_by_instant() =>
        JobsInstantScenarios.FiltersAndSortsRunsByInstantAsync(_store, AbortToken);

    [Fact]
    public Task recurring_jobs_are_listed_newest_first() =>
        JobsInstantScenarios.ListsRecurringJobsNewestFirstAsync(_store, AbortToken);

    [Fact]
    public Task runs_are_counted_by_instant() => JobsInstantScenarios.CountsRunsByInstantAsync(_store, AbortToken);

    [Fact]
    public Task the_overview_counts_the_runs_before_an_instant() =>
        JobsInstantScenarios.CountsTheRunsBeforeAnInstantAsync(_store, AbortToken);

    [Fact]
    public Task changes_are_polled_by_their_marker() =>
        JobsInstantScenarios.PollsChangesByTheirMarkerAsync(_store, _Now, AbortToken);

    [Fact]
    public Task a_cron_occurrence_is_queued_at_its_instant() =>
        JobsInstantScenarios.QueuesACronOccurrenceAtItsInstantAsync(_store, AbortToken);

    [Fact]
    public Task a_workflow_becomes_eligible_at_the_instant_it_starts() =>
        JobsInstantScenarios.KeepsTheInstantAWorkflowStartsAtAsync(_store, AbortToken);
}
