// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>Runs the shared instant scenarios against a relational store and its own clock.</summary>
public abstract class JobsInstantConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    [Fact]
    public virtual Task every_stored_time_reads_back_as_the_same_instant() =>
        _RunAsync((store, _, ct) => JobsInstantScenarios.KeepsEveryStoredTimeAsTheSameInstantAsync(store, ct));

    [Fact]
    public virtual Task both_occurrences_of_a_repeated_hour_are_kept() =>
        _RunAsync((store, _, ct) => JobsInstantScenarios.KeepsBothOccurrencesOfARepeatedHourAsync(store, ct));

    [Fact]
    public virtual Task a_job_is_claimed_at_its_instant() =>
        _RunAsync(JobsInstantScenarios.ClaimsAJobAtItsInstantAsync);

    [Fact]
    public virtual Task a_released_run_is_claimed_again() =>
        _RunAsync(JobsInstantScenarios.ClaimsAReleasedRunAgainAsync);

    [Fact]
    public virtual Task runs_filter_and_sort_by_instant() =>
        _RunAsync((store, _, ct) => JobsInstantScenarios.FiltersAndSortsRunsByInstantAsync(store, ct));

    [Fact]
    public virtual Task recurring_jobs_are_listed_newest_first() =>
        _RunAsync((store, _, ct) => JobsInstantScenarios.ListsRecurringJobsNewestFirstAsync(store, ct));

    [Fact]
    public virtual Task runs_are_counted_by_instant() =>
        _RunAsync((store, _, ct) => JobsInstantScenarios.CountsRunsByInstantAsync(store, ct));

    [Fact]
    public virtual Task the_overview_counts_the_runs_before_an_instant() =>
        _RunAsync((store, _, ct) => JobsInstantScenarios.CountsTheRunsBeforeAnInstantAsync(store, ct));

    [Fact]
    public virtual Task changes_are_polled_by_their_marker() =>
        _RunAsync(JobsInstantScenarios.PollsChangesByTheirMarkerAsync);

    [Fact]
    public virtual Task a_cron_occurrence_is_queued_at_its_instant() =>
        _RunAsync((store, _, ct) => JobsInstantScenarios.QueuesACronOccurrenceAtItsInstantAsync(store, ct));

    [Fact]
    public virtual Task a_workflow_becomes_eligible_at_the_instant_it_starts() =>
        _RunAsync((store, _, ct) => JobsInstantScenarios.KeepsTheInstantAWorkflowStartsAtAsync(store, ct));

    private async Task _RunAsync(
        Func<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>, DateTimeOffset, CancellationToken, Task> scenario
    )
    {
        // Joined to the cluster, so a scenario can claim a job; the host runs no background loop that would claim one.
        await using var host = await fixture.StartHostAsync(
            "instants",
            waitForStampOwner: true,
            cancellationToken: AbortToken
        );

        await scenario(host.Persistence, await fixture.ReadStoreUtcNowAsync(AbortToken), AbortToken);
    }
}
