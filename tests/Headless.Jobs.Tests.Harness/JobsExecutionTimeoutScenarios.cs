// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Cross-store conformance suite for per-job execution timeouts.
/// Runs identically on InMemory, PostgreSQL, SQL Server (RC), and SQL Server (RCSI).
/// </summary>
public static class JobsExecutionTimeoutScenarios
{
    private static readonly TimeSpan _WaitBudget = TimeSpan.FromSeconds(30);

    public static async Task ExecutionTimeoutConformanceScenariosAsync(
        IServiceProvider services,
        Func<Guid, DateTimeOffset, CancellationToken, Task> setWorkflowDeadlineAtAsync,
        CancellationToken ct
    )
    {
        var scheduler = services.GetRequiredService<IJobScheduler>();
        var store = services.GetRequiredService<IJobPersistenceProvider>();

        // 1. Hung handler ignores token -> ends within one renewal interval, retries, succeeds on attempt 2,
        //    and abandoned attempt 1's late checkpoint/progress/result/compensation/throw are all refused.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var probe = ExecutionTimeoutTestModule.RegisterRun(correlation);

            try
            {
                var jobId = await scheduler.EnqueueAsync(
                    new TimeoutTestArgs(correlation, "hang-then-succeed"),
                    new JobOptions { Retries = 1, RetryDelays = [TimeSpan.Zero] },
                    ct
                );

                var succeeded = await Eventually.UntilAsync(
                    probeCt => JobsScenarioReads.ReadAsync(store, jobId, probeCt),
                    j => j is not null && JobsScenarioReads.Success.Contains(j.Status),
                    timeout: _WaitBudget,
                    interval: TimeSpan.FromMilliseconds(25),
                    cancellationToken: ct
                );

                succeeded.Should().NotBeNull();
                succeeded!.RetryCount.Should().Be(1);
                probe.AttemptCount.Should().Be(2);

                // Release abandoned attempt 1 and verify every late mutation is refused without affecting attempt 2.
                probe.ReleaseAttempt1.TrySetResult();
                await probe.AbandonedChecksDone.Task.WaitAsync(_WaitBudget, ct);

                probe.LateCheckpointRefused.Should().BeTrue();
                probe.LateCompensationRefused.Should().BeTrue();

                // Attempt history must contain Failed (v1:execution-timed-out) followed by Succeeded.
                var attempts = await store.GetTimeJobAttemptsAsync(jobId, ct);
                attempts
                    .Should()
                    .Contain(a =>
                        a.Outcome == JobAttemptOutcome.Failed
                        && string.Equals(
                            a.FailureFingerprint,
                            JobFailureFingerprints.ExecutionTimedOut,
                            StringComparison.Ordinal
                        )
                    );
                attempts.Should().Contain(a => a.Outcome == JobAttemptOutcome.Succeeded);

                // Row remains Succeeded/DueDone with attempt 2's state intact.
                var finalRow = await JobsScenarioReads.ReadAsync(store, jobId, ct);
                finalRow!.Status.Should().BeOneOf(JobsScenarioReads.Success);
                finalRow.ProgressPercent.Should().NotBe(99);
            }
            finally
            {
                probe.ReleaseAttempt1.TrySetResult();
            }
        }

        // 2. FailOn<JobTimeoutException>() ends without a retry.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var probe = ExecutionTimeoutTestModule.RegisterRun(correlation);

