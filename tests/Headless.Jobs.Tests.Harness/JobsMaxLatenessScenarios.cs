// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Jobs;
using Headless.Reliability;
using Headless.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Cross-store conformance suite for maximum lateness. Every run is made late by scheduling it in the past, so no
/// scenario waits for a window to open.
/// </summary>
public static class JobsMaxLatenessScenarios
{
    private const string _LateReason = "Maximum lateness elapsed before the first attempt.";
    private static readonly TimeSpan _WaitBudget = TimeSpan.FromSeconds(30);

    // wall-clock: the stores judge lateness by their real clock, so due times have to be written relative to it.
    private static DateTimeOffset _Now() => DateTimeOffset.UtcNow;

    public static async Task MaxLatenessConformanceScenariosAsync(IServiceProvider services, CancellationToken ct)
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider>();

        // A late run is skipped before its handler: no attempt, no retry charged.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var jobId = await scheduler.ScheduleAsync(
                new LatenessArgs(correlation),
                _Now().AddHours(-1),
                new JobOptions { Retries = 3, MaxLateness = TimeSpan.FromMinutes(5) },
                ct
            );

            var job = await _WaitForJobAsync(store, jobId, JobStatus.Skipped, ct);
            job.SkippedReason.Should().Be(_LateReason);
            job.RetryCount.Should().Be(0);
            (await store.GetTimeJobAttemptsAsync(jobId, ct)).Should().BeEmpty();
            MaxLatenessTestModule.Invocations(correlation).Should().Be(0);
        }

        // A run past its due time but inside the window runs.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var jobId = await scheduler.ScheduleAsync(
                new LatenessArgs(correlation),
                _Now().AddHours(-1),
                new JobOptions { MaxLateness = TimeSpan.FromDays(1) },
                ct
            );

            await _WaitForJobAsync(store, jobId, JobStatus.Succeeded, ct);
            MaxLatenessTestModule.Invocations(correlation).Should().Be(1);
        }

        // A late workflow root ends the whole workflow: nothing runs, its wait closes, and a retry is refused.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var occurrence = $"order-{correlation}";
            var builder = JobWorkflow
                .Start(new LatenessArgs(correlation), _Now().AddHours(-1), new JobOptions { Retries = 0 })
                .MaxLateness(TimeSpan.FromMinutes(5));
            builder
                .Root.WaitFor(JobsSignalScenarios.PaymentKeyV1, occurrence, TimeSpan.FromMinutes(10))
                .Then(new LatenessArgs(correlation));

            var workflowId = await scheduler.EnqueueAsync(builder.Build(), ct);

            var run = await Eventually.UntilAsync(
                probeCt => scheduler.GetWorkflowAsync(workflowId, probeCt),
                r => r is not null && r.Status != JobWorkflowStatus.Running,
                timeout: _WaitBudget,
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: ct
            );

            run!.Status.Should().Be(JobWorkflowStatus.Skipped);
            run.EndReason.Should().Be(JobWorkflowEndReason.MaxLateness);
            run.StepCounts.GetValueOrDefault(JobStatus.Skipped).Should().Be(3);
            run.StepCounts.GetValueOrDefault(JobStatus.Idle).Should().Be(0);
            MaxLatenessTestModule.Invocations(correlation).Should().Be(0);
            (
                await scheduler.SignalAsync(
                    JobsSignalScenarios.PaymentKeyV1,
                    occurrence,
                    new PaymentReceipt("tx-late", 1m),
                    ct
                )
            )
                .Should()
                .Be(JobSignalOutcome.Closed);
            var repair = new JobWorkflowRepair
            {
                ExpectedRevision = run.Revision,
                Actor = "ops",
                Reason = "retry a late workflow",
            };
            (await scheduler.RetryWorkflowAsync(workflowId, repair, ct)).Should().BeFalse();
        }

        // Only the first attempt is judged: a requeued run has attempt history, so its age no longer matters.
        {
            var correlation = Guid.NewGuid().ToString("N");
            MaxLatenessTestModule.FailFirstAttempt(correlation);
            var jobId = await scheduler.ScheduleAsync(
                new LatenessArgs(correlation),
                _Now(),
                new JobOptions { Retries = 0, MaxLateness = TimeSpan.FromSeconds(5) },
                ct
            );
            var failed = await _WaitForJobAsync(store, jobId, JobStatus.Failed, ct);

            // Past the window as measured from the original due time.
            await Eventually.UntilAsync(
                _ => Task.FromResult(_Now()),
                now => now > failed.ScheduledAt!.Value.AddSeconds(6),
                timeout: _WaitBudget,
                interval: TimeSpan.FromMilliseconds(100),
                cancellationToken: ct
            );
            (await scheduler.RequeueAsync(jobId, ct)).Should().Be(JobRequeueOutcome.Requeued);

            await _WaitForJobAsync(store, jobId, JobStatus.Succeeded, ct);
            MaxLatenessTestModule.Invocations(correlation).Should().Be(2);
        }
    }

    /// <summary>
    /// The store's clock decides lateness. <paramref name="services" /> must run on a clock one hour behind the store.
    /// </summary>
    public static async Task SlowWorkerClockScenarioAsync(IServiceProvider services, CancellationToken ct)
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider>();
        var correlation = Guid.NewGuid().ToString("N");

        // Three hours late by the store, two by this worker: only the store's reading exceeds the window.
        var jobId = await scheduler.ScheduleAsync(
            new LatenessArgs(correlation),
            _Now().AddHours(-3),
            new JobOptions { MaxLateness = TimeSpan.FromMinutes(150) },
            ct
        );

        await _WaitForJobAsync(store, jobId, JobStatus.Skipped, ct);
        MaxLatenessTestModule.Invocations(correlation).Should().Be(0);
    }

    private static async Task<TimeJobEntity> _WaitForJobAsync(
        IJobPersistenceProvider store,
        Guid jobId,
        JobStatus expected,
        CancellationToken ct
    )
    {
        var job = await Eventually.UntilAsync(
            probeCt => JobsScenarioReads.ReadAsync(store, jobId, probeCt),
            j => j is not null && j.Status == expected,
            timeout: _WaitBudget,
            interval: TimeSpan.FromMilliseconds(25),
            cancellationToken: ct
        );
        job.Should().NotBeNull();
        job!.Status.Should().Be(expected);

        return job;
    }
}

