// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Retry;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tests.Simulation;

namespace Tests.CircuitBreaker;

/// <summary>
/// Verifies that <see cref="SubscribeExecutor"/> reports failures and successes
/// to <see cref="ICircuitBreakerStateManager"/> at the correct times.
/// </summary>
public sealed class SubscribeExecutorCircuitBreakerTests : TestBase
{
    private const string _MessageName = "cb.test.messageName";
    private const string _ConsumerIdentity = "cb.test.consumer";

    // The circuit follows the consumer identity the delivery carries, not the subscription its client consumes.
    private const string _SubscriptionName = "cb.test.subscription";
    private const string _CircuitKey = "0:cb.test.consumer";

    private static readonly IServiceProvider _EmptyScope = new ServiceCollection().BuildServiceProvider();

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static MediumMessage _CreateMediumMessage()
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = Guid.NewGuid().ToString(),
            [Headers.MessageName] = _MessageName,
            [Headers.ConsumerIdentity] = _ConsumerIdentity,
        };

        return new MediumMessage
        {
            StorageId = Guid.NewGuid(),
            Origin = new Message(headers, "{}"),
            Content = "{}",
            Lane = MessageLane.Bus,
            Added = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        };
    }

    private static ConsumerExecutorDescriptor _CreateDescriptor()
    {
        return new ConsumerExecutorDescriptor
        {
            // One attempt per dispatch, so each test observes exactly one failure report.
            FailurePolicy = FailurePolicyDefinition.None,
            Lane = MessageLane.Bus,
            ConsumerType = typeof(CbTestConsumer),
            MessageType = typeof(CbTestMessage),
            MessageBinding = ConsumeMessageBinding.For<CbTestMessage>(),
            MessageName = _MessageName,
            SubscriptionName = _SubscriptionName,
        };
    }

    private static (SubscribeExecutor executor, ICircuitBreakerStateManager cbMock) _CreateExecutor(
        ISubscribeInvoker invoker,
        IDataStorage storage
    )
    {
        storage
            .LeaseReceiveAsync(Arg.Any<MediumMessage>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(true));
        storage
            .LeaseReceiveAndReserveAttemptAsync(
                Arg.Any<MediumMessage>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult(true));
        storage
            .ReserveReceiveAttemptAsync(Arg.Any<MediumMessage>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(true));
        storage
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
        services.ConfigureMessaging(messaging => messaging.Message(CbTestMessage.Topic, MessageLanes.Bus));
        services.AddHeadlessMessaging(setup =>
        {
            setup.AddConsumer<CbTestConsumer>();
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });

        var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILogger<SubscribeExecutor>>();
        var options = Options.Create(new MessagingOptions());
        var circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();

        var executor = new SubscribeExecutor(
            provider,
            storage,
            invoker,
            TimeProvider.System,
            logger,
            options,
            circuitBreaker
        );

        return (executor, circuitBreaker);
    }

    private static IDataStorage _CreateStorage()
    {
        var storage = Substitute.For<IDataStorage>();
        // Use Arg.Any<>() on every parameter — including the optional ones.
        // NSubstitute records optional defaults as exact-value matchers, which makes
        // setups silently miss when callers pass a non-default nextRetryAt, lockedUntil,
        // originalRetries, or CT. #7 added originalRetries to every state-write site.
        storage
            .ChangeReceiveStateAsync(
                Arg.Any<MediumMessage>(),
                Arg.Any<StatusName>(),
                Arg.Any<MessageContentWrite>(),
                Arg.Any<RetryDelay?>(),
                Arg.Any<bool>(),
                Arg.Any<int?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult(true));
        storage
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
        return storage;
    }

    // -------------------------------------------------------------------------
    // Tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task should_report_failure_to_state_manager_when_handler_throws()
    {
        // given
        var storage = _CreateStorage();
        var invoker = Substitute.For<ISubscribeInvoker>();
        var original = new TimeoutException("downstream timeout");
        invoker
            .InvokeAsync(Arg.Any<ConsumerContext>(), Arg.Any<CancellationToken>())
            .Returns<Task<ConsumerExecutedResult>>(_ => Task.FromException<ConsumerExecutedResult>(original));

        var (executor, cbMock) = _CreateExecutor(invoker, storage);
        var message = _CreateMediumMessage();
        message.ProbeEpoch = 41L;

        // when
        await executor.ExecuteAsync(message, _EmptyScope, _CreateDescriptor(), AbortToken);

        // then — the report carries the epoch the message was admitted under
        await cbMock.Received(1).ReportFailureAsync(_CircuitKey, 41L, original, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_report_success_to_state_manager_when_handler_succeeds()
    {
        // given
        var storage = _CreateStorage();
        var invoker = Substitute.For<ISubscribeInvoker>();
        invoker
            .InvokeAsync(Arg.Any<ConsumerContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new ConsumerExecutedResult(null, null, "msg-1", null, null)));

        var (executor, cbMock) = _CreateExecutor(invoker, storage);
        var message = _CreateMediumMessage();
        message.ProbeEpoch = 43L;

        // when
        await executor.ExecuteAsync(message, _EmptyScope, _CreateDescriptor(), AbortToken);

        // then — the report carries the epoch the message was admitted under
        await cbMock.Received(1).ReportSuccessAsync(_CircuitKey, 43L, CancellationToken.None);
    }

    [Fact]
    public async Task should_report_unwrapped_inner_exception_not_wrapper()
    {
        // given — SubscribeExecutor wraps handler exceptions in SubscriberExecutionFailedException;
        //   the circuit breaker must see the original exception for transient classification.
        var storage = _CreateStorage();
        var invoker = Substitute.For<ISubscribeInvoker>();
        var original = new HttpRequestException("connection refused");
        invoker
            .InvokeAsync(Arg.Any<ConsumerContext>(), Arg.Any<CancellationToken>())
            .Returns<Task<ConsumerExecutedResult>>(_ => Task.FromException<ConsumerExecutedResult>(original));

        var (executor, cbMock) = _CreateExecutor(invoker, storage);

        // when
        await executor.ExecuteAsync(_CreateMediumMessage(), _EmptyScope, _CreateDescriptor(), AbortToken);

        // then — must receive HttpRequestException, not SubscriberExecutionFailedException
        await cbMock
            .Received(1)
            .ReportFailureAsync(
                _CircuitKey,
                0,
                Arg.Is<Exception>(e => e is HttpRequestException),
                Arg.Any<CancellationToken>()
            );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_report_an_unavailable_error_as_one_the_circuit_counts(bool thrown)
    {
        // given
        var error = Error.Unavailable();
        var invoker = Substitute.For<ISubscribeInvoker>();
        invoker
            .InvokeAsync(Arg.Any<ConsumerContext>(), Arg.Any<CancellationToken>())
            .Returns<Task<ConsumerExecutedResult>>(_ =>
                thrown
                    ? Task.FromException<ConsumerExecutedResult>(new UnavailableException(error))
                    : Task.FromResult(new ConsumerExecutedResult(null, null, "msg-1", null, null) { Error = error })
            );
        var (executor, cbMock) = _CreateExecutor(invoker, _CreateStorage());

        // when
        await executor.ExecuteAsync(_CreateMediumMessage(), _EmptyScope, _CreateDescriptor(), AbortToken);

        // then
        await cbMock
            .Received(1)
            .ReportFailureAsync(
                _CircuitKey,
                0,
                Arg.Is<Exception>(e => CircuitBreakerDefaults.IsTransient(e)),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_still_persist_db_state_when_circuit_breaker_is_wired()
    {
        // given
        var storage = _CreateStorage();
        var invoker = Substitute.For<ISubscribeInvoker>();
        var original = new InvalidOperationException("boom");
        invoker
            .InvokeAsync(Arg.Any<ConsumerContext>(), Arg.Any<CancellationToken>())
            .Returns<Task<ConsumerExecutedResult>>(_ => Task.FromException<ConsumerExecutedResult>(original));

        var (executor, _) = _CreateExecutor(invoker, storage);

        // when
        await executor.ExecuteAsync(_CreateMediumMessage(), _EmptyScope, _CreateDescriptor(), AbortToken);

        // then — DB state must still be persisted
        await storage
            .Received(1)
            .ChangeReceiveRetryStateAsync(
                Arg.Any<MediumMessage>(),
                StatusName.Failed,
                Arg.Any<MessageContentWrite>(),
                Arg.Any<RetryDelay?>(),
                Arg.Any<bool>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_release_half_open_probe_when_receive_lease_is_not_acquired()
    {
        // given
        var storage = _CreateStorage();
        var invoker = Substitute.For<ISubscribeInvoker>();
        var (executor, cbMock) = _CreateExecutor(invoker, storage);

        storage
            .LeaseReceiveAndReserveAttemptAsync(
                Arg.Any<MediumMessage>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult(false));

        // when
        var message = _CreateMediumMessage();
        message.ProbeEpoch = 57L;
        await executor.ExecuteAsync(message, _EmptyScope, _CreateDescriptor(), AbortToken);

        // then
        cbMock.Received(1).ReleaseHalfOpenProbe(_CircuitKey, 57L);
        await cbMock.DidNotReceiveWithAnyArgs().ReportSuccessAsync(default!, default, AbortToken);
        await cbMock.DidNotReceiveWithAnyArgs().ReportFailureAsync(default!, default, default!, AbortToken);
    }

    [Fact]
    public async Task should_release_half_open_probe_when_failed_state_write_is_already_terminal()
    {
        // given
        var storage = _CreateStorage();
        storage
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
            .Returns(ValueTask.FromResult(false));
        var invoker = Substitute.For<ISubscribeInvoker>();
        invoker
            .InvokeAsync(Arg.Any<ConsumerContext>(), Arg.Any<CancellationToken>())
            .Returns<Task<ConsumerExecutedResult>>(_ =>
                Task.FromException<ConsumerExecutedResult>(new TimeoutException("downstream timeout"))
            );
        var (executor, cbMock) = _CreateExecutor(invoker, storage);
        storage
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
            .Returns(ValueTask.FromResult(false));

        // when
        await executor.ExecuteAsync(_CreateMediumMessage(), _EmptyScope, _CreateDescriptor(), AbortToken);

        // then
        cbMock.Received(1).ReleaseHalfOpenProbe(_CircuitKey, 0L);
        await cbMock.DidNotReceiveWithAnyArgs().ReportSuccessAsync(default!, default, AbortToken);
        await cbMock.DidNotReceiveWithAnyArgs().ReportFailureAsync(default!, default, default!, AbortToken);
    }

    [Fact]
    public async Task should_persist_db_success_state_and_report_to_circuit_breaker()
    {
        // given
        var storage = _CreateStorage();
        var invoker = Substitute.For<ISubscribeInvoker>();
        invoker
            .InvokeAsync(Arg.Any<ConsumerContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new ConsumerExecutedResult(null, null, "msg-1", null, null)));

        var (executor, cbMock) = _CreateExecutor(invoker, storage);

        // when
        await executor.ExecuteAsync(_CreateMediumMessage(), _EmptyScope, _CreateDescriptor(), AbortToken);

        // then — both DB persistence and circuit breaker reporting happen
        await storage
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
        await cbMock.Received(1).ReportSuccessAsync(_CircuitKey, 0, CancellationToken.None);
    }

    [Theory]
    [InlineData(false, StorageOperation.LeaseReceiveAndReserveAttempt)]
    [InlineData(true, StorageOperation.ReserveReceiveAttempt)]
    [InlineData(false, StorageOperation.ChangeReceiveRetryState)]
    [InlineData(true, StorageOperation.ChangeReceiveRetryState)]
    public async Task should_release_half_open_probe_when_store_throws_during_single_message_execution(
        bool persistedRetry,
        StorageOperation failingOperation
    )
    {
        // given: a real circuit breaker in HalfOpen with its probe acquired, and a store fault on the chosen step
        var probe = new PipelineProbe();
        if (failingOperation == StorageOperation.ChangeReceiveRetryState)
        {
            probe.Behavior = static (_, _, _) =>
                ValueTask.FromException(new InvalidOperationException("handler failed"));
        }

        await using var host = await PipelineHosts.StartAsync(probe, AbortToken, setup =>
        {
            PipelineHosts.QuietRetryPickup(setup);
            setup.Options.CircuitBreaker.OpenDuration = TimeSpan.FromMilliseconds(1);
            setup.Tune(PipelineOrderConsumer.Identity, static consumer =>
                consumer.FailurePolicy(static policy =>
                    policy.Delayed(1, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5))
                )
            );
        });

        var descriptor = _ResolvePipelineDescriptor(host);
        var circuit = host.GetRequiredService<ICircuitBreakerStateManager>();
        var circuitKey = CircuitBreakerKeys.For(descriptor.Lane, descriptor.ResolvedConsumerIdentity);
        (await circuit.ForceOpenAsync(circuitKey, AbortToken)).Should().BeTrue();
        host.Advance(TimeSpan.FromMilliseconds(2));
        circuit.GetState(circuitKey).Should().Be(CircuitBreakerState.HalfOpen);

        var message = await _AdmitPipelineMessageAsync(host, descriptor, "probe-1");
        if (persistedRetry)
        {
            host.Advance(TimeSpan.FromMinutes(1));
            var claimed = await host.Storage.GetReceivedMessagesOfNeedRetryAsync(
                descriptor.Lane,
                filter: null,
                cancellationToken: AbortToken
            );
            message = claimed.Single(m => m.StorageId == message.StorageId);
        }

        message.ProbeEpoch = circuit.TryAcquireHalfOpenProbe(circuitKey)!.Value;
        circuit.TryAcquireHalfOpenProbe(circuitKey).Should().BeNull();
        host.Faults.FailStore(failingOperation);

        var executor = host.GetRequiredService<ISubscribeExecutor>();
        await using var scope = host.Services.CreateAsyncScope();

        // when
        var act = async () =>
        {
            if (persistedRetry)
            {
                await executor.ExecuteRetryAsync(
                    message,
                    scope.ServiceProvider,
                    new RetryExecutionState(),
                    descriptor,
                    AbortToken
                );
            }
            else
            {
                await executor.ExecuteAsync(message, scope.ServiceProvider, descriptor, AbortToken);
            }
        };
        await act.Should().ThrowAsync<SimulatedStoreException>();

        // then: the half-open probe was given back so another delivery can probe the circuit
        circuit.GetState(circuitKey).Should().Be(CircuitBreakerState.HalfOpen);
        circuit.TryAcquireHalfOpenProbe(circuitKey).Should().NotBeNull();
    }

    [Fact]
    public async Task should_release_half_open_probe_when_canceled_while_waiting_for_rate_limit_permit()
    {
        // given: a rate-limited consumer whose single permit is already spent, and a HalfOpen probe waiting for one
        var probe = new PipelineProbe();
        await using var host = await PipelineHosts.StartAsync(probe, AbortToken, setup =>
        {
            PipelineHosts.QuietRetryPickup(setup);
            setup.Options.CircuitBreaker.OpenDuration = TimeSpan.FromMilliseconds(1);
            setup.Tune(PipelineOrderConsumer.Identity, consumer =>
                consumer.RateLimit(ConsumerRateLimit.FixedWindow(1, TimeSpan.FromHours(1)))
            );
        });

        var descriptor = _ResolvePipelineDescriptor(host);
        var limiters = host.GetRequiredService<ConsumerRateLimiters>();
        limiters.TryAcquire(descriptor).Should().BeTrue();

        var circuit = host.GetRequiredService<ICircuitBreakerStateManager>();
        var circuitKey = CircuitBreakerKeys.For(descriptor.Lane, descriptor.ResolvedConsumerIdentity);
        (await circuit.ForceOpenAsync(circuitKey, AbortToken)).Should().BeTrue();
        host.Advance(TimeSpan.FromMilliseconds(2));
        circuit.GetState(circuitKey).Should().Be(CircuitBreakerState.HalfOpen);

        var message = await _AdmitPipelineMessageAsync(host, descriptor, "probe-rl");
        message.ProbeEpoch = circuit.TryAcquireHalfOpenProbe(circuitKey)!.Value;
        circuit.TryAcquireHalfOpenProbe(circuitKey).Should().BeNull();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var executor = host.GetRequiredService<ISubscribeExecutor>();
        await using var scope = host.Services.CreateAsyncScope();

        // when: execution blocks waiting for a permit and is then canceled
        var running = executor.ExecuteAsync(message, scope.ServiceProvider, descriptor, cts.Token);
        running.IsCompleted.Should().BeFalse();
        await cts.CancelAsync();
        await running.Invoking(static t => t).Should().ThrowAsync<OperationCanceledException>();

        // then: the half-open probe was released
        circuit.GetState(circuitKey).Should().Be(CircuitBreakerState.HalfOpen);
        circuit.TryAcquireHalfOpenProbe(circuitKey).Should().NotBeNull();
    }

    private static ConsumerExecutorDescriptor _ResolvePipelineDescriptor(SimulationHost host) =>
        host.GetRequiredService<MethodMatcherCache>()
            .GetCandidatesBySubscriptionName()
            .Values.SelectMany(static descriptors => descriptors)
            .Single(static descriptor =>
                string.Equals(descriptor.ConsumerIdentity, PipelineOrderConsumer.Identity, StringComparison.Ordinal)
            );

    private static async Task<MediumMessage> _AdmitPipelineMessageAsync(
        SimulationHost host,
        ConsumerExecutorDescriptor descriptor,
        string id
    )
    {
        var origin = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = id,
                [Headers.MessageName] = descriptor.MessageName,
                [Headers.ConsumerIdentity] = descriptor.ConsumerIdentity,
            },
            new PipelineOrder(id)
        );
        var admitted = await host.Storage.AdmitReceivedMessageAsync(
            descriptor.MessageName,
            descriptor.ConsumerIdentity!,
            descriptor.MessageContractVersion!,
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = origin,
                Content = string.Empty,
                Lane = descriptor.Lane,
            },
            cancellationToken: AbortToken
        );
        admitted.Disposition.Should().Be(InboxAdmissionDisposition.Winner);
        return admitted.Message;
    }
}

// Supporting types

public sealed record CbTestMessage(string Id)
{
    public static readonly SignalTopic<CbTestMessage> Topic = new("cb.test.messageName");
}

[BusConsumer("tests.circuit-breaker")]
public sealed class CbTestConsumer : IConsume<CbTestMessage>
{
    public ValueTask<Result> ConsumeAsync(ConsumeContext<CbTestMessage> context, CancellationToken cancellationToken)
    {
        return ValueTask.FromResult(Result.Success);
    }
}
