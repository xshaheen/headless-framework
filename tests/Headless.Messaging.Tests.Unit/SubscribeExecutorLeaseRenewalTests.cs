// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Retry;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Tests.Helpers;

namespace Tests;

/// <summary>
/// A consume attempt slides its lease forward while the handler runs, and an attempt whose lease is lost stops and
/// writes no state, because another node may own the row by then.
/// </summary>
public sealed class SubscribeExecutorLeaseRenewalTests : TestBase
{
    private static readonly TimeSpan _DispatchTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _RenewalInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _FirstLease = TimeSpan.FromSeconds(15);
    private static readonly IServiceProvider _EmptyScope = new ServiceCollection().BuildServiceProvider();

    private readonly TimerSignalingFakeTimeProvider _clock = new(DateTimeOffset.UnixEpoch);
    private readonly TaskCompletionSource _firstRenewal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly IDataStorage _storage = Substitute.For<IDataStorage>();
    private readonly ISubscribeInvoker _invoker = Substitute.For<ISubscribeInvoker>();
    private int _renewals;

    [Fact]
    public async Task should_renew_the_lease_on_its_cadence_while_a_long_handler_runs()
    {
        // given: a handler that runs for three renewal intervals
        _RenewalsReturn(true);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _invoker
            .InvokeAsync(Arg.Any<ConsumerContext>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await release.Task.Bounded();
                return new ConsumerExecutedResult(null, null, "message-id", null, null);
            });
        var executor = _CreateExecutor();

        // when
        var execution = executor.ExecuteAsync(_CreateMessage(), _EmptyScope, _CreateDescriptor(), AbortToken);
        await _AdvanceUntilAsync(() => Volatile.Read(ref _renewals) >= 3);
        release.SetResult();
        var result = await execution;

        // then: each renewal asked for a full lease, and the attempt still wrote its success
        result.Succeeded.Should().BeTrue();
        await _storage
            .Received()
            .RenewReceiveLeaseAsync(Arg.Any<MediumMessage>(), _DispatchTimeout, Arg.Any<CancellationToken>());
        await _storage
            .Received(1)
            .ChangeReceiveRetryStateAsync(
                Arg.Any<MediumMessage>(),
                StatusName.Succeeded,
                Arg.Any<MessageContentWrite>(),
                Arg.Any<RetryDelay?>(),
                Arg.Any<bool>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_cancel_the_handler_and_write_no_state_when_the_lease_is_lost()
    {
        // given: the first renewal finds the lease gone
        _RenewalsReturn(false);
        var handlerCancelled = false;
        _invoker
            .InvokeAsync(Arg.Any<ConsumerContext>(), Arg.Any<CancellationToken>())
            .Returns<Task<ConsumerExecutedResult>>(async call =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
                }
                catch (OperationCanceledException)
                {
                    handlerCancelled = true;
                    throw;
                }

                return new ConsumerExecutedResult(null, null, "message-id", null, null);
            });
        var executor = _CreateExecutor();

        // when
        var execution = executor.ExecuteAsync(_CreateMessage(), _EmptyScope, _CreateDescriptor(), AbortToken);
        await _AdvanceUntilAsync(() => execution.IsCompleted, wakeOn: execution);
        var result = await execution;

