// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Jobs;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// A retry whose delay is a second or less runs in process, under the lease of the attempt that failed. Its write of
/// the spent retry count must land on the row that attempt still holds, so the run retries instead of reading as a lost
/// lease and staying InProgress until the stalled-run sweep.
/// </summary>
public abstract class JobsInProcessRetryConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private static readonly TimeSpan _WaitBudget = TimeSpan.FromSeconds(60);

    [Fact]
    public virtual async Task in_process_retries_spend_the_budget_and_end_the_run_failed()
    {
        var ct = AbortToken;
        await fixture.ResetDatabaseAsync(ct);
        var id = Guid.NewGuid();

        using var node = fixture.BuildHost(
            "node-a",
            configureJobs: jobs => jobs.AddModule<AlwaysFailingJobsModule>(),
            runBackgroundServices: true
        );
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(node, ct);
        await node.StartAsync(ct);

        try
        {
            // given: a job that throws on every attempt, with two retries that wait no time
            var store = node.Services.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();
            await store.AddTimeJobsAsync(
                [
                    new TimeJobEntity
                    {
                        Id = id,
                        Function = AlwaysFailingJobsModule.FunctionName,
                        ExecutionTime = FixedInstants.LongPastUtc,
                        Retries = 2,
                        RetryDelays = [TimeSpan.Zero],
                        OnNodeDeath = NodeDeathPolicy.Retry,
                    },
                ],
                ct
            );

            // when: the scheduler runs it to the end of its budget
            var stored = await _WaitForTerminalAsync(store, id, ct);

            // then: three attempts ran and the run settled Failed with its whole budget spent
            stored.Status.Should().Be(JobStatus.Failed);
            stored.RetryCount.Should().Be(2);
            AlwaysFailingJobsModule.Invocations(id).Should().Be(3);
        }
        finally
        {
            await node.StopAsync(CancellationToken.None);
        }
    }

    private static async Task<TimeJobEntity> _WaitForTerminalAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Guid id,
        CancellationToken ct
    )
    {
        TimeJobEntity? stored = null;

        try
        {
            await Eventually.UntilAsync(
                async cancellationToken => stored = await store.GetTimeJobByIdAsync(id, cancellationToken),
                job =>
                    job
                        is {
                            Status: JobStatus.Failed or JobStatus.Succeeded or JobStatus.Cancelled or JobStatus.Skipped
                        },
                _WaitBudget,
                TimeSpan.FromMilliseconds(100),
                cancellationToken: ct
            );
        }
        catch (TimeoutException e)
        {
            // The probe's printed value is the entity type name, so the timeout names the fields that explain a stuck run.
            throw new TimeoutException(
                $"The run did not settle within {_WaitBudget}: status {stored?.Status}, retry count {stored?.RetryCount}, "
                    + $"invocations {AlwaysFailingJobsModule.Invocations(id)}.",
                e
            );
        }

        return stored!;
    }
}
