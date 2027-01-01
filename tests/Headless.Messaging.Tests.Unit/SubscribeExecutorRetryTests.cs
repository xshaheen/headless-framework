// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using Headless.Fencing;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Retry;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Tests.Helpers;

#pragma warning disable MA0015 // Specify the parameter name in ArgumentException
namespace Tests;

public sealed class SubscribeExecutorRetryTests : TestBase
{
    private static readonly IServiceProvider _EmptyScope = new ServiceCollection().BuildServiceProvider();

    private static readonly Task<ConsumerExecutedResult> _OkResult = Task.FromResult(
        new ConsumerExecutedResult(null, null, "id", null, null)
    );

    [Theory]
    [InlineData(true, MessageContentWrite.Preserve)]
    [InlineData(false, MessageContentWrite.Refresh)]
    public async Task should_refresh_stored_content_only_when_execution_instance_changes(
        bool sameHost,
        MessageContentWrite expectedWrite
    )
    {
        await using var harness = new SubscribeExecutorHarness();
        var message = _CreateMediumMessage();
        message.Origin.Headers[Headers.ExecutionInstanceId] = sameHost
            ? HostIdentity.GetInstanceHostname()
            : "previous-host";

        var result = await harness.ExecuteAsync(message);

        result.Succeeded.Should().BeTrue();
        message.Origin.GetExecutionInstanceId().Should().Be(HostIdentity.GetInstanceHostname());
        await _AssertReceiveRetryStateAsync(harness.Storage, message, StatusName.Succeeded, expectedWrite);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_notify_state_observers_only_when_success_write_lands(bool writeLanded)
    {
        var observer = Substitute.For<IMessageStateObserver>();
        await using var harness = new SubscribeExecutorHarness(
            observer: observer,
            acceptWrite: writeLanded ? null : write => write.Status != StatusName.Succeeded
        );
        var message = _CreateMediumMessage();

        await harness.ExecuteAsync(message);

        if (writeLanded)
        {
            observer.Received(1).OnStateWritten(MessageType.Subscribe, message, StatusName.Succeeded, true);
        }
        else
        {
            observer.DidNotReceiveWithAnyArgs().OnStateWritten(default, default!, default, default);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_notify_state_observers_only_after_transactional_inbox_commit_succeeds(bool commitSucceeds)
    {
        var observer = Substitute.For<IMessageStateObserver>();
        var message = _CreateTransactionalInboxMessage();
        var observedBeforeCommit = false;
        var runner = commitSucceeds
            ? _CreateInboxRunner(afterHandler: _ => observedBeforeCommit = observer.ReceivedCalls().Any())
            : _ThrowingRunner(() =>
                new UncommittedInboxCommitException(message.StorageId, new InvalidOperationException("boom"))
            );
        await using var harness = new SubscribeExecutorHarness(observer: observer, inboxRunner: runner);

        var result = await harness.ExecuteAsync(message);

        result.Succeeded.Should().Be(commitSucceeds);
        if (commitSucceeds)
        {
            observedBeforeCommit.Should().BeFalse();
            observer.Received(1).OnStateWritten(MessageType.Subscribe, message, StatusName.Succeeded, true);
        }
        else
        {
            observer
                .DidNotReceive()
                .OnStateWritten(MessageType.Subscribe, message, StatusName.Succeeded, Arg.Any<bool>());
            observer.Received().OnStateWritten(MessageType.Subscribe, message, StatusName.Failed, Arg.Any<bool>());
        }
    }

    [Fact]
    public async Task should_retry_release_lease_and_record_commit_exception_when_transactional_commit_rolls_back()
    {
        // given: a definite commit rollback on every attempt under 1 immediate + 1 delayed retry
        var commitException = new TimeoutException("commit serialization conflict");
        var circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        var runner = _ThrowingRunner(() => new UncommittedInboxCommitException(Guid.NewGuid(), commitException));
        await using var harness = new SubscribeExecutorHarness(circuitBreaker: circuitBreaker, inboxRunner: runner);
        var message = _CreateTransactionalInboxMessage();
        message.Lease = new Headless.Fencing.RowLeaseSnapshot(
            Generation: 1,
            Headless.Fencing.RowLeaseState.Active,
            new DateTimeOffset(2026, 6, 1, 0, 5, 0, TimeSpan.Zero),
            Holder: "node-a",
            TakeoverCount: 0
        );

        // when: first dispatch runs initial + 1 immediate retry, then schedules delayed retry with lease released
        var result = await harness.ExecuteAsync(message, _Policy(immediate: 1, delayed: 1));

        // then: both inline attempts ran, lease was released on the delayed-retry write, real commit exception was
        // recorded (never overwritten by crash recovery), and the circuit breaker observed the real commit exception
        result.Succeeded.Should().BeFalse();
        harness.Writes.Should().HaveCount(2);
        harness.Writes[0].Should().Match<StateWrite>(write => write.Status == StatusName.Scheduled && write.KeepLease);
        harness
            .Writes[1]
            .Should()
            .Match<StateWrite>(write =>
                write.Status == StatusName.Failed
                && !write.KeepLease
                && write.Delay != null
                && !write.Delay.Value.KeepsLaterDue
            );
        message.Retries.Should().Be(1);
        message.InlineAttempts.Should().Be(0);
        message.ExceptionInfo.Should().Contain("commit serialization conflict");
        await circuitBreaker
            .Received(2)
            .ReportFailureAsync(
                Arg.Any<string>(),
                Arg.Any<long>(),
                Arg.Is<Exception>(ex => ReferenceEquals(ex, commitException)),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_apply_fail_rules_and_terminate_with_commit_exception_when_transactional_commit_rolls_back()
    {
        // given: a fail rule matching the real commit exception
        var commitException = new InvalidOperationException("deferred unique violation");
        var policy = new FailurePolicyBuilder()
            .Immediate(2)
            .Delayed(3, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10))
            .FailOn<InvalidOperationException>()
            .Build();
        var runner = _ThrowingRunner(() => new UncommittedInboxCommitException(Guid.NewGuid(), commitException));
        await using var harness = new SubscribeExecutorHarness(inboxRunner: runner);
        var message = _CreateTransactionalInboxMessage();

        // when
        var result = await harness.ExecuteAsync(message, policy);

        // then: terminated immediately without retrying, lease released, and OnTerminal sees the real commit exception
        result.Succeeded.Should().BeFalse();
        var write = harness.AssertSingleTerminalWrite();
        write.KeepLease.Should().BeFalse();
        message.Retries.Should().Be(0);
        message.ExceptionInfo.Should().Contain("deferred unique violation");
        harness.Exhausted.Should().ContainSingle().Which.Exception.Should().BeSameAs(commitException);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_write_nothing_and_release_probe_when_inbox_commit_is_stale_or_indeterminate(
        bool indeterminate
    )
    {
        var circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        var runner = _ThrowingRunner(() =>
            indeterminate
                ? new IndeterminateInboxCommitException(
                    Guid.NewGuid(),
                    new TimeoutException("commit"),
                    new TimeoutException("rollback")
                )
                : new StaleInboxAttemptException(Guid.NewGuid())
        );
        await using var harness = new SubscribeExecutorHarness(circuitBreaker: circuitBreaker, inboxRunner: runner);
        var message = _CreateTransactionalInboxMessage();

        var result = await harness.ExecuteAsync(message, _Policy(immediate: 2, delayed: 2));

        result.Succeeded.Should().BeFalse();
        harness.Writes.Should().BeEmpty();
        harness.Exhausted.Should().BeEmpty();
        circuitBreaker.Received(1).ReleaseHalfOpenProbe(Arg.Any<string>(), message.ProbeEpoch);
        await circuitBreaker.DidNotReceiveWithAnyArgs().ReportFailureAsync(default!, default, default!, AbortToken);
    }

    [Fact]
    public async Task success_after_a_failed_attempt_rewrites_the_content_that_recorded_the_failure()
    {
        var options = new MessagingOptions
        {
            RetryPolicy = { RetryStrategy = TestRetryStrategies.FixedDelay(1, TimeSpan.Zero) },
        };
        await using var harness = new SubscribeExecutorHarness(options: options, invoke: attempt =>
            attempt == 1 ? Task.FromException<ConsumerExecutedResult>(new InvalidOperationException("boom")) : _OkResult
        );
        var message = _CreateMediumMessage();
        message.Origin.Headers[Headers.ExecutionInstanceId] = HostIdentity.GetInstanceHostname();

        var result = await harness.ExecuteAsync(message);

        result.Succeeded.Should().BeTrue();
        message.Origin.Headers.Should().ContainKey(Headers.Exception);
        await _AssertReceiveRetryStateAsync(
            harness.Storage,
            message,
            StatusName.Succeeded,
            MessageContentWrite.Refresh
        );
    }

    [Fact]
    public async Task persisted_inbox_retry_should_resolve_by_inbox_key_not_by_the_identity_header()
    {
        await using var harness = new SubscribeExecutorHarness(
            options: new MessagingOptions { MinimumInboxGuarantee = InboxGuarantee.Durable }
        );
        var message = _CreateTransactionalInboxMessage(contractVersion: "1");
        message.Origin.Headers[Headers.ConsumerIdentity] = "obsolete.consumer";

        var result = await harness.ExecuteAsync(message, omitDescriptor: true);

        result.Succeeded.Should().BeTrue();
        await harness
            .Invoker.Received(1)
            .InvokeAsync(
                Arg.Is<ConsumerContext>(context =>
                    context.ConsumerDescriptor.ConsumerIdentity == CancellationExecutorTestConsumer.Identity
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task transactional_inbox_should_share_attempt_scope_with_runner_and_invoker()
    {
        var runner = _CreateInboxRunner();
        IServiceProvider? runnerServices = null;
        await using var harness = new SubscribeExecutorHarness(inboxRunnerFactory: services =>
        {
            runnerServices = services;
            return runner;
        });
        var message = _CreateTransactionalInboxMessage();

        var result = await harness.ExecuteAsync(message);

        result.Succeeded.Should().BeTrue();
        await runner
            .Received(1)
            .ExecuteAsync(message, Arg.Any<Func<IUnitOfWork, CancellationToken, Task>>(), Arg.Any<CancellationToken>());
        await harness
            .Invoker.Received(1)
            .InvokeInScopeAsync(
                Arg.Any<ConsumerContext>(),
                Arg.Is<IServiceProvider>(services =>
                    ReferenceEquals(services, runnerServices) && !ReferenceEquals(services, harness.DispatchServices)
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task stale_transactional_inbox_fence_should_wait_for_recovery_without_inline_reentry()
    {
        var message = _CreateTransactionalInboxMessage();
        var runner = _ThrowingRunner(() => new StaleInboxAttemptException(message.StorageId));
        await using var harness = new SubscribeExecutorHarness(inboxRunner: runner);

        var result = await harness.ExecuteAsync(message);

        result.Succeeded.Should().BeFalse();
        await runner
            .Received(1)
            .ExecuteAsync(message, Arg.Any<Func<IUnitOfWork, CancellationToken, Task>>(), Arg.Any<CancellationToken>());
        await harness.Invoker.DidNotReceiveWithAnyArgs().InvokeAsync(default!, AbortToken);
    }

    // ─── Additive failure-policy budget ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task should_invoke_handler_one_plus_immediate_plus_delayed_times_before_the_row_is_terminal()
    {
        // 2 immediate and 3 delayed retries: 1 + 2 + 3 = 6 attempts, never (2 + 1) × (3 + 1).
        await using var harness = new SubscribeExecutorHarness(throwException: new TimeoutException("boom"));

        var dispatches = await harness.DispatchUntilTerminalAsync(_CreateMediumMessage(), _Policy(2, 3));

        harness.Invocations.Should().Be(6);
        dispatches.Should().Be(4, "the first dispatch plus one pickup per delayed retry");
        harness.Writes.Count(_IsTerminal).Should().Be(1);
        harness.Writes[^1].Should().Match<StateWrite>(write => _IsTerminal(write) && write.OriginalRetries == 3);
        harness.Exhausted.Should().ContainSingle();
    }

    [Fact]
    public async Task should_run_immediate_retries_in_one_dispatch_without_scheduling_a_delay_between_them()
    {
        // The strategy configured for publishing would sleep 5 s per retry; consuming must ignore it.
        var options = new MessagingOptions
        {
            RetryPolicy =
            {
                RetryStrategy = TestRetryStrategies.FixedDelay(2, TimeSpan.FromSeconds(5)),
                InitialDispatchGrace = TimeSpan.FromSeconds(7),
            },
        };
        await using var harness = new SubscribeExecutorHarness(
            options: options,
            throwException: new TimeoutException("boom")
        );
        var message = _CreateMediumMessage();

        // Shorter than the 5 s delay, so an immediate retry that waited it out fails here.
        await Task.Run(() => harness.ExecuteAsync(message, _Policy(immediate: 2, delayed: 1)), AbortToken)
            .WaitAsync(TimeSpan.FromSeconds(4), AbortToken);

        harness.Invocations.Should().Be(3);
        harness.Writes.Should().HaveCount(3);
        harness
            .Writes.Take(2)
            .Should()
            .OnlyContain(write =>
                write.Status == StatusName.Scheduled
                && write.Delay != null
                && write.Delay.Value.KeepsLaterDue
                && write.Delay.Value.Delay == options.RetryPolicy.InitialDispatchGrace
            );
        harness
            .Writes[2]
            .Should()
            .Match<StateWrite>(write =>
                write.Status == StatusName.Failed
                && write.Delay != null
                && !write.Delay.Value.KeepsLaterDue
                && write.OriginalRetries == 0
            );
        message.Retries.Should().Be(1);
        message.InlineAttempts.Should().Be(0);
    }

    [Fact]
    public async Task should_schedule_each_delayed_retry_with_a_delay_growing_with_the_attempt_number_up_to_the_cap()
    {
        var initial = TimeSpan.FromSeconds(30);
        var cap = TimeSpan.FromSeconds(100);
        await using var harness = new SubscribeExecutorHarness(throwException: new TimeoutException("boom"));

        await harness.DispatchUntilTerminalAsync(_CreateMediumMessage(), _Policy(0, 4, initial, cap));

        harness.Invocations.Should().Be(5);
        var scheduled = harness.Writes.Where(write => write.Delay is { KeepsLaterDue: false }).ToList();
        scheduled.Should().HaveCount(4);
        for (var n = 1; n <= 4; n++)
        {
            var (lower, upper) = _JitterBand(initial, cap, n);
            scheduled[n - 1].Delay!.Value.Delay.Should().BeGreaterThanOrEqualTo(lower).And.BeLessThanOrEqualTo(upper);
            scheduled[n - 1].OriginalRetries.Should().Be(n - 1);
        }

        scheduled[1].Delay!.Value.Delay.Should().BeGreaterThan(scheduled[0].Delay!.Value.Delay);
        scheduled[2].Delay!.Value.Delay.Should().BeGreaterThan(scheduled[1].Delay!.Value.Delay);
        _IsTerminal(harness.Writes[^1]).Should().BeTrue();
    }

    [Fact]
    public async Task should_run_one_attempt_without_immediate_retries_on_a_delayed_pickup()
    {
        var initial = TimeSpan.FromSeconds(10);
        var cap = TimeSpan.FromMinutes(10);
        await using var harness = new SubscribeExecutorHarness(throwException: new TimeoutException("boom"));
        var message = _CreateMediumMessage();
        message.Retries = 1;

        await harness.ExecuteRetryAsync(message, new RetryExecutionState(), _Policy(2, 3, initial, cap));

        harness.Invocations.Should().Be(1);
        var write = harness.AssertSingleWrite();
        var (lower, upper) = _JitterBand(initial, cap, 2);
        write.Status.Should().Be(StatusName.Failed);
        write.Delay!.Value.KeepsLaterDue.Should().BeFalse();
        write.Delay!.Value.Delay.Should().BeGreaterThanOrEqualTo(lower).And.BeLessThanOrEqualTo(upper);
        message.Retries.Should().Be(2);
    }

    [Fact]
    public async Task should_give_a_row_exactly_at_its_budget_its_final_attempt()
    {
        await using var harness = new SubscribeExecutorHarness(throwException: new TimeoutException("boom"));
        var message = _CreateMediumMessage();
        message.Retries = 3;

        await harness.ExecuteAsync(message, _Policy(0, 3));

        harness.Invocations.Should().Be(1);
        harness.AssertSingleTerminalWrite();
        harness.Exhausted.Should().ContainSingle();
    }

    [Fact]
    public async Task should_claim_and_run_a_consumer_budget_larger_than_the_publish_cap()
    {
        var options = new MessagingOptions();
        options.RetryPolicy.MaxPersistedRetries.Should().BeLessThan(16);
        await using var harness = new SubscribeExecutorHarness(
            options: options,
            throwException: new TimeoutException("boom")
        );
        var message = _CreateMediumMessage();
        message.Retries = 16;

        await harness.ExecuteAsync(message, _Policy(0, 20));

        harness.Invocations.Should().Be(1);
        harness.AssertSingleWrite().Delay.Should().NotBeNull();
        message.Retries.Should().Be(17);
    }

    // ─── Terminal failures and OnTerminal ──────────────────────────────────────────────────────────

    [Fact]
    public async Task should_not_rerun_a_succeeded_handler_when_its_success_write_fails()
    {
        var circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        await using var harness = new SubscribeExecutorHarness(circuitBreaker: circuitBreaker, beforeWrite: write =>
        {
            if (write.Status == StatusName.Succeeded)
            {
                throw new TimeoutException("storage blip");
            }
        });

        var result = await harness.ExecuteAsync(
            policy: _Policy(2, 3, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10))
        );

        result.Succeeded.Should().BeFalse();
        harness.Invocations.Should().Be(1);
        harness.Writes.Should().BeEmpty("no retry or failure state is written for a handler that succeeded");
        harness.Exhausted.Should().BeEmpty();
        await circuitBreaker.DidNotReceiveWithAnyArgs().ReportFailureAsync(default!, default, default!, AbortToken);
    }

    [Theory]
    [InlineData("matched-type")]
    [InlineData("argument-exception")]
    [InlineData("throwing-rule")]
    public async Task should_fail_at_once_when_exception_is_permanent_or_fail_rule_matches(string scenario)
    {
        Exception fault = scenario switch
        {
            "matched-type" => new InvalidOperationException("declined"),
            "argument-exception" => new ArgumentException("invalid param"),
            _ => new TimeoutException("boom"),
        };
        var policy = scenario switch
        {
            "matched-type" => new FailurePolicyBuilder()
                .Immediate(2)
                .Delayed(3, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10))
                .FailOn<InvalidOperationException>()
                .Build(),
            "argument-exception" => _Policy(3, 5),
            _ => new FailurePolicyBuilder()
                .Immediate(2)
                .FailWhen(static _ => throw new InvalidOperationException("broken rule"))
                .Build(),
        };
        await using var harness = new SubscribeExecutorHarness(throwException: fault);
        var message = _CreateMediumMessage();

        var result = await harness.ExecuteAsync(message, policy);

        result.Succeeded.Should().BeFalse();
        harness.Invocations.Should().Be(1);
        harness.AssertSingleTerminalWrite();
        message.Retries.Should().Be(0, "a matched or permanent fail rule skips the remaining retries");
        harness.Exhausted.Should().ContainSingle();
        harness.Exhausted[0].Exception!.GetBaseException().Should().BeOfType(fault.GetType());
    }

    [Fact]
    public async Task should_cut_off_a_hung_on_terminal_callback_on_the_backoff_clock_while_the_app_clock_is_frozen()
    {
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hung = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new MessagingOptions
        {
            RetryPolicy =
            {
                OnTerminalTimeout = TimeSpan.FromMilliseconds(50),
                OnTerminal = (_, _) =>
                {
                    callbackEntered.TrySetResult();
                    return hung.Task;
                },
            },
        };
        await using var harness = new SubscribeExecutorHarness(
            options: options,
            throwException: new ArgumentException("invalid param"),
            timeProvider: new FakeTimeProvider()
        );

        try
        {
            var execute = harness.ExecuteAsync(policy: _Policy(3, 5));
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

            var result = await execute.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
            result.Succeeded.Should().BeFalse();
        }
        finally
        {
            hung.TrySetResult();
        }
    }

    [Fact]
    public async Task should_keep_a_terminal_failure_for_the_failed_retention_from_now_when_the_row_was_stored_long_ago()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var options = new MessagingOptions();
        await using var harness = new SubscribeExecutorHarness(
            options: options,
            throwException: new ArgumentException("invalid param"),
            timeProvider: clock
        );
        var message = _CreateMediumMessage();
        message.Added = clock.GetUtcNow().Add(-2 * options.FailedMessageRetention);

        await harness.ExecuteAsync(message, _Policy(3, 5));

        message.ExpiresAt.Should().Be(clock.GetUtcNow().Add(options.FailedMessageRetention));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_roll_back_and_fail_at_once_when_the_handler_returns_a_business_error(bool transactional)
    {
        var committed = false;
        await using var harness = new SubscribeExecutorHarness(
            invoke: static _ => _ReturnedAsync(Error.Conflict("order:closed", "The order is closed.")),
            inboxRunner: transactional ? _CreateInboxRunner(afterHandler: _ => committed = true) : null
        );
        var message = transactional ? _CreateTransactionalInboxMessage() : _CreateMediumMessage();

        var result = await harness.ExecuteAsync(message, _Policy(immediate: 3, delayed: 5));

        result.Succeeded.Should().BeFalse();
        committed.Should().BeFalse("the error must leave the transaction as a failure, or the inbox would commit it");
        harness.Invocations.Should().Be(1);
        harness.AssertSingleTerminalWrite();
        message.Retries.Should().Be(0);
        message.ExceptionInfo.Should().Contain("The order is closed.");
        harness.Exhausted.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_retry_a_returned_error_that_can_pass(bool rateLimited)
    {
        Error error = rateLimited ? Error.RateLimited(TimeSpan.FromSeconds(5)) : Error.Unavailable();
        await using var harness = new SubscribeExecutorHarness(invoke: attempt =>
            attempt == 1 ? _ReturnedAsync(error) : _OkResult
        );
        var message = _CreateMediumMessage();

        var result = await harness.ExecuteAsync(message, _Policy(immediate: 1, delayed: 0));

        result.Succeeded.Should().BeTrue();
        harness.Invocations.Should().Be(2);
        harness.Exhausted.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_persist_the_first_retry_for_the_wait_when_the_failure_asks_for_one(bool returned)
    {
        var wait = TimeSpan.FromSeconds(90);
        Error error = Error.RateLimited(wait);
        await using var harness = new SubscribeExecutorHarness(invoke: _ =>
            returned ? _ReturnedAsync(error) : throw error.ToException()
        );
        var message = _CreateMediumMessage();

        await harness.ExecuteAsync(message, _Policy(2, 3, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(15)));

        harness.Invocations.Should().Be(1, "an immediate retry would run before the wait ends");
        var write = harness.AssertSingleWrite();
        write.Status.Should().Be(StatusName.Failed);
        write.Delay.Should().Be(RetryDelay.Exactly(wait));
        message.Retries.Should().Be(1);
        message.InlineAttempts.Should().Be(0);
    }

    [Fact]
    public async Task should_fail_at_once_when_a_fail_rule_matches_a_returned_error_that_can_pass()
    {
        var policy = new FailurePolicyBuilder().Immediate(3).FailOn<UnavailableException>().Build();
        await using var harness = new SubscribeExecutorHarness(invoke: static _ => _ReturnedAsync(Error.Unavailable()));

        var result = await harness.ExecuteAsync(_CreateMediumMessage(), policy);

        result.Succeeded.Should().BeFalse();
        harness.Invocations.Should().Be(1);
        harness.AssertSingleTerminalWrite();
    }

    [Fact]
    public async Task should_show_fail_rules_the_handler_exception_unwrapped()
    {
        await using var harness = new SubscribeExecutorHarness(throwException: new TimeoutException("boom"));
        var seen = new List<Type>();
        var policy = new FailurePolicyBuilder()
            .FailWhen(exception =>
            {
                seen.Add(exception.GetType());
                return false;
            })
            .Build();

        await harness.ExecuteAsync(policy: policy);

        seen.Should().Equal(typeof(TimeoutException));
    }

    [Fact]
    public async Task should_ignore_the_publish_retry_strategy_when_consuming()
    {
        var options = new MessagingOptions
        {
            RetryPolicy = { RetryStrategy = TestRetryStrategies.ZeroDelay(5), MaxPersistedRetries = 5 },
        };
        await using var harness = new SubscribeExecutorHarness(
            options: options,
            throwException: new TimeoutException("boom")
        );

        await harness.ExecuteAsync(policy: FailurePolicyDefinition.None);

        harness.Invocations.Should().Be(1);
        harness.AssertSingleTerminalWrite();
    }

    [Fact]
    public async Task should_schedule_a_delayed_retry_when_max_persisted_retries_is_zero_and_the_consumer_policy_allows_one()
    {
        await using var harness = new SubscribeExecutorHarness(
            options: new MessagingOptions { RetryPolicy = { MaxPersistedRetries = 0 } },
            throwException: new TimeoutException("boom")
        );

        await harness.ExecuteAsync(policy: _Policy(0, 1));

        harness.Invocations.Should().Be(1);
        harness
            .AssertSingleWrite()
            .Should()
            .Match<StateWrite>(write => write.Status == StatusName.Failed && write.Delay != null);
        harness.Exhausted.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_treat_deserialization_exception_as_terminal_and_fire_on_terminal_once(bool wrapped)
    {
        Exception fault = wrapped
            ? new SubscriberExecutionFailedException(
                "Invocation failed",
                new MessageDeserializationException("Corrupted element")
            )
            : new MessageDeserializationException("Stage B payload deserialization failed");
        await using var harness = new SubscribeExecutorHarness(throwException: fault);
        var message = _CreateMediumMessage();

        var result = await harness.ExecuteAsync(message, _Policy(5, 5));

        result.Succeeded.Should().BeFalse();
        harness.Invocations.Should().Be(1);
        message.Retries.Should().Be(0);
        var write = harness.AssertSingleTerminalWrite();
        write.KeepLease.Should().BeFalse();
        harness.Exhausted.Should().ContainSingle();
        harness.Exhausted[0].Exception!.GetBaseException().Should().BeOfType<MessageDeserializationException>();
        if (!wrapped)
        {
            result.Exception.Should().BeOfType<SubscriberExecutionFailedException>();
            result.Exception!.InnerException.Should().BeOfType<MessageDeserializationException>();
            write.FailureFingerprint.Should().Be("v1:deserialization");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_fail_an_unregistered_consumer_row_only_when_lease_is_acquired(bool leaseAcquired)
    {
        var options = new MessagingOptions { RetryPolicy = { DispatchTimeout = TimeSpan.FromSeconds(23) } };
        await using var harness = new SubscribeExecutorHarness(options: options, leaseReceive: leaseAcquired);
        var message = _CreateMediumMessage();
        message.Origin.Headers[Headers.ConsumerIdentity] = "unregistered.consumer";

        var result = await harness.ExecuteAsync(message, omitDescriptor: true);

        await harness.Invoker.DidNotReceiveWithAnyArgs().InvokeAsync(default!, AbortToken);
        if (leaseAcquired)
        {
            result.Succeeded.Should().BeFalse();
            await harness
                .Storage.Received(1)
                .LeaseReceiveAsync(message, TimeSpan.FromSeconds(23), Arg.Any<CancellationToken>());
            harness.AssertSingleTerminalWrite();
            harness.Exhausted.Should().ContainSingle().Which.Exception.Should().BeOfType<SubscriberNotFoundException>();
        }
        else
        {
            harness.Writes.Should().BeEmpty();
            harness.Exhausted.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task should_fire_on_terminal_only_on_the_node_that_wins_the_terminal_write()
    {
        var terminalWrites = 0;
        await using var nodeA = new SubscribeExecutorHarness(
            throwException: new TimeoutException("boom"),
            acceptWrite: write => !_IsTerminal(write) || Interlocked.Increment(ref terminalWrites) == 1
        );
        await using var nodeB = new SubscribeExecutorHarness(
            throwException: new TimeoutException("boom"),
            storage: nodeA.Storage,
            attachWriteCapture: false
        );
        var policy = _Policy(0, 2);
        var rowOnA = _CreateMediumMessage();
        rowOnA.Retries = 2;
        var rowOnB = _CreateMediumMessage();
        rowOnB.StorageId = rowOnA.StorageId;
        rowOnB.Retries = 2;

        await nodeA.ExecuteAsync(rowOnA, policy);
        await nodeB.ExecuteAsync(rowOnB, policy);

        nodeA.Writes.Count(_IsTerminal).Should().Be(2);
        (nodeA.Exhausted.Count + nodeB.Exhausted.Count).Should().Be(1);
    }

    [Fact]
    public async Task should_resolve_same_scoped_service_as_dispatch_scope_when_on_terminal_callback()
    {
        await using var rootProvider = new ServiceCollection().AddScoped<ScopedMarker>().BuildServiceProvider();
        using var dispatchScope = rootProvider.CreateScope();
        var expected = dispatchScope.ServiceProvider.GetRequiredService<ScopedMarker>();
        ScopedMarker? observed = null;
        var options = new MessagingOptions
        {
            RetryPolicy =
            {
                OnTerminal = (info, _) =>
                {
                    observed = info.ServiceProvider.GetRequiredService<ScopedMarker>();
                    return Task.CompletedTask;
                },
            },
        };
        await using var harness = new SubscribeExecutorHarness(
            options: options,
            throwException: new TimeoutException("boom")
        );

        await harness.ExecuteAsync(policy: FailurePolicyDefinition.None, scope: dispatchScope.ServiceProvider);

        observed.Should().NotBeNull().And.BeSameAs(expected);
    }

    [Fact]
    public async Task should_skip_on_terminal_when_status_already_failed_when_redelivered()
    {
        await using var harness = new SubscribeExecutorHarness(
            throwException: new TimeoutException("boom"),
            acceptWrite: _ => false
        );

        await harness.ExecuteAsync(policy: FailurePolicyDefinition.None);

        harness.Exhausted.Should().BeEmpty("OnTerminal must be skipped if storage update returned false");
    }

    // ─── Cancellation ───────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_write_nothing_and_fire_nothing_when_consume_token_is_cancelled(bool inInboxRunner)
    {
        using var shutdown = new CancellationTokenSource();
        var ruleCalls = 0;
        var policy = new FailurePolicyBuilder()
            .Immediate(2)
            .FailWhen(_ =>
            {
                ruleCalls++;
                return true;
            })
            .Build();
        await using var harness = inInboxRunner
            ? new SubscribeExecutorHarness(
                inboxRunner: _CreateInboxRunner(afterHandler: token =>
                {
                    shutdown.Cancel();
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
                    throw new OperationCanceledException(linked.Token);
                })
            )
            : new SubscribeExecutorHarness(
                invokeWithToken: async (_, token) =>
                {
                    await shutdown.CancelAsync();
                    token.ThrowIfCancellationRequested();
                    return await _OkResult;
                }
            );
        var message = inInboxRunner ? _CreateTransactionalInboxMessage() : _CreateMediumMessage();

        await harness.ExecuteWithTokenAsync(message, shutdown.Token, policy);

        harness.Invocations.Should().Be(1);
        harness.Writes.Should().BeEmpty();
        harness.Exhausted.Should().BeEmpty();
        ruleCalls.Should().Be(0, "cancellation with the consume token is never shown to the fail rules");
    }

    [Theory]
    [InlineData("client-timeout")]
    [InlineData("handler-owned")]
    [InlineData("transactional-handler")]
    [InlineData("transactional-runner")]
    public async Task should_retry_non_consume_cancellation_before_turning_terminal(string scenario)
    {
        using var clientTimeout = new CancellationTokenSource();
        await clientTimeout.CancelAsync();

        await using var harness = scenario switch
        {
            "client-timeout" => new SubscribeExecutorHarness(
                throwException: new TaskCanceledException(
                    "HttpClient timeout",
                    new TimeoutException(),
                    clientTimeout.Token
                )
            ),
            "handler-owned" => new SubscribeExecutorHarness(invoke: async _ =>
            {
                using var handlerDeadline = new CancellationTokenSource();
                await handlerDeadline.CancelAsync();
                handlerDeadline.Token.ThrowIfCancellationRequested();
                return await _OkResult;
            }),
            "transactional-handler" => new SubscribeExecutorHarness(
                throwException: new TaskCanceledException("HttpClient timeout", null, clientTimeout.Token),
                inboxRunner: _CreateInboxRunner()
            ),
            _ => new SubscribeExecutorHarness(
                inboxRunner: _CreateInboxRunner(afterHandler: _ =>
                    throw new TaskCanceledException("interceptor HttpClient timeout", null, clientTimeout.Token)
                )
            ),
        };
        var message = scenario.StartsWith("transactional-", StringComparison.Ordinal)
            ? _CreateTransactionalInboxMessage()
            : _CreateMediumMessage();

        var result = await harness.ExecuteAsync(message, _Policy(2, 0));

        result.Succeeded.Should().BeFalse();
        harness.Invocations.Should().Be(3);
        harness.Writes.Count(_IsTerminal).Should().Be(1);
        _IsTerminal(harness.Writes[^1]).Should().BeTrue();
        harness.Exhausted.Should().ContainSingle();
        if (string.Equals(scenario, "client-timeout", StringComparison.Ordinal))
        {
            harness.Exhausted[0].Exception!.InnerException.Should().BeOfType<TaskCanceledException>();
        }
        else if (string.Equals(scenario, "transactional-runner", StringComparison.Ordinal))
        {
            harness.Exhausted[0].Exception.Should().BeOfType<TaskCanceledException>();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_fail_non_consume_cancellation_at_once_when_a_fail_rule_matches_it(bool inInboxRunner)
    {
        using var clientTimeout = new CancellationTokenSource();
        await clientTimeout.CancelAsync();
        await using var harness = inInboxRunner
            ? new SubscribeExecutorHarness(
                inboxRunner: _CreateInboxRunner(afterHandler: _ =>
                    throw new TaskCanceledException("interceptor HttpClient timeout", null, clientTimeout.Token)
                )
            )
            : new SubscribeExecutorHarness(
                throwException: new TaskCanceledException("HttpClient timeout", null, clientTimeout.Token)
            );
        var message = inInboxRunner ? _CreateTransactionalInboxMessage() : _CreateMediumMessage();
        var policy = new FailurePolicyBuilder()
            .Immediate(2)
            .Delayed(3, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10))
            .FailOn<OperationCanceledException>()
            .Build();

        var result = await harness.ExecuteAsync(message, policy);

        result.Succeeded.Should().BeFalse();
        harness.Invocations.Should().Be(1);
        harness.AssertSingleTerminalWrite();
        message.Retries.Should().Be(0);
        harness.Exhausted.Should().ContainSingle();
        if (!inInboxRunner)
        {
            harness.Exhausted[0].Exception.Should().BeOfType<SubscriberExecutionFailedException>();
            harness.Exhausted[0].Exception!.InnerException.Should().BeOfType<TaskCanceledException>();
        }
    }

    // ─── Crash recovery and budget overrun ──────────────────────────────────────────────────────────

    [Fact]
    public async Task should_not_invoke_consumer_when_recovery_finds_reserved_inline_budget_consumed()
    {
        var options = new MessagingOptions { RetryPolicy = { DispatchTimeout = TimeSpan.FromSeconds(17) } };
        await using var harness = new SubscribeExecutorHarness(options: options);
        var message = _CreateMediumMessage();
        // The first dispatch of a 2-immediate policy reserves at most 3 attempts; all 3 were reserved before a crash.
        message.InlineAttempts = 3;

        await harness.ExecuteAsync(message, _Policy(2, 1));

        await harness.Invoker.DidNotReceiveWithAnyArgs().InvokeAsync(default!, AbortToken);
        message.Retries.Should().Be(1);
        message.InlineAttempts.Should().Be(0);
        harness
            .AssertSingleWrite()
            .Should()
            .Match<StateWrite>(write =>
                write.Status == StatusName.Failed
                && write.Delay != null
                && !write.KeepLease
                && write.OriginalRetries == 0
                && write.OriginalInlineAttempts == 3
            );
        await harness
            .Storage.Received(1)
            .LeaseReceiveAsync(message, options.RetryPolicy.DispatchTimeout, Arg.Any<CancellationToken>());
        await harness
            .Storage.DidNotReceiveWithAnyArgs()
            .LeaseReceiveAndReserveAttemptAsync(default!, TimeSpan.Zero, 0, AbortToken);
        await harness.Storage.DidNotReceiveWithAnyArgs().ReserveReceiveAttemptAsync(default!, 0, AbortToken);
    }

    [Fact]
    public async Task should_not_invoke_consumer_when_a_delayed_pickup_already_reserved_its_single_attempt()
    {
        await using var harness = new SubscribeExecutorHarness();
        var message = _CreateMediumMessage();
        message.Retries = 1;
        message.InlineAttempts = 1;

        await harness.ExecuteAsync(message, _Policy(2, 3));

        await harness.Invoker.DidNotReceiveWithAnyArgs().InvokeAsync(default!, AbortToken);
        message.Retries.Should().Be(2);
        harness.AssertSingleWrite().Delay.Should().NotBeNull();
    }

    [Fact]
    public async Task should_fail_a_row_already_past_its_consumer_budget_without_invoking_the_handler()
    {
        await using var harness = new SubscribeExecutorHarness();
        var message = _CreateMediumMessage();
        message.Retries = 4;

        await harness.ExecuteAsync(message, _Policy(2, 3));

        await harness.Invoker.DidNotReceiveWithAnyArgs().InvokeAsync(default!, AbortToken);
        harness.AssertSingleTerminalWrite().OriginalRetries.Should().Be(4);
        harness.Exhausted.Should().ContainSingle();
    }

    // ─── Storage interaction ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task should_stop_without_invoking_consumer_when_lease_rejects_terminal_row()
    {
        await using var harness = new SubscribeExecutorHarness(leaseAndReserve: false);

        var result = await harness.ExecuteAsync();

        result.Succeeded.Should().BeTrue();
        await harness.Invoker.DidNotReceiveWithAnyArgs().InvokeAsync(default!, AbortToken);
        harness.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_invoke_consumer_or_write_state_when_attempt_reservation_is_lost()
    {
        await using var harness = new SubscribeExecutorHarness(reserveAttempt: false);
        var message = _CreateMediumMessage();
        // Storage already acquired this lease; core must reserve under it without reacquiring.
        message.Lease = new RowLeaseSnapshot(
            1,
            RowLeaseState.Active,
            DateTimeOffset.UnixEpoch.AddMinutes(1),
            "store-owner",
            0
        );

        var result = await harness.ExecuteAsync(message);

        result.Succeeded.Should().BeTrue();
        message.InlineAttempts.Should().Be(0);
        await harness.Invoker.DidNotReceiveWithAnyArgs().InvokeAsync(default!, AbortToken);
        await harness
            .Storage.DidNotReceiveWithAnyArgs()
            .ChangeReceiveRetryStateAsync(default!, default, default, null, false, 0, 0, AbortToken);
        await harness.Storage.DidNotReceiveWithAnyArgs().LeaseReceiveAsync(default!, TimeSpan.Zero, AbortToken);
        await harness
            .Storage.DidNotReceiveWithAnyArgs()
            .LeaseReceiveAndReserveAttemptAsync(default!, TimeSpan.Zero, 0, AbortToken);
    }

    [Fact]
    public async Task should_issue_single_combined_storage_write_before_fresh_consume()
    {
        var options = new MessagingOptions { RetryPolicy = { DispatchTimeout = TimeSpan.FromSeconds(17) } };
        await using var harness = new SubscribeExecutorHarness(options: options);

        var result = await harness.ExecuteAsync();

        // A fresh (never-leased) consume must pay exactly one pre-attempt write: combined lease+reserve.
        result.Succeeded.Should().BeTrue();
        await harness
            .Storage.Received(1)
            .LeaseReceiveAndReserveAttemptAsync(
                Arg.Any<MediumMessage>(),
                options.RetryPolicy.DispatchTimeout,
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            );
        await harness.Storage.DidNotReceiveWithAnyArgs().LeaseReceiveAsync(default!, TimeSpan.Zero, AbortToken);
        await harness.Storage.DidNotReceiveWithAnyArgs().ReserveReceiveAttemptAsync(default!, 0, AbortToken);
    }

    [Fact]
    public async Task should_clear_the_lease_when_an_immediate_retry_succeeds()
    {
        await using var harness = new SubscribeExecutorHarness(invoke: attempt =>
            attempt <= 2 ? Task.FromException<ConsumerExecutedResult>(new TimeoutException("boom")) : _OkResult
        );
        var message = _CreateMediumMessage();
        var executionState = new RetryExecutionState();

        var result = await harness.ExecuteRetryAsync(message, executionState, _Policy(2, 0));

        result.Succeeded.Should().BeTrue();
        harness.Invocations.Should().Be(3);
        executionState.LeaseClearedByTransition.Should().BeTrue();
        message.Retries.Should().Be(0, "immediate retries do not count as delayed retries");
    }

    [Fact]
    public async Task should_store_one_fingerprint_for_two_consume_failures_that_differ_only_by_an_id_in_the_message()
    {
        var orders = new Queue<string>(["order-1001", "order-2002"]);
        await using var harness = new SubscribeExecutorHarness(invoke: _ =>
            Task.FromException<ConsumerExecutedResult>(_Catch(() => _ThrowOutOfStock(orders.Dequeue())))
        );

        await harness.ExecuteAsync(policy: FailurePolicyDefinition.None);
        await harness.ExecuteAsync(policy: FailurePolicyDefinition.None);

        harness.Writes.Should().HaveCount(2).And.OnlyContain(write => _IsTerminal(write));
        harness.Writes[0].ExceptionInfo.Should().Contain("order-1001");
        harness.Writes[1].ExceptionInfo.Should().Contain("order-2002");
        harness.Writes[0].FailureFingerprint.Should().MatchRegex("^v1:[0-9a-f]{16}$");
        harness.Writes[1].FailureFingerprint.Should().Be(harness.Writes[0].FailureFingerprint);
    }

    [Fact]
    public async Task should_store_the_failure_text_masked_when_a_text_masker_is_registered()
    {
        await using var harness = new SubscribeExecutorHarness(
            invoke: _ => Task.FromException<ConsumerExecutedResult>(_Catch(() => _ThrowOutOfStock("order-1001"))),
            masker: new OrderIdMasker()
        );

        await harness.ExecuteAsync(policy: FailurePolicyDefinition.None);

        harness
            .AssertSingleTerminalWrite()
            .ExceptionInfo.Should()
            .Contain("Order *** has an item out of stock")
            .And.NotContain("order-1001");
    }

    [Fact]
    public async Task should_store_a_fingerprint_on_the_retry_write_and_a_different_one_when_the_cause_changes()
    {
        await using var harness = new SubscribeExecutorHarness(invoke: attempt =>
            Task.FromException<ConsumerExecutedResult>(
                attempt == 1 ? _Catch(() => _ThrowOutOfStock("order-1")) : _Catch(_ThrowTimedOut)
            )
        );

        await harness.ExecuteAsync(policy: _Policy(1, 0));

        harness.Writes.Should().HaveCount(2);
        _IsTerminal(harness.Writes[0]).Should().BeFalse();
        harness.Writes[0].FailureFingerprint.Should().MatchRegex("^v1:[0-9a-f]{16}$");
        _IsTerminal(harness.Writes[1]).Should().BeTrue();
        harness.Writes[1].FailureFingerprint.Should().MatchRegex("^v1:[0-9a-f]{16}$");
        harness.Writes[1].FailureFingerprint.Should().NotBe(harness.Writes[0].FailureFingerprint);
    }

    // ─── Transactional attempts that fail before the handler runs ───────────────────────────────────

    [Fact]
    public async Task should_reschedule_an_attempt_that_failed_before_the_handler_ran_without_spending_the_budget()
    {
        var message = _CreateTransactionalInboxMessage();
        await using var harness = _PreEntryHarness(
            message,
            "pool exhausted",
            out var runs,
            throwException: new TimeoutException("handler")
        );

        var result = await harness.ExecuteAsync(message, _Policy(2, 3));

        result.Succeeded.Should().BeFalse();
        runs().Should().Be(1, "an attempt that never started is not retried inside the dispatch");
        harness.Invocations.Should().Be(0);
        var write = harness.AssertSingleWrite();
        write.Status.Should().Be(StatusName.Scheduled);
        write.KeepLease.Should().BeFalse();
        write.OriginalRetries.Should().Be(0);
        write.OriginalInlineAttempts.Should().Be(1, "the write is fenced on the attempt this dispatch reserved");
        write.Delay.Should().NotBeNull();
        write
            .Delay!.Value.Delay.Should()
            .BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(0.8))
            .And.BeLessThan(TimeSpan.FromSeconds(1.2));
        write.ExceptionInfo.Should().Contain("pool exhausted");
        message.Retries.Should().Be(0);
        message.InlineAttempts.Should().Be(0, "the next pickup reserves the attempt the handler never used");
        message.PreEntryFailures.Should().Be(1);
        harness.Exhausted.Should().BeEmpty();
    }

    [Fact]
    public async Task should_back_off_a_repeated_pre_entry_failure_from_the_rows_stored_count()
    {
        var message = _CreateTransactionalInboxMessage();
        message.PreEntryFailures = 3;
        await using var harness = _PreEntryHarness(message, "pool exhausted", out _);

        await harness.ExecuteAsync(message, _Policy(0, 0));

        var write = harness.AssertSingleWrite();
        _IsTerminal(write).Should().BeFalse();
        write
            .Delay!.Value.Delay.Should()
            .BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(6.4))
            .And.BeLessThan(TimeSpan.FromSeconds(9.6));
        message.PreEntryFailures.Should().Be(4);
    }

    [Fact]
    public async Task should_count_a_pre_entry_failure_against_the_budget_once_the_row_reaches_the_bound()
    {
        var message = _CreateTransactionalInboxMessage();
        message.PreEntryFailures = 2;
        await using var harness = _PreEntryHarness(message, "login revoked", out _, maxPreEntryFailures: 2);

        var result = await harness.ExecuteAsync(message, _Policy(0, 0));

        result.Exception.Should().BeOfType<TimeoutException>().Which.Message.Should().Be("login revoked");
        harness.AssertSingleTerminalWrite();
        harness.Exhausted.Should().ContainSingle().Which.Reason.Should().Be(MessageTerminalReason.RetriesExhausted);
        harness.Exhausted[0].Exception.Should().BeOfType<TimeoutException>();
        message.PreEntryFailures.Should().Be(2);
    }

    [Fact]
    public async Task should_end_a_pre_entry_failure_that_never_clears_after_the_bound_plus_the_budget()
    {
        var message = _CreateTransactionalInboxMessage();
        await using var harness = _PreEntryHarness(
            message,
            "wrong connection string",
            out var runs,
            maxPreEntryFailures: 3
        );

        var dispatches = await harness.DispatchUntilTerminalAsync(message, _Policy(0, 1), maxDispatches: 20);

        dispatches.Should().Be(5);
        runs().Should().Be(5);
        harness.Invocations.Should().Be(0);
        harness.Writes.Take(3).Should().AllSatisfy(write => write.Status.Should().Be(StatusName.Scheduled));
        harness.Writes[3].Should().Match<StateWrite>(write => !_IsTerminal(write) && write.OriginalRetries == 0);
        _IsTerminal(harness.Writes[4]).Should().BeTrue();
        harness.Exhausted.Should().ContainSingle();
        message.PreEntryFailures.Should().Be(3);
        message.Retries.Should().Be(1);
    }

    [Fact]
    public async Task should_count_a_requests_pre_entry_failure_against_the_budget()
    {
        var message = _CreateTransactionalInboxMessage();
        message.Lane = MessageLane.Queue;
        message.Origin.Headers[Headers.ReplyTo] = "replies";
        await using var harness = _PreEntryHarness(message, "pool exhausted", out _);

        var result = await harness.ExecuteAsync(message, _Policy(0, 0));

        result.Exception.Should().BeOfType<TimeoutException>();
        harness.AssertSingleTerminalWrite();
        message.PreEntryFailures.Should().Be(0);
    }

    [Fact]
    public async Task should_spend_the_budget_when_the_handler_ran_and_failed_inside_the_inbox_transaction()
    {
        await using var harness = new SubscribeExecutorHarness(
            throwException: new TimeoutException("handler"),
            inboxRunner: _CreateInboxRunner()
        );
        var message = _CreateTransactionalInboxMessage();

        await harness.ExecuteAsync(message, _Policy(0, 1));

        var write = harness.AssertSingleWrite();
        write.Status.Should().Be(StatusName.Failed);
        write.Delay.Should().NotBeNull();
        message.Retries.Should().Be(1);
        message.PreEntryFailures.Should().Be(0);
    }

    // ─── Helpers ────────────────────────────────────────────────────────────────────────────────────

    private static SubscribeExecutorHarness _PreEntryHarness(
        MediumMessage message,
        string faultMessage,
        out Func<int> runs,
        int? maxPreEntryFailures = null,
        Exception? throwException = null
    )
    {
        var count = 0;
        var runner = _ThrowingRunner(() =>
        {
            Interlocked.Increment(ref count);
            return new InboxAttemptNotStartedException(message.StorageId, new TimeoutException(faultMessage));
        });
        runs = () => Volatile.Read(ref count);
        var options = maxPreEntryFailures is { } bound
            ? new MessagingOptions { RetryPolicy = { MaxPreEntryFailures = bound } }
            : null;
        return new SubscribeExecutorHarness(options: options, throwException: throwException, inboxRunner: runner);
    }

    private static Task<ConsumerExecutedResult> _ReturnedAsync(Error error) =>
        Task.FromResult(new ConsumerExecutedResult(null, null, "id", null, null) { Error = error });

    private static MediumMessage _CreateMediumMessage() =>
        new()
        {
            StorageId = Guid.NewGuid(),
            Origin = new Message(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [Headers.MessageId] = Guid.NewGuid().ToString(),
                    [Headers.MessageName] = "test.messageName",
                    [Headers.ConsumerIdentity] = CancellationExecutorTestConsumer.Identity,
                },
                "{}"
            ),
            Content = "{}",
            Lane = MessageLane.Bus,
            Added = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        };

    private static MediumMessage _CreateTransactionalInboxMessage(string contractVersion = "v1")
    {
        var message = _CreateMediumMessage();
        message.InboxKey = new InboxKey(
            TenantId: null,
            message.Origin.Id,
            MessageLane.Bus,
            "test.messageName",
            contractVersion,
            CancellationExecutorTestConsumer.Identity,
            Generation: 0
        );
        return message;
    }

    private static ConsumerExecutorDescriptor _CreateDescriptor(FailurePolicyDefinition? failurePolicy = null) =>
        new()
        {
            FailurePolicy = failurePolicy ?? MessagingOptions.FrameworkDefaultFailurePolicy,
            Lane = MessageLane.Bus,
            ConsumerType = typeof(CancellationExecutorTestConsumer),
            MessageType = typeof(CancellationExecutorTestMessage),
            MessageBinding = ConsumeMessageBinding.For<CancellationExecutorTestMessage>(),
            MessageName = "test.messageName",
            SubscriptionName = "test-group",
            ConsumerIdentity = CancellationExecutorTestConsumer.Identity,
            MessageContractVersion = "1",
        };

    private static async Task _AssertReceiveRetryStateAsync(
        IDataStorage storage,
        MediumMessage message,
        StatusName status,
        MessageContentWrite contentWrite
    ) =>
        await storage
            .Received(1)
            .ChangeReceiveRetryStateAsync(
                message,
                status,
                contentWrite,
                Arg.Any<RetryDelay?>(),
                Arg.Any<bool>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            );

    private static IInboxTransactionRunner _CreateInboxRunner(Action<CancellationToken>? afterHandler = null)
    {
        var runner = Substitute.For<IInboxTransactionRunner>();
        runner
            .ExecuteAsync(default!, default!, AbortToken)
            .ReturnsForAnyArgs(async call =>
            {
                var token = call.ArgAt<CancellationToken>(2);
                await call.ArgAt<Func<IUnitOfWork, CancellationToken, Task>>(1)(Substitute.For<IUnitOfWork>(), token)
                    .ConfigureAwait(false);
                afterHandler?.Invoke(token);
            });
        return runner;
    }

    private static IInboxTransactionRunner _ThrowingRunner(Func<Exception> exceptionFactory)
    {
        var runner = Substitute.For<IInboxTransactionRunner>();
        runner
            .ExecuteAsync(default!, default!, AbortToken)
            .ReturnsForAnyArgs(_ => Task.FromException(exceptionFactory()));
        return runner;
    }

    private sealed record StateWrite(
        StatusName Status,
        RetryDelay? Delay,
        bool KeepLease,
        int OriginalRetries,
        int OriginalInlineAttempts,
        string? ExceptionInfo = null,
        string? FailureFingerprint = null
    );

    private static bool _IsTerminal(StateWrite write) => write.Status == StatusName.Failed && write.Delay is null;

    private static FailurePolicyDefinition _Policy(
        int immediate,
        int delayed,
        TimeSpan? initialDelay = null,
        TimeSpan? maxDelay = null
    )
    {
        var builder = new FailurePolicyBuilder().Immediate(immediate);
        if (delayed > 0)
        {
            builder.Delayed(delayed, initialDelay ?? TimeSpan.FromSeconds(1), maxDelay ?? TimeSpan.FromMinutes(1));
        }

        return builder.Build();
    }

    private static (TimeSpan Lower, TimeSpan Upper) _JitterBand(TimeSpan initial, TimeSpan cap, int n)
    {
        var baseSeconds = Math.Min(initial.TotalSeconds * Math.Pow(2, n - 1), cap.TotalSeconds);
        var lower = TimeSpan.FromSeconds(baseSeconds * (1 - FailurePolicyDefinition.JitterFraction));
        var upper = TimeSpan.FromSeconds(
            Math.Min(baseSeconds * (1 + FailurePolicyDefinition.JitterFraction), cap.TotalSeconds)
        );
        return (lower - TimeSpan.FromMilliseconds(1), upper + TimeSpan.FromMilliseconds(1));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Exception _Catch(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
#pragma warning disable ERP022 // False positive: the caught exception is the helper's return value, which the tests assert on.
            return ex;
#pragma warning restore ERP022
        }

        throw new InvalidOperationException("The action did not throw.");
    }

    private sealed class OrderIdMasker : ILogTextMasker
    {
        public string Mask(string text) => text.Replace("order-1001", "***", StringComparison.Ordinal);

        public Exception Mask(Exception exception) => exception;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void _ThrowOutOfStock(string orderId) =>
        throw new InvalidOperationException($"Order {orderId} has an item out of stock.");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void _ThrowTimedOut() => throw new TimeoutException("The stock service timed out after 30 s.");

    private sealed class SubscribeExecutorHarness : IAsyncDisposable
    {
        private readonly ServiceProvider _executorServices;
        private readonly ServiceProvider? _dispatchServices;
        private int _invocations;

        public SubscribeExecutorHarness(
            MessagingOptions? options = null,
            Exception? throwException = null,
            Func<int, Task<ConsumerExecutedResult>>? invoke = null,
            Func<int, CancellationToken, Task<ConsumerExecutedResult>>? invokeWithToken = null,
            IDataStorage? storage = null,
            bool attachWriteCapture = true,
            bool leaseReceive = true,
            bool leaseAndReserve = true,
            bool reserveAttempt = true,
            ICircuitBreakerStateManager? circuitBreaker = null,
            TimeProvider? timeProvider = null,
            IMessageStateObserver? observer = null,
            ILogTextMasker? masker = null,
            Action<StateWrite>? beforeWrite = null,
            Func<StateWrite, bool>? acceptWrite = null,
            IInboxTransactionRunner? inboxRunner = null,
            Func<IServiceProvider, IInboxTransactionRunner>? inboxRunnerFactory = null
        )
        {
            options ??= new MessagingOptions();
            options.RetryPolicy.OnTerminal ??= (info, _) =>
            {
                lock (Exhausted)
                {
                    Exhausted.Add(info);
                }

                return Task.CompletedTask;
            };

            Storage = storage ?? Substitute.For<IDataStorage>();
            if (storage is null)
            {
                Storage
                    .LeaseReceiveAsync(default!, default, AbortToken)
                    .ReturnsForAnyArgs(ValueTask.FromResult(leaseReceive));
                Storage
                    .LeaseReceiveAndReserveAttemptAsync(default!, default, default, AbortToken)
                    .ReturnsForAnyArgs(ValueTask.FromResult(leaseAndReserve));
                Storage
                    .ReserveReceiveAttemptAsync(default!, default, AbortToken)
                    .ReturnsForAnyArgs(ValueTask.FromResult(reserveAttempt));
            }

            if (attachWriteCapture)
            {
                Storage
                    .ChangeReceiveRetryStateAsync(
                        default!,
                        default,
                        default,
                        default,
                        default,
                        default,
                        default,
                        AbortToken
                    )
                    .ReturnsForAnyArgs(call =>
                    {
                        var written = call.ArgAt<MediumMessage>(0);
                        var write = new StateWrite(
                            call.ArgAt<StatusName>(1),
                            call.ArgAt<RetryDelay?>(3),
                            call.ArgAt<bool>(4),
                            call.ArgAt<int>(5),
                            call.ArgAt<int>(6),
                            written.ExceptionInfo,
                            written.FailureFingerprint
                        );
                        beforeWrite?.Invoke(write);
                        lock (Writes)
                        {
                            Writes.Add(write);
                        }

                        return ValueTask.FromResult(acceptWrite?.Invoke(write) ?? true);
                    });
            }

            Task<ConsumerExecutedResult> HandleInvoke(CancellationToken token)
            {
                var attempt = Interlocked.Increment(ref _invocations);
                return invokeWithToken is not null ? invokeWithToken(attempt, token)
                    : invoke is not null ? invoke(attempt)
                    : throwException is not null ? Task.FromException<ConsumerExecutedResult>(throwException)
                    : _OkResult;
            }

            Invoker = Substitute.For<ISubscribeInvoker>();
            Invoker
                .InvokeAsync(default!, AbortToken)
                .ReturnsForAnyArgs(call => HandleInvoke(call.ArgAt<CancellationToken>(1)));
            Invoker
                .InvokeInScopeAsync(default!, default!, AbortToken)
                .ReturnsForAnyArgs(call => HandleInvoke(call.ArgAt<CancellationToken>(2)));

            var services = new ServiceCollection();
            services.AddLogging();
            services.ConfigureMessaging(messaging =>
                messaging.Message(CancellationExecutorTestMessage.Topic, MessageLanes.Both)
            );
            services.AddHeadlessMessaging(setup =>
            {
                setup.AddConsumer<CancellationExecutorTestConsumer>();
                setup.UseInMemory();
                setup.UseProcessLocalInMemoryStorage();
            });
            if (observer is not null)
            {
                services.AddSingleton(observer);
            }

            _executorServices = services.BuildServiceProvider();
            var runnerFactory = inboxRunnerFactory ?? (inboxRunner is not null ? _ => inboxRunner : null);
            if (runnerFactory is not null)
            {
                _dispatchServices = new ServiceCollection().AddScoped(runnerFactory).BuildServiceProvider();
            }

            Executor = new SubscribeExecutor(
                _executorServices,
                Storage,
                Invoker,
                timeProvider ?? TimeProvider.System,
                _executorServices.GetRequiredService<ILogger<SubscribeExecutor>>(),
                Options.Create(options),
                circuitBreaker,
                masker is null ? null : new MessagingTelemetry([], masker: masker)
            );
        }

        public IDataStorage Storage { get; }
        public ISubscribeInvoker Invoker { get; }
        public SubscribeExecutor Executor { get; }
        public List<StateWrite> Writes { get; } = [];
        public List<TerminalMessageInfo> Exhausted { get; } = [];
        public IServiceProvider DispatchServices => _dispatchServices ?? _EmptyScope;
        public int Invocations => Volatile.Read(ref _invocations);

        public StateWrite AssertSingleWrite() => Writes.Should().ContainSingle().Which;

        public StateWrite AssertSingleTerminalWrite()
        {
            var write = AssertSingleWrite();
            _IsTerminal(write).Should().BeTrue();
            return write;
        }

        public Task<OperateResult> ExecuteAsync(
            MediumMessage? message = null,
            FailurePolicyDefinition? policy = null,
            bool omitDescriptor = false,
            IServiceProvider? scope = null
        ) =>
            Executor.ExecuteAsync(
                message ?? _CreateMediumMessage(),
                scope ?? DispatchServices,
                omitDescriptor ? null : _CreateDescriptor(policy),
                AbortToken
            );

        public Task<OperateResult> ExecuteWithTokenAsync(
            MediumMessage message,
            CancellationToken cancellationToken,
            FailurePolicyDefinition? policy = null
        ) => Executor.ExecuteAsync(message, DispatchServices, _CreateDescriptor(policy), cancellationToken);

        public Task<OperateResult> ExecuteRetryAsync(
            MediumMessage message,
            RetryExecutionState state,
            FailurePolicyDefinition policy
        ) => Executor.ExecuteRetryAsync(message, DispatchServices, state, _CreateDescriptor(policy), AbortToken);

        public async Task<int> DispatchUntilTerminalAsync(
            MediumMessage message,
            FailurePolicyDefinition policy,
            int maxDispatches = 10
        )
        {
            var descriptor = _CreateDescriptor(policy);
            var dispatches = 0;
            while (!Writes.Exists(_IsTerminal) && dispatches < maxDispatches)
            {
                dispatches++;
                await Executor
                    .ExecuteRetryAsync(message, DispatchServices, new RetryExecutionState(), descriptor, AbortToken)
                    .ConfigureAwait(false);
            }

            return dispatches;
        }

        public async ValueTask DisposeAsync()
        {
            if (_dispatchServices is not null)
            {
                await _dispatchServices.DisposeAsync().ConfigureAwait(false);
            }

            await _executorServices.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class ScopedMarker;
}