            try
            {
                var jobId = await scheduler.EnqueueAsync(
                    new TimeoutFailFastArgs(correlation),
                    new JobOptions
                    {
                        Retries = 3,
                        RetryDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3)],
                    },
                    ct
                );

                var failed = await Eventually.UntilAsync(
                    probeCt => JobsScenarioReads.ReadAsync(store, jobId, probeCt),
                    j => j is not null && j.Status == JobStatus.Failed,
                    timeout: _WaitBudget,
                    interval: TimeSpan.FromMilliseconds(25),
                    cancellationToken: ct
                );

                failed.Should().NotBeNull();
                failed!.RetryCount.Should().Be(0);
                failed.FailureFingerprint.Should().Be(JobFailureFingerprints.ExecutionTimedOut);
                failed.ExceptionMessage.Should().Contain(nameof(JobTimeoutException));
                probe.AttemptCount.Should().Be(1);
            }
            finally
            {
                probe.ReleaseAttempt1.TrySetResult();
            }
        }

        // 3. Cooperative handler that throws OperationCanceledException on timeout counts as timeout, not cancellation.
        {
            var correlation = Guid.NewGuid().ToString("N");
            ExecutionTimeoutTestModule.RegisterRun(correlation);

            var jobId = await scheduler.EnqueueAsync(
                new TimeoutTestArgs(correlation, "cooperative-wait"),
                new JobOptions { Retries = 0 },
                ct
            );

            var failed = await Eventually.UntilAsync(
                probeCt => JobsScenarioReads.ReadAsync(store, jobId, probeCt),
                j => j is not null && j.Status == JobStatus.Failed,
                timeout: _WaitBudget,
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: ct
            );

            failed.Should().NotBeNull();
            failed!.FailureFingerprint.Should().Be(JobFailureFingerprints.ExecutionTimedOut);
            failed.ExceptionMessage.Should().Contain(nameof(JobTimeoutException));
        }

        // 4. Synchronous thread-blocking handler times out cleanly.
        {
            var correlation = Guid.NewGuid().ToString("N");
            var probe = ExecutionTimeoutTestModule.RegisterRun(correlation);

            try
            {
                var jobId = await scheduler.EnqueueAsync(
                    new TimeoutTestArgs(correlation, "sync-block"),
                    new JobOptions { Retries = 0 },
                    ct
                );

                var failed = await Eventually.UntilAsync(
                    probeCt => JobsScenarioReads.ReadAsync(store, jobId, probeCt),
                    j => j is not null && j.Status == JobStatus.Failed,
                    timeout: _WaitBudget,
                    interval: TimeSpan.FromMilliseconds(25),
                    cancellationToken: ct
                );

                failed.Should().NotBeNull();
                failed!.FailureFingerprint.Should().Be(JobFailureFingerprints.ExecutionTimedOut);
            }
            finally
            {
                probe.SyncBlockRelease.Set();
            }
        }

        // 5. Workflow step timeout settles the workflow as Failed when retries are exhausted,
        //    and workflow deadline wins when expired on store clock before the step's timeout settles.
        {
            var stepCorr = Guid.NewGuid().ToString("N");
            var stepProbe = ExecutionTimeoutTestModule.RegisterRun(stepCorr);

            try
            {
                var wf = JobWorkflow
                    .Named("timeout-step-fails-workflow")
                    .Start(new TimeoutTestArgs(stepCorr, "hang-forever"), new JobOptions { Retries = 0 });
                wf.Root.Named("hung-step");

                var wfId = await scheduler.EnqueueAsync(wf.Build(), ct);
                var run = await Eventually.UntilAsync(
                    probeCt => scheduler.GetWorkflowAsync(wfId, probeCt),
                    r => r is not null && r.Status == JobWorkflowStatus.Failed,
                    timeout: _WaitBudget,
                    interval: TimeSpan.FromMilliseconds(25),
                    cancellationToken: ct
                );

                run.Should().NotBeNull();
                run!.EndReason.Should().Be(JobWorkflowEndReason.Failure);
            }
            finally
            {
                stepProbe.ReleaseAttempt1.TrySetResult();
            }

            // Workflow deadline racing step timeout: expire deadline while long-timeout step runs.
            var dlCorr = Guid.NewGuid().ToString("N");
            var dlProbe = ExecutionTimeoutTestModule.RegisterRun(dlCorr);

            try
            {
                var wf = JobWorkflow
                    .Named("timeout-vs-deadline")
                    .Deadline(TimeSpan.FromMinutes(10))
                    .Start(new TimeoutLongStepArgs(dlCorr), new JobOptions { Retries = 0 });
                wf.Root.Named("slow-step");

                var wfId = await scheduler.EnqueueAsync(wf.Build(), ct);
                await dlProbe.Attempt1Entered.Task.WaitAsync(_WaitBudget, ct);

                var peek = await store.GetNextWorkflowDeadlineAsync(ct);
                var storeNow = peek.StoreNow!.Value;
                await setWorkflowDeadlineAtAsync(wfId, storeNow.AddSeconds(-5), ct);

                var run = await Eventually.UntilAsync(
                    probeCt => scheduler.GetWorkflowAsync(wfId, probeCt),
                    r => r is not null && r.Status == JobWorkflowStatus.Failed,
                    timeout: _WaitBudget,
                    interval: TimeSpan.FromMilliseconds(25),
                    cancellationToken: ct
                );

                run.Should().NotBeNull();
                run!.EndReason.Should().Be(JobWorkflowEndReason.Deadline);
            }
            finally
            {
                dlProbe.ReleaseAttempt1.TrySetResult();
            }
        }

        // 6. ClusterMaxConcurrency = 1 slot is released once the timed-out attempt settles so a waiting job runs.
        {
            var corr1 = Guid.NewGuid().ToString("N");
            var corr2 = Guid.NewGuid().ToString("N");
            var probe1 = ExecutionTimeoutTestModule.RegisterRun(corr1);
            ExecutionTimeoutTestModule.RegisterRun(corr2);

            try
            {
                var job1Id = await scheduler.EnqueueAsync(
                    new TimeoutClusteredArgs(corr1, Hang: true),
                    new JobOptions { Retries = 0 },
                    ct
                );
                await probe1.Attempt1Entered.Task.WaitAsync(_WaitBudget, ct);

                var job2Id = await scheduler.EnqueueAsync(
                    new TimeoutClusteredArgs(corr2, Hang: false),
                    new JobOptions { Retries = 0 },
                    ct
                );

                var job1 = await Eventually.UntilAsync(
                    probeCt => JobsScenarioReads.ReadAsync(store, job1Id, probeCt),
                    j => j is not null && j.Status == JobStatus.Failed,
                    timeout: _WaitBudget,
                    interval: TimeSpan.FromMilliseconds(25),
                    cancellationToken: ct
                );
                job1!.FailureFingerprint.Should().Be(JobFailureFingerprints.ExecutionTimedOut);

                // Job 2 must complete even while job 1's abandoned handler is still parked.
                var job2 = await Eventually.UntilAsync(
                    probeCt => JobsScenarioReads.ReadAsync(store, job2Id, probeCt),
                    j => j is not null && JobsScenarioReads.Success.Contains(j.Status),
                    timeout: _WaitBudget,
                    interval: TimeSpan.FromMilliseconds(25),
                    cancellationToken: ct
                );
                job2.Should().NotBeNull();
            }
            finally
            {
                probe1.ReleaseAttempt1.TrySetResult();
            }
        }

        // 7. Job without a timeout runs normally to completion.
        {
            var correlation = Guid.NewGuid().ToString("N");
            ExecutionTimeoutTestModule.RegisterRun(correlation);

            var jobId = await scheduler.EnqueueAsync(
                new NoTimeoutArgs(correlation),
                new JobOptions { Retries = 0 },
                ct
            );

            var done = await Eventually.UntilAsync(
                probeCt => JobsScenarioReads.ReadAsync(store, jobId, probeCt),
                j => j is not null && JobsScenarioReads.Success.Contains(j.Status),
                timeout: _WaitBudget,
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: ct
            );
            done.Should().NotBeNull();
        }
    }
}

