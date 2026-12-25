// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics.Metrics;
using System.Globalization;
using Headless;
using Headless.Fencing;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Instrumentation;
using Headless.Jobs.Internal;
using Headless.Jobs.JobsThreadPool;
using Headless.Jobs.Managers;
using Headless.Jobs.Provider;
using Headless.Reliability;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// Deterministic unit tests for per-job execution timeouts covering hung handlers, retry and failure policies,
/// late-write fencing, resource lifetime, clock monotonicity, concurrency slots, overlap release, middleware/callback
/// ordering, metrics, and races with cancellation, lease loss, membership loss, host drain, workflow deadlines, and
/// compensation undo timeouts.
/// </summary>
public sealed class JobExecutionTimeoutTests : TestBase
{
    private static readonly DateTime _BaseTime = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task should_end_uncooperative_handler_on_timeout_stop_renewing_and_retry_with_full_new_timeout()
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        var timeout = TimeSpan.FromSeconds(5);
        var renewalInterval = TimeSpan.FromSeconds(2);
        var attempt1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new TimeoutLifecycleHook();
        var renewalCount = 0;

        try
        {
            await using var harness = new TimeoutHarness(
                clock: clock,
                timeout: timeout,
                leaseDuration: TimeSpan.FromSeconds(6),
                lifecycleHook: hook,
                configureManager: manager =>
                {
                    manager
                        .RenewLeaseAsync(Arg.Any<JobExecutionState>(), Arg.Any<CancellationToken>())
                        .Returns(_ =>
                        {
                            Interlocked.Increment(ref renewalCount);
                            return Task.FromResult(JobLeaseRenewalResult.Active);
                        });
                    manager
                        .RescheduleRetryAsync(
                            Arg.Any<JobExecutionState>(),
                            Arg.Any<int>(),
                            Arg.Any<TimeSpan>(),
                            Arg.Any<CancellationToken>()
                        )
                        .Returns(Task.FromResult<JobStatus?>(JobStatus.Idle));
                }
            );

            var job = _Job(TimeoutHarness.DefaultFunction, async (_, _, _) =>
            {
                attempt1Entered.TrySetResult();
                await attempt1Release.Task; // Ignores CancellationToken.
            });
            job.Retries = 1;
            job.RetryDelays = [TimeSpan.FromSeconds(10)];

            var runTask = harness.ExecuteAsync(job);

            await attempt1Entered.Task.Bounded();
            await hook.WaitForTimeoutArmedAsync(job.JobId, AbortToken);

            // Advance past one renewal interval: lease renews while handler hangs, but timeout has not passed yet.
            await hook.WaitForLeaseRenewalWaitingAsync(job.JobId, AbortToken);
            clock.Advance(renewalInterval);
            await hook.WaitForLeaseRenewalWaitingAsync(job.JobId, AbortToken);
            runTask.IsCompleted.Should().BeFalse();

            // Advance across the remaining timeout window -> settles without waiting for the hung handler.
            clock.Advance(timeout);
            await runTask.Bounded();

            // Standalone time job whose attempt was abandoned defers retry so ClaimGeneration advances.
            job.RetryCount.Should().Be(1);
            await harness
                .Manager.Received(1)
                .RescheduleRetryAsync(
                    Arg.Is<JobExecutionState>(x =>
                        x.JobId == job.JobId
                        && x.FailureFingerprint == JobFailureFingerprints.ExecutionTimedOut
                        && x.AttemptEnd != null
                        && x.AttemptEnd.Outcome == JobAttemptOutcome.Failed
                    ),
                    1,
                    TimeSpan.FromSeconds(10),
                    CancellationToken.None
                );

            // Renewal stopped once settled; further clock advances must not renew the lease.
            var renewalsAtSettle = Volatile.Read(ref renewalCount);
            clock.Advance(TimeSpan.FromMinutes(1));
            Volatile.Read(ref renewalCount).Should().Be(renewalsAtSettle);

            // Retry attempt in the same process gets a full new timeout (previous attempt and delay do not count).
            var attempt2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var attempt2Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var retryJob = _Job(TimeoutHarness.DefaultFunction, async (_, _, _) =>
            {
                attempt2Entered.TrySetResult();
                await attempt2Release.Task;
            });
            retryJob.RetryCount = 1;
            retryJob.Retries = 1;

            var retryTask = harness.ExecuteAsync(retryJob);
            await attempt2Entered.Task.Bounded();
            await hook.WaitForTimeoutArmedAsync(retryJob.JobId, AbortToken);

            // Advancing less than the full timeout must NOT time out attempt 2.
            clock.Advance(timeout - TimeSpan.FromMilliseconds(250));
            retryTask.IsCompleted.Should().BeFalse();

            attempt2Release.TrySetResult();
            await retryTask.Bounded();
            retryJob.Status.Should().Be(JobStatus.Succeeded);
        }
        finally
        {
            attempt1Release.TrySetResult();
        }
    }

    [Fact]
    public async Task should_end_without_retry_when_fail_on_job_timeout_exception_matches()
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        var timeout = TimeSpan.FromSeconds(3);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new TimeoutLifecycleHook();
        var invocations = 0;
        var callbackOrder = new ConcurrentQueue<string>();

        var exceptionHandler = Substitute.For<IJobExceptionHandler>();
        exceptionHandler
            .HandleExceptionAsync(
                Arg.Any<Exception>(),
                Arg.Any<Guid>(),
                Arg.Any<JobType>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                call.Arg<Exception>().Should().BeOfType<JobTimeoutException>();
                callbackOrder.Enqueue("exception-handler");
                return Task.CompletedTask;
            });

        try
        {
            var policy = new FailurePolicyBuilder().FailOn<JobTimeoutException>().Build();
            await using var harness = new TimeoutHarness(
                clock: clock,
                timeout: timeout,
                failurePolicy: policy,
                lifecycleHook: hook,
                retryOptions: new JobsRetryOptions
                {
                    OnExhausted = (exhaustedContext, _) =>
                    {
                        exhaustedContext.Exception.Should().BeOfType<JobTimeoutException>();
                        callbackOrder.Enqueue("on-exhausted");
                        return Task.CompletedTask;
                    },
                },
                configureServices: services => services.AddSingleton(exceptionHandler)
            );

            var job = _Job(TimeoutHarness.DefaultFunction, async (_, _, _) =>
            {
                Interlocked.Increment(ref invocations);
                entered.TrySetResult();
                await release.Task;
            });
            job.Retries = 3;
            job.RetryDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3)];

            var runTask = harness.ExecuteAsync(job);
            await entered.Task.Bounded();
            await hook.WaitForTimeoutArmedAsync(job.JobId, AbortToken);

            clock.Advance(timeout);
            await runTask.Bounded();

            invocations.Should().Be(1);
            job.Status.Should().Be(JobStatus.Failed);
            job.RetryCount.Should().Be(0);
            job.FailureFingerprint.Should().Be(JobFailureFingerprints.ExecutionTimedOut);
            job.ExceptionDetails.Should().Contain(nameof(JobTimeoutException));
            callbackOrder.Should().Equal("exception-handler", "on-exhausted");
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task should_count_cooperative_handler_cancellation_from_timeout_as_timeout_not_cancellation()
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        var timeout = TimeSpan.FromSeconds(4);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new TimeoutLifecycleHook();

        await using var harness = new TimeoutHarness(clock: clock, timeout: timeout, lifecycleHook: hook);

        var job = _Job(TimeoutHarness.DefaultFunction, async (_, _, ct) =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                observedCancel.TrySetResult();
                throw;
            }
        });
        job.Retries = 0;

        var runTask = harness.ExecuteAsync(job);
        await entered.Task.Bounded();
        await hook.WaitForTimeoutArmedAsync(job.JobId, AbortToken);

        clock.Advance(timeout);
        await runTask.Bounded();
        await observedCancel.Task.Bounded();

        job.Status.Should().Be(JobStatus.Failed);
        job.FailureFingerprint.Should().Be(JobFailureFingerprints.ExecutionTimedOut);
        job.ExceptionDetails.Should().Contain(nameof(JobTimeoutException));
    }

    [Fact]
    public async Task should_settle_once_for_same_moment_completion_and_swallowed_cancellation()
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        var timeout = TimeSpan.FromSeconds(4);
        var hook = new TimeoutLifecycleHook();

        await using var harness = new TimeoutHarness(clock: clock, timeout: timeout, lifecycleHook: hook);

        // 1. Handler completes just before timeout -> Succeeded; advancing clock later does not fire timeout.
        var gate1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var job1 = _Job(TimeoutHarness.DefaultFunction, async (_, _, _) =>
        {
            entered1.TrySetResult();
            await gate1.Task;
        });

        var task1 = harness.ExecuteAsync(job1);
        await entered1.Task.Bounded();
        await hook.WaitForTimeoutArmedAsync(job1.JobId, AbortToken);
        gate1.TrySetResult();
        await task1.Bounded();
        job1.Status.Should().Be(JobStatus.Succeeded);

        clock.Advance(TimeSpan.FromMinutes(1));
        job1.Status.Should().Be(JobStatus.Succeeded);

        // 2. Cooperative handler catches cancellation caused by timeout and returns normally -> STILL JobTimeoutException.
        var entered2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var job2 = _Job(TimeoutHarness.DefaultFunction, async (_, _, ct) =>
        {
            entered2.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                // Intentionally swallow and return normally.
            }
        });
        job2.Retries = 0;

        var task2 = harness.ExecuteAsync(job2);
        await entered2.Task.Bounded();
        await hook.WaitForTimeoutArmedAsync(job2.JobId, AbortToken);
        clock.Advance(timeout);
        await task2.Bounded();

        job2.Status.Should().Be(JobStatus.Failed);
        job2.FailureFingerprint.Should().Be(JobFailureFingerprints.ExecutionTimedOut);
    }

    [Fact]
    public async Task should_enforce_timeout_for_synchronous_thread_blocking_handler()
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        var timeout = TimeSpan.FromSeconds(2);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var unblock = new ManualResetEventSlim(false);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new TimeoutLifecycleHook();

        try
        {
            await using var harness = new TimeoutHarness(clock: clock, timeout: timeout, lifecycleHook: hook);
            var job = _Job(TimeoutHarness.DefaultFunction, (_, _, _) =>
            {
                entered.TrySetResult();
                unblock.Wait(CancellationToken.None);
                exited.TrySetResult();
                return Task.CompletedTask;
            });
            job.Retries = 0;

            var runTask = harness.ExecuteAsync(job);
            await entered.Task.Bounded();
            await hook.WaitForTimeoutArmedAsync(job.JobId, AbortToken);

            clock.Advance(timeout);
            await runTask.Bounded();

            job.Status.Should().Be(JobStatus.Failed);
            job.FailureFingerprint.Should().Be(JobFailureFingerprints.ExecutionTimedOut);
            exited.Task.IsCompleted.Should().BeFalse("executor must not wait for a blocked thread");
        }
        finally
        {
            unblock.Set();
            await exited.Task.Bounded();
        }
    }

    [Fact]
    public async Task should_fence_late_writes_and_observe_late_fault_from_abandoned_handler()
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        var timeout = TimeSpan.FromSeconds(2);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateChecksDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new TimeoutLifecycleHook();

        var checkpointRefused = false;
        var resultRefused = false;
        var decisionRefused = false;
        var compensationRefused = false;
        var progressWriteCount = 0;

        await using var harness = new TimeoutHarness(
            clock: clock,
            timeout: timeout,
            lifecycleHook: hook,
            configureManager: manager =>
            {
                manager
                    .UpdateProgressAsync(
                        Arg.Any<JobExecutionState>(),
                        Arg.Any<JobProgress>(),
                        Arg.Any<CancellationToken>()
                    )
                    .Returns(_ =>
                    {
                        Interlocked.Increment(ref progressWriteCount);
                        return Task.FromResult(true);
                    });
            }
        );

        var job = _Job(TimeoutHarness.DefaultFunction, async (_, ctx, _) =>
        {
            entered.TrySetResult();
            await release.Task;

            // After timeout settled, every state mutation from the abandoned handler must be refused.
            ctx.ReportProgress(50, "too-late");

            try
            {
                await ctx.SaveCheckpointAsync(
                    new JobCheckpointKey<string>("late", "1"),
                    "late-checkpoint",
                    CancellationToken.None
                );
            }
            catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException)
            {
                checkpointRefused = true;
            }

            try
            {
                ctx.SetResult(new JobStepKey<string>("out", "1"), "late-value");
            }
            catch (InvalidOperationException)
            {
                resultRefused = true;
            }

            try
            {
                ctx.Decide(new JobDecisionPath("approved"));
            }
            catch (InvalidOperationException)
            {
                decisionRefused = true;
            }

            try
            {
                await ctx.RegisterCompensationAsync(
                    "undo-payload",
                    new JobCompensationOptions { Retries = 0 },
                    CancellationToken.None
                );
            }
            catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException)
            {
                compensationRefused = true;
            }

            lateChecksDone.TrySetResult();
            throw new InvalidOperationException("late fault from abandoned handler");
        });
        job.Retries = 0;
        job.WorkflowId = Guid.NewGuid();
        job.ResultName = "out";
        job.ResultVersion = "1";
        job.DeclaredDecisionPaths = ["approved"];

        var unobserved = new ConcurrentBag<Exception>();
        EventHandler<UnobservedTaskExceptionEventArgs> onUnobserved = (_, e) =>
        {
            unobserved.Add(e.Exception);
            e.SetObserved();
        };
        TaskScheduler.UnobservedTaskException += onUnobserved;

        try
        {
            var runTask = harness.ExecuteAsync(job);
            await entered.Task.Bounded();
            await hook.WaitForTimeoutArmedAsync(job.JobId, AbortToken);

            clock.Advance(timeout);
            await runTask.Bounded();

            job.Status.Should().Be(JobStatus.Failed);
            job.FailureFingerprint.Should().Be(JobFailureFingerprints.ExecutionTimedOut);

            release.TrySetResult();
            await lateChecksDone.Task.Bounded();

            checkpointRefused.Should().BeTrue();
            resultRefused.Should().BeTrue();
            decisionRefused.Should().BeTrue();
            compensationRefused.Should().BeTrue();
            Volatile.Read(ref progressWriteCount).Should().Be(0);

            // Force finalization to verify _ObserveAbandonedAttemptAsync observed the late fault.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            unobserved.Should().BeEmpty();
        }
        finally
        {
            release.TrySetResult();
            TaskScheduler.UnobservedTaskException -= onUnobserved;
        }
    }

    [Fact]
    public async Task should_not_dispose_scope_while_abandoned_handler_runs_and_not_leak_async_local_or_culture()
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        var timeout = TimeSpan.FromSeconds(2);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scopeDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new TimeoutLifecycleHook();
        var probeBag = new ConcurrentQueue<TrackingScopedResource>();
        var ambient = new AsyncLocal<string?> { Value = "initial" };

        try
        {
            await using var harness = new TimeoutHarness(
                clock: clock,
                timeout: timeout,
                lifecycleHook: hook,
                configureServices: services =>
                    services.AddScoped(_ =>
                    {
                        var resource = new TrackingScopedResource(scopeDisposed);
                        probeBag.Enqueue(resource);
                        return resource;
                    })
            );

            var job1 = _Job(TimeoutHarness.DefaultFunction, async (sp, _, _) =>
            {
                var scoped = sp.GetRequiredService<TrackingScopedResource>();
                ambient.Value = "leaked-from-abandoned";
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
                entered.TrySetResult();
                await release.Task;
                scoped.AssertNotDisposed();
            });
            job1.Retries = 0;

            var run1 = harness.ExecuteAsync(job1);
            await entered.Task.Bounded();
            await hook.WaitForTimeoutArmedAsync(job1.JobId, AbortToken);

            clock.Advance(timeout);
            await run1.Bounded();

            probeBag.TryDequeue(out var firstScope).Should().BeTrue();
            firstScope!.IsDisposed.Should().BeFalse("scope must stay alive while the abandoned handler still runs");

            // Next attempt must not see AsyncLocal or CultureInfo mutations from the abandoned handler.
            string? seenAmbient = null;
            string? seenCulture = null;
            var job2 = _Job(TimeoutHarness.DefaultFunction, (_, _, _) =>
            {
                seenAmbient = ambient.Value;
                seenCulture = CultureInfo.CurrentCulture.Name;
                return Task.CompletedTask;
            });

            await harness.ExecuteAsync(job2).Bounded();
            seenAmbient.Should().Be("initial");
            seenCulture.Should().NotBe("fr-FR");

            // Once abandoned handler finishes, its DI scope is disposed cleanly.
            release.TrySetResult();
            await scopeDisposed.Task.Bounded();
            firstScope.IsDisposed.Should().BeTrue();
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task should_not_start_timer_before_open_attempt_and_ignore_wall_clock_jumps()
    {
        var clock = new WallClockJumpableFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        var timeout = TimeSpan.FromSeconds(5);
        var openEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var openRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new TimeoutLifecycleHook();

        try
        {
            await using var harness = new TimeoutHarness(
                clock: clock,
                timeout: timeout,
                lifecycleHook: hook,
                configureManager: manager =>
                {
                    manager
                        .OpenAttemptAsync(
                            Arg.Any<JobExecutionState>(),
                            Arg.Any<DateTime>(),
                            Arg.Any<CancellationToken>()
                        )
                        .Returns(async _ =>
                        {
                            openEntered.TrySetResult();
                            await openRelease.Task;
                            return true;
                        });
                }
            );

            var job = _Job(TimeoutHarness.DefaultFunction, async (_, _, _) =>
            {
                handlerEntered.TrySetResult();
                await handlerRelease.Task;
            });
            job.Retries = 0;

            var runTask = harness.ExecuteAsync(job);
            await openEntered.Task.Bounded();

            // Advance far past timeout while _OpenAttemptAsync is still pending: timer must NOT have started yet.
            clock.Advance(TimeSpan.FromMinutes(1));
            runTask.IsCompleted.Should().BeFalse();

            openRelease.TrySetResult();
            await handlerEntered.Task.Bounded();
            await hook.WaitForTimeoutArmedAsync(job.JobId, AbortToken);

            // Jumping wall clock ahead by hours must NOT fire the monotonic timeout timer.
            clock.JumpWallClock(TimeSpan.FromHours(2));
            runTask.IsCompleted.Should().BeFalse();

            // Advancing monotonic time less than timeout keeps the handler running; crossing timeout ends it.
            clock.Advance(timeout - TimeSpan.FromMilliseconds(500));
            runTask.IsCompleted.Should().BeFalse();

            clock.Advance(TimeSpan.FromSeconds(1));
            await runTask.Bounded();

            job.Status.Should().Be(JobStatus.Failed);
            job.FailureFingerprint.Should().Be(JobFailureFingerprints.ExecutionTimedOut);
        }
        finally
        {
            openRelease.TrySetResult();
            handlerRelease.TrySetResult();
        }
    }

    [Fact]
    public async Task should_not_report_host_shutdown_as_timeout()
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        var timeout = TimeSpan.FromSeconds(10);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new TimeoutLifecycleHook();
        using var hostStopCts = new CancellationTokenSource();

        await using var harness = new TimeoutHarness(clock: clock, timeout: timeout, lifecycleHook: hook);

        var job = _Job(TimeoutHarness.DefaultFunction, async (_, _, ct) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        });
        job.Retries = 0;

        var runTask = harness.Handler.ExecuteTaskAsync(job, isDue: false, cancellationToken: hostStopCts.Token);
        await entered.Task.Bounded();
        await hook.WaitForTimeoutArmedAsync(job.JobId, AbortToken);

        await hostStopCts.CancelAsync();
        await runTask.Bounded();

        job.Status.Should().NotBe(JobStatus.Failed);
        job.FailureFingerprint.Should().NotBe(JobFailureFingerprints.ExecutionTimedOut);
    }

    [Fact]
    public async Task should_settle_durable_cancellation_instead_of_timeout_when_cancel_wins()
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        var timeout = TimeSpan.FromSeconds(5);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new TimeoutLifecycleHook();

        try
        {
            await using var harness = new TimeoutHarness(
                clock: clock,
                timeout: timeout,
                lifecycleHook: hook,
                configureManager: manager =>
                {
                    // Simulate cancel requested in store before timeout terminal write commits:
                    // first UpdateTickerAsync (RequireNotCancelRequested = true) returns 0, then IsTimeJobCancellationRequestedAsync returns true.
                    manager
                        .UpdateTickerAsync(
                            Arg.Is<JobExecutionState>(x => x.RequireNotCancelRequested && x.Status == JobStatus.Failed),
                            Arg.Any<CancellationToken>()
                        )
                        .Returns(Task.FromResult(0));
                    manager
                        .IsTimeJobCancellationRequestedAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                        .Returns(Task.FromResult<bool?>(true));
                }
            );

            var job = _Job(TimeoutHarness.DefaultFunction, async (_, _, _) =>
            {
                entered.TrySetResult();
                await release.Task;
            });
            job.Retries = 0;

            var runTask = harness.ExecuteAsync(job);
            await entered.Task.Bounded();
            await hook.WaitForTimeoutArmedAsync(job.JobId, AbortToken);

            clock.Advance(timeout);
            await runTask.Bounded();

            job.Status.Should().Be(JobStatus.Cancelled);
            job.FailureFingerprint.Should().BeNull();
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task should_let_lease_loss_and_membership_loss_win_over_timeout()
    {
        // 1. Lease loss detected on renewal before timeout fires.
        {
            var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hook = new TimeoutLifecycleHook();
            var renewalCalls = 0;

            var leaseGrace = TimeSpan.FromSeconds(4);
            try
            {
                await using var harness = new TimeoutHarness(
                    clock: clock,
                    timeout: TimeSpan.FromSeconds(10),
                    leaseDuration: TimeSpan.FromSeconds(6),
                    shutdownTimeout: leaseGrace,
                    lifecycleHook: hook,
                    configureManager: manager =>
                    {
                        manager
                            .RenewLeaseAsync(Arg.Any<JobExecutionState>(), Arg.Any<CancellationToken>())
                            .Returns(_ =>
                            {
                                // Initial verification succeeds; first background renewal detects lease loss.
                                var call = Interlocked.Increment(ref renewalCalls);
                                return Task.FromResult(
                                    call == 1 ? JobLeaseRenewalResult.Active : JobLeaseRenewalResult.Lost
                                );
                            });
                    }
                );

                var job = _Job(TimeoutHarness.DefaultFunction, async (_, _, _) =>
                {
                    entered.TrySetResult();
                    await release.Task;
                });
                job.Retries = 0;

                var runTask = harness.ExecuteAsync(job);
                await entered.Task.Bounded();
                await hook.WaitForTimeoutArmedAsync(job.JobId, AbortToken);
                await hook.WaitForLeaseRenewalWaitingAsync(job.JobId, AbortToken);

                // First renewal runs at 2s and detects lease loss; passing the 10s timeout opens the cleanup grace,
                // and advancing past the grace abandons the uncooperative handler as LeaseLost (never timeout).
                clock.Advance(TimeSpan.FromSeconds(2));
                clock.Advance(TimeSpan.FromSeconds(10));
                await clock.WaitForTimerAsync(leaseGrace, AbortToken);
                runTask.IsCompleted.Should().BeFalse("cleanup grace must wait before abandoning");
                clock.Advance(leaseGrace);
                await runTask.Bounded();

                job.LeaseLost.Should().BeTrue();
                job.Status.Should().NotBe(JobStatus.Failed);
                job.FailureFingerprint.Should().NotBe(JobFailureFingerprints.ExecutionTimedOut);
            }
            finally
            {
                release.TrySetResult();
            }
        }

        // 2. Membership loss cancels the run before timeout fires.
        {
            var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hook = new TimeoutLifecycleHook();
            using var membershipLostCts = new CancellationTokenSource();
            var ownerIdentity = Substitute.For<IJobsOwnerIdentity>();
            ownerIdentity.MembershipLostToken.Returns(membershipLostCts.Token);
            ownerIdentity.GetMembershipLostToken(Arg.Any<string?>()).Returns(membershipLostCts.Token);
            ownerIdentity
                .TryGetStampOwner(out Arg.Any<string?>())
                .Returns(call =>
                {
                    call[0] = "node-1";
                    return !membershipLostCts.IsCancellationRequested;
                });

            await using var harness = new TimeoutHarness(
                clock: clock,
                timeout: TimeSpan.FromSeconds(10),
                lifecycleHook: hook,
                ownerIdentity: ownerIdentity
            );

            var job = _Job(TimeoutHarness.DefaultFunction, async (_, _, ct) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            });
            job.Retries = 0;
            job.ClaimOwner = "node-1";

            var runTask = harness.ExecuteAsync(job);
            await entered.Task.Bounded();
            await hook.WaitForTimeoutArmedAsync(job.JobId, AbortToken);

            await membershipLostCts.CancelAsync();
            await runTask.Bounded();

            job.LeaseLost.Should().BeTrue();
            job.FailureFingerprint.Should().NotBe(JobFailureFingerprints.ExecutionTimedOut);
        }
    }

    [Fact]
    public async Task should_let_workflow_deadline_win_when_expired_on_store_clock_at_timeout_settle()
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        var timeout = TimeSpan.FromSeconds(3);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new TimeoutLifecycleHook();
        var renewalCalls = 0;

        try
        {
            await using var harness = new TimeoutHarness(
                clock: clock,
                timeout: timeout,
                leaseDuration: TimeSpan.FromSeconds(30),
                lifecycleHook: hook,
                configureManager: manager =>
                {
                    manager
                        .RenewLeaseAsync(Arg.Any<JobExecutionState>(), Arg.Any<CancellationToken>())
                        .Returns(_ =>
                        {
                            var call = Interlocked.Increment(ref renewalCalls);
                            // Initial lease verification reports HasWorkflowDeadline = true;
                            // store-clock check at timeout settle reports DeadlineExpired = true.
                            return Task.FromResult(
                                call == 1
                                    ? new JobLeaseRenewalResult(
                                        Renewed: true,
                                        CancellationRequested: false,
                                        DeadlineExpired: false,
                                        HasWorkflowDeadline: true
                                    )
                                    : JobLeaseRenewalResult.Expired
                            );
                        });
                    manager
                        .SettleDeadlineExpiredMemberAsync(Arg.Any<JobExecutionState>(), Arg.Any<CancellationToken>())
                        .Returns(call => Task.FromResult(new[] { call.Arg<JobExecutionState>().JobId }));
                }
            );

            var job = _Job(TimeoutHarness.DefaultFunction, async (_, _, _) =>
            {
                entered.TrySetResult();
                await release.Task;
            });
            job.WorkflowId = Guid.NewGuid();
            job.Retries = 0;

            var runTask = harness.ExecuteAsync(job);
            await entered.Task.Bounded();
            await hook.WaitForTimeoutArmedAsync(job.JobId, AbortToken);

            clock.Advance(timeout);
            await runTask.Bounded();

            job.SettledByWorkflowDeadline.Should().BeTrue();
            job.Status.Should().NotBe(JobStatus.Failed);
            await harness
                .Manager.Received(1)
                .SettleDeadlineExpiredMemberAsync(
                    Arg.Is<JobExecutionState>(x => x.JobId == job.JobId),
                    CancellationToken.None
                );
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task should_never_lengthen_compensation_undo_attempt_timeout_and_tighten_only_when_shorter()
    {
        // 1. Job timeout >= AttemptTimeout -> local timeout is NOT armed; store-clock AttemptTimeout governs.
        {
            var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hook = new TimeoutLifecycleHook();

            await using var harness = new TimeoutHarness(
                clock: clock,
                timeout: TimeSpan.FromSeconds(30),
                lifecycleHook: hook
            );

            var undo = _Job(TimeoutHarness.DefaultFunction, async (_, _, _) =>
            {
                entered.TrySetResult();
                await release.Task;
            });
            undo.CompensationForStepId = Guid.NewGuid();
            undo.CompensationAttemptTimeoutTicks = TimeSpan.FromSeconds(10).Ticks;

            var runTask = harness.ExecuteAsync(undo);
            await entered.Task.Bounded();

            // Advancing past both AttemptTimeout and job timeout does not trigger local JobTimeoutException.
            clock.Advance(TimeSpan.FromSeconds(45));
            hook.ArmedJobIds.Should().NotContain(undo.JobId);
            runTask.IsCompleted.Should().BeFalse();

            release.TrySetResult();
            await runTask.Bounded();
            undo.Status.Should().Be(JobStatus.Succeeded);
        }

        // 2. Job timeout strictly shorter than AttemptTimeout -> tightens locally and fails with JobTimeoutException.
        {
            var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hook = new TimeoutLifecycleHook();

            try
            {
                await using var harness = new TimeoutHarness(
                    clock: clock,
                    timeout: TimeSpan.FromSeconds(2),
                    lifecycleHook: hook
                );

                var undo = _Job(TimeoutHarness.DefaultFunction, async (_, _, _) =>
                {
                    entered.TrySetResult();
                    await release.Task;
                });
                undo.CompensationForStepId = Guid.NewGuid();
                undo.CompensationAttemptTimeoutTicks = TimeSpan.FromSeconds(30).Ticks;
                undo.Retries = 0;

                var runTask = harness.ExecuteAsync(undo);
                await entered.Task.Bounded();
                await hook.WaitForTimeoutArmedAsync(undo.JobId, AbortToken);

                clock.Advance(TimeSpan.FromSeconds(2));
                await runTask.Bounded();

                undo.Status.Should().Be(JobStatus.Failed);
                undo.FailureFingerprint.Should().Be(JobFailureFingerprints.ExecutionTimedOut);
            }
            finally
            {
                release.TrySetResult();
            }
        }
    }

    [Fact]
    public async Task should_retry_transient_store_error_on_timeout_settle_write()
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        var timeout = TimeSpan.FromSeconds(2);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new TimeoutLifecycleHook();
        var writeAttempts = 0;

        try
        {
            await using var harness = new TimeoutHarness(
                clock: clock,
                timeout: timeout,
                lifecycleHook: hook,
                configureManager: manager =>
                {
                    manager
                        .UpdateTickerAsync(
                            Arg.Is<JobExecutionState>(x => x.Status == JobStatus.Failed),
                            Arg.Any<CancellationToken>()
                        )
                        .Returns(_ =>
                        {
                            var attempt = Interlocked.Increment(ref writeAttempts);
                            if (attempt < 3)
                            {
                                throw new InvalidOperationException($"transient store error #{attempt}");
                            }

                            return Task.FromResult(1);
                        });
                }
            );

            var job = _Job(TimeoutHarness.DefaultFunction, async (_, _, _) =>
            {
                entered.TrySetResult();
                await release.Task;
            });
            job.Retries = 0;

            var runTask = harness.ExecuteAsync(job);
            await entered.Task.Bounded();
            await hook.WaitForTimeoutArmedAsync(job.JobId, AbortToken);

            clock.Advance(timeout);
            await runTask.Bounded();

            writeAttempts.Should().Be(3);
            job.Status.Should().Be(JobStatus.Failed);
            job.LeaseLost.Should().BeFalse();
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task should_release_concurrency_slots_after_timeout_and_never_double_release_when_abandoned_handler_exits()
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        var timeout = TimeSpan.FromSeconds(2);
        var entered1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new TimeoutLifecycleHook();

        try
        {
            await using var harness = new TimeoutHarness(
                clock: clock,
                timeout: timeout,
                maxConcurrency: 1,
                lifecycleHook: hook
            );

            await using var taskScheduler = new JobsTaskScheduler(maxConcurrency: 1, timeProvider: clock);

            var job1 = _Job(TimeoutHarness.DefaultFunction, async (_, _, _) =>
            {
                entered1.TrySetResult();
                await release1.Task;
                exited1.TrySetResult();
            });
            job1.Retries = 0;

            var job2Finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var job2 = _Job(TimeoutHarness.DefaultFunction, static (_, _, _) => Task.CompletedTask);
            job2.Retries = 0;

            await taskScheduler.QueueAsync(
                ct => harness.Handler.ExecuteTaskAsync(job1, isDue: false, ct),
                JobPriority.Normal,
                AbortToken
            );
            await entered1.Task.Bounded();
            await hook.WaitForTimeoutArmedAsync(job1.JobId, AbortToken);

            // Queue job2 while job1 holds the single scheduler slot and single function concurrency slot.
            await taskScheduler.QueueAsync(
                async ct =>
                {
                    await harness.Handler.ExecuteTaskAsync(job2, isDue: false, ct);
                    job2Finished.TrySetResult();
                },
                JobPriority.Normal,
                AbortToken
            );

            // Time out job1 -> releases both scheduler worker and per-function MaxConcurrency slot so job2 runs.
            clock.Advance(timeout);
            await job2Finished.Task.Bounded();
            job1.Status.Should().Be(JobStatus.Failed);
            job2.Status.Should().Be(JobStatus.Succeeded);

            // Releasing the abandoned handler later must not throw or double-release the concurrency semaphore.
            release1.TrySetResult();
            await exited1.Task.Bounded();

            // A third job still acquires and releases cleanly.
            var job3Finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var job3 = _Job(TimeoutHarness.DefaultFunction, static (_, _, _) => Task.CompletedTask);
            await taskScheduler.QueueAsync(
                async ct =>
                {
                    await harness.Handler.ExecuteTaskAsync(job3, isDue: false, ct);
                    job3Finished.TrySetResult();
                },
                JobPriority.Normal,
                AbortToken
            );
            await job3Finished.Task.Bounded();
            job3.Status.Should().Be(JobStatus.Succeeded);
        }
        finally
        {
            release1.TrySetResult();
        }
    }

    [Fact]
    public async Task should_run_execute_middleware_once_and_record_timeout_error_type_metric()
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        var timeout = TimeSpan.FromSeconds(2);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new TimeoutLifecycleHook();
        var middlewareCalls = 0;

        var outcomes = new ConcurrentBag<(string? Outcome, string? ErrorType)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (
                string.Equals(instrument.Meter.Name, JobsDiagnostics.SourceName, StringComparison.Ordinal)
                && string.Equals(instrument.Name, "headless.jobs.execution.outcomes", StringComparison.Ordinal)
            )
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>(
            (_, _, tags, _) =>
            {
                string? outcome = null;
                string? errorType = null;
                foreach (var tag in tags)
                {
                    if (string.Equals(tag.Key, "headless.jobs.outcome", StringComparison.Ordinal))
                    {
                        outcome = tag.Value?.ToString();
                    }
                    else if (string.Equals(tag.Key, "error.type", StringComparison.Ordinal))
                    {
                        errorType = tag.Value?.ToString();
                    }
                }

                outcomes.Add((outcome, errorType));
            }
        );
        listener.Start();

        try
        {
            await using var harness = new TimeoutHarness(
                clock: clock,
                timeout: timeout,
                lifecycleHook: hook,
                middleware: [new CountingMiddleware(() => Interlocked.Increment(ref middlewareCalls))]
            );

            var job = _Job(TimeoutHarness.DefaultFunction, async (_, _, _) =>
            {
                entered.TrySetResult();
                await release.Task;
            });
            job.Retries = 0;

            var runTask = harness.ExecuteAsync(job);
            await entered.Task.Bounded();
            await hook.WaitForTimeoutArmedAsync(job.JobId, AbortToken);

            clock.Advance(timeout);
            await runTask.Bounded();

            middlewareCalls.Should().Be(1);
            outcomes
                .Should()
                .Contain(x =>
                    string.Equals(x.Outcome, "failed", StringComparison.Ordinal)
                    && string.Equals(x.ErrorType, typeof(JobTimeoutException).FullName, StringComparison.Ordinal)
                );
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task should_add_zero_extra_store_round_trips_when_timeout_is_off()
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        var hook = new TimeoutLifecycleHook();
        var renewCalls = 0;
        var openCalls = 0;
        var updateCalls = 0;

        await using var harness = new TimeoutHarness(
            clock: clock,
            timeout: null,
            lifecycleHook: hook,
            configureManager: manager =>
            {
                manager
                    .RenewLeaseAsync(Arg.Any<JobExecutionState>(), Arg.Any<CancellationToken>())
                    .Returns(_ =>
                    {
                        Interlocked.Increment(ref renewCalls);
                        return Task.FromResult(JobLeaseRenewalResult.Active);
                    });
                manager
                    .OpenAttemptAsync(Arg.Any<JobExecutionState>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
                    .Returns(_ =>
                    {
                        Interlocked.Increment(ref openCalls);
                        return Task.FromResult(true);
                    });
                manager
                    .UpdateTickerAsync(Arg.Any<JobExecutionState>(), Arg.Any<CancellationToken>())
                    .Returns(_ =>
                    {
                        Interlocked.Increment(ref updateCalls);
                        return Task.FromResult(1);
                    });
            }
        );

        var job = _Job(TimeoutHarness.DefaultFunction, static (_, _, _) => Task.CompletedTask);
        await harness.ExecuteAsync(job).Bounded();

        job.Status.Should().Be(JobStatus.Succeeded);
        hook.ArmedJobIds.Should().BeEmpty();
        renewCalls.Should().Be(1, "only initial lease verification should run");
        openCalls.Should().Be(1, "only the attempt open write should run");
        updateCalls.Should().Be(1, "only the terminal completion write should run");
    }

    [Fact]
    public async Task should_stop_skipping_cron_overlap_after_timed_out_occurrence_settles()
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        var timeout = TimeSpan.FromSeconds(2);
        var occ1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var occ1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var occ2Ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new TimeoutLifecycleHook();
        var attemptCount = 0;

        const string cronFn = "timeout.cron.overlap";
        var options = new SchedulerOptionsBuilder { NodeId = "node-overlap" };
        var registry = JobFunctionRegistryBuilder.Build(
            [
                new KeyValuePair<string, JobFunctionRegistration>(
                    cronFn,
                    new()
                    {
                        CronExpression = "0 * * * * *",
                        Priority = JobPriority.Normal,
                        MaxConcurrency = 0,
                        ExecutionTimeout = timeout,
                        Delegate = async (_, _, _) =>
                        {
                            if (Interlocked.Increment(ref attemptCount) == 1)
                            {
                                occ1Entered.TrySetResult();
                                await occ1Release.Task;
                            }
                            else
                            {
                                occ2Ran.TrySetResult();
                            }
                        },
                    }
                ),
            ],
            [],
            [
                new KeyValuePair<string, JobFunctionDescriptor>(
                    cronFn,
                    new(cronFn, null, "0 * * * * *", JobPriority.Normal, 0)
                ),
            ]
        ) with
        {
            ExecutionTimeouts = new Dictionary<string, TimeSpan?>(StringComparer.Ordinal)
            {
                [cronFn] = timeout,
            }.ToFrozenDictionary(StringComparer.Ordinal),
        };

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IJobsExecutionLifecycleHook>(hook);
        services.AddSingleton(options);
        services.AddSingleton(registry);
        services.AddSingleton(new JobsFunctionTagBound(registry));
        services.AddSingleton(Substitute.For<IJobsHostScheduler>());
        services.AddSingleton(Substitute.For<IJobsInstrumentation>());
        services.AddHeadlessGuidGenerator();
        await using var provider = services.BuildServiceProvider();

        var store = new JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>(provider);
        var manager = new InternalJobsManager<TimeJobEntity, CronJobEntity>(
            store,
            clock,
            Substitute.For<IJobsNotificationHubSender>(),
            new CronScheduleCache(TimeZoneInfo.Utc),
            NullLogger<InternalJobsManager<TimeJobEntity, CronJobEntity>>.Instance,
            JobsRequestSerializationOptions.Default,
            provider.GetRequiredService<IGuidGenerator>(),
            provider,
            options
        );

        var cronId = Guid.NewGuid();
        await store.InsertCronJobsAsync(
            [
                new CronJobEntity
                {
                    Id = cronId,
                    Function = cronFn,
                    Expression = "0 * * * * *",
                    OnOverlap = CronOverlapPolicy.Skip,
                    Retries = 0,
                    ReconciledThroughUtc = _BaseTime,
                    NextDueUtc = _BaseTime.AddMinutes(1),
                    CreatedAt = new DateTimeOffset(_BaseTime, TimeSpan.Zero),
                    UpdatedAt = new DateTimeOffset(_BaseTime, TimeSpan.Zero),
                },
            ],
            AbortToken
        );

        var handler = new JobsExecutionTaskHandler(
            provider,
            clock,
            Substitute.For<IJobsInstrumentation>(),
            manager,
            registry,
            new JobsExecutionCancellationRegistry(),
            options,
            NullLogger<JobsExecutionTaskHandler>.Instance,
            new JobsFunctionTagBound(registry)
        );

        try
        {
            // Trigger occurrence 1 at minute 1.
            clock.Advance(TimeSpan.FromMinutes(1));
            var (_, batch1) = await manager.GetNextJobs(AbortToken);
            var occ1 = (
                await manager.SetTickersInProgress(
                    [batch1.Single(x => string.Equals(x.FunctionName, cronFn, StringComparison.Ordinal))],
                    AbortToken
                )
            ).Single();
            JobsExecutionContext.CacheFunctionReferences(occ1, registry);

            var run1 = handler.ExecuteTaskAsync(occ1, isDue: true, cancellationToken: AbortToken);
            await occ1Entered.Task.Bounded();
            await hook.WaitForTimeoutArmedAsync(occ1.JobId, AbortToken);

            // Time out occurrence 1 while abandoned handler stays blocked.
            clock.Advance(timeout);
            await run1.Bounded();
            occ1.Status.Should().Be(JobStatus.Failed);

            // Trigger occurrence 2 at minute 2: must NOT be skipped by OnOverlap = Skip.
            clock.Advance(TimeSpan.FromMinutes(1));
            var (_, batch2) = await manager.GetNextJobs(AbortToken);
            var occ2 = (
                await manager.SetTickersInProgress(
                    [batch2.Single(x => string.Equals(x.FunctionName, cronFn, StringComparison.Ordinal))],
                    AbortToken
                )
            ).Single();
            JobsExecutionContext.CacheFunctionReferences(occ2, registry);

            await handler.ExecuteTaskAsync(occ2, isDue: true, cancellationToken: AbortToken).Bounded();
            await occ2Ran.Task.Bounded();
            occ2.Status.Should().Be(JobStatus.DueDone);
        }
        finally
        {
            occ1Release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_allow_final_shutdown_checkpoint_with_cancellation_token_none(bool withTimeout)
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkpointSaved = false;
        using var hostStopCts = new CancellationTokenSource();

        await using var harness = new TimeoutHarness(
            clock: clock,
            timeout: withTimeout ? TimeSpan.FromMinutes(5) : null,
            configureManager: manager =>
            {
                manager
                    .SaveCheckpointAsync(
                        Arg.Any<JobValueOwnerKind>(),
                        Arg.Any<Guid>(),
                        Arg.Any<long>(),
                        Arg.Any<string>(),
                        Arg.Any<string>(),
                        Arg.Any<byte[]>(),
                        Arg.Any<CancellationToken>()
                    )
                    .Returns(_ =>
                    {
                        checkpointSaved = true;
                        return Task.FromResult(true);
                    });
            }
        );

        var job = _Job(TimeoutHarness.DefaultFunction, async (_, ctx, ct) =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                // Final cursor checkpoint during host stop must succeed even though ct is cancelled.
                await ctx.SaveCheckpointAsync(
                    new JobCheckpointKey<string>("cursor", "1"),
                    "page-42",
                    CancellationToken.None
                );
                throw;
            }
        });
        job.ClaimGeneration = 1;

        var runTask = harness.Handler.ExecuteTaskAsync(job, isDue: false, cancellationToken: hostStopCts.Token);
        await entered.Task.Bounded();
        await hostStopCts.CancelAsync();
        await runTask.Bounded();

        checkpointSaved.Should().BeTrue("shutdown checkpoints with CancellationToken.None must still succeed");
    }

    [Fact]
    public async Task should_not_invoke_handler_when_middleware_outlasts_timeout()
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        var timeout = TimeSpan.FromSeconds(2);
        var middlewareEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var middlewareRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var middlewareExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new TimeoutLifecycleHook();
        var handlerInvoked = 0;

        try
        {
            await using var harness = new TimeoutHarness(
                clock: clock,
                timeout: timeout,
                lifecycleHook: hook,
                middleware:
                [
                    new DelayedMiddleware(
                        async (next, _) =>
                        {
                            middlewareEntered.TrySetResult();
                            await middlewareRelease.Task;
                            try
                            {
                                // Middleware ignores cancellation and calls next(CancellationToken.None) after timeout.
                                await next(CancellationToken.None);
                            }
                            finally
                            {
                                middlewareExited.TrySetResult();
                            }
                        }
                    ),
                ]
            );

            var job = _Job(TimeoutHarness.DefaultFunction, (_, _, _) =>
            {
                Interlocked.Increment(ref handlerInvoked);
                return Task.CompletedTask;
            });
            job.Retries = 0;

            var runTask = harness.ExecuteAsync(job);
            await middlewareEntered.Task.Bounded();
            await hook.WaitForTimeoutArmedAsync(job.JobId, AbortToken);

            clock.Advance(timeout);
            await runTask.Bounded();
            job.Status.Should().Be(JobStatus.Failed);

            middlewareRelease.TrySetResult();
            await middlewareExited.Task.Bounded();
            Volatile.Read(ref handlerInvoked).Should().Be(0, "abandoned attempt must never start handler after settle");
        }
        finally
        {
            middlewareRelease.TrySetResult();
        }
    }

    [Fact]
    public async Task should_not_mark_settled_run_lease_lost_when_in_flight_checkpoint_returns_false_after_timeout()
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        var timeout = TimeSpan.FromSeconds(2);
        var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new TimeoutLifecycleHook();
        var childRan = false;

        try
        {
            await using var harness = new TimeoutHarness(
                clock: clock,
                timeout: timeout,
                lifecycleHook: hook,
                configureManager: manager =>
                {
                    manager
                        .SaveCheckpointAsync(
                            Arg.Any<JobValueOwnerKind>(),
                            Arg.Any<Guid>(),
                            Arg.Any<long>(),
                            Arg.Any<string>(),
                            Arg.Any<string>(),
                            Arg.Any<byte[]>(),
                            Arg.Any<CancellationToken>()
                        )
                        .Returns(_ =>
                        {
                            writeStarted.TrySetResult();
                            // Ignores cancellation and returns false (fence lost) after the timeout settled.
                            return writeRelease.Task;
                        });
                }
            );

            var parent = _Job(TimeoutHarness.DefaultFunction, async (_, ctx, _) =>
            {
                await ctx.SaveCheckpointAsync(
                    new JobCheckpointKey<string>("in-flight", "1"),
                    "v1",
                    CancellationToken.None
                );
            });
            parent.ClaimGeneration = 1;
            parent.Retries = 0;
            parent.TimeJobChildren.Add(
                new JobExecutionState
                {
                    JobId = Guid.NewGuid(),
                    FunctionName = TimeoutHarness.DefaultFunction,
                    Type = JobType.TimeJob,
                    ExecutionTime = _BaseTime,
                    RetryDelays = [TimeSpan.Zero],
                    Status = JobStatus.Queued,
                    RunCondition = RunCondition.OnFailure,
                    CachedDelegate = (_, _, _) =>
                    {
                        childRan = true;
                        return Task.CompletedTask;
                    },
                }
            );

            var runTask = harness.ExecuteAsync(parent);
            await writeStarted.Task.Bounded();
            await hook.WaitForTimeoutArmedAsync(parent.JobId, AbortToken);

            clock.Advance(timeout);
            // Return false from the stale in-flight checkpoint write while parent settles.
            writeRelease.TrySetResult(false);
            await runTask.Bounded();

            parent.Status.Should().Be(JobStatus.Failed);
            parent.LeaseLost.Should().BeFalse("late rejected write must not flip a timed-out run to LeaseLost");
            childRan.Should().BeTrue("OnFailure child must still run when parent settles as Failed");
        }
        finally
        {
            writeRelease.TrySetResult(false);
        }
    }

    [Fact]
    public async Task should_preserve_cooperative_cancellation_as_inner_exception_on_job_timeout_exception()
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        var timeout = TimeSpan.FromSeconds(3);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new TimeoutLifecycleHook();
        Exception? captured = null;

        var exceptionHandler = Substitute.For<IJobExceptionHandler>();
        exceptionHandler
            .HandleExceptionAsync(
                Arg.Any<Exception>(),
                Arg.Any<Guid>(),
                Arg.Any<JobType>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                captured = call.Arg<Exception>();
                return Task.CompletedTask;
            });

        await using var harness = new TimeoutHarness(
            clock: clock,
            timeout: timeout,
            lifecycleHook: hook,
            configureServices: services => services.AddSingleton(exceptionHandler)
        );

        var job = _Job(TimeoutHarness.DefaultFunction, async (_, _, ct) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        });
        job.Retries = 0;

        var runTask = harness.ExecuteAsync(job);
        await entered.Task.Bounded();
        await hook.WaitForTimeoutArmedAsync(job.JobId, AbortToken);

        clock.Advance(timeout);
        await runTask.Bounded();

        var timeoutEx = captured.Should().BeOfType<JobTimeoutException>().Subject;
        timeoutEx.InnerException.Should().BeAssignableTo<OperationCanceledException>();
    }

    [Fact]
    public async Task should_preserve_fatal_fail_verdict_recorded_before_timeout_and_skip_retries()
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        var timeout = TimeSpan.FromSeconds(2);
        var failedAndHung = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new TimeoutLifecycleHook();
        var invocations = 0;

        try
        {
            await using var harness = new TimeoutHarness(clock: clock, timeout: timeout, lifecycleHook: hook);

            var job = _Job(TimeoutHarness.DefaultFunction, async (_, ctx, _) =>
            {
                Interlocked.Increment(ref invocations);
                try
                {
                    ctx.Fail("non-retryable business error");
                }
                catch (JobFailedException)
                {
                    // Simulate slow/hung unwinding after recording a fatal Fail verdict.
                    failedAndHung.TrySetResult();
                    await release.Task;
                    throw;
                }
            });
            job.Retries = 3;
            job.RetryDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3)];

            var runTask = harness.ExecuteAsync(job);
            await failedAndHung.Task.Bounded();
            await hook.WaitForTimeoutArmedAsync(job.JobId, AbortToken);

            clock.Advance(timeout);
            await runTask.Bounded();

            invocations.Should().Be(1);
            job.Status.Should().Be(JobStatus.Failed);
            job.RetryCount.Should().Be(0);
            job.ExceptionDetails.Should().Contain("non-retryable business error");
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task should_not_report_timeout_when_host_shutdown_wins_against_uncooperative_handler()
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        var timeout = TimeSpan.FromSeconds(5);
        var grace = TimeSpan.FromSeconds(8);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new TimeoutLifecycleHook();
        using var hostStopCts = new CancellationTokenSource();

        try
        {
            await using var harness = new TimeoutHarness(
                clock: clock,
                timeout: timeout,
                shutdownTimeout: grace,
                lifecycleHook: hook
            );

            var job = _Job(TimeoutHarness.DefaultFunction, async (_, _, _) =>
            {
                entered.TrySetResult();
                await release.Task; // Ignores CancellationToken.
            });
            job.Retries = 0;

            var runTask = harness.Handler.ExecuteTaskAsync(job, isDue: false, cancellationToken: hostStopCts.Token);
            await entered.Task.Bounded();
            await hook.WaitForTimeoutArmedAsync(job.JobId, AbortToken);

            // Host stop arrives before the execution timeout expires. Passing the timeout starts the cleanup grace
            // rather than abandoning immediately; advancing past the grace settles as interrupted, never timeout.
            await hostStopCts.CancelAsync();
            clock.Advance(timeout);
            await clock.WaitForTimerAsync(grace, AbortToken);
            runTask.IsCompleted.Should().BeFalse("cleanup grace must hold before abandoning after host stop");

            clock.Advance(grace);
            await runTask.Bounded();

            job.Status.Should().NotBe(JobStatus.Failed);
            job.FailureFingerprint.Should().NotBe(JobFailureFingerprints.ExecutionTimedOut);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task should_keep_context_valid_for_shutdown_checkpoint_even_past_timeout_instant()
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        var timeout = TimeSpan.FromSeconds(5);
        var grace = TimeSpan.FromSeconds(30);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelCaught = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new TimeoutLifecycleHook();
        var checkpointSaved = false;
        using var hostStopCts = new CancellationTokenSource();

        try
        {
            await using var harness = new TimeoutHarness(
                clock: clock,
                timeout: timeout,
                shutdownTimeout: grace,
                lifecycleHook: hook,
                configureManager: manager =>
                {
                    manager
                        .SaveCheckpointAsync(
                            Arg.Any<JobValueOwnerKind>(),
                            Arg.Any<Guid>(),
                            Arg.Any<long>(),
                            Arg.Any<string>(),
                            Arg.Any<string>(),
                            Arg.Any<byte[]>(),
                            Arg.Any<CancellationToken>()
                        )
                        .Returns(_ =>
                        {
                            checkpointSaved = true;
                            return Task.FromResult(true);
                        });
                }
            );

            var job = _Job(TimeoutHarness.DefaultFunction, async (_, ctx, ct) =>
            {
                entered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    cancelCaught.TrySetResult();
                    await resumeCleanup.Task;
                    await ctx.SaveCheckpointAsync(
                        new JobCheckpointKey<string>("cursor", "1"),
                        "after-timeout-instant",
                        CancellationToken.None
                    );
                    throw;
                }
            });
            job.ClaimGeneration = 1;

            var runTask = harness.Handler.ExecuteTaskAsync(job, isDue: false, cancellationToken: hostStopCts.Token);
            await entered.Task.Bounded();
            await hook.WaitForTimeoutArmedAsync(job.JobId, AbortToken);

            await hostStopCts.CancelAsync();
            await cancelCaught.Task.Bounded();

            // Advance past the 5s timeout instant while the handler is still preparing its final checkpoint.
            clock.Advance(timeout);
            await clock.WaitForTimerAsync(grace, AbortToken);
            runTask.IsCompleted.Should().BeFalse("timeout instant must not abandon active shutdown cleanup");

            resumeCleanup.TrySetResult();
            await runTask.Bounded();

            checkpointSaved.Should().BeTrue("shutdown checkpoint must succeed even after the timeout instant passes");
            job.Status.Should().NotBe(JobStatus.Failed);
            job.FailureFingerprint.Should().NotBe(JobFailureFingerprints.ExecutionTimedOut);
        }
        finally
        {
            resumeCleanup.TrySetResult();
        }
    }

    [Fact]
    public async Task should_preserve_durable_cancel_cleanup_past_timeout_and_abandon_uncooperative_handler_after_grace()
    {
        // 1. Cooperative handler finishes durable-cancel cleanup past the timeout instant -> checkpoint saved, Cancelled.
        {
            var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
            var timeout = TimeSpan.FromSeconds(5);
            var grace = TimeSpan.FromSeconds(15);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelCaught = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resumeCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hook = new TimeoutLifecycleHook();
            var checkpointSaved = false;
            var renewalCalls = 0;

            try
            {
                await using var harness = new TimeoutHarness(
                    clock: clock,
                    timeout: timeout,
                    leaseDuration: TimeSpan.FromSeconds(6),
                    shutdownTimeout: grace,
                    lifecycleHook: hook,
                    configureManager: manager =>
                    {
                        manager
                            .RenewLeaseAsync(Arg.Any<JobExecutionState>(), Arg.Any<CancellationToken>())
                            .Returns(_ =>
                            {
                                var call = Interlocked.Increment(ref renewalCalls);
                                return Task.FromResult(
                                    call == 1 ? JobLeaseRenewalResult.Active : JobLeaseRenewalResult.Cancelled
                                );
                            });
                        manager
                            .SaveCheckpointAsync(
                                Arg.Any<JobValueOwnerKind>(),
                                Arg.Any<Guid>(),
                                Arg.Any<long>(),
                                Arg.Any<string>(),
                                Arg.Any<string>(),
                                Arg.Any<byte[]>(),
                                Arg.Any<CancellationToken>()
                            )
                            .Returns(_ =>
                            {
                                checkpointSaved = true;
                                return Task.FromResult(true);
                            });
                    }
                );

                var job = _Job(TimeoutHarness.DefaultFunction, async (_, ctx, ct) =>
                {
                    entered.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.Infinite, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        cancelCaught.TrySetResult();
                        await resumeCleanup.Task;
                        await ctx.SaveCheckpointAsync(
                            new JobCheckpointKey<string>("cancel-cursor", "1"),
                            "saved",
                            CancellationToken.None
                        );
                        throw;
                    }
                });
                job.ClaimGeneration = 1;

                var runTask = harness.ExecuteAsync(job);
                await entered.Task.Bounded();
                await hook.WaitForTimeoutArmedAsync(job.JobId, AbortToken);
                await hook.WaitForLeaseRenewalWaitingAsync(job.JobId, AbortToken);

                // Renewal at 2s signals durable cancellation; advance past timeout while cleanup runs.
                clock.Advance(TimeSpan.FromSeconds(2));
                await cancelCaught.Task.Bounded();

                clock.Advance(timeout);
                await clock.WaitForTimerAsync(grace, AbortToken);
                runTask.IsCompleted.Should().BeFalse();

                resumeCleanup.TrySetResult();
                await runTask.Bounded();

                checkpointSaved.Should().BeTrue();
                job.Status.Should().Be(JobStatus.Cancelled);
                job.FailureFingerprint.Should().BeNull();
            }
            finally
            {
                resumeCleanup.TrySetResult();
            }
        }

        // 2. Uncooperative handler ignores durable cancel -> survives timeout instant, then abandoned after grace,
        //    settles Cancelled, and frees its concurrency slot.
        {
            var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
            var timeout = TimeSpan.FromSeconds(5);
            var grace = TimeSpan.FromSeconds(6);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hook = new TimeoutLifecycleHook();
            var renewalCalls = 0;

            var job1Id = Guid.NewGuid();
            try
            {
                await using var harness = new TimeoutHarness(
                    clock: clock,
                    timeout: timeout,
                    leaseDuration: TimeSpan.FromSeconds(6),
                    shutdownTimeout: grace,
                    maxConcurrency: 1,
                    lifecycleHook: hook,
                    configureManager: manager =>
                    {
                        manager
                            .RenewLeaseAsync(Arg.Any<JobExecutionState>(), Arg.Any<CancellationToken>())
                            .Returns(callInfo =>
                            {
                                var state = callInfo.Arg<JobExecutionState>();
                                if (state.JobId != job1Id)
                                {
                                    return Task.FromResult(JobLeaseRenewalResult.Active);
                                }

                                var call = Interlocked.Increment(ref renewalCalls);
                                return Task.FromResult(
                                    call == 1 ? JobLeaseRenewalResult.Active : JobLeaseRenewalResult.Cancelled
                                );
                            });
                    }
                );

                var job1 = _Job(TimeoutHarness.DefaultFunction, async (_, _, _) =>
                {
                    entered.TrySetResult();
                    await release.Task; // Ignores durable cancellation.
                });
                job1.JobId = job1Id;
                var run1 = harness.ExecuteAsync(job1);
                await entered.Task.Bounded();
                await hook.WaitForTimeoutArmedAsync(job1.JobId, AbortToken);
                await hook.WaitForLeaseRenewalWaitingAsync(job1.JobId, AbortToken);

                clock.Advance(TimeSpan.FromSeconds(2));
                clock.Advance(timeout);
                await clock.WaitForTimerAsync(grace, AbortToken);
                run1.IsCompleted.Should().BeFalse("uncooperative cancelled run waits through cleanup grace");

                clock.Advance(grace);
                await run1.Bounded();
                job1.Status.Should().Be(JobStatus.Cancelled);

                // Slot is free even while abandoned handler remains blocked.
                var job2 = _Job(TimeoutHarness.DefaultFunction, static (_, _, _) => Task.CompletedTask);
                await harness.ExecuteAsync(job2).Bounded();
                job2.Status.Should().Be(JobStatus.Succeeded);
            }
            finally
            {
                release.TrySetResult();
            }
        }
    }

    [Fact]
    public async Task should_clamp_oversized_shutdown_timeout_for_cancelled_cleanup_grace_without_throwing()
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        var timeout = TimeSpan.FromSeconds(5);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new TimeoutLifecycleHook();
        using var hostStopCts = new CancellationTokenSource();

        try
        {
            await using var harness = new TimeoutHarness(
                clock: clock,
                timeout: timeout,
                shutdownTimeout: TimeSpan.FromDays(400),
                lifecycleHook: hook
            );

            var job = _Job(TimeoutHarness.DefaultFunction, async (_, _, _) =>
            {
                entered.TrySetResult();
                await release.Task;
            });

            var runTask = harness.Handler.ExecuteTaskAsync(job, isDue: false, cancellationToken: hostStopCts.Token);
            await entered.Task.Bounded();
            await hook.WaitForTimeoutArmedAsync(job.JobId, AbortToken);

            await hostStopCts.CancelAsync();
            clock.Advance(timeout);
            await clock.WaitForTimerAsync(JobContract.MaxExecutionTimeout, AbortToken);

            clock.Advance(JobContract.MaxExecutionTimeout);
            await runTask.Bounded();

            job.Status.Should().NotBe(JobStatus.Failed);
            job.FailureFingerprint.Should().NotBe(JobFailureFingerprints.ExecutionTimedOut);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task should_start_timed_long_running_job_off_thread_pool_and_normal_job_on_thread_pool()
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        await using var harness = new TimeoutHarness(clock: clock, timeout: TimeSpan.FromSeconds(5));

        bool? longRunningOnPool = null;
        var longRunningJob = _Job(TimeoutHarness.DefaultFunction, (_, _, _) =>
        {
            longRunningOnPool = Thread.CurrentThread.IsThreadPoolThread;
            return Task.CompletedTask;
        });
        longRunningJob.CachedPriority = JobPriority.LongRunning;
        await harness.ExecuteAsync(longRunningJob).Bounded();

        bool? normalOnPool = null;
        var normalJob = _Job(TimeoutHarness.DefaultFunction, (_, _, _) =>
        {
            normalOnPool = Thread.CurrentThread.IsThreadPoolThread;
            return Task.CompletedTask;
        });
        normalJob.CachedPriority = JobPriority.Normal;
        await harness.ExecuteAsync(normalJob).Bounded();

        longRunningOnPool.Should().BeFalse("LongRunning jobs must keep starting on a dedicated thread");
        normalOnPool.Should().BeTrue("Normal priority timed jobs should run on the thread pool");
    }

    [Fact]
    public async Task should_not_hide_stored_failure_when_dashboard_notification_throws_in_update_ticker_async()
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(_BaseTime, TimeSpan.Zero));
        var options = new SchedulerOptionsBuilder { NodeId = "node-notify-throw" };
        var registry = JobFunctionRegistryBuilder.Build(
            [
                new KeyValuePair<string, JobFunctionRegistration>(
                    TimeoutHarness.DefaultFunction,
                    new()
                    {
                        CronExpression = string.Empty,
                        Priority = JobPriority.Normal,
                        MaxConcurrency = 0,
                        ExecutionTimeout = TimeSpan.FromSeconds(2),
                        Delegate = static (_, _, _) => Task.CompletedTask,
                    }
                ),
            ],
            [],
            [
                new KeyValuePair<string, JobFunctionDescriptor>(
                    TimeoutHarness.DefaultFunction,
                    new(TimeoutHarness.DefaultFunction, null, string.Empty, JobPriority.Normal, 0)
                ),
            ]
        );

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(options);
        services.AddSingleton(registry);
        services.AddSingleton(new JobsFunctionTagBound(registry));
        services.AddSingleton(Substitute.For<IJobsHostScheduler>());
        services.AddSingleton(Substitute.For<IJobsInstrumentation>());
        services.AddHeadlessGuidGenerator();
        await using var provider = services.BuildServiceProvider();

        var store = new JobsInMemoryPersistenceProvider<TimeJobEntity, CronJobEntity>(provider);
        var throwingHub = Substitute.For<IJobsNotificationHubSender>();
        throwingHub
            .UpdateTimeJobFromExecutionState<TimeJobEntity>(Arg.Any<JobExecutionState>())
            .Returns(_ => Task.FromException(new InvalidOperationException("dashboard push failed")));

        var manager = new InternalJobsManager<TimeJobEntity, CronJobEntity>(
            store,
            clock,
            throwingHub,
            new CronScheduleCache(TimeZoneInfo.Utc),
            NullLogger<InternalJobsManager<TimeJobEntity, CronJobEntity>>.Instance,
            JobsRequestSerializationOptions.Default,
            provider.GetRequiredService<IGuidGenerator>(),
            provider,
            options
        );

        var entity = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = TimeoutHarness.DefaultFunction,
            ExecutionTime = _BaseTime,
            Status = JobStatus.Idle,
            Retries = 0,
            CreatedAt = new DateTimeOffset(_BaseTime, TimeSpan.Zero),
            UpdatedAt = new DateTimeOffset(_BaseTime, TimeSpan.Zero),
        };
        await store.AddTimeJobsAsync([entity], AbortToken);
        var claimed = (await store.AcquireImmediateTimeJobsAsync([entity.Id], AbortToken)).Single();

        var state = new JobExecutionState
        {
            JobId = claimed.Id,
            FunctionName = claimed.Function,
            Type = JobType.TimeJob,
            ExecutionTime = claimed.ExecutionTime!.Value,
            Status = JobStatus.InProgress,
            ClaimOwner = claimed.Lease.Holder,
            ClaimGeneration = claimed.Lease.Generation,
        };
        state.SetProperty(x => x.Status, JobStatus.Failed);
        state.SetProperty(x => x.FailureFingerprint, JobFailureFingerprints.ExecutionTimedOut);

        var affected = await manager.UpdateTickerAsync(state, AbortToken);

        affected.Should().Be(1, "a throwing notification push must not hide a committed failure write");
        var stored = await store.GetTimeJobByIdAsync(entity.Id, AbortToken);
        stored!.Status.Should().Be(JobStatus.Failed);
    }

    [Fact]
    public async Task should_report_execution_timeout_including_sub_millisecond_on_dashboard_reader()
    {
        var services = new ServiceCollection();
        services.AddHeadlessJobs(options =>
        {
            options.AddModule<ExecutionTimeoutTestModule>();
            options.Tune(ExecutionTimeoutTestModule.NoTimeoutFunction, j => j.Timeout(TimeSpan.FromMicroseconds(500)));
        });
        await using var provider = services.BuildServiceProvider();

        var reader = provider.GetRequiredService<IJobsDashboardReader>();
        var standard = reader.Functions.Single(f =>
            string.Equals(f.Name, ExecutionTimeoutTestModule.TimeoutFunction, StringComparison.Ordinal)
        );
        var subMs = reader.Functions.Single(f =>
            string.Equals(f.Name, ExecutionTimeoutTestModule.NoTimeoutFunction, StringComparison.Ordinal)
        );

        standard.TimeoutMilliseconds.Should().Be(400);
        subMs.TimeoutMilliseconds.Should().Be(1, "sub-millisecond timeout must not truncate to 0 / No limit");
    }

    private sealed class DelayedMiddleware(Func<JobExecuteNext, CancellationToken, Task> invoke) : IJobExecuteMiddleware
    {
        public Task InvokeAsync(
            JobExecuteContext context,
            JobExecuteNext next,
            CancellationToken cancellationToken = default
        ) => invoke(next, cancellationToken);
    }

    private static JobExecutionState _Job(string functionName, JobFunctionDelegate handler) =>
        new()
        {
            JobId = Guid.NewGuid(),
            FunctionName = functionName,
            Type = JobType.TimeJob,
            ExecutionTime = _BaseTime,
            RetryDelays = [TimeSpan.Zero],
            Status = JobStatus.InProgress,
            CachedDelegate = handler,
        };

    private sealed class TimeoutHarness : IAsyncDisposable
    {
        public const string DefaultFunction = "tests.timeout.fn";

        private readonly ServiceProvider _services;

        public IInternalJobManager Manager { get; }

        public JobsExecutionTaskHandler Handler { get; }

        public TimeoutHarness(
            TimeProvider clock,
            TimeSpan? timeout,
            TimeSpan? leaseDuration = null,
            TimeSpan? shutdownTimeout = null,
            int maxConcurrency = 0,
            FailurePolicyDefinition? failurePolicy = null,
            TimeoutLifecycleHook? lifecycleHook = null,
            JobsRetryOptions? retryOptions = null,
            IJobsOwnerIdentity? ownerIdentity = null,
            IJobExecuteMiddleware[]? middleware = null,
            Action<IInternalJobManager>? configureManager = null,
            Action<IServiceCollection>? configureServices = null
        )
        {
            Manager = Substitute.For<IInternalJobManager>();
            Manager
                .RenewLeaseAsync(default!, CancellationToken.None)
                .ReturnsForAnyArgs(Task.FromResult(JobLeaseRenewalResult.Active));
            Manager.UpdateTickerAsync(default!, CancellationToken.None).ReturnsForAnyArgs(Task.FromResult(1));
            Manager
                .IsTimeJobCancellationRequestedAsync(default, CancellationToken.None)
                .ReturnsForAnyArgs(Task.FromResult<bool?>(false));
            Manager
                .OpenAttemptAsync(default!, default, CancellationToken.None)
                .ReturnsForAnyArgs(Task.FromResult(true));
            Manager
                .SettleInterruptedAsync(default!, default, CancellationToken.None)
                .ReturnsForAnyArgs(Task.FromResult<JobStatus?>(JobStatus.Idle));
            configureManager?.Invoke(Manager);

            var services = new ServiceCollection();
            services.AddSingleton(Manager);
            services.AddSingleton(clock);
            if (lifecycleHook is not null)
            {
                services.AddSingleton<IJobsExecutionLifecycleHook>(lifecycleHook);
            }

            configureServices?.Invoke(services);
            _services = services.BuildServiceProvider();

            var failurePolicies = failurePolicy is not null
                ? new Dictionary<string, FailurePolicyDefinition>(StringComparer.Ordinal)
                {
                    [DefaultFunction] = failurePolicy,
                }.ToFrozenDictionary(StringComparer.Ordinal)
                : [];
            var timeouts = timeout is { } t
                ? new Dictionary<string, TimeSpan?>(StringComparer.Ordinal)
                {
                    [DefaultFunction] = t,
                }.ToFrozenDictionary(StringComparer.Ordinal)
                : [];

            var registry = JobFunctionRegistryBuilder.Build(
                [
                    new KeyValuePair<string, JobFunctionRegistration>(
                        DefaultFunction,
                        new()
                        {
                            CronExpression = "",
                            Priority = JobPriority.Normal,
                            MaxConcurrency = maxConcurrency,
                            ExecutionTimeout = timeout,
                            Delegate = static (_, _, _) => Task.CompletedTask,
                        }
                    ),
                ],
                [],
                [
                    new KeyValuePair<string, JobFunctionDescriptor>(
                        DefaultFunction,
                        new(DefaultFunction, null, "", JobPriority.Normal, maxConcurrency)
                    ),
                ]
            ) with
            {
                FailurePolicies = failurePolicies,
                Middleware = middleware is not null
                    ? JobMiddlewarePipeline.Create(
                        [],
                        middleware.Select(
                            (m, i) =>
                                new JobExecuteMiddlewareRegistration(
                                    $"test-mw-{i}",
                                    Function: null,
                                    Priority: i,
                                    (ctx, next, ct) => m.InvokeAsync(ctx, next, ct)
                                )
                        )
                    )
                    : JobMiddlewarePipeline.Empty,
                ExecutionTimeouts = timeouts,
            };

            var options = new SchedulerOptionsBuilder();
            if (leaseDuration is { } ld)
            {
                options.LeaseDuration = ld;
            }

            if (shutdownTimeout is { } st)
            {
                options.ShutdownTimeout = st;
            }

            Handler = new JobsExecutionTaskHandler(
                _services,
                clock,
                Substitute.For<IJobsInstrumentation>(),
                Manager,
                registry,
                new JobsExecutionCancellationRegistry(),
                options,
                NullLogger<JobsExecutionTaskHandler>.Instance,
                new JobsFunctionTagBound(registry),
                retryOptions: retryOptions,
                ownerIdentity: ownerIdentity
            );
        }

        public Task ExecuteAsync(JobExecutionState context) =>
            Handler.ExecuteTaskAsync(context, isDue: false, cancellationToken: AbortToken);

        public ValueTask DisposeAsync() => _services.DisposeAsync();
    }

    private sealed class TimeoutLifecycleHook : IJobsExecutionLifecycleHook
    {
        private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _timeoutArmed = new();
        private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _leaseRenewalWaiting = new();

        public ICollection<Guid> ArmedJobIds => _timeoutArmed.Keys;

        public void OnExecutionStarted(Guid jobId) { }

        public void OnExecutionFinished(Guid jobId) { }

        public void OnRetryDelayStarted(Guid jobId, TimeSpan delay) { }

        public void OnRetryDelayCompleted(Guid jobId) { }

        public void OnLeaseRenewalWaiting(Guid jobId, TimeSpan delay)
        {
            _leaseRenewalWaiting.GetOrAdd(jobId, static _ => new SemaphoreSlim(0)).Release();
        }

        public void OnLeaseRenewalStopped(Guid jobId) { }

        public void OnAttemptTimeoutArmed(Guid jobId, TimeSpan timeout)
        {
            _timeoutArmed
                .GetOrAdd(jobId, static _ => new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                ))
                .TrySetResult();
        }

        public Task WaitForTimeoutArmedAsync(Guid jobId, CancellationToken ct) =>
            _timeoutArmed
                .GetOrAdd(jobId, static _ => new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                ))
                .Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        public Task WaitForLeaseRenewalWaitingAsync(Guid jobId, CancellationToken ct) =>
            _leaseRenewalWaiting
                .GetOrAdd(jobId, static _ => new SemaphoreSlim(0))
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    private sealed class TrackingScopedResource(TaskCompletionSource disposedSignal) : IAsyncDisposable
    {
        private int _disposed;

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public void AssertNotDisposed()
        {
            if (IsDisposed)
            {
                throw new ObjectDisposedException(nameof(TrackingScopedResource));
            }
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _disposed, 1);
            disposedSignal.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CountingMiddleware(Action onInvoke) : IJobExecuteMiddleware
    {
        public Task InvokeAsync(
            JobExecuteContext context,
            JobExecuteNext next,
            CancellationToken cancellationToken = default
        )
        {
            onInvoke();
            return next(cancellationToken);
        }
    }

    private sealed class WallClockJumpableFakeTimeProvider(DateTimeOffset startTime) : FakeTimeProvider(startTime)
    {
        private long _wallClockOffsetTicks;

        public void JumpWallClock(TimeSpan delta) => Interlocked.Add(ref _wallClockOffsetTicks, delta.Ticks);

        public override DateTimeOffset GetUtcNow() =>
            base.GetUtcNow().AddTicks(Volatile.Read(ref _wallClockOffsetTicks));
    }
}
