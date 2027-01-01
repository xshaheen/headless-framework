// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;
using Headless.Jobs;
using Headless.Jobs.Instrumentation;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class RetryBehaviorTests : TestBase
{
    private static readonly DateTimeOffset _BaseUtc = new(2026, 7, 17, 10, 0, 0, TimeSpan.Zero);
    private static readonly JobFunctionRegistry _EmptyRegistry = JobFunctionRegistryBuilder.Build([], [], []);
    private readonly List<ServiceProvider> _serviceProviders = [];

    protected override async ValueTask DisposeAsyncCore()
    {
        foreach (var serviceProvider in _serviceProviders)
        {
            await serviceProvider.DisposeAsync();
        }

        await base.DisposeAsyncCore();
    }

    // End-to-end unit tests that call the public ExecuteTaskAsync with a CronJobOccurrence
    // so RunContextFunctionAsync + retry logic is exercised. Tests that count attempts pass a
    // zero stored delay so retries run back-to-back: an empty delay array leaves pacing to
    // the failure policy, whose fallback delay is 30 seconds per retry.

    [Fact]
    public async Task execute_task_async_cron_job_occurrence_applies_retry_delays_and_updates_retry_count()
    {
        // given: cron occurrence -> RunContextFunctionAsync path. The fake clock drives the retry delays, so
        // the 1..3s delays pass by advancing time instead of waiting them out.
        var timeProvider = new FakeTimeProvider();
        var sut = _CreateFixture(
            [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3)],
            retries: 3,
            timeProvider: timeProvider
        );

        var execution = sut.Handler.ExecuteTaskAsync(sut.Context, isDue: true, cancellationToken: AbortToken);

        // Pump the clock until the run finishes: whenever the retry pipeline parks on a stored delay, the
        // next advance fires it. The iteration bound only stops a run parked somewhere the fake clock cannot
        // reach; the WaitAsync then turns that into a clear failure instead of a hang.
        for (var i = 0; !execution.IsCompleted && i < 1_000; i++)
        {
            timeProvider.Advance(TimeSpan.FromMilliseconds(50));
            await Task.Yield();
        }

        await execution.WaitAsync(TimeSpan.FromSeconds(30), AbortToken);

        // then - initial + 3 retries = 4 attempts
        sut.Attempts.Select(a => a.RetryCount).Should().Equal(0, 1, 2, 3);

        // Verify mapped retry delays produced the expected spacing between attempts. The pump advances in
        // 50ms steps, so each spacing is the stored delay rounded up to one step.
        double[] timeDiffs =
        [
            (sut.Attempts[1].Timestamp - sut.Attempts[0].Timestamp).TotalSeconds,
            (sut.Attempts[2].Timestamp - sut.Attempts[1].Timestamp).TotalSeconds,
            (sut.Attempts[3].Timestamp - sut.Attempts[2].Timestamp).TotalSeconds,
        ];

        // A fake-clock timer never fires early, so the lower bound is exact; the upper bound only tolerates pump
        // steps that ran while a continuation had not parked on its timer yet, and stays far under the 30s
        // fallback delay a regression would park on instead.
        timeDiffs[0].Should().BeInRange(1.0, 2.0); // first retry uses ~1s
        timeDiffs[1].Should().BeInRange(2.0, 3.0); // second retry uses ~2s
        timeDiffs[2].Should().BeInRange(3.0, 4.0); // third retry uses ~3s
    }

    [Fact]
    public async Task execute_task_async_cron_job_occurrence_uses_last_delay_when_retries_exceed_array_length()
    {
        var sut = _CreateFixture([TimeSpan.Zero, TimeSpan.Zero], retries: 4);

        await sut.Handler.ExecuteTaskAsync(sut.Context, isDue: true, cancellationToken: AbortToken);

        // initial + 4 retries = 5 attempts
        sut.Attempts.Should().HaveCount(5);
        sut.Attempts.Select(a => a.Timestamp).Should().BeInAscendingOrder();
    }

    [Fact]
    public async Task execute_task_async_cron_job_occurrence_stops_retrying_when_function_succeeds()
    {
        var sut = _CreateFixture(
            [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero],
            retries: 4,
            succeedOnRetryCount: 2
        );

        await sut.Handler.ExecuteTaskAsync(sut.Context, isDue: true, cancellationToken: AbortToken);

        // Should stop after success on attempt with RetryCount=2 => initial + retry1 + retry2 = 3 attempts
        sut.Attempts.Should().HaveCount(3);
        sut.Attempts[^1].RetryCount.Should().Be(2);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    public async Task execute_task_async_translates_retries_excluding_the_original_attempt(
        int retries,
        int expectedAttempts
    )
    {
        var sut = _CreateFixture([TimeSpan.Zero], retries, retryOptions: new JobsRetryOptions());

        await sut.Handler.ExecuteTaskAsync(sut.Context, isDue: true, cancellationToken: AbortToken);

        sut.Attempts.Should().HaveCount(expectedAttempts);
        sut.Context.RetryCount.Should().Be(retries);
        sut.Context.Status.Should().Be(JobStatus.Failed);
        await sut
            .Manager.Received(retries + 1)
            .UpdateTickerAsync(Arg.Any<JobExecutionState>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task execute_task_async_fails_at_once_and_notifies_exhaustion_when_a_fail_rule_matches(
        bool matchSubtype
    )
    {
        var exhausted = new List<JobExhaustedContext>();
        var policy = matchSubtype
            ? new FailurePolicyBuilder().FailOn<OperationCanceledException>().Build()
            : new FailurePolicyBuilder().FailOn<InvalidOperationException>().Build();
        Func<Exception> exceptionFactory = matchSubtype
            ? static () => new TaskCanceledException("handler timeout")
            : static () => new InvalidOperationException("permanent");
        var expectedType = matchSubtype ? typeof(TaskCanceledException) : typeof(InvalidOperationException);

        var sut = _CreateFixture(
            [TimeSpan.Zero],
            retries: 5,
            retryOptions: _ExhaustionRecordingOptions(exhausted),
            exceptionFactory: exceptionFactory,
            functionRegistry: _RegistryWith("TestFunction", policy)
        );

        await sut.Handler.ExecuteTaskAsync(sut.Context, isDue: true, cancellationToken: AbortToken);

        sut.Attempts.Should().ContainSingle("a matching fail rule skips the remaining retries");
        sut.Context.RetryCount.Should().Be(0);
        sut.Context.Status.Should().Be(JobStatus.Failed);
        exhausted.Should().ContainSingle().Which.Exception.Should().BeOfType(expectedType);
    }

    [Theory]
    [InlineData("timeout", 2)]
    [InlineData("argument", 2)]
    [InlineData("foreign-cancel", 2)]
    [InlineData("foreign-cancel", 0)]
    public async Task execute_task_async_spends_the_row_budget_for_retryable_failures_then_notifies_exhaustion(
        string failureKind,
        int retries
    )
    {
        var exhausted = new List<JobExhaustedContext>();
        using var foreignCancellation = new CancellationTokenSource();
        await foreignCancellation.CancelAsync();

        Func<Exception> exceptionFactory = failureKind switch
        {
            "timeout" => static () => new TimeoutException("transient"),
#pragma warning disable MA0015 // False positive: the test stands in for a handler's argument failure, so no parameter of this lambda is involved.
            "argument" => static () => new ArgumentException("bad input", "request"),
#pragma warning restore MA0015
            "foreign-cancel" => () => new OperationCanceledException(foreignCancellation.Token),
            _ => throw new ArgumentOutOfRangeException(nameof(failureKind)),
        };
        var expectedExceptionType = failureKind switch
        {
            "timeout" => typeof(TimeoutException),
            "argument" => typeof(ArgumentException),
            "foreign-cancel" => typeof(OperationCanceledException),
            _ => throw new ArgumentOutOfRangeException(nameof(failureKind)),
        };

        var sut = _CreateFixture(
            string.Equals(failureKind, "timeout", StringComparison.Ordinal)
                ? [TimeSpan.Zero, TimeSpan.Zero]
                : [TimeSpan.Zero],
            retries: retries,
            retryOptions: _ExhaustionRecordingOptions(exhausted),
            exceptionFactory: exceptionFactory
        );

        await sut.Handler.ExecuteTaskAsync(sut.Context, isDue: true, cancellationToken: AbortToken);

        sut.Attempts.Select(x => x.RetryCount).Should().Equal(Enumerable.Range(0, retries + 1));
        sut.Context.RetryCount.Should().Be(retries);
        sut.Context.Status.Should().Be(JobStatus.Failed);
        var record = exhausted.Should().ContainSingle().Which;
        record.RetryCount.Should().Be(retries);
        record.Exception.Should().BeOfType(expectedExceptionType);
        await sut
            .Manager.Received(1)
            .UpdateTickerAsync(Arg.Is<JobExecutionState>(x => x.Status == JobStatus.Failed), CancellationToken.None);
    }

    [Theory]
    [InlineData(JobStatus.Skipped)]
    [InlineData(JobStatus.Failed)]
    public async Task execute_task_async_ends_with_the_requested_status_without_exhaustion_on_terminate_execution(
        JobStatus requested
    )
    {
        var exhausted = new List<JobExhaustedContext>();
        var sut = _CreateFixture(
            [TimeSpan.Zero],
            retries: 3,
            retryOptions: _ExhaustionRecordingOptions(exhausted),
            exceptionFactory: () => new TerminateExecutionException(requested, "stop here")
        );

        await sut.Handler.ExecuteTaskAsync(sut.Context, isDue: true, cancellationToken: AbortToken);

        sut.Attempts.Should().ContainSingle();
        sut.Context.Status.Should().Be(requested);
        exhausted.Should().BeEmpty("a handler that terminates its own run did not exhaust a retry budget");
    }

    [Theory]
    [InlineData(typeof(InvalidOperationException), 1)]
    [InlineData(typeof(TimeoutException), 4)]
    public async Task execute_task_async_applies_the_host_default_fail_rules_to_an_undeclared_function(
        Type exceptionType,
        int expectedAttempts
    )
    {
        var exhausted = new List<JobExhaustedContext>();
        var registry = _EmptyRegistry with
        {
            DefaultFailurePolicy = new FailurePolicyBuilder().FailOn<InvalidOperationException>().Build(),
        };
        var sut = _CreateFixture(
            [TimeSpan.Zero],
            retries: 3,
            retryOptions: _ExhaustionRecordingOptions(exhausted),
            exceptionFactory: () => (Exception)Activator.CreateInstance(exceptionType, "failure")!,
            functionRegistry: registry
        );

        await sut.Handler.ExecuteTaskAsync(sut.Context, isDue: true, cancellationToken: AbortToken);

        sut.Attempts.Should().HaveCount(expectedAttempts);
        sut.Context.Status.Should().Be(JobStatus.Failed);
        exhausted.Should().ContainSingle();
    }

    [Fact]
    public async Task execute_task_async_logs_a_throwing_fail_rule_and_treats_it_as_matched()
    {
        var logger = new CapturingLogger<JobsExecutionTaskHandler>();
        var exhausted = new List<JobExhaustedContext>();
        var registry = _RegistryWith(
            "TestFunction",
            new FailurePolicyBuilder().FailWhen(static _ => throw new FormatException("broken rule")).Build()
        );
        var sut = _CreateFixture(
            [TimeSpan.Zero],
            retries: 3,
            retryOptions: _ExhaustionRecordingOptions(exhausted),
            exceptionFactory: static () => new TimeoutException("transient"),
            functionRegistry: registry,
            logger: logger
        );

        await sut.Handler.ExecuteTaskAsync(sut.Context, isDue: true, cancellationToken: AbortToken);

        sut.Attempts.Should().ContainSingle("a fail rule that cannot classify the failure must not let it retry");
        sut.Context.Status.Should().Be(JobStatus.Failed);
        exhausted.Should().ContainSingle();
        logger.Entries.Should().ContainSingle(e => e.EventId == 3108 && e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task execute_task_async_persists_retry_count_before_the_next_attempt()
    {
        var sut = _CreateFixture([TimeSpan.Zero], retries: 1, retryOptions: new JobsRetryOptions());
        var persistedBeforeSecondAttempt = false;
        sut.Manager.UpdateTickerAsync(default!, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                var state = call.Arg<JobExecutionState>();
                if (state.RetryCount == 1 && state.Status == JobStatus.InProgress)
                {
                    persistedBeforeSecondAttempt = sut.Attempts.Count == 1;
                }

                return Task.FromResult(1);
            });

        await sut.Handler.ExecuteTaskAsync(sut.Context, isDue: true, cancellationToken: AbortToken);

        persistedBeforeSecondAttempt.Should().BeTrue();
        sut.Attempts.Select(x => x.RetryCount).Should().Equal(0, 1);
    }

    [Fact]
    public async Task execute_task_async_keeps_renewal_active_during_delay_and_fences_after_lease_loss()
    {
        // given: the renewal cadence and the 30s retry delay both run on a fake clock, so the loop renews only when the
        // test advances it.
        var timeProvider = new FakeTimeProvider();
        var scheduler = new SchedulerOptionsBuilder
        {
            LeaseDuration = TimeSpan.FromSeconds(1),
            LeaseRenewalInterval = TimeSpan.FromMilliseconds(20),
        };
        var sut = _CreateFixture(
            [TimeSpan.FromSeconds(30)],
            retries: 1,
            retryOptions: new JobsRetryOptions(),
            schedulerOptions: scheduler,
            timeProvider: timeProvider
        );
        sut.Manager.RenewLeaseAsync(default!, AbortToken)
            .ReturnsForAnyArgs(
                Task.FromResult(JobLeaseRenewalResult.Active),
                Task.FromResult(JobLeaseRenewalResult.Lost)
            );

        // The run writes the retry count right before it waits out the retry delay, so that write marks the delay.
        var retryWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.Manager.UpdateTickerAsync(default!, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                if (call.Arg<JobExecutionState>().RetryCount == 1)
                {
                    retryWritten.TrySetResult();
                }

                return Task.FromResult(1);
            });

        // when: the first attempt fails and the run parks on its retry delay; one renewal cadence then passes
        var execution = sut.Handler.ExecuteTaskAsync(sut.Context, isDue: true, cancellationToken: AbortToken);
        await retryWritten.Task.WaitAsync(AbortToken);
        timeProvider.Advance(scheduler.LeaseRenewalInterval.Value);
        await execution.WaitAsync(AbortToken);

        // then: the renewal saw the loss during the delay, and no second attempt started
        sut.Attempts.Should().ContainSingle();
        sut.Context.LeaseLost.Should().BeTrue();
        sut.Context.LeaseLossReason.Should().Be(JobsLeaseLossReason.RenewalUnmatched);
        sut.Context.Status.Should().Be(JobStatus.InProgress);
        await sut
            .Manager.DidNotReceive()
            .UpdateTickerAsync(
                Arg.Is<JobExecutionState>(state => state.Status == JobStatus.Failed),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task execute_task_async_resumes_from_the_durable_retry_count_without_resetting_the_budget()
    {
        var sut = _CreateFixture([TimeSpan.Zero], retries: 2, retryOptions: new JobsRetryOptions());
        sut.Context.RetryCount = 1;

        await sut.Handler.ExecuteTaskAsync(sut.Context, isDue: true, cancellationToken: AbortToken);

        sut.Attempts.Select(x => x.RetryCount).Should().Equal(1, 2);
        sut.Context.RetryCount.Should().Be(2);
    }

    [Fact]
    public async Task execute_task_async_uses_a_fresh_scope_and_observes_each_failure()
    {
        var exceptionHandler = Substitute.For<Headless.Jobs.IJobExceptionHandler>();
        var scopes = new List<RetryScopeMarker>();
        var sut = _CreateFixture(
            [TimeSpan.Zero],
            retries: 1,
            retryOptions: new JobsRetryOptions(),
            configureServices: services =>
            {
                services.AddScoped<RetryScopeMarker>();
                services.AddSingleton(exceptionHandler);
            }
        );
        sut.Context.CachedDelegate = (provider, jobContext, _) =>
        {
            sut.Attempts.Add(new Attempt(_BaseUtc, jobContext.RetryCount));
            scopes.Add(provider.GetRequiredService<RetryScopeMarker>());
            throw new TimeoutException("transient");
        };

        await sut.Handler.ExecuteTaskAsync(sut.Context, isDue: true, cancellationToken: AbortToken);

        scopes.Should().HaveCount(2);
        scopes[0].Should().NotBeSameAs(scopes[1]);
        await exceptionHandler
            .Received(2)
            .HandleExceptionAsync(
                Arg.Any<Exception>(),
                sut.Context.JobId,
                sut.Context.Type,
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task execute_task_async_fails_the_run_when_a_completed_attempts_scope_dispose_throws_and_the_retry_fails()
    {
        var sut = _CreateFixture(
            [TimeSpan.Zero],
            retries: 1,
            retryOptions: new JobsRetryOptions(),
            configureServices: static services => services.AddScoped<ThrowingOnDisposeService>()
        );
        sut.Context.CachedDelegate = async (provider, jobContext, ct) =>
        {
            _ = ct;
            sut.Attempts.Add(new Attempt(_BaseUtc, jobContext.RetryCount));
            _ = provider.GetRequiredService<ThrowingOnDisposeService>();

            await Task.CompletedTask;

            return jobContext.RetryCount == 0
                ? Result.Success
                : throw new InvalidOperationException("the retry failed");
        };

        await sut.Handler.ExecuteTaskAsync(sut.Context, isDue: false, cancellationToken: AbortToken);

        // The scope's dispose is part of the attempt: its failure fails the attempt, so the run is not recorded as a
        // success that no attempt finished.
        sut.Attempts.Select(x => x.RetryCount).Should().Equal(0, 1);
        sut.Context.Status.Should().Be(JobStatus.Failed);
        sut.Context.AttemptEnd!.Outcome.Should().Be(JobAttemptOutcome.Failed);
    }

    [Fact]
    public async Task execute_task_async_composes_cross_assembly_execute_middleware_once_per_attempt_and_observes_errors()
    {
        var catalog = new JobsCatalogBuilder();
        var descriptor = new JobFunctionDescriptor("TestFunction", null, "", JobPriority.Normal, 0);
        catalog.AddFunctions(
            new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
            {
                [descriptor.FunctionName] = new()
                {
                    CronExpression = string.Empty,
                    FailurePolicy = static () => new NoRetryFailurePolicy(),
                    Priority = JobPriority.Normal,
                    Delegate = static (_, _, _) => Task.FromResult(Result.Success),
                    MaxConcurrency = 0,
                },
            }
        );
        catalog.AddDescriptors(
            new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
            {
                [descriptor.FunctionName] = descriptor,
            }
        );

        var attempts = new List<(int Attempt, RetryScopeMarker Scope, CancellationToken Token)>();
        var observedErrors = new List<string>();
        var terminalInvocations = 0;
        catalog.AddExecuteMiddleware("Consumer:ConsumerMiddleware", null, 10, async (middlewareContext, next, token) =>
        {
            try
            {
                attempts.Add(
                    (
                        middlewareContext.Attempt,
                        middlewareContext.Services.GetRequiredService<RetryScopeMarker>(),
                        token
                    )
                );
                return await next(token);
            }
            catch (TimeoutException)
            {
                observedErrors.Add("consumer");
                throw;
            }
        });
        catalog.AddExecuteMiddleware("Producer:ProducerMiddleware", null, -10, async (_, next, token) =>
        {
            try
            {
                return await next(token);
            }
            catch (TimeoutException)
            {
                observedErrors.Add("producer");
                throw;
            }
        });
        var registry = catalog.Build([], [], configuration: null);

        var sut = _CreateFixture(
            [TimeSpan.Zero],
            retries: 1,
            retryOptions: new JobsRetryOptions(),
            configureServices: static services => services.AddScoped<RetryScopeMarker>(),
            functionRegistry: registry,
            cachedDelegate: (_, functionContext, _) =>
            {
                terminalInvocations++;
                return functionContext.RetryCount == 0
                    ? throw new TimeoutException("transient")
                    : Task.FromResult(Result.Success);
            }
        );

        await sut.Handler.ExecuteTaskAsync(sut.Context, isDue: true, cancellationToken: AbortToken);

        attempts.Select(attempt => attempt.Attempt).Should().Equal(0, 1);
        terminalInvocations.Should().Be(2);
        attempts[0].Scope.Should().NotBeSameAs(attempts[1].Scope);
        attempts.Should().OnlyContain(attempt => attempt.Token.CanBeCanceled);
        observedErrors.Should().Equal("consumer", "producer");
        sut.Context.Status.Should().Be(JobStatus.DueDone);
        await sut.Manager.Received(2).UpdateTickerAsync(Arg.Any<JobExecutionState>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public async Task execute_task_async_invokes_exhausted_callback_only_after_an_owned_terminal_write(
        int terminalWriteRows,
        bool expectCallback
    )
    {
        var terminalWriteObserved = false;
        var callbackCount = 0;
        var callbackObservedTerminalWrite = false;
        var options = new JobsRetryOptions
        {
            OnExhausted = (_, _) =>
            {
                callbackCount++;
                callbackObservedTerminalWrite = terminalWriteObserved;
                return Task.CompletedTask;
            },
        };
        var sut = _CreateFixture([TimeSpan.Zero], retries: 1, retryOptions: options);
        sut.Manager.UpdateTickerAsync(default!, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                var isFailed = call.Arg<JobExecutionState>().Status == JobStatus.Failed;
                if (isFailed)
                {
                    terminalWriteObserved = true;
                }

                return Task.FromResult(isFailed ? terminalWriteRows : 1);
            });

        await sut.Handler.ExecuteTaskAsync(sut.Context, isDue: true, cancellationToken: AbortToken);

        callbackCount.Should().Be(expectCallback ? 1 : 0);
        if (expectCallback)
        {
            callbackObservedTerminalWrite.Should().BeTrue();
        }
    }

    [Theory]
    [InlineData("hang-system")]
    [InlineData("hang-frozen")]
    [InlineData("throw")]
    public async Task execute_task_async_contains_exhausted_callback_failures_and_real_time_timeouts(string mode)
    {
        var callbackTokenCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new JobsRetryOptions
        {
            OnExhaustedTimeout = TimeSpan.FromMilliseconds(20),
            OnExhausted = string.Equals(mode, "throw", StringComparison.Ordinal)
                ? static (_, _) => throw new InvalidOperationException("observer failure")
                : (_, token) =>
                {
                    token.Register(() => callbackTokenCancelled.TrySetResult());
                    return Task.Delay(Timeout.InfiniteTimeSpan, token);
                },
        };
        var sut = _CreateFixture(
            [],
            retries: 0,
            retryOptions: options,
            timeProvider: string.Equals(mode, "hang-frozen", StringComparison.Ordinal) ? new FakeTimeProvider() : null
        );

        await sut
            .Handler.ExecuteTaskAsync(sut.Context, isDue: true, cancellationToken: AbortToken)
            .WaitAsync(TimeSpan.FromSeconds(30), AbortToken);

        sut.Context.Status.Should().Be(JobStatus.Failed);
        if (!string.Equals(mode, "throw", StringComparison.Ordinal))
        {
            callbackTokenCancelled.Task.IsCompleted.Should().BeTrue();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task execute_task_async_bounds_a_hanging_per_retry_exception_observer_in_real_time(bool frozenClock)
    {
        // #6 (sibling of the OnExhausted bound): a slow / hanging IJobExceptionHandler.HandleExceptionAsync on the
        // per-retry path must not stall retry progression until lease loss, even when the registered clock is frozen.
        var observerTokenCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exceptionHandler = Substitute.For<Headless.Jobs.IJobExceptionHandler>();
        exceptionHandler
            .HandleExceptionAsync(default!, default, default, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                var token = call.Arg<CancellationToken>();
                // Never disposed: the delay ends first, and disposing then could remove the callback before it runs.
                token.Register(() => observerTokenCancelled.TrySetResult());

                return Task.Delay(Timeout.InfiniteTimeSpan, token);
            });

        var sut = _CreateFixture(
            [TimeSpan.Zero],
            retries: 1,
            retryOptions: new JobsRetryOptions { OnExhaustedTimeout = TimeSpan.FromMilliseconds(20) },
            configureServices: services => services.AddSingleton(exceptionHandler),
            timeProvider: frozenClock ? new FakeTimeProvider() : null
        );

        await sut
            .Handler.ExecuteTaskAsync(sut.Context, isDue: true, cancellationToken: AbortToken)
            .WaitAsync(TimeSpan.FromSeconds(30), AbortToken);

        sut.Attempts.Should().HaveCount(2);
        sut.Context.Status.Should().Be(JobStatus.Failed);
        observerTokenCancelled.Task.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task execute_task_async_stamps_child_ownership_before_running_child_delegate()
    {
        var childId = Guid.NewGuid();
        var childOwned = false;
        var childInvoked = false;
        var sut = _CreateFixture(
            [TimeSpan.Zero],
            retries: 0,
            type: JobType.TimeJob,
            status: JobStatus.Queued,
            functionName: "Parent",
            cachedDelegate: static (_, _, _) => Task.FromResult(Result.Success)
        );
        sut.Manager.UpdateTickerAsync(Arg.Is<JobExecutionState>(x => x.JobId == childId), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                childOwned = true;
                return Task.FromResult(1);
            });
        sut.Manager.RenewLeaseAsync(default!, AbortToken)
            .ReturnsForAnyArgs(call =>
                Task.FromResult(
                    call.Arg<JobExecutionState>().JobId != childId || childOwned
                        ? JobLeaseRenewalResult.Active
                        : JobLeaseRenewalResult.Lost
                )
            );

        sut.Context.TimeJobChildren.Add(
            new JobExecutionState
            {
                JobId = childId,
                ParentId = sut.Context.JobId,
                FunctionName = "Child",
                Type = JobType.TimeJob,
                RetryDelays = [TimeSpan.Zero],
                RunCondition = RunCondition.OnSuccess,
                Status = JobStatus.Idle,
                CachedDelegate = (_, _, _) =>
                {
                    childInvoked = true;
                    return Task.FromResult(Result.Success);
                },
            }
        );

        await sut.Handler.ExecuteTaskAsync(sut.Context, isDue: false, cancellationToken: AbortToken);

        childInvoked.Should().BeTrue();
        await sut
            .Manager.Received()
            .UpdateTickerAsync(Arg.Is<JobExecutionState>(x => x.JobId == childId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task execute_task_async_observes_pre_registration_durable_cancellation_before_user_code()
    {
        var invoked = false;
        var sut = _CreateFixture([TimeSpan.Zero], retries: 0, type: JobType.TimeJob, cachedDelegate: (_, _, _) =>
        {
            invoked = true;
            return Task.FromResult(Result.Success);
        });
        sut.Manager.RenewLeaseAsync(default!, AbortToken)
            .ReturnsForAnyArgs(Task.FromResult(JobLeaseRenewalResult.Cancelled));

        await sut.Handler.ExecuteTaskAsync(sut.Context, isDue: true, cancellationToken: AbortToken);

        invoked.Should().BeFalse();
        sut.Context.Status.Should().Be(JobStatus.Cancelled);
        await sut
            .Manager.DidNotReceive()
            .IsTimeJobCancellationRequestedAsync(sut.Context.JobId, Arg.Any<CancellationToken>());
        await sut
            .Manager.Received(1)
            .UpdateTickerAsync(Arg.Is<JobExecutionState>(x => x.Status == JobStatus.Cancelled), CancellationToken.None);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public async Task execute_task_async_keeps_host_shutdown_distinct_from_durable_cancellation_and_failure(
        int retries,
        bool linkedHandlerToken
    )
    {
        // Host shutdown must not mark the row Cancelled or Failed, must not retry even with budget left,
        // and must still be recognized when the handler links its own timeout token to the execution token.
        var exhausted = new List<JobExhaustedContext>();
        var exceptionHandler = Substitute.For<Headless.Jobs.IJobExceptionHandler>();
        var invocations = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sut = _CreateFixture(
            [TimeSpan.Zero],
            retries: retries,
            retryOptions: _ExhaustionRecordingOptions(exhausted),
            configureServices: services => services.AddSingleton(exceptionHandler),
            type: JobType.TimeJob,
            cachedDelegate: async (_, _, token) =>
            {
                Interlocked.Increment(ref invocations);
                if (linkedHandlerToken)
                {
                    using var handlerTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    handlerTimeout.CancelAfter(TimeSpan.FromHours(1));
                    started.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, handlerTimeout.Token);
                }
                else
                {
                    started.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }

                return Result.Success;
            }
        );
        using var hostStopping = new CancellationTokenSource();

        var execution = sut.Handler.ExecuteTaskAsync(sut.Context, isDue: false, hostStopping.Token);
        await started.Task.Bounded();
        await hostStopping.CancelAsync();
        await execution.WaitAsync(AbortToken).Bounded();

        invocations.Should().Be(1);
        sut.Context.RetryCount.Should().Be(0);
        sut.Context.Status.Should().Be(JobStatus.InProgress);
        exhausted.Should().BeEmpty();
        await sut
            .Manager.DidNotReceive()
            .UpdateTickerAsync(Arg.Is<JobExecutionState>(x => x.Status == JobStatus.Cancelled), CancellationToken.None);
        await sut
            .Manager.DidNotReceive()
            .UpdateTickerAsync(
                Arg.Is<JobExecutionState>(x => x.Status == JobStatus.Failed),
                Arg.Any<CancellationToken>()
            );
        await exceptionHandler.DidNotReceiveWithAnyArgs().HandleExceptionAsync(default!, default, default, AbortToken);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(3, true)]
    public async Task execute_task_async_observes_periodic_durable_cancellation_without_failing(
        int retries,
        bool linkedHandlerToken
    )
    {
        var exhausted = new List<JobExhaustedContext>();
        var (sut, timeProvider) = _CreatePeriodicCancellationFixture(
            retries: retries,
            retryOptions: _ExhaustionRecordingOptions(exhausted)
        );
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.Context.CachedDelegate = async (_, _, token) =>
        {
            if (linkedHandlerToken)
            {
                using var handlerTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, handlerTimeout.Token);
            }
            else
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            return Result.Success;
        };

        var execution = sut.Handler.ExecuteTaskAsync(sut.Context, isDue: false, cancellationToken: AbortToken);
        await started.Task.Bounded();
        timeProvider.Advance(TimeSpan.FromSeconds(2));
        await execution.WaitAsync(AbortToken).Bounded();

        sut.Context.Status.Should().Be(JobStatus.Cancelled);
        exhausted.Should().BeEmpty();
        await sut
            .Manager.Received(1)
            .IsTimeJobCancellationRequestedAsync(sut.Context.JobId, Arg.Any<CancellationToken>());
        await sut
            .Manager.DidNotReceive()
            .UpdateTickerAsync(
                Arg.Is<JobExecutionState>(x => x.Status == JobStatus.Failed),
                Arg.Any<CancellationToken>()
            );
    }

    [Theory]
    [InlineData(false, JobStatus.Succeeded)]
    [InlineData(true, JobStatus.Failed)]
    public async Task execute_task_async_preserves_an_uncooperative_handlers_natural_outcome(
        bool throwFailure,
        JobStatus expectedStatus
    )
    {
        var (sut, timeProvider) = _CreatePeriodicCancellationFixture();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        sut.Context.CachedDelegate = async (_, _, token) =>
        {
            await using var registration = token.Register(() => cancellationObserved.TrySetResult());
            started.TrySetResult();
            await release.Task.Bounded();
            if (throwFailure)
            {
                throw new InvalidOperationException("natural failure after cancellation request");
            }

            return Result.Success;
        };

        var execution = sut.Handler.ExecuteTaskAsync(sut.Context, isDue: false, cancellationToken: AbortToken);
        await started.Task.Bounded();
        timeProvider.Advance(TimeSpan.FromSeconds(2));
        await cancellationObserved.Task.Bounded();
        release.TrySetResult();
        await execution.WaitAsync(AbortToken).Bounded();

        sut.Context.Status.Should().Be(expectedStatus);
        await sut
            .Manager.Received(1)
            .UpdateTickerAsync(Arg.Is<JobExecutionState>(x => x.Status == expectedStatus), CancellationToken.None);
        await sut
            .Manager.DidNotReceive()
            .UpdateTickerAsync(Arg.Is<JobExecutionState>(x => x.Status == JobStatus.Cancelled), CancellationToken.None);
    }

    [Fact]
    public async Task execute_task_async_aborts_on_initial_observation_failure_and_allows_later_recovery_execution()
    {
        var invoked = false;
        var sut = _CreateFixture([TimeSpan.Zero], retries: 0, type: JobType.TimeJob, cachedDelegate: (_, _, _) =>
        {
            invoked = true;
            return Task.FromResult(Result.Success);
        });
        var renewalCalls = 0;
        sut.Manager.RenewLeaseAsync(default!, AbortToken)
            .ReturnsForAnyArgs(_ =>
                Interlocked.Increment(ref renewalCalls) == 1
                    ? Task.FromException<JobLeaseRenewalResult>(new TimeoutException("store unavailable"))
                    : Task.FromResult(JobLeaseRenewalResult.Active)
            );

        await sut.Handler.ExecuteTaskAsync(sut.Context, isDue: false, cancellationToken: AbortToken);

        invoked.Should().BeFalse();
        sut.Context.Status.Should().Be(JobStatus.InProgress);
        await sut.Manager.DidNotReceive().UpdateTickerAsync(Arg.Any<JobExecutionState>(), CancellationToken.None);

        var recoveryContext = new JobExecutionState
        {
            JobId = sut.Context.JobId,
            FunctionName = sut.Context.FunctionName,
            Type = sut.Context.Type,
            Status = JobStatus.InProgress,
            Retries = sut.Context.Retries,
            RetryDelays = sut.Context.RetryDelays,
            CachedDelegate = sut.Context.CachedDelegate,
        };
        await sut.Handler.ExecuteTaskAsync(recoveryContext, isDue: false, cancellationToken: AbortToken);

        invoked.Should().BeTrue();
        recoveryContext.Status.Should().Be(JobStatus.Succeeded);
        await sut
            .Manager.Received(1)
            .UpdateTickerAsync(Arg.Is<JobExecutionState>(x => x.Status == JobStatus.Succeeded), CancellationToken.None);
    }

    [Fact]
    public async Task execute_task_async_retries_transient_periodic_observation_failures()
    {
        var (sut, timeProvider) = _CreatePeriodicCancellationFixture(stubCancellationSequence: false);
        var observationCount = 0;
        var transientFailureObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.Manager.IsTimeJobCancellationRequestedAsync(sut.Context.JobId, Arg.Any<CancellationToken>())
            .Returns(_ =>
                Interlocked.Increment(ref observationCount) switch
                {
                    1 => _TransientFailure(),
                    _ => Task.FromResult<bool?>(true),
                }
            );
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.Context.CachedDelegate = async (_, _, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);

            return Result.Success;
        };

        var execution = sut.Handler.ExecuteTaskAsync(sut.Context, isDue: false, cancellationToken: AbortToken);
        await started.Task.Bounded();
        timeProvider.Advance(TimeSpan.FromSeconds(2));
        await transientFailureObserved.Task.Bounded();
        timeProvider.Advance(TimeSpan.FromSeconds(2));
        await execution.WaitAsync(AbortToken).Bounded();

        sut.Context.Status.Should().Be(JobStatus.Cancelled);
        Volatile.Read(ref observationCount).Should().Be(2);

        Task<bool?> _TransientFailure()
        {
            transientFailureObserved.TrySetResult();
            return Task.FromException<bool?>(new TimeoutException("transient observation failure"));
        }
    }

    [Fact]
    public async Task execute_task_async_cancels_and_awaits_a_blocked_observation_before_disposal()
    {
        var (sut, timeProvider) = _CreatePeriodicCancellationFixture(stubCancellationSequence: false);
        var observationCount = 0;
        var observationBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.Manager.IsTimeJobCancellationRequestedAsync(sut.Context.JobId, Arg.Any<CancellationToken>())
            .Returns(call => observeCancellationAsync(call.Arg<CancellationToken>()));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.Context.CachedDelegate = async (_, _, _) =>
        {
            started.TrySetResult();
            await complete.Task.Bounded();

            return Result.Success;
        };

        var execution = sut.Handler.ExecuteTaskAsync(sut.Context, isDue: false, cancellationToken: AbortToken);
        await started.Task.Bounded();
        timeProvider.Advance(TimeSpan.FromSeconds(2));
        await observationBlocked.Task.Bounded();
        complete.TrySetResult();
        await execution.WaitAsync(AbortToken).Bounded();

        sut.Context.Status.Should().Be(JobStatus.Succeeded);
        Volatile.Read(ref observationCount).Should().Be(1);

        async Task<bool?> observeCancellationAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref observationCount);
            observationBlocked.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return false;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task execute_task_async_trips_cancel_on_loss_without_terminalizing_on_renewal_failure_or_deadline(
        bool hangInsteadOfThrow
    )
    {
        // #6/#463/#1: both a DB-outage throw and a hanging renewal whose per-cadence deadline elapses must trip
        // cancel-on-loss for the in-flight job without writing a terminal status.
        var sut = _CreateFixture(
            [TimeSpan.Zero],
            retries: 0,
            schedulerOptions: new SchedulerOptionsBuilder
            {
                // Less than two cadences, so the first failed renewal leaves no confirmed lease to try again on.
                LeaseDuration = TimeSpan.FromMilliseconds(150),
                LeaseRenewalInterval = TimeSpan.FromMilliseconds(100),
            },
            functionName: "LongJob",
            cachedDelegate: static async (_, _, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return Result.Success;
            }
        );
        var renewalCalls = 0;
        sut.Manager.RenewLeaseAsync(default!, AbortToken)
            .ReturnsForAnyArgs(async call =>
            {
                if (Interlocked.Increment(ref renewalCalls) == 1)
                {
                    return JobLeaseRenewalResult.Active;
                }

                if (hangInsteadOfThrow)
                {
                    await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
                    return JobLeaseRenewalResult.Active;
                }

                throw new TimeoutException("simulated DB outage");
            });

        await sut.Handler.ExecuteTaskAsync(sut.Context, isDue: true, cancellationToken: AbortToken);

        sut.Context.LeaseLost.Should().BeTrue();
        sut.Context.Status.Should().NotBe(JobStatus.Cancelled);
        renewalCalls.Should().BeGreaterThanOrEqualTo(2);
        await sut.Manager.DidNotReceiveWithAnyArgs().UpdateTickerAsync(default!, AbortToken);
    }

    [Fact]
    public async Task execute_task_async_cancels_running_time_job_from_lease_renewal_without_polling_cancellation_separately()
    {
        var timeProvider = new FakeTimeProvider();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sut = _CreateFixture(
            [TimeSpan.Zero],
            retries: 0,
            schedulerOptions: new SchedulerOptionsBuilder
            {
                LeaseDuration = TimeSpan.FromMinutes(5),
                LeaseRenewalInterval = TimeSpan.FromSeconds(10),
            },
            timeProvider: timeProvider,
            functionName: "LongJob",
            cachedDelegate: async (_, _, ct) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);

                return Result.Success;
            }
        );

        var renewalCalls = 0;
        sut.Manager.RenewLeaseAsync(default!, AbortToken)
            .ReturnsForAnyArgs(_ =>
                Task.FromResult(
                    Interlocked.Increment(ref renewalCalls) == 1
                        ? JobLeaseRenewalResult.Active
                        : JobLeaseRenewalResult.Cancelled
                )
            );

        sut.Context.Type = JobType.TimeJob;
        var execution = sut.Handler.ExecuteTaskAsync(sut.Context, isDue: true, cancellationToken: AbortToken);
        await started.Task.Bounded();

        // Advance one renewal cadence: the renewal returns Cancelled and stops the job without a separate poll loop.
        timeProvider.Advance(TimeSpan.FromSeconds(10));
        await execution.Bounded();

        sut.Context.LeaseLost.Should().BeFalse();
        sut.Context.Status.Should().Be(JobStatus.Cancelled);
        renewalCalls.Should().Be(2);
        // Durable cancellation is read atomically by the pre-execution and periodic lease renewals; no separate
        // cancellation observation query runs at start or during execution.
        await sut
            .Manager.DidNotReceive()
            .IsTimeJobCancellationRequestedAsync(sut.Context.JobId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task execute_task_async_renewal_deadline_runs_on_real_time_when_the_app_clock_stands_still()
    {
        // The store can ignore cancellation and the app clock can stop after the first tick. The I/O deadline must
        // still cancel the job and let it exit while the renewal is pending.
        var timeProvider = new FakeTimeProvider();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sut = _CreateFixture(
            [TimeSpan.Zero],
            retries: 0,
            schedulerOptions: new SchedulerOptionsBuilder
            {
                LeaseDuration = TimeSpan.FromMinutes(5),
                LeaseRenewalInterval = TimeSpan.FromMilliseconds(100),
            },
            timeProvider: timeProvider,
            functionName: "LongJob",
            cachedDelegate: async (_, _, ct) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);

                return Result.Success;
            }
        );

        var renewalCalls = 0;
        var blockedRenewal = new TaskCompletionSource<JobLeaseRenewalResult>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        sut.Manager.RenewLeaseAsync(default!, AbortToken)
            .ReturnsForAnyArgs(_ =>
                Interlocked.Increment(ref renewalCalls) == 1
                    ? Task.FromResult(JobLeaseRenewalResult.Active)
                    : blockedRenewal.Task
            );

        // Cancelled on exit so a failing run does not leave the job parked for the rest of the suite.
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var execution = sut.Handler.ExecuteTaskAsync(sut.Context, isDue: true, cancellationToken: runCts.Token);

        try
        {
            await started.Task.Bounded();

            // The renewal loop armed its cadence delay before the job started; one tick fires the second renewal,
            // which hangs. The app clock never moves again.
            timeProvider.Advance(TimeSpan.FromMilliseconds(100));

            await execution.Bounded();
            sut.Context.LeaseLossReason.Should().Be(JobsLeaseLossReason.RenewalTimedOut);
            sut.Context.Status.Should().NotBe(JobStatus.Cancelled);
            renewalCalls.Should().Be(2);
            await sut.Manager.DidNotReceiveWithAnyArgs().UpdateTickerAsync(default!, AbortToken);
        }
        finally
        {
            blockedRenewal.TrySetResult(JobLeaseRenewalResult.Active);
            await runCts.CancelAsync();
            await execution.Bounded();
        }
    }

    [Fact]
    public async Task should_keep_the_job_running_when_a_renewal_fails_while_the_last_confirmed_lease_is_safe()
    {
        // given: renewals 100 s apart on a 300 s lease; the first one inside the run fails, as a dropped connection does
        var run = _StartRenewingJob(call => call == 2 ? throw new IOException("connection dropped") : _Confirmed);
        await run.WaitUntilRunningAsync();

        // when
        await run.AdvanceToNextRenewalAsync();

        // then: the failure at 100 s leaves 200 s of lease, so the job still runs and the next renewal confirms it
        run.Execution.IsCompleted.Should().BeFalse();
        run.Token.IsCancellationRequested.Should().BeFalse();
        await run.AdvanceToNextRenewalAsync();
        run.Token.IsCancellationRequested.Should().BeFalse();

        run.Finish.SetResult();
        await run.Execution.Bounded();
        run.Sut.Context.LeaseLost.Should().BeFalse();
        run.Sut.Context.Status.Should().Be(JobStatus.DueDone);
    }

    [Fact]
    public async Task should_measure_the_lease_from_the_last_confirmed_renewal_when_renewals_fail_again()
    {
        // given: calls 2 and 4 fail; call 3 between them confirms the lease again
        var run = _StartRenewingJob(call => call is 2 or 4 ? throw new IOException("connection dropped") : _Confirmed);
        await run.WaitUntilRunningAsync();

        // when: 100 s fails, 200 s confirms, 300 s fails
        await run.AdvanceToNextRenewalAsync();
        await run.AdvanceToNextRenewalAsync();
        await run.AdvanceToNextRenewalAsync();

        // then: the second failure is one interval after a confirmation, not three after the start
        run.Token.IsCancellationRequested.Should().BeFalse();
        run.Finish.SetResult();
        await run.Execution.Bounded();
        run.Sut.Context.LeaseLost.Should().BeFalse();
    }

    [Fact]
    public async Task should_cancel_the_job_before_the_lease_can_lapse_when_every_renewal_fails()
    {
        // given
        var run = _StartRenewingJob(call => call > 1 ? throw new IOException("store unreachable") : _Confirmed);
        await run.WaitUntilRunningAsync();
        await run.AdvanceToNextRenewalAsync();
        run.Token.IsCancellationRequested.Should().BeFalse();

        // when: the failure at 200 s, after which the next renewal would come as the 300 s lease lapses
        run.Clock.Advance(run.RenewalInterval);

        // then
        await run.Execution.Bounded();
        run.Clock.GetElapsedTime(run.StartedAt).Should().BeLessThan(run.LeaseDuration);
        run.Token.IsCancellationRequested.Should().BeTrue();
        run.Sut.Context.LeaseLossReason.Should().Be(JobsLeaseLossReason.RenewalFailed);
        run.RenewalCalls.Should().Be(3);
        await run.Sut.Manager.DidNotReceiveWithAnyArgs().UpdateTickerAsync(default!, AbortToken);
    }

    [Fact]
    public async Task should_cancel_the_job_when_the_store_reports_the_lease_lost_after_a_failed_renewal()
    {
        // given
        var run = _StartRenewingJob(call =>
            call switch
            {
                2 => throw new IOException("connection dropped"),
                3 => Task.FromResult(JobLeaseRenewalResult.Lost),
                _ => _Confirmed,
            }
        );
        await run.WaitUntilRunningAsync();
        await run.AdvanceToNextRenewalAsync();

        // when
        run.Clock.Advance(run.RenewalInterval);

        // then
        await run.Execution.Bounded();
        run.Sut.Context.LeaseLossReason.Should().Be(JobsLeaseLossReason.RenewalUnmatched);
    }

    [Fact]
    public async Task should_cancel_the_job_at_once_when_a_renewal_is_cancelled_by_the_store()
    {
        // given: a renewal the store gave up on is one that did not complete in time, not one that failed
        var run = _StartRenewingJob(call => call == 2 ? throw new OperationCanceledException("timed out") : _Confirmed);
        await run.WaitUntilRunningAsync();

        // when
        run.Clock.Advance(run.RenewalInterval);

        // then
        await run.Execution.Bounded();
        run.Sut.Context.LeaseLossReason.Should().Be(JobsLeaseLossReason.RenewalTimedOut);
        run.RenewalCalls.Should().Be(2);
    }

    [Fact]
    public async Task should_stop_waiting_for_a_silent_store_before_the_lease_lapses_when_the_last_renewal_failed()
    {
        // given: the error leaves 100 ms of lease at the next attempt, and that attempt never gets an answer. The answer
        // is awaited on the system clock, so a wait of a whole 100 s interval would run past the limit of Bounded.
        var silent = new TaskCompletionSource<JobLeaseRenewalResult>();
        var run = _StartRenewingJob(
            call =>
                call switch
                {
                    2 => throw new IOException("connection dropped"),
                    3 => silent.Task,
                    _ => _Confirmed,
                },
            leaseDuration: TimeSpan.FromSeconds(200.1)
        );
        await run.WaitUntilRunningAsync();
        await run.AdvanceToNextRenewalAsync();
        run.Token.IsCancellationRequested.Should().BeFalse();

        // when
        run.Clock.Advance(run.RenewalInterval);

        // then
        await run.Execution.Bounded();
        run.Sut.Context.LeaseLossReason.Should().Be(JobsLeaseLossReason.RenewalTimedOut);
        silent.SetResult(JobLeaseRenewalResult.Active);
    }

    [Fact]
    public async Task should_warn_once_per_window_when_renewals_fail_while_the_lease_is_safe()
    {
        // given: renewals 20 s apart, so two failures fall inside the one-minute window
        var logger = new CapturingLogger<JobsExecutionTaskHandler>();
        var run = _StartRenewingJob(
            call => call is 2 or 3 ? throw new IOException("connection dropped") : _Confirmed,
            leaseDuration: TimeSpan.FromSeconds(100),
            renewalInterval: TimeSpan.FromSeconds(20),
            logger: logger
        );
        await run.WaitUntilRunningAsync();

        // when
        await run.AdvanceToNextRenewalAsync();
        await run.AdvanceToNextRenewalAsync();
        run.Finish.SetResult();
        await run.Execution.Bounded();

        // then
        logger.Entries.Count(x => x.EventId == 3141 && x.Level == LogLevel.Warning).Should().Be(1);
        logger.Entries.Count(x => x.EventId == 3142 && x.Level == LogLevel.Debug).Should().Be(1);
    }

    private static readonly Task<JobLeaseRenewalResult> _Confirmed = Task.FromResult(JobLeaseRenewalResult.Active);

    // A job that runs until its token is cancelled or the test finishes it, on a clock only the test moves. The first
    // renewal call is the check before the handler starts.
    private RenewingJob _StartRenewingJob(
        Func<int, Task<JobLeaseRenewalResult>> answer,
        TimeSpan? leaseDuration = null,
        TimeSpan? renewalInterval = null,
        ILogger<JobsExecutionTaskHandler>? logger = null
    )
    {
        var run = new RenewingJob
        {
            LeaseDuration = leaseDuration ?? TimeSpan.FromSeconds(300),
            RenewalInterval = renewalInterval ?? TimeSpan.FromSeconds(100),
        };
        run.Sut = _CreateFixture(
            [TimeSpan.Zero],
            retries: 0,
            schedulerOptions: new SchedulerOptionsBuilder
            {
                LeaseDuration = run.LeaseDuration,
                LeaseRenewalInterval = run.RenewalInterval,
            },
            timeProvider: run.Clock,
            logger: logger,
            functionName: "LongJob",
            cachedDelegate: async (_, _, token) =>
            {
                run.Token = token;
                run.Started.TrySetResult();
                await run.Finish.Task.WaitAsync(token);

                return Result.Success;
            }
        );
        run.Sut.Manager.RenewLeaseAsync(default!, AbortToken).ReturnsForAnyArgs(_ => answer(++run.RenewalCalls));
        run.StartedAt = run.Clock.GetTimestamp();
        run.Execution = run.Sut.Handler.ExecuteTaskAsync(run.Sut.Context, isDue: true, cancellationToken: AbortToken);

        return run;
    }

    private sealed class RenewingJob
    {
        public required TimeSpan LeaseDuration { get; init; }

        public required TimeSpan RenewalInterval { get; init; }

        public TimerSignalingFakeTimeProvider Clock { get; } = new();

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Fixture Sut { get; set; } = null!;

        public Task Execution { get; set; } = null!;

        public long StartedAt { get; set; }

        public CancellationToken Token { get; set; }

        public int RenewalCalls { get; set; }

        // The first renewal is only due once the loop has armed its wait, which it does beside the handler.
        public async Task WaitUntilRunningAsync()
        {
            await Started.Task.Bounded();
            await Clock.WhenTimerCreated(RenewalInterval).Bounded();
        }

        // Moves one cadence, then waits until the loop either arms the wait for the renewal after this one or gives up.
        public async Task AdvanceToNextRenewalAsync()
        {
            var nextWait = Clock.WatchForTimer(RenewalInterval);
            Clock.Advance(RenewalInterval);
            await Task.WhenAny(nextWait, Execution).Bounded();
        }
    }

    [Fact]
    public async Task execute_task_async_does_not_terminalize_when_delegate_ignores_lease_loss_cancellation()
    {
        var sut = _CreateFixture(
            [],
            retries: 0,
            schedulerOptions: new SchedulerOptionsBuilder
            {
                LeaseDuration = TimeSpan.FromMinutes(5),
                LeaseRenewalInterval = TimeSpan.FromMilliseconds(20),
            },
            functionName: "CancellationIgnoringJob",
            cachedDelegate: static async (_, _, attemptToken) =>
            {
                // Lease loss is flagged before the attempt token is cancelled; the job then carries on as if the
                // cancellation had not happened.
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, attemptToken);
                }
                catch (OperationCanceledException)
                {
                    // Ignored on purpose: this is the job that ignores cancellation.
                }

                return Result.Success;
            }
        );
        var renewalCalls = 0;
        sut.Manager.RenewLeaseAsync(default!, AbortToken)
            .ReturnsForAnyArgs(_ =>
                Task.FromResult(
                    Interlocked.Increment(ref renewalCalls) == 1
                        ? JobLeaseRenewalResult.Active
                        : JobLeaseRenewalResult.Lost
                )
            );

        await sut.Handler.ExecuteTaskAsync(sut.Context, isDue: true, cancellationToken: AbortToken);

        sut.Context.LeaseLost.Should().BeTrue();
        sut.Context.Status.Should().Be(JobStatus.InProgress);
        await sut.Manager.DidNotReceiveWithAnyArgs().UpdateTickerAsync(default!, AbortToken);
    }

    [Fact]
    public async Task execute_task_async_does_not_invoke_delegate_when_start_lease_check_loses_ownership()
    {
        var logger = new CapturingLogger<JobsExecutionTaskHandler>();
        var invoked = false;
        var sut = _CreateFixture(
            [TimeSpan.Zero],
            retries: 0,
            logger: logger,
            functionName: "LostBeforeStart",
            cachedDelegate: (_, _, _) =>
            {
                invoked = true;
                return Task.FromResult(Result.Success);
            }
        );
        sut.Manager.RenewLeaseAsync(default!, AbortToken)
            .ReturnsForAnyArgs(Task.FromResult(JobLeaseRenewalResult.Lost));

        await sut.Handler.ExecuteTaskAsync(sut.Context, isDue: true, cancellationToken: AbortToken);

        invoked.Should().BeFalse();
        sut.Context.LeaseLost.Should().BeTrue();
        sut.Context.Status.Should().Be(JobStatus.InProgress);
        logger.Entries.Should().Contain(e => e.EventId == 3105);
        await sut.Manager.DidNotReceiveWithAnyArgs().UpdateTickerAsync(default!, AbortToken);
    }

    [Fact]
    public async Task execute_task_async_does_not_run_or_fail_the_row_when_membership_is_unknown_and_the_release_fails()
    {
        // With no identity to write under, a failed hand-back leaves the row for reclaim instead of failing it.
        var writes = new List<JobStatus>();
        var invoked = false;
        var sut = _CreateFixture(
            [TimeSpan.Zero],
            retries: 0,
            ownerIdentity: Substitute.For<IJobsOwnerIdentity>(),
            type: JobType.TimeJob,
            status: JobStatus.Queued,
            functionName: "UnknownMembership",
            cachedDelegate: (_, _, _) =>
            {
                invoked = true;
                return Task.FromResult(Result.Success);
            }
        );
        sut.Context.ClaimOwner = "node-a@1";
        sut.Manager.ReleaseInProgressAsync(default!, AbortToken)
            .ReturnsForAnyArgs(Task.FromException<JobStatus?>(new TimeoutException("store unreachable")));
        sut.Manager.UpdateTickerAsync(
                Arg.Do<JobExecutionState>(state => writes.Add(state.Status)),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(1));

        var execute = () => sut.Handler.ExecuteTaskAsync(sut.Context, isDue: false, cancellationToken: AbortToken);

        await execute.Should().NotThrowAsync();
        invoked.Should().BeFalse();
        sut.Context.Status.Should().Be(JobStatus.InProgress);
        writes.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task execute_task_async_leaves_the_row_running_when_the_retry_count_write_is_lost(bool writeThrows)
    {
        // A retry count that did not reach the store means this node can no longer vouch for the row: the run stops
        // as lease loss and the row stays non-terminal for reclaim, never Failed.
        var writes = new List<JobStatus>();
        var sut = _CreateFixture([TimeSpan.Zero], retries: 1);
        sut.Manager.UpdateTickerAsync(default!, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                var state = call.Arg<JobExecutionState>();
                if (state.Status == JobStatus.InProgress && state.RetryCount == 1)
                {
                    return writeThrows
                        ? Task.FromException<int>(new TimeoutException("store unreachable"))
                        : Task.FromResult(0);
                }

                writes.Add(state.Status);
                return Task.FromResult(1);
            });

        await sut.Handler.ExecuteTaskAsync(sut.Context, isDue: true, cancellationToken: AbortToken);

        sut.Attempts.Should().ContainSingle();
        sut.Context.LeaseLost.Should().BeTrue();
        sut.Context.Status.Should().Be(JobStatus.InProgress);
        writes.Should().NotContain(JobStatus.Failed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task execute_task_async_runs_no_exception_or_cancellation_callback_when_terminal_write_is_fenced(
        bool cancelledPath
    )
    {
        var exceptionHandler = Substitute.For<Headless.Jobs.IJobExceptionHandler>();
        var sut = _CreateFixture(
            [],
            retries: 0,
            configureServices: services => services.AddSingleton(exceptionHandler),
            type: cancelledPath ? JobType.TimeJob : JobType.CronJobOccurrence,
            cachedDelegate: cancelledPath
                ? static async (_, _, token) =>
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);

                    return Result.Success;
                }
                : null
        );
        if (cancelledPath)
        {
            sut.Manager.RenewLeaseAsync(default!, AbortToken)
                .ReturnsForAnyArgs(Task.FromResult(JobLeaseRenewalResult.Cancelled));
            sut.Manager.UpdateTickerAsync(default!, AbortToken).ReturnsForAnyArgs(Task.FromResult(0));
        }
        else
        {
            sut.Manager.UpdateTickerAsync(default!, AbortToken)
                .ReturnsForAnyArgs(call =>
                    Task.FromResult(call.Arg<JobExecutionState>().Status == JobStatus.Failed ? 0 : 1)
                );
        }

        await sut.Handler.ExecuteTaskAsync(sut.Context, isDue: !cancelledPath, cancellationToken: AbortToken);

        if (cancelledPath)
        {
            sut.Context.Status.Should().Be(JobStatus.Cancelled);
        }

        sut.Context.LeaseLost.Should().BeTrue();
        exceptionHandler.ReceivedCalls().Should().BeEmpty("a peer owns the row, so its outcome is not this run's");
    }

    [Fact]
    public async Task execute_task_async_logs_reconciliation_when_a_successful_completion_write_is_fenced()
    {
        // #462: a job that completes successfully but whose completion write matches 0 rows (the row was reclaimed/
        // terminalized by a sweep after a stall) must log a reconciliation warning so operators don't treat the
        // recorded failure as real and re-trigger.
        var logger = new CapturingLogger<JobsExecutionTaskHandler>();
        var sut = _CreateFixture(
            [TimeSpan.Zero],
            retries: 0,
            logger: logger,
            functionName: "QuickJob",
            cachedDelegate: static (_, _, _) => Task.FromResult(Result.Success)
        );
        // The completion write is fenced out (0 rows) — the row was already terminalized by a sweep.
        sut.Manager.UpdateTickerAsync(default!, AbortToken).ReturnsForAnyArgs(Task.FromResult(0));

        await sut.Handler.ExecuteTaskAsync(sut.Context, isDue: true, cancellationToken: AbortToken);

        sut.Context.Status.Should().Be(JobStatus.DueDone); // local outcome is success...
        logger.Entries.Should().Contain(e => e.EventId == 3104); // ...but the fenced write is flagged for reconcile
    }

    // Minimal in-memory ILogger that records emitted entries so tests can assert a specific [LoggerMessage] fired.
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, int EventId, string Message)> Entries { get; } = [];

        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => Entries.Add((logLevel, eventId.Id, formatter(state, exception)));

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose() { }
        }
    }

    private sealed record Attempt(DateTimeOffset Timestamp, int RetryCount);

    private sealed record Fixture(
        JobsExecutionTaskHandler Handler,
        JobExecutionState Context,
        IInternalJobManager Manager,
        List<Attempt> Attempts
    );

    private (Fixture Fixture, FakeTimeProvider TimeProvider) _CreatePeriodicCancellationFixture(
        int retries = 0,
        JobsRetryOptions? retryOptions = null,
        bool stubCancellationSequence = true
    )
    {
        var timeProvider = new FakeTimeProvider();
        var fixture = _CreateFixture(
            [TimeSpan.Zero],
            retries: retries,
            retryOptions: retryOptions,
            schedulerOptions: new SchedulerOptionsBuilder
            {
                LeaseDuration = TimeSpan.FromMinutes(1),
                LeaseRenewalInterval = TimeSpan.FromSeconds(10),
                CancellationObservationInterval = TimeSpan.FromSeconds(2),
            },
            timeProvider: timeProvider,
            type: JobType.TimeJob
        );

        if (stubCancellationSequence)
        {
            fixture
                .Manager.IsTimeJobCancellationRequestedAsync(fixture.Context.JobId, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<bool?>(true));
        }

        return (fixture, timeProvider);
    }

    private Fixture _CreateFixture(
        TimeSpan[]? retryDelays = null,
        int retries = 0,
        int? succeedOnRetryCount = null,
        JobsRetryOptions? retryOptions = null,
        Func<Exception>? exceptionFactory = null,
        Action<IServiceCollection>? configureServices = null,
        SchedulerOptionsBuilder? schedulerOptions = null,
        JobFunctionRegistry? functionRegistry = null,
        TimeProvider? timeProvider = null,
        ILogger<JobsExecutionTaskHandler>? logger = null,
        IJobsOwnerIdentity? ownerIdentity = null,
        JobType type = JobType.CronJobOccurrence,
        JobStatus status = JobStatus.Idle,
        string functionName = "TestFunction",
        JobFunctionDelegate? cachedDelegate = null
    )
    {
        var services = new ServiceCollection();
        var internalManager = Substitute.For<IInternalJobManager>();
        var instrumentation = Substitute.For<IJobsInstrumentation>();
        internalManager
            .IsTimeJobCancellationRequestedAsync(default, AbortToken)
            .ReturnsForAnyArgs(Task.FromResult<bool?>(false));

        // The renewal loop cancels the job when RenewLeaseAsync returns 0 (lease lost). NSubstitute defaults a
        // Task<int> to 0, so without this stub every retry test is one renewal interval away from a spurious
        // cancel-on-loss. Return 1 ("lease held") so these tests exercise retry timing, not lease loss.
        internalManager
            .RenewLeaseAsync(default!, AbortToken)
            .ReturnsForAnyArgs(Task.FromResult(JobLeaseRenewalResult.Active));
        internalManager.UpdateTickerAsync(default!, AbortToken).ReturnsForAnyArgs(Task.FromResult(1));

        services.AddSingleton(internalManager);
        services.AddSingleton(instrumentation);
        configureServices?.Invoke(services);
        var serviceProvider = services.BuildServiceProvider();
        _serviceProviders.Add(serviceProvider);

        var effectiveTimeProvider = timeProvider ?? TimeProvider.System;
        var effectiveRegistry = functionRegistry ?? _EmptyRegistry;
        var handler = new JobsExecutionTaskHandler(
            serviceProvider,
            effectiveTimeProvider,
            instrumentation,
            internalManager,
            effectiveRegistry,
            new JobsExecutionCancellationRegistry(),
            schedulerOptions ?? new SchedulerOptionsBuilder(),
            logger ?? NullLogger<JobsExecutionTaskHandler>.Instance,
            new JobsFunctionTagBound(effectiveRegistry),
            retryOptions: retryOptions,
            ownerIdentity: ownerIdentity
        );

        var attempts = new List<Attempt>();
        var context = new JobExecutionState
        {
            JobId = Guid.NewGuid(),
            FunctionName = functionName,
            Type = type,
            ScheduledAt = _BaseUtc,
            RetryDelays = retryDelays ?? [TimeSpan.Zero],
            Retries = retries,
            RetryCount = 0,
            Status = status,
            CachedDelegate = cachedDelegate
                ?? (
                    (_, tctx, _) =>
                    {
                        attempts.Add(new Attempt(effectiveTimeProvider.GetUtcNow(), tctx.RetryCount));

                        if (succeedOnRetryCount.HasValue && tctx.RetryCount >= succeedOnRetryCount.Value)
                        {
                            return Task.FromResult(Result.Success);
                        }

                        throw exceptionFactory?.Invoke() ?? new InvalidOperationException("Fail for retry test");
                    }
                ),
        };

        return new Fixture(handler, context, internalManager, attempts);
    }

    private static JobsRetryOptions _ExhaustionRecordingOptions(List<JobExhaustedContext> exhausted)
    {
        return new JobsRetryOptions
        {
            OnExhausted = (context, _) =>
            {
                exhausted.Add(context);
                return Task.CompletedTask;
            },
        };
    }

    private static JobFunctionRegistry _RegistryWith(string functionName, FailurePolicyDefinition policy)
    {
        return _EmptyRegistry with
        {
            FailurePolicies = new Dictionary<string, FailurePolicyDefinition>(StringComparer.Ordinal)
            {
                [functionName] = policy,
            }.ToFrozenDictionary(StringComparer.Ordinal),
        };
    }

    private sealed class RetryScopeMarker;

    // A scoped service that flushes on dispose, as a unit of work can, and whose flush fails.
    private sealed class ThrowingOnDisposeService : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => throw new InvalidOperationException("flush on dispose failed");
    }
}