public sealed record TimeoutTestArgs(string Correlation, string Mode);

public sealed record TimeoutFailFastArgs(string Correlation);

public sealed record TimeoutLongStepArgs(string Correlation);

public sealed record TimeoutClusteredArgs(string Correlation, bool Hang);

public sealed record NoTimeoutArgs(string Correlation);

public sealed class ExecutionTimeoutRunProbe
{
    private int _attemptCount;

    public int AttemptCount => Volatile.Read(ref _attemptCount);

    public TaskCompletionSource Attempt1Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource ReleaseAttempt1 { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource AbandonedChecksDone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ManualResetEventSlim SyncBlockRelease { get; } = new(false);

    public bool LateCheckpointRefused { get; set; }

    public bool LateCompensationRefused { get; set; }

    public int NextAttempt() => Interlocked.Increment(ref _attemptCount);
}

public sealed class ExecutionTimeoutTestModule : IJobsModule
{
    public const string TimeoutFunction = "tests.timeout.standard";
    public const string FailFastFunction = "tests.timeout.fail-fast";
    public const string LongStepFunction = "tests.timeout.long-step";
    public const string ClusteredFunction = "tests.timeout.clustered";
    public const string NoTimeoutFunction = "tests.timeout.none";

    private static readonly ConcurrentDictionary<string, ExecutionTimeoutRunProbe> _Probes = new(
        StringComparer.Ordinal
    );