public sealed record LatenessArgs(string Correlation);

public sealed class MaxLatenessTestModule : IJobsModule
{
    public const string Function = "tests.lateness.standard";

    private static readonly ConcurrentDictionary<string, int> _Invocations = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, bool> _FailFirst = new(StringComparer.Ordinal);

    public static int Invocations(string correlation) => _Invocations.GetValueOrDefault(correlation);

    public static void FailFirstAttempt(string correlation) => _FailFirst[correlation] = true;

    public static void Register(JobsCatalogBuilder catalog)
    {
        catalog.AddFunctions(
            new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
            {
                [Function] = new()
                {
                    CronExpression = string.Empty,
                    FailurePolicy = static () => new NoRetryFailurePolicy(),
                    Priority = JobPriority.Normal,
                    MaxConcurrency = 0,
                    JobType = typeof(LatenessJob),
                    Delegate = static async (_, ctx, ct) =>
                    {
                        var args = (
                            await JobsRequestProvider.GetRequestAsync<LatenessArgs>(ctx, ct).ConfigureAwait(false)
                        )!;
                        var attempt = _Invocations.AddOrUpdate(args.Correlation, 1, static (_, count) => count + 1);

                        if (attempt == 1 && _FailFirst.ContainsKey(args.Correlation))
                        {
                            throw new InvalidOperationException("The first attempt fails.");
                        }
                    },
                },
            }
        );

        catalog.AddDescriptors(
            new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
            {
                [Function] = new(Function, typeof(LatenessArgs), string.Empty, JobPriority.Normal, 0),
            }
        );
    }

    public sealed class LatenessJob : IJob<LatenessArgs>
    {
        public ValueTask ExecuteAsync(JobContext<LatenessArgs> context, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }
}
