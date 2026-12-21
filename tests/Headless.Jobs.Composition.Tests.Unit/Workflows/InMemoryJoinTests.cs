// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests.Chains;

/// <summary>Runs the cross-store fan-out and join scenarios on the in-memory store, through a real host.</summary>
public sealed class InMemoryJoinTests : TestBase
{
    [Fact]
    public Task should_run_the_join_once_after_its_last_branch() =>
        _RunAsync(JobsJoinScenarios.JoinRunsOnceAfterItsLastBranchAsync);

    [Fact]
    public Task should_fail_an_unmet_all_succeeded_join_without_running_it_and_run_its_catch() =>
        _RunAsync(JobsJoinScenarios.UnmetAllSucceededFailsTheJoinAndRunsItsCatchAsync);

    [Fact]
    public Task should_run_an_all_completed_join_with_mixed_branch_outcomes() =>
        _RunAsync(JobsJoinScenarios.AllCompletedJoinReadsMixedOutcomesAsync);

    [Fact]
    public Task should_refuse_edits_and_deletes_that_change_a_stored_group() =>
        _RunAsync(JobsJoinScenarios.StoredGroupRefusesShapeChangesAsync);

    [Fact]
    public Task should_cancel_the_group_of_a_succeeded_fan_out() =>
        _RunAsync(JobsJoinScenarios.CancellingASucceededFanOutCancelsItsGroupAsync);

    private async Task _RunAsync(Func<IServiceProvider, CancellationToken, Task> scenario)
    {
        using var host = new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
                services.AddHeadlessJobs(jobs =>
                    jobs.AddModule<JoinJobsModule>()
                        .ConfigureScheduler(scheduler =>
                            scheduler.CancellationObservationInterval = TimeSpan.FromMilliseconds(50)
                        )
                )
            )
            .Build();
        await host.StartAsync(AbortToken);

        try
        {
            await scenario(host.Services, AbortToken);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }
}