    public static ExecutionTimeoutRunProbe RegisterRun(string correlation)
    {
        var probe = new ExecutionTimeoutRunProbe();
        _Probes[correlation] = probe;
        return probe;
    }

    public static void Register(JobsCatalogBuilder catalog)
    {
        catalog.AddFunctions(
            new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
            {
                [TimeoutFunction] = new()
                {
                    CronExpression = string.Empty,
                    FailurePolicy = static () => new NoRetryFailurePolicy(),
                    Priority = JobPriority.Normal,
                    MaxConcurrency = 0,
                    ExecutionTimeout = TimeSpan.FromMilliseconds(400),
                    JobType = typeof(TimeoutTestJob),
                    Delegate = static async (_, ctx, ct) =>
                    {
                        var args = (
                            await JobsRequestProvider.GetRequestAsync<TimeoutTestArgs>(ctx, ct).ConfigureAwait(false)
                        )!;
                        var probe = _Probes[args.Correlation];
                        var attempt = probe.NextAttempt();

                        switch (args.Mode)
                        {
                            case "hang-then-succeed":
                                if (attempt == 1)
                                {
                                    probe.Attempt1Entered.TrySetResult();
                                    await probe.ReleaseAttempt1.Task.ConfigureAwait(false);

                                    ctx.ReportProgress(99, "late-progress");
                                    try
                                    {
                                        await ctx.SaveCheckpointAsync(
                                                new JobCheckpointKey<string>("late", "1"),
                                                "late",
                                                CancellationToken.None
                                            )
                                            .ConfigureAwait(false);
                                    }
                                    catch (Exception ex)
                                        when (ex is InvalidOperationException or OperationCanceledException)
                                    {
                                        probe.LateCheckpointRefused = true;
                                    }

                                    try
                                    {
                                        await ctx.RegisterCompensationAsync(
                                                new NoTimeoutArgs(args.Correlation),
                                                new JobCompensationOptions { Retries = 0 },
                                                CancellationToken.None
                                            )
                                            .ConfigureAwait(false);
                                    }
                                    catch (Exception ex)
                                        when (ex is InvalidOperationException or OperationCanceledException)
                                    {
                                        probe.LateCompensationRefused = true;
                                    }

                                    probe.AbandonedChecksDone.TrySetResult();
                                    throw new InvalidOperationException("late throw from abandoned attempt");
                                }

                                break;

                            case "hang-forever":
                                probe.Attempt1Entered.TrySetResult();
                                await probe.ReleaseAttempt1.Task.ConfigureAwait(false);
                                break;

                            case "cooperative-wait":
                                probe.Attempt1Entered.TrySetResult();
                                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                                break;

                            case "sync-block":
                                probe.Attempt1Entered.TrySetResult();
                                probe.SyncBlockRelease.Wait(CancellationToken.None);
                                break;
                        }

                        return Result.Success;
                    },
                },
                [FailFastFunction] = new()
                {
                    CronExpression = string.Empty,
                    FailurePolicy = static () => new NoRetryFailurePolicy(),
                    Priority = JobPriority.Normal,
                    MaxConcurrency = 0,
                    ExecutionTimeout = TimeSpan.FromMilliseconds(400),
                    JobType = typeof(TimeoutFailFastJob),
                    Delegate = static async (_, ctx, ct) =>
                    {
                        var args = (
                            await JobsRequestProvider
                                .GetRequestAsync<TimeoutFailFastArgs>(ctx, ct)
                                .ConfigureAwait(false)
                        )!;
                        var probe = _Probes[args.Correlation];
                        probe.NextAttempt();
                        probe.Attempt1Entered.TrySetResult();
                        await probe.ReleaseAttempt1.Task.ConfigureAwait(false);

                        return Result.Success;
                    },
                },
                [LongStepFunction] = new()
                {
                    CronExpression = string.Empty,
                    FailurePolicy = static () => new NoRetryFailurePolicy(),
                    Priority = JobPriority.Normal,
                    MaxConcurrency = 0,
                    ExecutionTimeout = TimeSpan.FromSeconds(1),
                    JobType = typeof(TimeoutLongStepJob),
                    Delegate = static async (_, ctx, ct) =>
                    {
                        var args = (
                            await JobsRequestProvider
                                .GetRequestAsync<TimeoutLongStepArgs>(ctx, ct)
                                .ConfigureAwait(false)
                        )!;
                        var probe = _Probes[args.Correlation];
                        probe.NextAttempt();
                        probe.Attempt1Entered.TrySetResult();
                        await probe.ReleaseAttempt1.Task.ConfigureAwait(false);

                        return Result.Success;
                    },
                },
                [ClusteredFunction] = new()
                {
                    CronExpression = string.Empty,
                    FailurePolicy = static () => new NoRetryFailurePolicy(),
                    Priority = JobPriority.Normal,
                    MaxConcurrency = 0,
                    ClusterMaxConcurrency = 1,
                    ExecutionTimeout = TimeSpan.FromMilliseconds(400),
                    JobType = typeof(TimeoutClusteredJob),
                    Delegate = static async (_, ctx, ct) =>
                    {
                        var args = (
                            await JobsRequestProvider
                                .GetRequestAsync<TimeoutClusteredArgs>(ctx, ct)
                                .ConfigureAwait(false)
                        )!;
                        var probe = _Probes[args.Correlation];
                        probe.NextAttempt();
                        probe.Attempt1Entered.TrySetResult();
                        if (args.Hang)
                        {
                            await probe.ReleaseAttempt1.Task.ConfigureAwait(false);
                        }

                        return Result.Success;
                    },
                },
                [NoTimeoutFunction] = new()
                {
                    CronExpression = string.Empty,
                    FailurePolicy = static () => new NoRetryFailurePolicy(),
                    Priority = JobPriority.Normal,
                    MaxConcurrency = 0,
                    JobType = typeof(NoTimeoutJob),
                    Delegate = static async (_, ctx, ct) =>
                    {
                        var args = (
                            await JobsRequestProvider.GetRequestAsync<NoTimeoutArgs>(ctx, ct).ConfigureAwait(false)
                        )!;
                        _Probes[args.Correlation].NextAttempt();

                        return Result.Success;
                    },
                },
            }
        );

        catalog.AddDescriptors(
            new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
            {
                [TimeoutFunction] = new(TimeoutFunction, typeof(TimeoutTestArgs), string.Empty, JobPriority.Normal, 0),
                [FailFastFunction] = new(
                    FailFastFunction,
                    typeof(TimeoutFailFastArgs),
                    string.Empty,
                    JobPriority.Normal,
                    0
                ),
                [LongStepFunction] = new(
                    LongStepFunction,
                    typeof(TimeoutLongStepArgs),
                    string.Empty,
                    JobPriority.Normal,
                    0
                ),
                [ClusteredFunction] = new(
                    ClusteredFunction,
                    typeof(TimeoutClusteredArgs),
                    string.Empty,
                    JobPriority.Normal,
                    0
                ),
                [NoTimeoutFunction] = new(
                    NoTimeoutFunction,
                    typeof(NoTimeoutArgs),
                    string.Empty,
                    JobPriority.Normal,
                    0
                ),
            }
        );
    }

    public sealed class TimeoutTestJob : IJob<TimeoutTestArgs>
    {
        public ValueTask<Result> ExecuteAsync(
            JobContext<TimeoutTestArgs> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    public sealed class TimeoutFailFastJob : IJob<TimeoutFailFastArgs>
    {
        public ValueTask<Result> ExecuteAsync(
            JobContext<TimeoutFailFastArgs> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    public sealed class TimeoutLongStepJob : IJob<TimeoutLongStepArgs>
    {
        public ValueTask<Result> ExecuteAsync(
            JobContext<TimeoutLongStepArgs> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    public sealed class TimeoutClusteredJob : IJob<TimeoutClusteredArgs>
    {
        public ValueTask<Result> ExecuteAsync(
            JobContext<TimeoutClusteredArgs> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    public sealed class NoTimeoutJob : IJob<NoTimeoutArgs>
    {
        public ValueTask<Result> ExecuteAsync(JobContext<NoTimeoutArgs> context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }
}