        // then: the handler saw its token cancelled, and nothing was written to the row another node may own
        handlerCancelled.Should().BeTrue();
        result.Succeeded.Should().BeFalse();
        result.Exception.Should().BeAssignableTo<OperationCanceledException>();
        _AssertNoStateWritten();
    }

    [Fact]
    public async Task should_write_no_success_when_a_handler_ignores_its_token_and_finishes_after_the_lease_is_lost()
    {
        // given: a handler that never looks at its token
        _RenewalsReturn(false);
        var renewed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _storage
            .RenewReceiveLeaseAsync(Arg.Any<MediumMessage>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                renewed.TrySetResult();
                return ValueTask.FromResult(false);
            });
        _invoker
            .InvokeAsync(Arg.Any<ConsumerContext>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await renewed.Task.Bounded();
                return new ConsumerExecutedResult(null, null, "message-id", null, null);
            });
        var executor = _CreateExecutor();

        // when
        var execution = executor.ExecuteAsync(_CreateMessage(), _EmptyScope, _CreateDescriptor(), AbortToken);
        await _AdvanceUntilAsync(() => execution.IsCompleted, wakeOn: execution);
        var result = await execution;

        // then
        result.Succeeded.Should().BeFalse();
        _AssertNoStateWritten();
    }

    [Fact]
    public async Task should_not_renew_when_the_handler_finishes_within_one_interval()
    {
        // given
        _RenewalsReturn(true);
        _invoker
            .InvokeAsync(Arg.Any<ConsumerContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new ConsumerExecutedResult(null, null, "message-id", null, null)));
        var executor = _CreateExecutor();

        // when
        var result = await executor.ExecuteAsync(_CreateMessage(), _EmptyScope, _CreateDescriptor(), AbortToken);
        _clock.Advance(_RenewalInterval * 3);

        // then
        result.Succeeded.Should().BeTrue();
        Volatile.Read(ref _renewals).Should().Be(0);
    }

    [Fact]
    public async Task should_roll_back_the_inbox_unit_and_write_no_state_when_the_lease_is_lost_in_a_transactional_attempt()
    {
        // given: a transactional-inbox attempt whose handler ignores its token and finishes after the lease is lost
        _RenewalsReturn(false);
        var renewed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _storage
            .RenewReceiveLeaseAsync(Arg.Any<MediumMessage>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                renewed.TrySetResult();
                return ValueTask.FromResult(false);
            });
        _invoker
            .InvokeInScopeAsync(Arg.Any<ConsumerContext>(), Arg.Any<IServiceProvider>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await renewed.Task.Bounded();
                return new ConsumerExecutedResult(null, null, "message-id", null, null);
            });
        var runner = new RecordingInboxRunner();
        var executor = _CreateExecutor(InboxGuarantee.Transactional);

        // when
        var execution = executor.ExecuteAsync(
            _CreateTransactionalMessage(),
            _ServicesWith(runner),
            _CreateDescriptor(),
            AbortToken
        );
        await _AdvanceUntilAsync(() => execution.IsCompleted, wakeOn: execution);
        var result = await execution;

        // then: the unit's callback threw, so the runner never commits the row another node may own
        result.Succeeded.Should().BeFalse();
        runner.CallbackException.Should().BeOfType<MessageLeaseLostException>();
        _AssertNoStateWritten();
    }

    [Fact]
    public async Task should_stop_renewing_before_the_transactional_inbox_commits()
    {
        // given: a transactional-inbox attempt whose handler outlasts one renewal
        _RenewalsReturn(true);
        _invoker
            .InvokeInScopeAsync(Arg.Any<ConsumerContext>(), Arg.Any<IServiceProvider>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await _firstRenewal.Task.Bounded();
                return new ConsumerExecutedResult(null, null, "message-id", null, null);
            });
        var runner = new RecordingInboxRunner();
        var executor = _CreateExecutor(InboxGuarantee.Transactional);

        // when
        var execution = executor.ExecuteAsync(
            _CreateTransactionalMessage(),
            _ServicesWith(runner),
            _CreateDescriptor(),
            AbortToken
        );
        await _AdvanceUntilAsync(() => execution.IsCompleted, wakeOn: execution);
        var result = await execution;
        var renewalsAtCommit = runner.RenewalsAtCallbackExit(() => Volatile.Read(ref _renewals));
        _clock.Advance(_RenewalInterval * 3);

        // then: the commit saw a settled lease identity, and nothing renewed after it
        result.Succeeded.Should().BeTrue();
        runner.CallbackException.Should().BeNull();
        Volatile.Read(ref _renewals).Should().Be(renewalsAtCommit);
    }

    [Fact]
    public async Task should_run_the_handler_without_a_lease_write_when_the_admission_took_the_lease()
    {
        // given
        _HandlerSucceeds();
        var executor = _CreateExecutor();

        // when
        var result = await executor.ExecuteAsync(
            _CreateFirstLeasedMessage(),
            _EmptyScope,
            _CreateDescriptor(),
            AbortToken
        );

        // then: the outcome is the only write, fenced on the attempt the admission reserved
        result.Succeeded.Should().BeTrue();
        _LeaseCalls().Should().BeEmpty();
        await _storage
            .Received(1)
            .ChangeReceiveRetryStateAsync(
                Arg.Any<MediumMessage>(),
                StatusName.Succeeded,
                Arg.Any<MessageContentWrite>(),
                Arg.Any<RetryDelay?>(),
                Arg.Any<bool>(),
                Arg.Any<int>(),
                originalInlineAttempts: 1,
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_extend_the_admissions_lease_before_the_handler_when_the_row_waited_for_its_turn()
    {
        // given: a third of the short lease has passed
        _RenewalsReturn(true);
        _HandlerSucceeds();
        var executor = _CreateExecutor();
        var message = _CreateFirstLeasedMessage();
        _clock.Advance(_FirstLease / 3);

        // when
        var result = await executor.ExecuteAsync(message, _EmptyScope, _CreateDescriptor(), AbortToken);

        // then
        result.Succeeded.Should().BeTrue();
        _LeaseCalls().Should().Equal(nameof(IDataStorage.RenewReceiveLeaseAsync));
        message.InlineAttempts.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_run_the_handler_only_when_it_can_take_the_row_again_after_the_admissions_lease_lapsed(
        bool taken
    )
    {
        // given: the renewal finds the lease lapsed, and another node may have taken the row since
        _RenewalsReturn(false);
        _HandlerSucceeds();
        var circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        var executor = _CreateExecutor(circuitBreaker: circuitBreaker);
        _storage
            .LeaseReceiveAndReserveAttemptAsync(default!, default, default, AbortToken)
            .ReturnsForAnyArgs(ValueTask.FromResult(taken));
        var message = _CreateFirstLeasedMessage();
        _clock.Advance(_FirstLease * 2);

        // when
        await executor.ExecuteAsync(message, _EmptyScope, _CreateDescriptor(), AbortToken);

        // then: the attempt the admission reserved is not counted twice
        await _storage
            .Received(1)
            .LeaseReceiveAndReserveAttemptAsync(message, _DispatchTimeout, 1, Arg.Any<CancellationToken>());
        message.InlineAttempts.Should().Be(1);
        await _invoker.Received(taken ? 1 : 0).InvokeAsync(Arg.Any<ConsumerContext>(), Arg.Any<CancellationToken>());
        if (!taken)
        {
            _AssertNoStateWritten();
            circuitBreaker.ReceivedWithAnyArgs(1).ReleaseHalfOpenProbe(default!, default);
        }
    }

    [Fact]
    public async Task should_renew_early_when_a_long_handler_runs_under_the_admissions_lease()
    {
        // given: a handler that lasts until its lease is renewed
        _RenewalsReturn(true);
        _invoker
            .InvokeAsync(Arg.Any<ConsumerContext>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await _firstRenewal.Task.Bounded();
                return new ConsumerExecutedResult(null, null, "message-id", null, null);
            });
        var executor = _CreateExecutor();

        // when: a third of the admission's lease passes, well before the full lease's own cadence
        var execution = executor.ExecuteAsync(
            _CreateFirstLeasedMessage(),
            _EmptyScope,
            _CreateDescriptor(),
            AbortToken
        );
        await _clock.WhenTimerCreated(_FirstLease / 3).Bounded();
        _clock.Advance(_FirstLease / 3);
        var result = await execution.Bounded();

        // then
        result.Succeeded.Should().BeTrue();
        _LeaseCalls().Should().Equal(nameof(IDataStorage.RenewReceiveLeaseAsync));
        await _storage
            .Received(1)
            .RenewReceiveLeaseAsync(Arg.Any<MediumMessage>(), _DispatchTimeout, Arg.Any<CancellationToken>());
    }

    private void _HandlerSucceeds()
    {
        _invoker
            .InvokeAsync(Arg.Any<ConsumerContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new ConsumerExecutedResult(null, null, "message-id", null, null)));
    }

    /// <summary>A row as its admission leaves it when it took the lease of the first attempt.</summary>
    private MediumMessage _CreateFirstLeasedMessage()
    {
        var message = _CreateMessage();
        message.InlineAttempts = 1;
        message.Lease = new RowLeaseSnapshot(
            1,
            RowLeaseState.Active,
            _clock.GetUtcNow().Add(_FirstLease),
            "store-owner",
            0
        );
        message.FirstAttemptLease = new FirstAttemptLease(_clock.GetTimestamp(), _FirstLease);

        return message;
    }

    private List<string> _LeaseCalls()
    {
        return
        [
            .. _storage
                .ReceivedCalls()
                .Select(call => call.GetMethodInfo().Name)
                .Where(name =>
                    name.StartsWith("Lease", StringComparison.Ordinal)
                    || name.StartsWith("Renew", StringComparison.Ordinal)
                    || name.StartsWith("Reserve", StringComparison.Ordinal)
                ),
        ];
    }

    /// <summary>
    /// Stands in for the EF inbox runners: runs the attempt's callback inside a unit and records how it ended, which is
    /// what decides whether the real runners commit or roll back.
    /// </summary>
    private sealed class RecordingInboxRunner : IInboxTransactionRunner
    {
        private int _renewalsAtExit = -1;

        public Exception? CallbackException { get; private set; }

        public Func<int>? RenewalCount { get; set; }

        public int RenewalsAtCallbackExit(Func<int> fallback) => _renewalsAtExit >= 0 ? _renewalsAtExit : fallback();

        public async Task ExecuteAsync(
            MediumMessage message,
            Func<IUnitOfWork, CancellationToken, Task> handler,
            CancellationToken cancellationToken
        )
        {
            try
            {
                await handler(Substitute.For<IUnitOfWork>(), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                CallbackException = exception;
                throw;
            }
            finally
            {
                _renewalsAtExit = RenewalCount?.Invoke() ?? -1;
            }
        }

        public Task RehearseAsync(
            Guid storageId,
            Func<IUnitOfWork, CancellationToken, Task> handler,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException("These tests run without a host environment, so nothing is rehearsed.");

        public Task ExecuteBatchAsync(
            IReadOnlyList<MediumMessage> messages,
            Func<IUnitOfWork, CancellationToken, Task<InboxBatchSettlement>> handler,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException("These tests run single-message consumers only.");
    }

    private IServiceProvider _ServicesWith(RecordingInboxRunner runner)
    {
        runner.RenewalCount = () => Volatile.Read(ref _renewals);
        var services = new ServiceCollection();
        services.AddSingleton<IInboxTransactionRunner>(runner);
        return services.BuildServiceProvider();
    }

    private static MediumMessage _CreateTransactionalMessage()
    {
        var message = _CreateMessage();
        message.InboxKey = new InboxKey(
            TenantId: null,
            message.Origin.Id,
            MessageLane.Bus,
            "test.messageName",
            "1",
            CancellationExecutorTestConsumer.Identity,
            Generation: 0
        );

        return message;
    }

    private void _RenewalsReturn(bool renewed)
    {
        _storage
            .RenewReceiveLeaseAsync(Arg.Any<MediumMessage>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref _renewals);
                _firstRenewal.TrySetResult();
                return ValueTask.FromResult(renewed);
            });
    }

    /// <summary>
    /// Steps the renewal cadence until <paramref name="condition"/> holds, advancing only once the loop has armed its
    /// next wait; <paramref name="wakeOn"/> ends a wait for an arm that will not come because the loop has stopped.
    /// </summary>
    private async Task _AdvanceUntilAsync(Func<bool> condition, Task? wakeOn = null)
    {
        while (!condition())
        {
            Task armed = _clock.WaitForTimerAsync(TestContext.Current.CancellationToken);
            await (wakeOn is null ? armed : Task.WhenAny(armed, wakeOn));
            if (condition())
            {
                break;
            }

            _clock.Advance(_RenewalInterval);
        }

        condition().Should().BeTrue();
    }

    private void _AssertNoStateWritten()
    {
        _storage
            .ReceivedCalls()
            .Select(call => call.GetMethodInfo().Name)
            .Should()
            .NotContain(name => name.StartsWith("Change", StringComparison.Ordinal));
    }

    private SubscribeExecutor _CreateExecutor(
        InboxGuarantee? minimumInboxGuarantee = null,
        ICircuitBreakerStateManager? circuitBreaker = null
    )
    {
        _storage
            .LeaseReceiveAndReserveAttemptAsync(
                Arg.Any<MediumMessage>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult(true));
        _storage
            .ChangeReceiveRetryStateAsync(
                Arg.Any<MediumMessage>(),
                Arg.Any<StatusName>(),
                Arg.Any<MessageContentWrite>(),
                Arg.Any<RetryDelay?>(),
                Arg.Any<bool>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult(true));

        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging =>
            messaging.Message<CancellationExecutorTestMessage>("test.messageName", MessageLanes.Bus)
        );
        services.AddHeadlessMessaging(setup =>
        {
            setup.AddConsumer<CancellationExecutorTestConsumer>();
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });

        var provider = services.BuildServiceProvider();
        var options = Options.Create(
            new MessagingOptions
            {
                RetryPolicy =
                {
                    RetryStrategy = TestRetryStrategies.FixedDelay(0, TimeSpan.Zero),
                    MaxPersistedRetries = 0,
                    DispatchTimeout = _DispatchTimeout,
                    LeaseRenewalInterval = _RenewalInterval,
                },
            }
        );
        if (minimumInboxGuarantee is { } guarantee)
        {
            options.Value.MinimumInboxGuarantee = guarantee;
        }

        return new SubscribeExecutor(
            provider,
            _storage,
            _invoker,
            _clock,
            provider.GetRequiredService<ILogger<SubscribeExecutor>>(),
            options,
            circuitBreaker ?? Substitute.For<ICircuitBreakerStateManager>()
        );
    }

    private static MediumMessage _CreateMessage()
    {
        return new MediumMessage
        {
            StorageId = Guid.NewGuid(),
            Origin = new Message(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [Headers.MessageId] = Guid.NewGuid().ToString(),
                    [Headers.MessageName] = "test.messageName",
                },
                "{}"
            ),
            Content = "{}",
            Lane = MessageLane.Bus,
            Added = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        };
    }

    private static ConsumerExecutorDescriptor _CreateDescriptor()
    {
        return new ConsumerExecutorDescriptor
        {
            FailurePolicy = MessagingOptions.FrameworkDefaultFailurePolicy,
            Lane = MessageLane.Bus,
            ConsumerType = typeof(CancellationExecutorTestConsumer),
            MessageType = typeof(CancellationExecutorTestMessage),
            MessageBinding = ConsumeMessageBinding.For<CancellationExecutorTestMessage>(),
            MessageName = "test.messageName",
            SubscriptionName = "test",
        };
    }
}
