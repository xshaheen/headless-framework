// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>Retry delay behavior every Jobs store must share, run against a started host.</summary>
public static class JobsRetryDelayScenarios
{
    private static readonly TimeSpan _WaitBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan _DueSlack = TimeSpan.FromSeconds(1);

    /// <summary>
    /// A failing run waits a sub-second delay in process and longer ones in the store. The host must register
    /// <see cref="AlwaysFailingJobsModule"/> and run its background services.
    /// </summary>
    public static async Task RunWaitsItsDelaysAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        TimeSpan[] delays = [TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3)];
        var id = Guid.NewGuid();
        var store = services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
        await store.AddTimeJobsAsync(
            [
                new TimeJobEntity
                {
                    Id = id,
                    Function = AlwaysFailingJobsModule.FunctionName,
                    ExecutionTime = FixedInstants.LongPastUtc,
                    Retries = delays.Length,
                    RetryDelays = delays,
                    OnNodeDeath = NodeDeathPolicy.Retry,
                },
            ],
            cancellationToken
        );

        var run = await Eventually.UntilAsync(
            ct => store.GetTimeJobByIdAsync(id, ct),
            job => job?.Status == JobStatus.Failed,
            _WaitBudget,
            TimeSpan.FromMilliseconds(100),
            cancellationToken: cancellationToken
        );

        run!.RetryDelays.Should().Equal(delays);
        AlwaysFailingJobsModule.Invocations(id).Should().Be(delays.Length + 1);

        // A lower bound only: a loaded runner may start a retry late. A store hands out a run up to one second before it
        // is due, so a stored delay may be that much shorter.
        var attempts = await store.GetTimeJobAttemptsAsync(id, cancellationToken);
        var starts = attempts.OrderBy(x => x.Number).Select(x => x.StartedAt!.Value).ToArray();
        starts.Should().HaveCount(delays.Length + 1);
        (starts[1] - starts[0]).Should().BeGreaterThanOrEqualTo(delays[0]);
        (starts[2] - starts[1]).Should().BeGreaterThanOrEqualTo(delays[1] - _DueSlack);
        (starts[3] - starts[2]).Should().BeGreaterThanOrEqualTo(delays[2] - _DueSlack);
    }
}
