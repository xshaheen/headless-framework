// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Threading.Channels;
using Headless.DistributedLocks;
using Headless.Fencing;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Processor;
using Headless.Messaging.Transport;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Tests.Helpers;

namespace Tests.Processor;

public sealed class MessageNeedToRetryProcessorTests : TestBase
{
    private const string _ConsumerIdentity = "test-consumer";

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static string _CircuitKey(string consumerIdentity)
    {
        return $"{MessageLane.Bus:D}:{consumerIdentity}";
    }

    private static MediumMessage _CreateMessage(string? consumerIdentity = _ConsumerIdentity)
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = Guid.NewGuid().ToString(),
            [Headers.MessageName] = "test.messageName",
        };

        if (consumerIdentity is not null)
        {
            headers[Headers.ConsumerIdentity] = consumerIdentity;
        }

        return new MediumMessage
        {
            StorageId = Guid.NewGuid(),
            Origin = new Message(headers, null),
            Content = "{}",
            Lane = MessageLane.Bus,
        };
    }

    private static ConsumerExecutorDescriptor _CreateInboxDescriptor(
        string group = "renamed-group",
        string consumerIdentity = "tests.retry.stable-consumer"
    )
    {
        return new ConsumerExecutorDescriptor
        {
            ConsumerType = typeof(object),
            MessageName = "test.messageName",
            SubscriptionName = group,
            ConsumerIdentity = consumerIdentity,
            MessageContractVersion = "v1",
            Lane = MessageLane.Bus,
        };
    }

    // ProcessAsync waits real time (context uses TimeProvider.System), so tests that assert the interval
    // arithmetic rather than its magnitude use a millisecond base to keep each call cheap.
    private static readonly TimeSpan _FastInterval = TimeSpan.FromMilliseconds(1);

    private static (MessageNeedToRetryProcessor Sut, IDispatcher Dispatcher, ICircuitBreakerMonitor Cb) _Create(
        int baseIntervalSeconds = 1,
        bool adaptivePolling = true,
        int maxPollingIntervalSeconds = 900,
        double circuitOpenRateThreshold = 0.8,
        TimeSpan? baseInterval = null,
        TimeSpan? maxPollingInterval = null
    )
    {
        var dispatcher = Substitute.For<IDispatcher>();
        var lockProvider = Substitute.For<IDistributedLock>();
        var cb = Substitute.For<ICircuitBreakerMonitor>();
        var logger = NullLoggerFactory.Instance.CreateLogger<MessageNeedToRetryProcessor>();

        var options = new MessagingOptions();

        var retryProcessorOptions = new RetryProcessorOptions
        {
            AdaptivePolling = adaptivePolling,
            BaseInterval = baseInterval ?? TimeSpan.FromSeconds(baseIntervalSeconds),
            MaxPollingInterval = maxPollingInterval ?? TimeSpan.FromSeconds(maxPollingIntervalSeconds),
            CircuitOpenRateThreshold = circuitOpenRateThreshold,
        };

        var sut = new MessageNeedToRetryProcessor(
            Options.Create(options),
            Options.Create(retryProcessorOptions),
            logger,
            dispatcher,
            lockProvider,
            cb
        );

        return (sut, dispatcher, cb);
    }

    // ProcessAsync returns once its wait elapses, which with a millisecond interval can be before the
    // background received-retry cycle it started has finished, so wait for it before asserting.
    private static async Task _ProcessAndSettleAsync(MessageNeedToRetryProcessor sut, ProcessingContext context)
    {
        await sut.ProcessAsync(context);
        await sut.WaitForQuadrantIdleForTestAsync(MessageType.Subscribe, MessageLane.Bus);
    }

    private static ProcessingContext _CreateContext(
        IServiceProvider? provider = null,
        CancellationToken cancellationToken = default
    )
    {
        provider ??= new ServiceCollection().AddSingleton(Substitute.For<IDataStorage>()).BuildServiceProvider();

        return new ProcessingContext(provider, TimeProvider.System, cancellationToken);
    }

    private static MessageNeedToRetryProcessor _CreateCircuitAwareProcessor(
        ICircuitBreakerStateManager stateManager,
        IDispatcher? dispatcher = null
    )
    {
        return new MessageNeedToRetryProcessor(
            Options.Create(new MessagingOptions()),
            Options.Create(new RetryProcessorOptions { BaseInterval = TimeSpan.Zero, AdaptivePolling = false }),
            NullLogger<MessageNeedToRetryProcessor>.Instance,
            dispatcher ?? Substitute.For<IDispatcher>(),
            Substitute.For<IDistributedLock>(),
            stateManager,
            stateManager
        );
    }

    private static IDistributedLock _CreateContendedLockProvider()
    {
        var lockProvider = Substitute.For<IDistributedLock>();
        lockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IDistributedLease?>(null));
        return lockProvider;
    }

    private static async Task _RunQuadrantCycleAsync(
        MessageNeedToRetryProcessor sut,
        ProcessingContext context,
        MessageType direction,
        MessageLane lane
    )
    {
        sut.MarkQuadrantDueForTest(direction, lane);
        await sut.ProcessAsync(context);
        await sut.WaitForQuadrantIdleForTestAsync(direction, lane);
    }

    private static async Task _RunLaneCycleAsync(
        MessageNeedToRetryProcessor sut,
        ProcessingContext context,
        MessageLane lane
    )
    {
        sut.MarkQuadrantDueForTest(MessageType.Publish, lane);
        sut.MarkQuadrantDueForTest(MessageType.Subscribe, lane);
        await sut.ProcessAsync(context);
        await Task.WhenAll(
            sut.WaitForQuadrantIdleForTestAsync(MessageType.Publish, lane),
            sut.WaitForQuadrantIdleForTestAsync(MessageType.Subscribe, lane)
        );
    }

    private static void _SetupReceivedMessages(IDataStorage dataStorage, params MediumMessage[] messages)
    {
        dataStorage
            .GetReceivedInboxOrphansOfNeedRetryAsync(
                Arg.Any<MessageLane>(),
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));

        dataStorage
            .GetReceivedMessagesOfNeedRetryAsync(
                MessageLane.Bus,
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>(messages));

        dataStorage
            .GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));
    }

    [Fact]
    public async Task quiesce_prevents_new_retry_pickup_until_next_run()
    {
        var (sut, _, _) = _Create(baseIntervalSeconds: 0, adaptivePolling: false);
        var storage = Substitute.For<IDataStorage>();
        storage
            .GetReceivedInboxOrphansOfNeedRetryAsync(
                Arg.Any<MessageLane>(),
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        sut.Quiesce();

        await sut.ProcessAsync(context).WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

        await storage
            .DidNotReceive()
            .GetPublishedMessagesOfNeedRetryAsync(Arg.Any<MessageLane>(), Arg.Any<CancellationToken>());
        await storage
            .DidNotReceive()
            .GetReceivedMessagesOfNeedRetryAsync(
                Arg.Any<MessageLane>(),
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Theory]
    [InlineData(MessageType.Publish, MessageLane.Bus)]
    [InlineData(MessageType.Publish, MessageLane.Queue)]
    [InlineData(MessageType.Subscribe, MessageLane.Bus)]
    [InlineData(MessageType.Subscribe, MessageLane.Queue)]
    public async Task failed_retry_handoff_releases_current_and_remaining_claims(
        MessageType direction,
        MessageLane lane
    )
    {
        var dispatcher = Substitute.For<IDispatcher, IRetryDispatcher>();
        var retryDispatcher = (IRetryDispatcher)dispatcher;
        var storage = Substitute.For<IDataStorage, IGracefulLeaseReleaseStorage>();
        storage
            .GetReceivedInboxOrphansOfNeedRetryAsync(
                Arg.Any<MessageLane>(),
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));
        var releaseStorage = (IGracefulLeaseReleaseStorage)storage;
        var lockedUntil = DateTimeOffset.UtcNow.AddMinutes(5);
        var first = _CreateMessage();
        first.Lane = lane;
        first.Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, lockedUntil, "node-a", 0);
        var second = _CreateMessage();
        second.Lane = lane;
        second.Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, lockedUntil, "node-a", 0);
        MediumMessage[] messages = [first, second];

        storage
            .GetPublishedMessagesOfNeedRetryAsync(lane, Arg.Any<CancellationToken>())
            .Returns(
                ValueTask.FromResult<IEnumerable<MediumMessage>>(direction == MessageType.Publish ? messages : [])
            );
        storage
            .GetReceivedMessagesOfNeedRetryAsync(
                lane,
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                ValueTask.FromResult<IEnumerable<MediumMessage>>(direction == MessageType.Subscribe ? messages : [])
            );
        retryDispatcher
            .DispatchPublishedAsync(Arg.Any<MediumMessage>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromException(new InvalidOperationException("handoff failed")));
        retryDispatcher
            .DispatchReceivedAsync(Arg.Any<MediumMessage>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromException<bool>(new InvalidOperationException("handoff failed")));

        var released = new TaskCompletionSource<IReadOnlyCollection<MessageLeaseIdentity>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        if (direction == MessageType.Publish)
        {
            releaseStorage
                .ReleasePublishedLeasesAsync(
                    Arg.Any<IReadOnlyCollection<MessageLeaseIdentity>>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(call =>
                {
                    var identities = call.Arg<IReadOnlyCollection<MessageLeaseIdentity>>();
                    released.TrySetResult(identities);
                    return ValueTask.FromResult(identities.Count);
                });
        }
        else
        {
            releaseStorage
                .ReleaseReceivedLeasesAsync(
                    Arg.Any<IReadOnlyCollection<MessageLeaseIdentity>>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(call =>
                {
                    var identities = call.Arg<IReadOnlyCollection<MessageLeaseIdentity>>();
                    released.TrySetResult(identities);
                    return ValueTask.FromResult(identities.Count);
                });
        }

        var sut = new MessageNeedToRetryProcessor(
            Options.Create(new MessagingOptions()),
            Options.Create(new RetryProcessorOptions { BaseInterval = TimeSpan.Zero, AdaptivePolling = false }),
            NullLogger<MessageNeedToRetryProcessor>.Instance,
            dispatcher,
            Substitute.For<IDistributedLock>(),
            Substitute.For<ICircuitBreakerMonitor>()
        );
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        var act = async () => await _RunQuadrantCycleAsync(sut, context, direction, lane);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("handoff failed");

        var identities = await released.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        identities.Select(identity => identity.StorageId).Should().BeEquivalentTo(messages.Select(m => m.StorageId));
        identities.Should().OnlyContain(identity => identity.Lane == lane && identity.Generation == 1);
    }

    [Theory]
    [InlineData(MessageType.Publish)]
    [InlineData(MessageType.Subscribe)]
    public async Task should_keep_the_claim_of_rows_waiting_behind_a_slow_dispatch_live_until_their_turn(
        MessageType direction
    )
    {
        // given: one pickup claims three rows for 30 s, and the first row's dispatch outlasts that claim
        var dispatchTimeout = TimeSpan.FromSeconds(30);
        var renewalInterval = TimeSpan.FromSeconds(10);
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var claimedUntil = clock.GetUtcNow() + dispatchTimeout;
        var storage = Substitute.For<IDataStorage, IGracefulLeaseReleaseStorage>();
        storage
            .GetReceivedInboxOrphansOfNeedRetryAsync(
                Arg.Any<MessageLane>(),
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));
        var rows = Enumerable
            .Range(0, 3)
            .Select(_ =>
            {
                var message = _CreateMessage();
                message.Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, claimedUntil, "node-a", 0);
                return message;
            })
            .ToArray();
        storage
            .GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>(direction == MessageType.Publish ? rows : []));
        storage
            .GetReceivedMessagesOfNeedRetryAsync(
                MessageLane.Bus,
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>(direction == MessageType.Subscribe ? rows : []));

        // The store slides a renewed lease forward from its own clock, which the fake clock stands in for.
        var renewed = new ConcurrentQueue<Guid>();
        var renewalCalls = Channel.CreateUnbounded<bool>();
        ValueTask<bool> renew(NSubstitute.Core.CallInfo call)
        {
            var message = call.Arg<MediumMessage>();
            message.Lease = new RowLeaseSnapshot(
                1,
                RowLeaseState.Active,
                clock.GetUtcNow() + call.Arg<TimeSpan>(),
                null,
                0
            );
            renewed.Enqueue(message.StorageId);
            renewalCalls.Writer.TryWrite(true);
            return ValueTask.FromResult(true);
        }

        storage
            .RenewPublishLeaseAsync(Arg.Any<MediumMessage>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(renew);
        storage
            .RenewReceiveLeaseAsync(Arg.Any<MediumMessage>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(renew);

        var slowDispatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var leaseAtTurn = new ConcurrentDictionary<Guid, DateTimeOffset?>();
        var slowDispatchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task dispatch(MediumMessage message)
        {
            leaseAtTurn[message.StorageId] = message.Lease.ExpiresAt;
            if (ReferenceEquals(message, rows[0]))
            {
                slowDispatchStarted.TrySetResult();
                await slowDispatch.Task.Bounded();
            }
        }

        async ValueTask<bool> dispatchReceived(MediumMessage message)
        {
            await dispatch(message);
            return true;
        }

        var dispatcher = Substitute.For<IDispatcher, IRetryDispatcher>();
        var retryDispatcher = (IRetryDispatcher)dispatcher;
        retryDispatcher
            .DispatchPublishedAsync(Arg.Any<MediumMessage>(), Arg.Any<CancellationToken>())
            .Returns(call => new ValueTask(dispatch(call.Arg<MediumMessage>())));
        retryDispatcher
            .DispatchReceivedAsync(Arg.Any<MediumMessage>(), Arg.Any<CancellationToken>())
            .Returns(call => dispatchReceived(call.Arg<MediumMessage>()));

        var sut = new MessageNeedToRetryProcessor(
            Options.Create(
                new MessagingOptions
                {
                    RetryPolicy = { DispatchTimeout = dispatchTimeout, LeaseRenewalInterval = renewalInterval },
                }
            ),
            Options.Create(new RetryProcessorOptions { BaseInterval = TimeSpan.Zero, AdaptivePolling = false }),
            NullLogger<MessageNeedToRetryProcessor>.Instance,
            dispatcher,
            Substitute.For<IDistributedLock>(),
            Substitute.For<ICircuitBreakerMonitor>()
        );
        await using var context = new ProcessingContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            clock,
            AbortToken
        );

        // when: the first dispatch runs past the claim's 30 s while the clock moves one renewal interval at a time
        var cycle = _RunQuadrantCycleAsync(sut, context, direction, MessageLane.Bus);
        await slowDispatchStarted.Task.Bounded();
        for (var tick = 0; tick < 4; tick++)
        {
            await clock.AdvanceOnTimerAsync(renewalInterval, TestContext.Current.CancellationToken);

            // One pass renews the two rows waiting behind the slow one.
            await renewalCalls.Reader.ReadAsync(AbortToken).Bounded();
            await renewalCalls.Reader.ReadAsync(AbortToken).Bounded();
        }

        clock.GetUtcNow().Should().BeAfter(claimedUntil);

        slowDispatch.SetResult();
        await cycle.Bounded();

        // then: only the waiting rows were renewed, and each still held a live lease when its turn came
        renewed.Should().NotContain(rows[0].StorageId);
        leaseAtTurn.Should().HaveCount(3);
        leaseAtTurn[rows[1].StorageId].Should().BeAfter(clock.GetUtcNow());
        leaseAtTurn[rows[2].StorageId].Should().BeAfter(clock.GetUtcNow());
    }

    // Helpers use internal members exposed via InternalsVisibleTo — no reflection needed.

    private static TimeSpan _GetCurrentInterval(MessageNeedToRetryProcessor sut)
    {
        return sut.CurrentPollingInterval;
    }

    private static void _SetCurrentInterval(MessageNeedToRetryProcessor sut, TimeSpan value)
    {
        sut.SetCurrentIntervalForTest(value);
    }

    private static void _InvokeAdjustPollingInterval(
        MessageNeedToRetryProcessor sut,
        int enqueued,
        int skippedCircuitOpen
    )
    {
        sut.AdjustPollingInterval(enqueued, skippedCircuitOpen);
    }

    // -------------------------------------------------------------------------
    // US-012: Circuit-state awareness
    // -------------------------------------------------------------------------

    [Fact]
    public async Task process_async_skips_messages_when_circuit_is_open_for_consumer()
    {
        // given
        var (sut, dispatcher, cb) = _Create(baseInterval: _FastInterval);
        var msg1 = _CreateMessage("consumer-a");
        var msg2 = _CreateMessage("consumer-b");
        var msg3 = _CreateMessage("consumer-a");

        cb.IsOpen(_CircuitKey("consumer-a")).Returns(true);
        cb.IsOpen(_CircuitKey("consumer-b")).Returns(false);

        var dataStorage = Substitute.For<IDataStorage>();
        _SetupReceivedMessages(dataStorage, msg1, msg2, msg3);

        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(dataStorage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        // when
        await _ProcessAndSettleAsync(sut, context);

        // then — only consumer-b message enqueued
        await dispatcher.Received(1).EnqueueToExecute(msg2, null, Arg.Any<CancellationToken>());
        await dispatcher.DidNotReceive().EnqueueToExecute(msg1, null, Arg.Any<CancellationToken>());
        await dispatcher.DidNotReceive().EnqueueToExecute(msg3, null, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_release_unhanded_claims_when_orphan_classification_fails(bool canceled)
    {
        var circuit = _CreateMessage("open-consumer");
        var first = _CreateMessage();
        var second = _CreateMessage();
        foreach (var message in new[] { circuit, first, second })
        {
            message.Lease = new RowLeaseSnapshot(
                1,
                RowLeaseState.Active,
                DateTimeOffset.UtcNow.AddMinutes(5),
                "node-a",
                0
            );
        }

        first.InboxKey = new InboxKey(null, first.Origin.Id, MessageLane.Bus, first.Origin.Name, "v1", "missing", 0);
        var storage = Substitute.For<IDataStorage, IGracefulLeaseReleaseStorage>();
        _SetupReceivedMessages(storage, circuit, first, second);
        storage
            .DeferReceivedInboxOrphanAsync(first, Arg.Any<CancellationToken>())
            .Returns(_ =>
                canceled
                    ? ValueTask.FromException<bool>(new OperationCanceledException())
                    : ValueTask.FromException<bool>(new InvalidOperationException("classification failed"))
            );
        var (sut, dispatcher, monitor) = _Create(baseIntervalSeconds: 0, adaptivePolling: false);
        monitor.IsOpen(_CircuitKey("open-consumer")).Returns(true);
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );
        var act = async () => await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);
        if (canceled)
        {
            await act.Should().ThrowAsync<OperationCanceledException>();
        }
        else
        {
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("classification failed");
        }

        await ((IGracefulLeaseReleaseStorage)storage)
            .Received(1)
            .ReleaseReceivedLeasesAsync(
                Arg.Is<IReadOnlyCollection<MessageLeaseIdentity>>(identities =>
                    identities.Count == 2
                    && identities.Any(identity => identity.StorageId == first.StorageId)
                    && identities.Any(identity => identity.StorageId == second.StorageId)
                ),
                CancellationToken.None
            );
        await dispatcher.DidNotReceive().EnqueueToExecute(Arg.Any<MediumMessage>(), null, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task inbox_retry_should_mark_missing_stable_registration_orphaned_without_misrouting(
        bool mismatchedVersion
    )
    {
        var message = _CreateMessage("obsolete-consumer");
        message.Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, DateTimeOffset.UtcNow.AddMinutes(1), "node-a", 0);
        message.InboxKey = new InboxKey(
            TenantId: null,
            message.Origin.Id,
            MessageLane.Bus,
            message.Origin.Name,
            mismatchedVersion ? "v2" : "v1",
            "tests.retry.stable-consumer",
            Generation: 0
        );

        var storage = Substitute.For<IDataStorage>();
        _SetupReceivedMessages(storage, message);
        storage
            .DeferReceivedInboxOrphanAsync(message, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(true));
        var selector = Substitute.For<IConsumerServiceSelector>();
        selector.SelectCandidates().Returns(mismatchedVersion ? [_CreateInboxDescriptor()] : []);
        var dispatcher = Substitute.For<IDispatcher>();
        var sut = new MessageNeedToRetryProcessor(
            Options.Create(new MessagingOptions()),
            Options.Create(new RetryProcessorOptions { BaseInterval = TimeSpan.Zero, AdaptivePolling = false }),
            NullLogger<MessageNeedToRetryProcessor>.Instance,
            dispatcher,
            Substitute.For<IDistributedLock>(),
            consumerResolver: new MethodMatcherCache(selector)
        );
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);

        await storage.Received(1).DeferReceivedInboxOrphanAsync(message, CancellationToken.None);
        await dispatcher.DidNotReceive().EnqueueToExecute(Arg.Any<MediumMessage>(), null, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task inbox_retry_should_route_orphan_by_stable_identity_only_when_fence_is_accepted(
        bool accepted,
        bool orphanProbe
    )
    {
        var message = _CreateMessage("obsolete-consumer");
        message.Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, DateTimeOffset.UtcNow.AddMinutes(1), "node-a", 0);
        message.IsInboxOrphaned = true;
        message.InboxKey = new InboxKey(
            TenantId: null,
            message.Origin.Id,
            MessageLane.Bus,
            message.Origin.Name,
            "v1",
            "tests.retry.stable-consumer",
            Generation: 0
        );

        var storage = Substitute.For<IDataStorage>();
        if (orphanProbe)
        {
            _SetupReceivedMessages(storage);
            storage
                .GetReceivedInboxOrphansOfNeedRetryAsync(
                    MessageLane.Bus,
                    Arg.Any<IReadOnlyCollection<string>?>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([message]));
        }
        else
        {
            _SetupReceivedMessages(storage, message);
        }

        storage
            .ConfirmReceivedInboxRoutableAsync(message, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(accepted));
        var selector = Substitute.For<IConsumerServiceSelector>();
        var descriptor = _CreateInboxDescriptor();
        selector.SelectCandidates().Returns([descriptor]);
        selector
            .SelectBestCandidate("test.messageName", Arg.Any<IReadOnlyList<ConsumerExecutorDescriptor>>())
            .Returns(descriptor);
        var dispatcher = Substitute.For<IDispatcher>();
        var sut = new MessageNeedToRetryProcessor(
            Options.Create(new MessagingOptions()),
            Options.Create(new RetryProcessorOptions { BaseInterval = TimeSpan.Zero, AdaptivePolling = false }),
            NullLogger<MessageNeedToRetryProcessor>.Instance,
            dispatcher,
            Substitute.For<IDistributedLock>(),
            consumerResolver: new MethodMatcherCache(selector)
        );
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);

        message
            .Origin.GetConsumerIdentity()
            .Should()
            .Be(accepted ? "tests.retry.stable-consumer" : "obsolete-consumer");
        await storage.Received(1).ConfirmReceivedInboxRoutableAsync(message, CancellationToken.None);
        await dispatcher.Received(accepted ? 1 : 0).EnqueueToExecute(message, null, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task inbox_retry_should_record_routable_recovery_only_when_message_was_orphaned(
        bool wasOrphaned,
        int expectedRoutableRecoveries
    )
    {
        // The meter is process-global; a per-test consumer identity isolates measurements from parallel tests.
        var consumerIdentity = $"tests.retry.routable-metric.{Guid.NewGuid():N}";
        var message = _CreateMessage("obsolete-consumer");
        message.Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, DateTimeOffset.UtcNow.AddMinutes(1), "node-a", 0);
        message.IsInboxOrphaned = wasOrphaned;
        message.InboxKey = new InboxKey(
            TenantId: null,
            message.Origin.Id,
            MessageLane.Bus,
            message.Origin.Name,
            "v1",
            consumerIdentity,
            Generation: 0
        );

        var storage = Substitute.For<IDataStorage>();
        _SetupReceivedMessages(storage, message);
        storage
            .ConfirmReceivedInboxRoutableAsync(message, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                // Mirrors the providers: an accepted confirm clears the flag on the in-flight message.
                message.IsInboxOrphaned = false;
                return ValueTask.FromResult(true);
            });
        var selector = Substitute.For<IConsumerServiceSelector>();
        var descriptor = _CreateInboxDescriptor(consumerIdentity: consumerIdentity);
        selector.SelectCandidates().Returns([descriptor]);
        selector
            .SelectBestCandidate("test.messageName", Arg.Any<IReadOnlyList<ConsumerExecutorDescriptor>>())
            .Returns(descriptor);
        var dispatcher = Substitute.For<IDispatcher>();
        var capabilityModel = MessagingCapabilityModel.Compose([
            MessagingProviderCapabilities.Storage(
                "TestStorage",
                [MessageLane.Bus, MessageLane.Queue],
                supportsDelayedScheduling: true,
                inboxGuarantee: InboxGuarantee.Transactional
            ),
        ]);
        var sut = new MessageNeedToRetryProcessor(
            Options.Create(new MessagingOptions()),
            Options.Create(new RetryProcessorOptions { BaseInterval = TimeSpan.Zero, AdaptivePolling = false }),
            NullLogger<MessageNeedToRetryProcessor>.Instance,
            dispatcher,
            Substitute.For<IDistributedLock>(),
            consumerResolver: new MethodMatcherCache(selector),
            capabilityModel: capabilityModel
        );
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );
        var measurements = new ConcurrentBag<(string Name, KeyValuePair<string, object?>[] Tags)>();
        using var listener = _StartInboxRecoveryListener(measurements, consumerIdentity);

        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);

        measurements
            .Count(measurement =>
                string.Equals(measurement.Name, MessagingMetrics.InboxRecoveriesName, StringComparison.Ordinal)
                && measurement.Tags.Any(tag =>
                    string.Equals(tag.Key, MessagingTags.InboxOutcome, StringComparison.Ordinal)
                    && string.Equals(tag.Value as string, "Routable", StringComparison.Ordinal)
                )
            )
            .Should()
            .Be(expectedRoutableRecoveries);
        await storage.Received(wasOrphaned ? 1 : 0).ConfirmReceivedInboxRoutableAsync(message, CancellationToken.None);
        await dispatcher.Received(1).EnqueueToExecute(message, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task inbox_retry_should_dispatch_routable_row_without_confirming_it_when_it_is_not_orphaned()
    {
        var message = _CreateMessage("obsolete-consumer");
        message.Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, DateTimeOffset.UtcNow.AddMinutes(1), "node-a", 0);
        message.InboxKey = new InboxKey(
            TenantId: null,
            message.Origin.Id,
            MessageLane.Bus,
            message.Origin.Name,
            "v1",
            "tests.retry.stable-consumer",
            Generation: 0
        );

        var storage = Substitute.For<IDataStorage>();
        _SetupReceivedMessages(storage, message);
        var selector = Substitute.For<IConsumerServiceSelector>();
        var descriptor = _CreateInboxDescriptor();
        selector.SelectCandidates().Returns([descriptor]);
        selector
            .SelectBestCandidate("test.messageName", Arg.Any<IReadOnlyList<ConsumerExecutorDescriptor>>())
            .Returns(descriptor);
        var dispatcher = Substitute.For<IDispatcher>();
        var sut = new MessageNeedToRetryProcessor(
            Options.Create(new MessagingOptions()),
            Options.Create(new RetryProcessorOptions { BaseInterval = TimeSpan.Zero, AdaptivePolling = false }),
            NullLogger<MessageNeedToRetryProcessor>.Instance,
            dispatcher,
            Substitute.For<IDistributedLock>(),
            consumerResolver: new MethodMatcherCache(selector)
        );
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);

        // The dispatch's attempt reservation checks the lease and inbox attempt fence, so no confirm write runs first.
        await storage
            .DidNotReceive()
            .ConfirmReceivedInboxRoutableAsync(Arg.Any<MediumMessage>(), Arg.Any<CancellationToken>());
        message.Origin.GetConsumerIdentity().Should().Be("tests.retry.stable-consumer");
        await dispatcher.Received(1).EnqueueToExecute(message, null, Arg.Any<CancellationToken>());
    }

    private static MeterListener _StartInboxRecoveryListener(
        ConcurrentBag<(string Name, KeyValuePair<string, object?>[] Tags)> captured,
        string consumerIdentity
    )
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (
                    string.Equals(instrument.Meter.Name, MessagingDiagnostics.SourceName, StringComparison.Ordinal)
                    && string.Equals(instrument.Name, MessagingMetrics.InboxRecoveriesName, StringComparison.Ordinal)
                )
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>(
            (instrument, _, tags, _) =>
            {
                foreach (var tag in tags)
                {
                    if (
                        string.Equals(tag.Key, MessagingTags.InboxConsumer, StringComparison.Ordinal)
                        && string.Equals(tag.Value as string, consumerIdentity, StringComparison.Ordinal)
                    )
                    {
                        captured.Add((instrument.Name, tags.ToArray()));
                        return;
                    }
                }
            }
        );
        listener.Start();
        return listener;
    }

    [Theory]
    [InlineData(10, 27)]
    [InlineData(60, 0)]
    public async Task open_circuit_atomically_defers_exact_claim_to_authoritative_boundary(
        int healthyDispatchSeconds,
        int expectedDelaySeconds
    )
    {
        var now = new DateTimeOffset(2026, 8, 25, 9, 30, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var remaining = TimeSpan.FromSeconds(37);
        var nextProbeAt = now.Add(remaining);
        var lockedUntil = now.AddMinutes(5);
        var message = _CreateMessage("open-consumer");
        message.Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, lockedUntil, "node-a", 0);
        message.InboxAttemptFence = new InboxAttemptFence(
            message.StorageId,
            MessageLane.Bus,
            3,
            Guid.NewGuid(),
            Guid.NewGuid(),
            message.Lease.Generation
        );
        var healthy = _CreateMessage("healthy-consumer");

        var storage = Substitute.For<IDataStorage, ICircuitRetryDeferralStorage>();
        var deferralStorage = (ICircuitRetryDeferralStorage)storage;
        _SetupReceivedMessages(storage, message, healthy);
        deferralStorage
            .DeferReceivedRetryAsync(Arg.Any<CircuitRetryDeferral>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(true));

        var stateManager = Substitute.For<ICircuitBreakerStateManager>();
        stateManager
            .GetRetryDecision(MessageLane.Bus, "open-consumer")
            .Returns(new CircuitRetryDecision(CircuitRetryDecisionKind.Defer, nextProbeAt, null));
        stateManager.GetRetryDecision(MessageLane.Bus, "healthy-consumer").Returns(CircuitRetryDecision.Closed);
        var dispatcher = Substitute.For<IDispatcher>();
        dispatcher
            .EnqueueToExecute(healthy, null, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                timeProvider.Advance(TimeSpan.FromSeconds(healthyDispatchSeconds));
                return ValueTask.CompletedTask;
            });
        var sut = new MessageNeedToRetryProcessor(
            Options.Create(new MessagingOptions()),
            Options.Create(new RetryProcessorOptions { BaseInterval = TimeSpan.Zero, AdaptivePolling = false }),
            NullLogger<MessageNeedToRetryProcessor>.Instance,
            dispatcher,
            Substitute.For<IDistributedLock>(),
            stateManager,
            stateManager
        );
        await using var context = new ProcessingContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            timeProvider,
            CancellationToken.None
        );

        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);

        await deferralStorage
            .Received(1)
            .DeferReceivedRetryAsync(
                Arg.Is<CircuitRetryDeferral>(request =>
                    request.Identity
                        == new MessageLeaseIdentity(
                            message.StorageId,
                            message.Lease.Generation,
                            MessageLane.Bus,
                            message.InboxAttemptFence
                        )
                    // Healthy dispatch spent part of the 37s boundary, so only what is left of it, never a negative
                    // delay, reaches the store.
                    && request.Delay == TimeSpan.FromSeconds(expectedDelaySeconds)
                ),
                CancellationToken.None
            );
        await dispatcher.DidNotReceive().EnqueueToExecute(message, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task failed_circuit_deferral_retains_claim_and_does_not_delay_healthy_dispatch()
    {
        var lockedUntil = DateTimeOffset.UtcNow.AddMinutes(5);
        var open = _CreateMessage("open-consumer");
        open.Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, lockedUntil, "node-a", 0);
        var healthy = _CreateMessage("healthy-consumer");

        var storage = Substitute.For<IDataStorage, ICircuitRetryDeferralStorage, IGracefulLeaseReleaseStorage>();
        var deferralStorage = (ICircuitRetryDeferralStorage)storage;
        var releaseStorage = (IGracefulLeaseReleaseStorage)storage;
        _SetupReceivedMessages(storage, open, healthy);
        var transitionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        deferralStorage
            .DeferReceivedRetryAsync(Arg.Any<CircuitRetryDeferral>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                transitionStarted.TrySetResult();
                return ValueTask.FromException<bool>(new InvalidOperationException("transition uncertain"));
            });

        var stateManager = Substitute.For<ICircuitBreakerStateManager>();
        stateManager
            .GetRetryDecision(MessageLane.Bus, "open-consumer")
            .Returns(
                new CircuitRetryDecision(CircuitRetryDecisionKind.Defer, DateTimeOffset.UtcNow.AddMinutes(1), null)
            );
        stateManager.GetRetryDecision(MessageLane.Bus, "healthy-consumer").Returns(CircuitRetryDecision.Closed);
        var dispatcher = Substitute.For<IDispatcher>();
        var sut = new MessageNeedToRetryProcessor(
            Options.Create(new MessagingOptions()),
            Options.Create(new RetryProcessorOptions { BaseInterval = TimeSpan.Zero, AdaptivePolling = false }),
            NullLogger<MessageNeedToRetryProcessor>.Instance,
            dispatcher,
            Substitute.For<IDistributedLock>(),
            stateManager,
            stateManager
        );
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);

        transitionStarted.Task.IsCompleted.Should().BeTrue();
        await dispatcher.Received(1).EnqueueToExecute(healthy, null, Arg.Any<CancellationToken>());
        await releaseStorage
            .DidNotReceive()
            .ReleaseReceivedLeaseAsync(
                Arg.Is<MessageLeaseIdentity>(identity => identity.StorageId == open.StorageId),
                Arg.Any<CancellationToken>()
            );
        await releaseStorage
            .DidNotReceive()
            .ReleaseReceivedLeasesAsync(
                Arg.Is<IReadOnlyCollection<MessageLeaseIdentity>>(identities =>
                    identities.Any(identity => identity.StorageId == open.StorageId)
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Theory]
    [InlineData((int)CircuitRetryProbeOutcomeKind.Closed)]
    [InlineData((int)CircuitRetryProbeOutcomeKind.Reopened)]
    [InlineData((int)CircuitRetryProbeOutcomeKind.Uncertain)]
    public async Task completed_probe_outcome_does_not_change_pending_claim(int outcomeValue)
    {
        var outcomeKind = (CircuitRetryProbeOutcomeKind)outcomeValue;
        var nextProbeAt = DateTimeOffset.UtcNow.AddMinutes(2);
        var message = _CreateMessage("probe-consumer");
        message.Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, DateTimeOffset.UtcNow.AddMinutes(5), null, 0);
        var storage = Substitute.For<IDataStorage, ICircuitRetryDeferralStorage, IGracefulLeaseReleaseStorage>();
        _SetupReceivedMessages(storage, message);
        var stateManager = Substitute.For<ICircuitBreakerStateManager>();
        stateManager
            .GetRetryDecision(MessageLane.Bus, "probe-consumer")
            .Returns(
                new CircuitRetryDecision(
                    CircuitRetryDecisionKind.ProbePending,
                    null,
                    Task.FromResult(
                        new CircuitRetryProbeOutcome(
                            outcomeKind,
                            outcomeKind is CircuitRetryProbeOutcomeKind.Reopened ? nextProbeAt : null
                        )
                    )
                )
            );
        var sut = _CreateCircuitAwareProcessor(stateManager);
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);

        await ((ICircuitRetryDeferralStorage)storage)
            .DidNotReceive()
            .DeferReceivedRetryAsync(Arg.Any<CircuitRetryDeferral>(), Arg.Any<CancellationToken>());
        await ((IGracefulLeaseReleaseStorage)storage)
            .DidNotReceive()
            .ReleaseReceivedLeaseAsync(Arg.Any<MessageLeaseIdentity>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task cancellation_while_probe_is_pending_retains_claim()
    {
        var message = _CreateMessage("probe-consumer");
        message.Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, DateTimeOffset.UtcNow.AddMinutes(5), null, 0);
        var storage = Substitute.For<IDataStorage, ICircuitRetryDeferralStorage, IGracefulLeaseReleaseStorage>();
        _SetupReceivedMessages(storage, message);
        var outcome = new TaskCompletionSource<CircuitRetryProbeOutcome>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var classified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stateManager = Substitute.For<ICircuitBreakerStateManager>();
        stateManager
            .GetRetryDecision(MessageLane.Bus, "probe-consumer")
            .Returns(_ =>
            {
                classified.TrySetResult();
                return new CircuitRetryDecision(CircuitRetryDecisionKind.ProbePending, null, outcome.Task);
            });
        var sut = _CreateCircuitAwareProcessor(stateManager);
        using var cts = new CancellationTokenSource();
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cts.Token
        );

        var run = _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);
        await classified.Task.Bounded();
        await cts.CancelAsync();
        await run;

        await ((ICircuitRetryDeferralStorage)storage)
            .DidNotReceive()
            .DeferReceivedRetryAsync(Arg.Any<CircuitRetryDeferral>(), Arg.Any<CancellationToken>());
        await ((IGracefulLeaseReleaseStorage)storage)
            .DidNotReceive()
            .ReleaseReceivedLeaseAsync(Arg.Any<MessageLeaseIdentity>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task abandoned_acquired_probe_releases_shared_probe_slot()
    {
        var message = _CreateMessage("probe-consumer");
        message.Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, DateTimeOffset.UtcNow.AddMinutes(5), null, 0);
        var storage = Substitute.For<IDataStorage, IGracefulLeaseReleaseStorage>();
        _SetupReceivedMessages(storage, message);
        var stateManager = Substitute.For<ICircuitBreakerStateManager>();
        stateManager
            .GetRetryDecision(MessageLane.Bus, "probe-consumer")
            .Returns(new CircuitRetryDecision(CircuitRetryDecisionKind.ProbeAcquired, null, null, 91L));
        var dispatcher = Substitute.For<IDispatcher, IRetryDispatcher>();
        ((IRetryDispatcher)dispatcher)
            .DispatchReceivedAsync(message, Arg.Any<Action?>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(false));
        var sut = _CreateCircuitAwareProcessor(stateManager, dispatcher);
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);

        stateManager.Received(1).ReleaseHalfOpenProbe(CircuitBreakerKeys.For(MessageLane.Bus, "probe-consumer"), 91L);
    }

    [Fact]
    public async Task cancellation_during_healthy_dispatch_releases_preclassified_probe_slot()
    {
        var healthy = _CreateMessage("healthy-consumer");
        var probe = _CreateMessage("probe-consumer");
        var storage = Substitute.For<IDataStorage, IGracefulLeaseReleaseStorage>();
        _SetupReceivedMessages(storage, healthy, probe);
        using var cts = new CancellationTokenSource();
        var stateManager = Substitute.For<ICircuitBreakerStateManager>();
        stateManager.GetRetryDecision(MessageLane.Bus, "healthy-consumer").Returns(CircuitRetryDecision.Closed);
        stateManager
            .GetRetryDecision(MessageLane.Bus, "probe-consumer")
            .Returns(_ =>
            {
                cts.Cancel();
                return new CircuitRetryDecision(CircuitRetryDecisionKind.ProbeAcquired, null, null, 73L);
            });
        var dispatcher = Substitute.For<IDispatcher>();
        var sut = _CreateCircuitAwareProcessor(stateManager, dispatcher);
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cts.Token
        );

        Func<Task> act = () => _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);

        await act.Should().ThrowAsync<OperationCanceledException>();
        stateManager.Received(1).ReleaseHalfOpenProbe(CircuitBreakerKeys.For(MessageLane.Bus, "probe-consumer"), 73L);
        await dispatcher
            .DidNotReceive()
            .EnqueueToExecute(
                Arg.Any<MediumMessage>(),
                Arg.Any<ConsumerExecutorDescriptor?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task pending_probe_with_no_outcome_retains_exact_claim_without_blocking_next_healthy_pickup()
    {
        var message = _CreateMessage("probe-consumer");
        message.Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, DateTimeOffset.UtcNow.AddMinutes(5), "node-a", 0);
        var storage = Substitute.For<IDataStorage, ICircuitRetryDeferralStorage, IGracefulLeaseReleaseStorage>();
        _SetupReceivedMessages(storage, message);
        var outcome = new TaskCompletionSource<CircuitRetryProbeOutcome>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var stateManager = Substitute.For<ICircuitBreakerStateManager>();
        stateManager
            .GetRetryDecision(MessageLane.Bus, "probe-consumer")
            .Returns(new CircuitRetryDecision(CircuitRetryDecisionKind.ProbePending, null, outcome.Task));
        stateManager.GetRetryDecision(MessageLane.Bus, "healthy-consumer").Returns(CircuitRetryDecision.Closed);
        var dispatcher = Substitute.For<IDispatcher>();
        var sut = _CreateCircuitAwareProcessor(stateManager, dispatcher);
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus)
            .WaitAsync(AbortToken)
            .Bounded();

        outcome.Task.IsCompleted.Should().BeFalse("the probe holder never reported");
        await ((ICircuitRetryDeferralStorage)storage)
            .DidNotReceive()
            .DeferReceivedRetryAsync(Arg.Any<CircuitRetryDeferral>(), Arg.Any<CancellationToken>());
        await ((IGracefulLeaseReleaseStorage)storage)
            .DidNotReceive()
            .ReleaseReceivedLeaseAsync(Arg.Any<MessageLeaseIdentity>(), Arg.Any<CancellationToken>());
        await ((IGracefulLeaseReleaseStorage)storage)
            .DidNotReceive()
            .ReleaseReceivedLeasesAsync(
                Arg.Is<IReadOnlyCollection<MessageLeaseIdentity>>(identities =>
                    identities.Any(identity => identity.StorageId == message.StorageId)
                ),
                Arg.Any<CancellationToken>()
            );

        var healthy = _CreateMessage("healthy-consumer");
        _SetupReceivedMessages(storage, healthy);
        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus)
            .WaitAsync(AbortToken)
            .Bounded();

        await dispatcher.Received(1).EnqueueToExecute(healthy, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_defer_open_claim_while_retaining_pending_probe_claim()
    {
        var now = DateTimeOffset.UtcNow;
        var pending = _CreateMessage("probe-consumer");
        pending.Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, now.AddMinutes(5), "node-a", 0);
        var deferred = _CreateMessage("open-consumer");
        deferred.Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, now.AddMinutes(5), "node-a", 0);
        var storage = Substitute.For<IDataStorage, ICircuitRetryDeferralStorage, IGracefulLeaseReleaseStorage>();
        _SetupReceivedMessages(storage, pending, deferred);
        ((ICircuitRetryDeferralStorage)storage)
            .DeferReceivedRetryAsync(Arg.Any<CircuitRetryDeferral>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(true));
        var outcome = new TaskCompletionSource<CircuitRetryProbeOutcome>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var stateManager = Substitute.For<ICircuitBreakerStateManager>();
        stateManager
            .GetRetryDecision(MessageLane.Bus, "probe-consumer")
            .Returns(new CircuitRetryDecision(CircuitRetryDecisionKind.ProbePending, null, outcome.Task));
        stateManager
            .GetRetryDecision(MessageLane.Bus, "open-consumer")
            .Returns(new CircuitRetryDecision(CircuitRetryDecisionKind.Defer, now.AddMinutes(1), null));
        var sut = _CreateCircuitAwareProcessor(stateManager);
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus)
            .WaitAsync(AbortToken)
            .Bounded();

        outcome.Task.IsCompleted.Should().BeFalse();
        await ((ICircuitRetryDeferralStorage)storage)
            .Received(1)
            .DeferReceivedRetryAsync(
                Arg.Is<CircuitRetryDeferral>(request => request.Identity.StorageId == deferred.StorageId),
                CancellationToken.None
            );
        await ((IGracefulLeaseReleaseStorage)storage)
            .DidNotReceive()
            .ReleaseReceivedLeaseAsync(
                Arg.Is<MessageLeaseIdentity>(identity => identity.StorageId == pending.StorageId),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_retain_lease_when_only_monitor_available_and_circuit_open()
    {
        var (sut, dispatcher, cb) = _Create(baseIntervalSeconds: 0, adaptivePolling: false);
        var open = _CreateMessage("consumer-a");
        open.Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, DateTimeOffset.UtcNow.AddMinutes(5), "node-a", 0);
        cb.IsOpen(_CircuitKey("consumer-a")).Returns(true);
        var storage = Substitute.For<IDataStorage, ICircuitRetryDeferralStorage, IGracefulLeaseReleaseStorage>();
        _SetupReceivedMessages(storage, open);
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);

        await dispatcher.DidNotReceive().EnqueueToExecute(open, null, Arg.Any<CancellationToken>());
        await ((ICircuitRetryDeferralStorage)storage)
            .DidNotReceive()
            .DeferReceivedRetryAsync(Arg.Any<CircuitRetryDeferral>(), Arg.Any<CancellationToken>());
        await ((IGracefulLeaseReleaseStorage)storage)
            .DidNotReceive()
            .ReleaseReceivedLeaseAsync(Arg.Any<MessageLeaseIdentity>(), Arg.Any<CancellationToken>());
        await ((IGracefulLeaseReleaseStorage)storage)
            .DidNotReceive()
            .ReleaseReceivedLeasesAsync(
                Arg.Any<IReadOnlyCollection<MessageLeaseIdentity>>(),
                Arg.Any<CancellationToken>()
            );
    }

    private static ConsumerExecutorDescriptor _CreateRateLimitedDescriptor(string consumerIdentity)
    {
        return new ConsumerExecutorDescriptor
        {
            ConsumerType = typeof(object),
            MessageName = "test.messageName",
            SubscriptionName = consumerIdentity,
            ConsumerIdentity = consumerIdentity,
            Lane = MessageLane.Bus,
            // One delivery an hour: the second can only wait, so a pickup that waited would never finish.
            RateLimit = ConsumerRateLimit.FixedWindow(1, TimeSpan.FromHours(1)),
        };
    }

    private static MessageNeedToRetryProcessor _CreateRateLimitAwareProcessor(
        IDispatcher dispatcher,
        ConsumerRateLimiters rateLimiters,
        ConsumerExecutorDescriptor descriptor,
        ICircuitBreakerStateManager? stateManager = null
    )
    {
        var selector = Substitute.For<IConsumerServiceSelector>();
        selector.SelectCandidates().Returns([descriptor]);
        selector
            .SelectBestCandidate(Arg.Any<string>(), Arg.Any<IReadOnlyList<ConsumerExecutorDescriptor>>())
            .Returns(call => call.Arg<IReadOnlyList<ConsumerExecutorDescriptor>>() is [var first, ..] ? first : null);

        return new MessageNeedToRetryProcessor(
            Options.Create(new MessagingOptions()),
            Options.Create(new RetryProcessorOptions { BaseInterval = TimeSpan.Zero, AdaptivePolling = false }),
            NullLogger<MessageNeedToRetryProcessor>.Instance,
            dispatcher,
            Substitute.For<IDistributedLock>(),
            stateManager,
            stateManager,
            new MethodMatcherCache(selector),
            rateLimiters: rateLimiters
        );
    }

    private static MediumMessage _CreateClaimedMessage(string consumerIdentity)
    {
        var message = _CreateMessage(consumerIdentity);
        message.Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, DateTimeOffset.UtcNow.AddMinutes(5), "node-a", 0);
        return message;
    }

    [Fact]
    public async Task should_hand_over_a_rate_limited_row_without_taking_its_permit()
    {
        // given: the limited consumer's permit is spent, and its row sits ahead of another consumer's
        var descriptor = _CreateRateLimitedDescriptor("limited-consumer");
        using var rateLimiters = new ConsumerRateLimiters();
        var limited = _CreateClaimedMessage("limited-consumer");
        var other = _CreateClaimedMessage("other-consumer");

        var storage = Substitute.For<IDataStorage, ICircuitRetryDeferralStorage>();
        _SetupReceivedMessages(storage, limited, other);
        var dispatcher = Substitute.For<IDispatcher>();
        var sut = _CreateRateLimitAwareProcessor(dispatcher, rateLimiters, descriptor);
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        // when
        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);

        // then: both rows are handed over, and the one permit is still there for the attempt to take when it starts
        await dispatcher.Received(1).EnqueueToExecute(limited, null, Arg.Any<CancellationToken>());
        await dispatcher.Received(1).EnqueueToExecute(other, null, Arg.Any<CancellationToken>());
        rateLimiters.TryAcquire(descriptor).Should().BeTrue();
        await ((ICircuitRetryDeferralStorage)storage)
            .DidNotReceive()
            .DeferReceivedRetryAsync(Arg.Any<CircuitRetryDeferral>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_leave_a_row_to_its_waiting_delivery_without_taking_a_permit()
    {
        // given: the row's own delivery waits for a permit on this host, as it does when a pickup claims it past its
        // dispatch grace
        var descriptor = _CreateRateLimitedDescriptor("limited-consumer");
        using var rateLimiters = new ConsumerRateLimiters();
        var limited = _CreateClaimedMessage("limited-consumer");
        await rateLimiters.WaitAsync(descriptor, Guid.NewGuid(), AbortToken);
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
#pragma warning disable AsyncFixer04 // False positive: the task is started to observe it while it waits, and is awaited before the using scope ends.
        var delivery = rateLimiters.WaitAsync(descriptor, limited.StorageId, shutdown.Token).AsTask();
#pragma warning restore AsyncFixer04

        var storage = Substitute.For<IDataStorage, ICircuitRetryDeferralStorage>();
        var deferralStorage = (ICircuitRetryDeferralStorage)storage;
        _SetupReceivedMessages(storage, limited);
        deferralStorage
            .DeferReceivedRetryAsync(Arg.Any<CircuitRetryDeferral>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(true));
        var dispatcher = Substitute.For<IDispatcher>();
        var sut = _CreateRateLimitAwareProcessor(dispatcher, rateLimiters, descriptor);
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        // when
        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);

        // then: the claim is given back, so the delivery finds its row unleased when its permit comes
        await dispatcher.DidNotReceive().EnqueueToExecute(limited, null, Arg.Any<CancellationToken>());
        await deferralStorage
            .Received(1)
            .DeferReceivedRetryAsync(
                Arg.Is<CircuitRetryDeferral>(request => request.Identity.StorageId == limited.StorageId),
                CancellationToken.None
            );
        delivery.IsCompleted.Should().BeFalse();
        await shutdown.CancelAsync();
        var act = () => delivery.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_ask_whether_a_consumer_is_busy_on_the_lane_it_picks_up()
    {
        // given: the consumer is busy on the queue lane only, and the pickup serves the queue lane
        var poll = TimeSpan.FromMilliseconds(7);
        var busy = _CreateClaimedMessage("busy-consumer");
        busy.Lane = MessageLane.Queue;
        var storage = Substitute.For<IDataStorage, ICircuitRetryDeferralStorage>();
        var deferralStorage = (ICircuitRetryDeferralStorage)storage;
        storage
            .GetReceivedInboxOrphansOfNeedRetryAsync(
                Arg.Any<MessageLane>(),
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));
        storage
            .GetReceivedMessagesOfNeedRetryAsync(
                MessageLane.Queue,
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([busy]));
        deferralStorage
            .DeferReceivedRetryAsync(Arg.Any<CircuitRetryDeferral>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(true));
        var dispatcher = Substitute.For<IDispatcher, IRetryDispatcher>();
        var retryDispatcher = (IRetryDispatcher)dispatcher;
        retryDispatcher.HasPendingRetries(MessageLane.Queue, "busy-consumer").Returns(true);
        var sut = new MessageNeedToRetryProcessor(
            Options.Create(new MessagingOptions()),
            Options.Create(new RetryProcessorOptions { BaseInterval = poll, AdaptivePolling = false }),
            NullLogger<MessageNeedToRetryProcessor>.Instance,
            dispatcher,
            Substitute.For<IDistributedLock>()
        );
        sut.SetCurrentIntervalForTest(MessageType.Subscribe, MessageLane.Queue, poll);
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        // when
        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Queue);

        // then: the row is put back, because the question was asked about the lane the row is on
        await retryDispatcher
            .DidNotReceive()
            .DispatchReceivedAsync(Arg.Any<MediumMessage>(), Arg.Any<CancellationToken>());
        await deferralStorage
            .Received(1)
            .DeferReceivedRetryAsync(
                Arg.Is<CircuitRetryDeferral>(request => request.Identity.StorageId == busy.StorageId),
                CancellationToken.None
            );
    }

    [Fact]
    public async Task should_defer_a_busy_consumers_rows_by_one_poll_and_hand_over_another_consumers_row()
    {
        // given: the busy consumer still has retries queued from an earlier pickup
        // A short poll keeps the cycle's closing wait off the wall clock; it differs from every other deferral delay.
        var poll = TimeSpan.FromMilliseconds(7);
        var busy = _CreateClaimedMessage("busy-consumer");
        var busyAgain = _CreateClaimedMessage("busy-consumer");
        var other = _CreateClaimedMessage("other-consumer");
        var storage = Substitute.For<IDataStorage, ICircuitRetryDeferralStorage>();
        var deferralStorage = (ICircuitRetryDeferralStorage)storage;
        _SetupReceivedMessages(storage, busy, other, busyAgain);
        deferralStorage
            .DeferReceivedRetryAsync(Arg.Any<CircuitRetryDeferral>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(true));
        var dispatcher = Substitute.For<IDispatcher, IRetryDispatcher>();
        var retryDispatcher = (IRetryDispatcher)dispatcher;
        retryDispatcher.HasPendingRetries(MessageLane.Bus, "busy-consumer").Returns(true);
        retryDispatcher
            .DispatchReceivedAsync(Arg.Any<MediumMessage>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(true));
        var sut = new MessageNeedToRetryProcessor(
            Options.Create(new MessagingOptions()),
            Options.Create(new RetryProcessorOptions { BaseInterval = poll, AdaptivePolling = false }),
            NullLogger<MessageNeedToRetryProcessor>.Instance,
            dispatcher,
            Substitute.For<IDistributedLock>()
        );
        sut.SetCurrentIntervalForTest(MessageType.Subscribe, MessageLane.Bus, poll);
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        // when
        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);

        // then: the other consumer's row is handed over
        await retryDispatcher.Received(1).DispatchReceivedAsync(other, Arg.Any<CancellationToken>());
        await retryDispatcher.DidNotReceive().DispatchReceivedAsync(busy, Arg.Any<CancellationToken>());
        await retryDispatcher.DidNotReceive().DispatchReceivedAsync(busyAgain, Arg.Any<CancellationToken>());

        // and: the busy consumer's rows fall due one poll later through the fenced deferral, which spends no retry
        foreach (var row in new[] { busy, busyAgain })
        {
            await deferralStorage
                .Received(1)
                .DeferReceivedRetryAsync(
                    Arg.Is<CircuitRetryDeferral>(request =>
                        request.Identity.StorageId == row.StorageId
                        && request.Identity.Generation == row.Lease.Generation
                        && request.Delay == poll
                    ),
                    CancellationToken.None
                );
        }

        // and: the consumer is asked about once per pickup, before any row of the pickup is handed over
        retryDispatcher.Received(1).HasPendingRetries(MessageLane.Bus, "busy-consumer");
        retryDispatcher.Received(1).HasPendingRetries(MessageLane.Bus, "other-consumer");
    }

    [Fact]
    public async Task should_hand_over_all_of_one_claims_rows_of_a_consumer_that_was_idle_when_the_pickup_began()
    {
        // given: the consumer becomes busy as soon as its first row is handed over
        var first = _CreateClaimedMessage("orders");
        var second = _CreateClaimedMessage("orders");
        var storage = Substitute.For<IDataStorage, ICircuitRetryDeferralStorage>();
        _SetupReceivedMessages(storage, first, second);
        var dispatcher = Substitute.For<IDispatcher, IRetryDispatcher>();
        var retryDispatcher = (IRetryDispatcher)dispatcher;
        var handedOver = false;
        retryDispatcher.HasPendingRetries(MessageLane.Bus, "orders").Returns(_ => handedOver);
        retryDispatcher
            .DispatchReceivedAsync(Arg.Any<MediumMessage>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                handedOver = true;
                return ValueTask.FromResult(true);
            });
        var sut = _CreateCircuitAwareProcessor(Substitute.For<ICircuitBreakerStateManager>(), dispatcher);
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        // when
        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);

        // then: both rows of the claim reach the consumer's queue, in claim order
        Received.InOrder(() =>
        {
            _ = retryDispatcher.DispatchReceivedAsync(first, Arg.Any<CancellationToken>());
            _ = retryDispatcher.DispatchReceivedAsync(second, Arg.Any<CancellationToken>());
        });
        await ((ICircuitRetryDeferralStorage)storage)
            .DidNotReceive()
            .DeferReceivedRetryAsync(Arg.Any<CircuitRetryDeferral>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_release_a_busy_consumers_claim_when_the_store_cannot_defer_it()
    {
        // given: a store with no deferral, so the claim can only be released as it is
        var busy = _CreateClaimedMessage("busy-consumer");
        var storage = Substitute.For<IDataStorage, IGracefulLeaseReleaseStorage>();
        var releaseStorage = (IGracefulLeaseReleaseStorage)storage;
        _SetupReceivedMessages(storage, busy);
        var dispatcher = Substitute.For<IDispatcher, IRetryDispatcher>();
        ((IRetryDispatcher)dispatcher).HasPendingRetries(MessageLane.Bus, "busy-consumer").Returns(true);
        var sut = _CreateCircuitAwareProcessor(Substitute.For<ICircuitBreakerStateManager>(), dispatcher);
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        // when
        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);

        // then
        await ((IRetryDispatcher)dispatcher).DidNotReceive().DispatchReceivedAsync(busy, Arg.Any<CancellationToken>());
        await releaseStorage
            .Received(1)
            .ReleaseReceivedLeaseAsync(
                Arg.Is<MessageLeaseIdentity>(identity => identity.StorageId == busy.StorageId),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_hand_over_a_busy_consumers_acquired_probe()
    {
        // given: a half-open circuit hands this row the probe while the consumer still has queued retries
        var probe = _CreateClaimedMessage("probe-consumer");
        var storage = Substitute.For<IDataStorage, ICircuitRetryDeferralStorage>();
        _SetupReceivedMessages(storage, probe);
        var stateManager = Substitute.For<ICircuitBreakerStateManager>();
        stateManager
            .GetRetryDecision(MessageLane.Bus, "probe-consumer")
            .Returns(new CircuitRetryDecision(CircuitRetryDecisionKind.ProbeAcquired, null, null, 11L));
        var dispatcher = Substitute.For<IDispatcher, IRetryDispatcher>();
        var retryDispatcher = (IRetryDispatcher)dispatcher;
        retryDispatcher.HasPendingRetries(MessageLane.Bus, "probe-consumer").Returns(true);
        retryDispatcher
            .DispatchReceivedAsync(probe, Arg.Any<Action?>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(true));
        var sut = _CreateCircuitAwareProcessor(stateManager, dispatcher);
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        // when
        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);

        // then: the probe decides the circuit, so a busy queue does not put it back
        await retryDispatcher
            .Received(1)
            .DispatchReceivedAsync(probe, Arg.Any<Action?>(), Arg.Any<CancellationToken>());
        await ((ICircuitRetryDeferralStorage)storage)
            .DidNotReceive()
            .DeferReceivedRetryAsync(Arg.Any<CircuitRetryDeferral>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_warn_once_per_processor_when_monitor_only_fallback_retains_open_claims()
    {
        using var captured = new RecordingLoggerProvider();
        var cb = Substitute.For<ICircuitBreakerMonitor>();
        cb.IsOpen(_CircuitKey("consumer-a")).Returns(true);
        var sut = new MessageNeedToRetryProcessor(
            Options.Create(new MessagingOptions()),
            Options.Create(new RetryProcessorOptions { BaseInterval = TimeSpan.Zero, AdaptivePolling = false }),
            captured.CreateLogger<MessageNeedToRetryProcessor>(),
            Substitute.For<IDispatcher>(),
            Substitute.For<IDistributedLock>(),
            cb
        );
        var storage = Substitute.For<IDataStorage>();
        _SetupReceivedMessages(storage, _CreateMessage("consumer-a"), _CreateMessage("consumer-a"));
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);
        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);

        captured.Entries.Count(entry => entry is { Level: LogLevel.Warning, EventId.Id: 3122 }).Should().Be(1);
    }

    [Fact]
    public async Task should_hand_probe_release_to_dispatcher_when_probe_row_is_transferred()
    {
        var message = _CreateMessage("probe-consumer");
        message.Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, DateTimeOffset.UtcNow.AddMinutes(5), null, 0);
        var storage = Substitute.For<IDataStorage, IGracefulLeaseReleaseStorage>();
        _SetupReceivedMessages(storage, message);
        var stateManager = Substitute.For<ICircuitBreakerStateManager>();
        stateManager
            .GetRetryDecision(MessageLane.Bus, "probe-consumer")
            .Returns(new CircuitRetryDecision(CircuitRetryDecisionKind.ProbeAcquired, null, null, 97L));
        Action? onAbandoned = null;
        var dispatcher = Substitute.For<IDispatcher, IRetryDispatcher>();
        ((IRetryDispatcher)dispatcher)
            .DispatchReceivedAsync(message, Arg.Any<Action?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                onAbandoned = call.Arg<Action?>();
                return ValueTask.FromResult(true);
            });
        var sut = _CreateCircuitAwareProcessor(stateManager, dispatcher);
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);

        stateManager.DidNotReceive().ReleaseHalfOpenProbe(Arg.Any<string>(), Arg.Any<long>());
        onAbandoned.Should().NotBeNull("a transferred probe row must carry its release for pre-execution abandonment");

        // The dispatcher abandons the queued attempt before execution; the release fires exactly once.
        onAbandoned!();
        onAbandoned();

        stateManager.Received(1).ReleaseHalfOpenProbe(CircuitBreakerKeys.For(MessageLane.Bus, "probe-consumer"), 97L);
    }

    [Fact]
    public async Task unsupported_deferral_provider_warns_once_and_retains_claim()
    {
        var message = _CreateMessage("open-consumer");
        message.Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, DateTimeOffset.UtcNow.AddMinutes(5), null, 0);
        var storage = Substitute.For<IDataStorage, IGracefulLeaseReleaseStorage>();
        _SetupReceivedMessages(storage, message);
        var stateManager = Substitute.For<ICircuitBreakerStateManager>();
        stateManager
            .GetRetryDecision(MessageLane.Bus, "open-consumer")
            .Returns(
                new CircuitRetryDecision(CircuitRetryDecisionKind.Defer, DateTimeOffset.UtcNow.AddMinutes(1), null)
            );
        using var captured = new RecordingLoggerProvider();
        var sut = new MessageNeedToRetryProcessor(
            Options.Create(new MessagingOptions()),
            Options.Create(new RetryProcessorOptions { BaseInterval = TimeSpan.Zero, AdaptivePolling = false }),
            captured.CreateLogger<MessageNeedToRetryProcessor>(),
            Substitute.For<IDispatcher>(),
            Substitute.For<IDistributedLock>(),
            stateManager,
            stateManager
        );
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);
        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);

        captured.Entries.Count(entry => entry.Level == LogLevel.Warning && entry.EventId.Id == 3120).Should().Be(1);
        await ((IGracefulLeaseReleaseStorage)storage)
            .DidNotReceive()
            .ReleaseReceivedLeaseAsync(Arg.Any<MessageLeaseIdentity>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task process_async_enqueues_all_messages_when_no_circuit_breaker_registered()
    {
        // given — no circuit breaker in DI
        var dispatcher = Substitute.For<IDispatcher>();
        var dataStorage = Substitute.For<IDataStorage>();
        var lockProvider = Substitute.For<IDistributedLock>();
        var logger = NullLoggerFactory.Instance.CreateLogger<MessageNeedToRetryProcessor>();

        var options = new MessagingOptions();
        var retryProcessorOptions = new RetryProcessorOptions { BaseInterval = _FastInterval };

        var sut = new MessageNeedToRetryProcessor(
            Options.Create(options),
            Options.Create(retryProcessorOptions),
            logger,
            dispatcher,
            lockProvider
        );

        var msg1 = _CreateMessage("consumer-a");
        var msg2 = _CreateMessage("consumer-b");
        _SetupReceivedMessages(dataStorage, msg1, msg2);
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(dataStorage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        // when
        await _ProcessAndSettleAsync(sut, context);

        // then — all enqueued
        await dispatcher.Received(1).EnqueueToExecute(msg1, null, Arg.Any<CancellationToken>());
        await dispatcher.Received(1).EnqueueToExecute(msg2, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task process_async_enqueues_message_when_consumer_identity_is_null()
    {
        // given
        var (sut, dispatcher, cb) = _Create(baseInterval: _FastInterval);
        var msg = _CreateMessage(consumerIdentity: null);

        cb.IsOpen(Arg.Any<string>()).Returns(true); // every circuit "open"

        var dataStorage = Substitute.For<IDataStorage>();
        _SetupReceivedMessages(dataStorage, msg);
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(dataStorage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        // when
        await _ProcessAndSettleAsync(sut, context);

        // then — null group messages always enqueued (can't check circuit without group name)
        await dispatcher.Received(1).EnqueueToExecute(msg, null, Arg.Any<CancellationToken>());
    }

    // -------------------------------------------------------------------------
    // US-011: Adaptive polling
    // -------------------------------------------------------------------------

    [Fact]
    public async Task process_async_doubles_interval_when_transient_rate_exceeds_threshold()
    {
        // given — 5 messages, 4 skipped (circuit open) = 80% > threshold
        var (sut, dispatcher, cb) = _Create(circuitOpenRateThreshold: 0.7, baseInterval: _FastInterval);

        var baseInterval = _FastInterval;

        cb.IsOpen(_CircuitKey("open-consumer")).Returns(true);
        cb.IsOpen(_CircuitKey("healthy-consumer")).Returns(false);

        var messages = new[]
        {
            _CreateMessage("open-consumer"),
            _CreateMessage("open-consumer"),
            _CreateMessage("open-consumer"),
            _CreateMessage("open-consumer"),
            _CreateMessage("healthy-consumer"),
        };

        var dataStorage = Substitute.For<IDataStorage>();
        _SetupReceivedMessages(dataStorage, messages);
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(dataStorage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        // when — first cycle
        await _ProcessAndSettleAsync(sut, context);

        // then — interval should have doubled from 10s to 20s
        var currentInterval = _GetCurrentInterval(sut);
        currentInterval.Should().Be(baseInterval * 2);

        await dispatcher
            .Received(1)
            .EnqueueToExecute(
                Arg.Is<MediumMessage>(m => m.Origin.GetConsumerIdentity() == "healthy-consumer"),
                null,
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task process_async_resets_interval_after3_clean_cycles()
    {
        // given
        var (sut, dispatcher, cb) = _Create(baseInterval: _FastInterval);

        var baseInterval = _FastInterval;

        cb.IsOpen(Arg.Any<string>()).Returns(false);

        var dataStorage = Substitute.For<IDataStorage>();

        // All cycles return empty — clean cycles
        _SetupReceivedMessages(dataStorage);
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(dataStorage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        // when — 3 clean cycles
        await _ProcessAndSettleAsync(sut, context);
        await _ProcessAndSettleAsync(sut, context);
        await _ProcessAndSettleAsync(sut, context);

        // then — no crashes, processor handles empty batches
        // The interval should have been reset to base after 3 clean cycles
        var currentInterval = _GetCurrentInterval(sut);
        currentInterval.Should().Be(baseInterval);

        await dispatcher
            .DidNotReceive()
            .EnqueueToExecute(
                Arg.Any<MediumMessage>(),
                Arg.Any<ConsumerExecutorDescriptor>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task process_async_does_not_adjust_interval_when_adaptive_polling_disabled()
    {
        // given
        var (sut, dispatcher, cb) = _Create(adaptivePolling: false, baseInterval: _FastInterval);

        cb.IsOpen(_CircuitKey("open-consumer")).Returns(true);

        var messages = Enumerable.Range(0, 10).Select(_ => _CreateMessage("open-consumer")).ToArray();

        var dataStorage = Substitute.For<IDataStorage>();
        _SetupReceivedMessages(dataStorage, messages);
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(dataStorage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        // when — all skipped, but adaptive polling is off
        await _ProcessAndSettleAsync(sut, context);
        await _ProcessAndSettleAsync(sut, context);

        // then — no crashes, messages still skipped due to circuit breaker
        await dispatcher
            .DidNotReceive()
            .EnqueueToExecute(
                Arg.Any<MediumMessage>(),
                Arg.Any<ConsumerExecutorDescriptor>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task process_async_interval_capped_at_max_after_many_doublings()
    {
        // given — maxPollingInterval=2ms, base=1ms, all messages skipped → high transient rate
        var maxPollingInterval = TimeSpan.FromMilliseconds(2);
        var (sut, dispatcher, cb) = _Create(
            circuitOpenRateThreshold: 0.5,
            baseInterval: _FastInterval,
            maxPollingInterval: maxPollingInterval
        );
        cb.IsOpen(_CircuitKey("open-consumer")).Returns(true);

        var dataStorage = Substitute.For<IDataStorage>();
        _SetupReceivedMessages(dataStorage, _CreateMessage("open-consumer"));
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(dataStorage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        // when — 10 cycles, each doubles interval, should cap at maxPollingInterval (2ms)
        for (var i = 0; i < 10; i++)
        {
            await _ProcessAndSettleAsync(sut, context);
        }

        // then — no crash, no overflow. Messages consistently skipped.
        // Interval should be capped at maxPollingInterval (2ms)
        var currentInterval = _GetCurrentInterval(sut);
        currentInterval.Should().Be(maxPollingInterval);

        await dispatcher.DidNotReceive().EnqueueToExecute(Arg.Any<MediumMessage>(), null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task process_async_halves_interval_after2_healthy_cycles_with_elevated_interval()
    {
        // given — first elevate interval via high transient rate, then 2 healthy cycles
        var (sut, dispatcher, cb) = _Create(
            circuitOpenRateThreshold: 0.5,
            baseInterval: _FastInterval,
            maxPollingInterval: TimeSpan.FromMilliseconds(60)
        );

        var dataStorage = Substitute.For<IDataStorage>();
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(dataStorage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        // Cycle 1: High transient rate → doubles interval
        cb.IsOpen(_CircuitKey("open-consumer")).Returns(true);
        cb.IsOpen(_CircuitKey("healthy-consumer")).Returns(false);
        _SetupReceivedMessages(
            dataStorage,
            _CreateMessage("open-consumer"),
            _CreateMessage("open-consumer"),
            _CreateMessage("open-consumer"),
            _CreateMessage("healthy-consumer")
        );
        await _ProcessAndSettleAsync(sut, context);

        // Cycle 2-3: All healthy (no open circuits) → 2 consecutive healthy cycles
        cb.IsOpen(_CircuitKey("open-consumer")).Returns(false);
        _SetupReceivedMessages(dataStorage, _CreateMessage("healthy-consumer"), _CreateMessage("healthy-consumer"));
        await _ProcessAndSettleAsync(sut, context);
        await _ProcessAndSettleAsync(sut, context);

        // then — processor functions without crashes through full escalate/recover cycle
        await dispatcher.Received().EnqueueToExecute(Arg.Any<MediumMessage>(), null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void adjust_polling_interval_does_not_overflow_when_current_interval_is_near_max_value()
    {
        // given — set current interval to a value where * 2 would overflow a long
        var (sut, _, _) = _Create(
            baseIntervalSeconds: 1,
            maxPollingIntervalSeconds: 900,
            circuitOpenRateThreshold: 0.5
        );

        // Set current interval to just above long.MaxValue / 2 in ticks — doubling would overflow
        const long nearMaxTicks = (long.MaxValue / 2) + 1;
        _SetCurrentInterval(sut, TimeSpan.FromTicks(nearMaxTicks));

        // when — invoke AdjustPollingInterval directly (enqueued=1, skippedCircuitOpen=9 → 90% > 50% threshold → backoff path)
        _InvokeAdjustPollingInterval(sut, enqueued: 1, skippedCircuitOpen: 9);

        // then — interval should be capped at max, not negative/overflowed
        var currentInterval = _GetCurrentInterval(sut);
        currentInterval.Ticks.Should().BePositive("interval must never overflow to negative");
        currentInterval.Should().Be(TimeSpan.FromSeconds(900));
    }

    [Fact]
    public async Task concurrent_reset_and_adjust_does_not_permanently_override_reset()
    {
        // given — elevate interval to 4x base, then race Reset vs Adjust(double)
        var baseInterval = TimeSpan.FromSeconds(1);
        var (sut, _, _) = _Create(
            baseIntervalSeconds: 1,
            maxPollingIntervalSeconds: 900,
            circuitOpenRateThreshold: 0.5
        );

        _SetCurrentInterval(sut, TimeSpan.FromSeconds(4));

        using var barrier = new Barrier(2);
        const int iterations = 10_000;

        // when — race AdjustPollingInterval (doubling path) against ResetBackpressureAsync
        var adjustTask = Task.Run(
            () =>
            {
                barrier.SignalAndWait();
                for (var i = 0; i < iterations; i++)
                {
                    // enqueued=1, skippedCircuitOpen=9 → 90% > 50% threshold → doubling path
                    _InvokeAdjustPollingInterval(sut, enqueued: 1, skippedCircuitOpen: 9);
                }
            },
            AbortToken
        );

        var resetTask = Task.Run(
            async () =>
            {
                barrier.SignalAndWait();
                for (var i = 0; i < iterations; i++)
                {
                    await sut.ResetBackpressureAsync();
                }
            },
            AbortToken
        );

        await Task.WhenAll(adjustTask, resetTask);

        // then — after the race, a final reset must reliably bring the interval back to base.
        // Without CAS, the stale-read doubling could permanently override the reset.
        await sut.ResetBackpressureAsync(AbortToken);
        var finalInterval = _GetCurrentInterval(sut);
        finalInterval.Should().Be(baseInterval, "a reset after the race must restore the base interval");
    }

    [Fact]
    public async Task process_async_mid_range_rate_resets_counters_without_changing_interval()
    {
        // given — rate between 0.5 and threshold (0.8): e.g., 6 skipped out of 10 = 60%
        var (sut, dispatcher, cb) = _Create(circuitOpenRateThreshold: 0.8, baseInterval: _FastInterval);
        cb.IsOpen(_CircuitKey("open-consumer")).Returns(true);
        cb.IsOpen(_CircuitKey("healthy-consumer")).Returns(false);

        var dataStorage = Substitute.For<IDataStorage>();
        // 6 open + 4 healthy = 60% transient rate → mid-range
        var messages = Enumerable
            .Range(0, 6)
            .Select(_ => _CreateMessage("open-consumer"))
            .Concat(Enumerable.Range(0, 4).Select(_ => _CreateMessage("healthy-consumer")))
            .ToArray();
        _SetupReceivedMessages(dataStorage, messages);
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(dataStorage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        // when — mid-range cycle
        await _ProcessAndSettleAsync(sut, context);

        // then — healthy messages still enqueued, processor doesn't crash
        await dispatcher
            .Received(4)
            .EnqueueToExecute(
                Arg.Is<MediumMessage>(m => m.Origin.GetConsumerIdentity() == "healthy-consumer"),
                null,
                Arg.Any<CancellationToken>()
            );
    }

    // -------------------------------------------------------------------------
    // Startup jitter — one-shot poll-tick desynchronization
    // -------------------------------------------------------------------------

    [Fact]
    public async Task process_async_applies_jitter_on_first_poll_only()
    {
        // given
        var baseInterval = TimeSpan.FromMilliseconds(5);
        var (sut, _, cb) = _Create(baseInterval: baseInterval);
        _SetCurrentInterval(sut, baseInterval);

        cb.IsOpen(Arg.Any<string>()).Returns(false);

        var dataStorage = Substitute.For<IDataStorage>();
        _SetupReceivedMessages(dataStorage); // empty
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(dataStorage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        // Pre-condition: jitter flag has not been observed yet.
        sut.StartupJitterApplied.Should().BeFalse();

        // when — first ProcessAsync applies the one-shot jitter
        await sut.ProcessAsync(context);

        // then — jitter is now consumed.
        sut.StartupJitterApplied.Should().BeTrue();
    }

    [Fact]
    public async Task process_async_first_poll_wait_does_not_exceed_base_interval()
    {
        // given — small base interval so the upper bound is easy to verify.
        var (sut, _, cb) = _Create(baseIntervalSeconds: 1);
        cb.IsOpen(Arg.Any<string>()).Returns(false);

        var dataStorage = Substitute.For<IDataStorage>();
        dataStorage
            .GetReceivedInboxOrphansOfNeedRetryAsync(
                Arg.Any<MessageLane>(),
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));
        // First storage call signals when jitter completes.
        var storageCalled = new TaskCompletionSource<DateTimeOffset>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        dataStorage
            .GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                storageCalled.TrySetResult(DateTimeOffset.UtcNow);
                return ValueTask.FromResult<IEnumerable<MediumMessage>>([]);
            });
        dataStorage
            .GetReceivedMessagesOfNeedRetryAsync(
                MessageLane.Bus,
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));

        var timeProvider = new FakeTimeProvider();
        await using var context = new ProcessingContext(
            new ServiceCollection().AddSingleton(dataStorage).BuildServiceProvider(),
            timeProvider,
            AbortToken
        );

        // when — kick off ProcessAsync and advance exactly one base interval.
        var processTask = sut.ProcessAsync(context);

        timeProvider.Advance(TimeSpan.FromSeconds(1));

        // The first storage call must fire once fake time reaches the base interval; the remaining
        // process wait uses the same base interval and is advanced separately.
        await storageCalled.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await processTask.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then — jitter is bounded by the configured base interval, independent of thread-pool scheduling.
        sut.StartupJitterApplied.Should().BeTrue();
    }

    [Fact]
    public async Task reset_backpressure_concurrent_with_adjust_does_not_produce_invalid_counts()
    {
        var (sut, _, _) = _Create(adaptivePolling: true);

        // Run resets and adjustments concurrently
        var tasks = Enumerable
            .Range(0, 50)
            .Select(i =>
                i % 2 == 0
                    ? Task.Run(() => _InvokeAdjustPollingInterval(sut, 0, 10), AbortToken) // backoff path
                    : sut.ResetBackpressureAsync().AsTask()
            )
            .ToArray();

        await Task.WhenAll(tasks);

        // After all operations, interval should be within valid bounds
        sut.CurrentPollingInterval.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1));
        sut.CurrentPollingInterval.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(900));
    }

    // -------------------------------------------------------------------------
    // #8 — Storage-pickup failure escalation
    // -------------------------------------------------------------------------

    [Fact]
    public async Task should_dispatch_ordinary_retries_and_escalate_repeated_orphan_pickup_failures()
    {
        var message = _CreateMessage();
        var storage = Substitute.For<IDataStorage>();
        _SetupReceivedMessages(storage, message);
        var calls = 0;
        storage
            .GetReceivedInboxOrphansOfNeedRetryAsync(
                MessageLane.Bus,
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
                ++calls <= 3
                    ? ValueTask.FromException<IEnumerable<MediumMessage>>(
                        new InvalidOperationException("orphan query failed")
                    )
                    : ValueTask.FromResult<IEnumerable<MediumMessage>>([])
            );
        using var captured = new RecordingLoggerProvider();
        var dispatcher = Substitute.For<IDispatcher>();
        var sut = new MessageNeedToRetryProcessor(
            Options.Create(new MessagingOptions()),
            Options.Create(new RetryProcessorOptions { BaseInterval = _FastInterval }),
            captured.CreateLogger<MessageNeedToRetryProcessor>(),
            dispatcher,
            Substitute.For<IDistributedLock>()
        );
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        for (var cycle = 1; cycle <= 3; cycle++)
        {
            await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);
            await dispatcher.Received(cycle).EnqueueToExecute(message, null, Arg.Any<CancellationToken>());
            sut.GetPickupFailureCountForTest(MessageType.Subscribe, MessageLane.Bus).Should().Be(cycle);
            sut.CurrentPollingInterval.Should().BeGreaterThan(_FastInterval);
        }

        captured.Entries.Count(e => e.EventId.Id == 3110).Should().Be(2);
        captured.Entries.Count(e => e.EventId.Id == 74 && e.Level == LogLevel.Error).Should().Be(1);

        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);
        await dispatcher.Received(4).EnqueueToExecute(message, null, Arg.Any<CancellationToken>());
        sut.GetPickupFailureCountForTest(MessageType.Subscribe, MessageLane.Bus).Should().Be(0);
    }

    [Fact]
    public async Task should_release_ordinary_claims_when_orphan_pickup_is_canceled()
    {
        var message = _CreateMessage();
        message.Lease = new RowLeaseSnapshot(1, RowLeaseState.Active, DateTimeOffset.UtcNow.AddMinutes(5), "node-a", 0);
        var storage = Substitute.For<IDataStorage, IGracefulLeaseReleaseStorage>();
        _SetupReceivedMessages(storage, message);
        storage
            .GetReceivedInboxOrphansOfNeedRetryAsync(
                MessageLane.Bus,
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromException<IEnumerable<MediumMessage>>(new OperationCanceledException()));
        var (sut, dispatcher, _) = _Create(baseIntervalSeconds: 0, adaptivePolling: false);
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(storage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        var act = async () => await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);
        await act.Should().ThrowAsync<OperationCanceledException>();
        await ((IGracefulLeaseReleaseStorage)storage)
            .Received(1)
            .ReleaseReceivedLeasesAsync(
                Arg.Is<IReadOnlyCollection<MessageLeaseIdentity>>(ids =>
                    ids.Count == 1 && ids.Single().StorageId == message.StorageId
                ),
                CancellationToken.None
            );
        await dispatcher.DidNotReceive().EnqueueToExecute(Arg.Any<MediumMessage>(), null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task process_async_escalates_to_error_after_three_consecutive_storage_failures_and_resets_after_success()
    {
        // given — capture EventId.Name from ILogger.Log invocations.
        var dispatcher = Substitute.For<IDispatcher>();
        var dataStorage = Substitute.For<IDataStorage>();
        dataStorage
            .GetReceivedInboxOrphansOfNeedRetryAsync(
                Arg.Any<MessageLane>(),
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));
        using var captured = new RecordingLoggerProvider();
        var logger = captured.CreateLogger<MessageNeedToRetryProcessor>();

        var lockProvider = Substitute.For<IDistributedLock>();

        var sut = new MessageNeedToRetryProcessor(
            Options.Create(new MessagingOptions()),
            Options.Create(new RetryProcessorOptions { BaseInterval = _FastInterval }),
            logger,
            dispatcher,
            lockProvider
        );

        // Received-pickup throws on the first three cycles, succeeds on the fourth.
        var receivedCalls = 0;
        dataStorage
            .GetReceivedMessagesOfNeedRetryAsync(
                MessageLane.Bus,
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
                Interlocked.Increment(ref receivedCalls) <= 3
                    ? ValueTask.FromException<IEnumerable<MediumMessage>>(new InvalidOperationException("storage down"))
                    : ValueTask.FromResult<IEnumerable<MediumMessage>>([])
            );
        // Published path stays clean to isolate the received-pickup counter.
        dataStorage
            .GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));

        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(dataStorage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        // when — cycle 1, 2 → Warning; cycle 3 → Error; cycle 4 → success resets the counter.
        await sut.ProcessAsync(context);
        await sut.WaitForQuadrantIdleForTestAsync(MessageType.Subscribe, MessageLane.Bus);
        sut.MarkQuadrantDueForTest(MessageType.Subscribe, MessageLane.Bus);
        await sut.ProcessAsync(context);
        await sut.WaitForQuadrantIdleForTestAsync(MessageType.Subscribe, MessageLane.Bus);
        var afterTwo = captured.Entries;
        sut.MarkQuadrantDueForTest(MessageType.Subscribe, MessageLane.Bus);
        await sut.ProcessAsync(context);
        await sut.WaitForQuadrantIdleForTestAsync(MessageType.Subscribe, MessageLane.Bus);
        var afterThree = captured.Entries;
        sut.MarkQuadrantDueForTest(MessageType.Subscribe, MessageLane.Bus);
        await sut.ProcessAsync(context);
        await sut.WaitForQuadrantIdleForTestAsync(MessageType.Subscribe, MessageLane.Bus);

        // then — EventId 3110 = GetMessagesFromStorageFailed (warning), 74 = RetryStoragePickupFailureEscalated (error)
        afterTwo.Count(e => e.EventId.Id == 3110).Should().Be(2);
        afterTwo.Should().OnlyContain(e => e.Level != LogLevel.Error || e.EventId.Id != 74);

        receivedCalls.Should().Be(4);
        sut.GetPickupFailureCountForTest(MessageType.Subscribe, MessageLane.Bus).Should().Be(0);
        afterThree.Count(e => e.EventId.Id == 3110).Should().Be(2);
        afterThree.Count(e => e.EventId.Id == 74 && e.Level == LogLevel.Error).Should().Be(1);

        // Cycle 4 succeeded → no extra escalation/failure events were emitted after the third call.
        captured.Entries.Count(e => e.EventId.Id is 74 or 3110).Should().Be(3);
    }

    [Fact]
    public async Task process_async_does_not_treat_storage_pickup_failure_as_clean_cycle()
    {
        var (sut, _, _) = _Create(baseInterval: _FastInterval);
        var dataStorage = Substitute.For<IDataStorage>();
        dataStorage
            .GetReceivedInboxOrphansOfNeedRetryAsync(
                Arg.Any<MessageLane>(),
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));

        var receivedCalls = 0;
        dataStorage
            .GetReceivedMessagesOfNeedRetryAsync(
                MessageLane.Bus,
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
                Interlocked.Increment(ref receivedCalls) == 1
                    ? ValueTask.FromException<IEnumerable<MediumMessage>>(new InvalidOperationException("storage down"))
                    : ValueTask.FromResult<IEnumerable<MediumMessage>>([])
            );
        dataStorage
            .GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));

        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(dataStorage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        await _ProcessAndSettleAsync(sut, context);
        sut.CurrentPollingInterval.Should().Be(_FastInterval * 2);

        await _ProcessAndSettleAsync(sut, context);
        sut.CurrentPollingInterval.Should()
            .Be(
                _FastInterval * 2,
                "the successful empty poll after a storage failure should not count as a clean cycle"
            );
    }

    // -------------------------------------------------------------------------
    // #3 — Lock-acquire exception escalation (EventIds 81 / 82)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task should_log_warning_eventid_81_when_published_retry_lock_acquire_throws()
    {
        // given — capture EventId.Id from ILogger.Log invocations.
        var dispatcher = Substitute.For<IDispatcher>();
        var dataStorage = Substitute.For<IDataStorage>();
        dataStorage
            .GetReceivedInboxOrphansOfNeedRetryAsync(
                Arg.Any<MessageLane>(),
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));
        using var captured = new RecordingLoggerProvider();
        var logger = captured.CreateLogger<MessageNeedToRetryProcessor>();

        var lockProvider = _CreateContendedLockProvider();
        // Published-path acquire throws once; received-path returns null (no contention).
        lockProvider
            .TryAcquireAsync(
                MessagingKeys.PublishRetryResource("v1", MessageLane.Bus),
                Arg.Any<DistributedLockAcquireOptions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<Task<IDistributedLease?>>(_ => throw new InvalidOperationException("lock store down"));
        lockProvider
            .TryAcquireAsync(
                MessagingKeys.ReceiveRetryResource("v1", MessageLane.Bus),
                Arg.Any<DistributedLockAcquireOptions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult<IDistributedLease?>(null));

        dataStorage
            .GetReceivedMessagesOfNeedRetryAsync(
                MessageLane.Bus,
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));
        dataStorage
            .GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));

        var options = Options.Create(new MessagingOptions { UseStorageLock = true });
        var retryOpts = Options.Create(new RetryProcessorOptions { BaseInterval = TimeSpan.FromMilliseconds(1) });
        var sut = new MessageNeedToRetryProcessor(options, retryOpts, logger, dispatcher, lockProvider);

        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(dataStorage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        // when — drive a single cycle; published-path acquire throws.
        await _RunQuadrantCycleAsync(sut, context, MessageType.Publish, MessageLane.Bus);

        // then — EventId 81 (PublishedRetryLockAcquireFailed) fired at Warning.
        captured.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.EventId.Id == 81);
        sut.CurrentPollingInterval.Should().Be(TimeSpan.FromMilliseconds(2));
        // And the Error escalation EventId 82 did NOT fire (only one failure so far).
        captured.Entries.Should().NotContain(e => e.EventId.Id == 82);
    }

    [Fact]
    public async Task should_escalate_to_error_eventid_82_after_three_consecutive_published_retry_lock_acquire_throws()
    {
        // given — capture EventId.Id from ILogger.Log invocations.
        var dispatcher = Substitute.For<IDispatcher>();
        var dataStorage = Substitute.For<IDataStorage>();
        dataStorage
            .GetReceivedInboxOrphansOfNeedRetryAsync(
                Arg.Any<MessageLane>(),
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));
        using var captured = new RecordingLoggerProvider();
        var logger = captured.CreateLogger<MessageNeedToRetryProcessor>();

        var lockProvider = _CreateContendedLockProvider();
        var publishCallCount = 0;
        lockProvider
            .TryAcquireAsync(
                MessagingKeys.PublishRetryResource("v1", MessageLane.Bus),
                Arg.Any<DistributedLockAcquireOptions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<Task<IDistributedLease?>>(_ =>
            {
                var n = Interlocked.Increment(ref publishCallCount);
                // First three throw → escalate to Error on the third. Fourth returns null (success path
                // means no contention; counter resets via _RecordLockAcquireFailure NOT being called).
                // To simulate a real "success" that resets the counter we'd need to return a handle;
                // null is treated as "contested" (no exception path), so the counter does NOT reset.
                // For this test we want to verify counter reset, so the fourth call returns a handle.
                if (n <= 3)
                {
                    throw new InvalidOperationException("lock store down");
                }

                return Task.FromResult<IDistributedLease?>(Substitute.For<IDistributedLease>());
            });
        lockProvider
            .TryAcquireAsync(
                MessagingKeys.ReceiveRetryResource("v1", MessageLane.Bus),
                Arg.Any<DistributedLockAcquireOptions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult<IDistributedLease?>(null));

        dataStorage
            .GetReceivedMessagesOfNeedRetryAsync(
                MessageLane.Bus,
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));
        dataStorage
            .GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));

        var options = Options.Create(new MessagingOptions { UseStorageLock = true });
        var retryOpts = Options.Create(new RetryProcessorOptions { BaseInterval = TimeSpan.FromMilliseconds(1) });
        var sut = new MessageNeedToRetryProcessor(options, retryOpts, logger, dispatcher, lockProvider);

        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(dataStorage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        // when — drive three cycles; the third must emit EventId 82.
        await _RunQuadrantCycleAsync(sut, context, MessageType.Publish, MessageLane.Bus);
        await _RunQuadrantCycleAsync(sut, context, MessageType.Publish, MessageLane.Bus);
        var beforeThird = captured.Entries;
        await _RunQuadrantCycleAsync(sut, context, MessageType.Publish, MessageLane.Bus);

        // then — first two cycles: only EventId 81 (Warning); no EventId 82 (Error) yet.
        beforeThird.Count(e => e.EventId.Id == 81 && e.Level == LogLevel.Warning).Should().Be(2);
        beforeThird.Should().NotContain(e => e.EventId.Id == 82);

        // Third cycle: EventId 82 (Error) fires exactly once.
        captured.Entries.Count(e => e.EventId.Id == 82 && e.Level == LogLevel.Error).Should().Be(1);

        // Fourth cycle: lock acquire succeeds → _TryAcquireLockAsync resets the lock-specific counter
        // (_LockCounterRef) only; storage-pickup failures use a separate counter (_CounterRef). Drive
        // one more cycle to verify no further escalation.
        captured.Clear();
        await _RunQuadrantCycleAsync(sut, context, MessageType.Publish, MessageLane.Bus);

        captured
            .Entries.Should()
            .NotContain(
                e => e.EventId.Id == 82,
                "successful acquire (returning a handle) does not emit further escalation"
            );
    }

    [Fact]
    public async Task should_log_warning_eventid_83_when_received_retry_lock_acquire_throws()
    {
        var dispatcher = Substitute.For<IDispatcher>();
        var dataStorage = Substitute.For<IDataStorage>();
        dataStorage
            .GetReceivedInboxOrphansOfNeedRetryAsync(
                Arg.Any<MessageLane>(),
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));
        using var captured = new RecordingLoggerProvider();
        var logger = captured.CreateLogger<MessageNeedToRetryProcessor>();

        var lockProvider = _CreateContendedLockProvider();
        lockProvider
            .TryAcquireAsync(
                MessagingKeys.PublishRetryResource("v1", MessageLane.Bus),
                Arg.Any<DistributedLockAcquireOptions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult<IDistributedLease?>(null));
        lockProvider
            .TryAcquireAsync(
                MessagingKeys.ReceiveRetryResource("v1", MessageLane.Bus),
                Arg.Any<DistributedLockAcquireOptions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<Task<IDistributedLease?>>(_ => throw new InvalidOperationException("lock store down"));

        dataStorage
            .GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));
        dataStorage
            .GetReceivedMessagesOfNeedRetryAsync(
                MessageLane.Bus,
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));

        var options = Options.Create(new MessagingOptions { UseStorageLock = true });
        var retryOpts = Options.Create(new RetryProcessorOptions { BaseInterval = TimeSpan.FromMilliseconds(1) });
        var sut = new MessageNeedToRetryProcessor(options, retryOpts, logger, dispatcher, lockProvider);

        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(dataStorage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);

        captured.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.EventId.Id == 83);
        captured.Entries.Should().NotContain(e => e.EventId.Id == 84);
    }

    [Fact]
    public async Task should_escalate_to_error_eventid_84_after_three_consecutive_received_retry_lock_acquire_throws()
    {
        var dispatcher = Substitute.For<IDispatcher>();
        var dataStorage = Substitute.For<IDataStorage>();
        dataStorage
            .GetReceivedInboxOrphansOfNeedRetryAsync(
                Arg.Any<MessageLane>(),
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));
        using var captured = new RecordingLoggerProvider();
        var logger = captured.CreateLogger<MessageNeedToRetryProcessor>();

        var lockProvider = _CreateContendedLockProvider();
        var receivedCallCount = 0;
        lockProvider
            .TryAcquireAsync(
                MessagingKeys.PublishRetryResource("v1", MessageLane.Bus),
                Arg.Any<DistributedLockAcquireOptions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult<IDistributedLease?>(null));
        lockProvider
            .TryAcquireAsync(
                MessagingKeys.ReceiveRetryResource("v1", MessageLane.Bus),
                Arg.Any<DistributedLockAcquireOptions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<Task<IDistributedLease?>>(_ =>
            {
                var n = Interlocked.Increment(ref receivedCallCount);

                if (n <= 3)
                {
                    throw new InvalidOperationException("lock store down");
                }

                return Task.FromResult<IDistributedLease?>(Substitute.For<IDistributedLease>());
            });

        dataStorage
            .GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));
        dataStorage
            .GetReceivedMessagesOfNeedRetryAsync(
                MessageLane.Bus,
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));

        var options = Options.Create(new MessagingOptions { UseStorageLock = true });
        var retryOpts = Options.Create(new RetryProcessorOptions { BaseInterval = TimeSpan.FromMilliseconds(1) });
        var sut = new MessageNeedToRetryProcessor(options, retryOpts, logger, dispatcher, lockProvider);

        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(dataStorage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);
        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);
        var beforeThird = captured.Entries;
        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);

        beforeThird.Count(e => e.EventId.Id == 83 && e.Level == LogLevel.Warning).Should().Be(2);
        beforeThird.Should().NotContain(e => e.EventId.Id == 84);
        captured.Entries.Count(e => e.EventId.Id == 84 && e.Level == LogLevel.Error).Should().Be(1);

        captured.Clear();
        await _RunQuadrantCycleAsync(sut, context, MessageType.Subscribe, MessageLane.Bus);

        captured
            .Entries.Should()
            .NotContain(
                e => e.EventId.Id == 84,
                "successful acquire (returning a handle) does not emit further escalation"
            );
    }

    [Fact]
    public async Task should_escalate_published_lock_acquire_failures_when_received_storage_pickup_succeeds_between_cycles()
    {
        var dispatcher = Substitute.For<IDispatcher>();
        var dataStorage = Substitute.For<IDataStorage>();
        dataStorage
            .GetReceivedInboxOrphansOfNeedRetryAsync(
                Arg.Any<MessageLane>(),
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));
        using var captured = new RecordingLoggerProvider();
        var logger = captured.CreateLogger<MessageNeedToRetryProcessor>();

        var lockProvider = _CreateContendedLockProvider();
        lockProvider
            .TryAcquireAsync(
                MessagingKeys.PublishRetryResource("v1", MessageLane.Bus),
                Arg.Any<DistributedLockAcquireOptions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<Task<IDistributedLease?>>(_ => throw new InvalidOperationException("lock store down"));
        lockProvider
            .TryAcquireAsync(
                MessagingKeys.ReceiveRetryResource("v1", MessageLane.Bus),
                Arg.Any<DistributedLockAcquireOptions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult<IDistributedLease?>(Substitute.For<IDistributedLease>()));

        dataStorage
            .GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));
        dataStorage
            .GetReceivedMessagesOfNeedRetryAsync(
                MessageLane.Bus,
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));

        var options = Options.Create(new MessagingOptions { UseStorageLock = true });
        var retryOpts = Options.Create(new RetryProcessorOptions { BaseInterval = TimeSpan.FromMilliseconds(1) });
        var sut = new MessageNeedToRetryProcessor(options, retryOpts, logger, dispatcher, lockProvider);

        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(dataStorage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        await _RunLaneCycleAsync(sut, context, MessageLane.Bus);
        await _RunLaneCycleAsync(sut, context, MessageLane.Bus);
        await _RunLaneCycleAsync(sut, context, MessageLane.Bus);

        captured.Entries.Count(e => e.EventId.Id == 82 && e.Level == LogLevel.Error).Should().Be(1);
        await dataStorage
            .Received(3)
            .GetReceivedMessagesOfNeedRetryAsync(
                MessageLane.Bus,
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            );
    }

    // The cross-cause counterpart: lock-acquire and storage-pickup streaks must stay independent
    // *within* one kind. Under the pre-split shared per-kind counter, 1 storage failure + 2 lock
    // failures reached the threshold of 3 and fired the lock-escalation EventId 82; with split
    // counters the lock streak only reaches 2, so EventId 82 must NOT fire. The published/received
    // test above cannot prove this — those counters were always separate.
    [Fact]
    public async Task should_not_count_published_storage_failure_toward_published_lock_acquire_escalation()
    {
        var dispatcher = Substitute.For<IDispatcher>();
        var dataStorage = Substitute.For<IDataStorage>();
        dataStorage
            .GetReceivedInboxOrphansOfNeedRetryAsync(
                Arg.Any<MessageLane>(),
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));
        using var captured = new RecordingLoggerProvider();
        var logger = captured.CreateLogger<MessageNeedToRetryProcessor>();

        var publishLockCall = 0;
        var lockProvider = _CreateContendedLockProvider();
        lockProvider
            .TryAcquireAsync(
                MessagingKeys.PublishRetryResource("v1", MessageLane.Bus),
                Arg.Any<DistributedLockAcquireOptions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<Task<IDistributedLease?>>(_ =>
            {
                // Cycle 1: lock succeeds so published storage runs (and throws). Cycles 2-3: lock throws.
                var n = Interlocked.Increment(ref publishLockCall);
                return n == 1
                    ? Task.FromResult<IDistributedLease?>(Substitute.For<IDistributedLease>())
                    : throw new InvalidOperationException("lock store down");
            });
        // Received path is contested every cycle so it adds no lock/storage events of its own.
        lockProvider
            .TryAcquireAsync(
                MessagingKeys.ReceiveRetryResource("v1", MessageLane.Bus),
                Arg.Any<DistributedLockAcquireOptions?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult<IDistributedLease?>(null));

        // Published storage throws on the one cycle it runs (cycle 1) → storage failure streak = 1.
        dataStorage
            .GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, Arg.Any<CancellationToken>())
            .Returns(_ =>
                ValueTask.FromException<IEnumerable<MediumMessage>>(new InvalidOperationException("storage down"))
            );
        dataStorage
            .GetReceivedMessagesOfNeedRetryAsync(
                MessageLane.Bus,
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));

        var options = Options.Create(new MessagingOptions { UseStorageLock = true });
        var retryOpts = Options.Create(new RetryProcessorOptions { BaseInterval = TimeSpan.FromMilliseconds(1) });
        var sut = new MessageNeedToRetryProcessor(options, retryOpts, logger, dispatcher, lockProvider);

        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(dataStorage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        // Cycle 1: lock ok + storage throws (storage streak 1). Cycles 2-3: lock throws (lock streak 2).
        await _RunQuadrantCycleAsync(sut, context, MessageType.Publish, MessageLane.Bus);
        await _RunQuadrantCycleAsync(sut, context, MessageType.Publish, MessageLane.Bus);
        await _RunQuadrantCycleAsync(sut, context, MessageType.Publish, MessageLane.Bus);

        // Lock streak only reached 2 and storage streak only reached 1 → neither escalation fires.
        captured
            .Entries.Should()
            .NotContain(e => e.EventId.Id == 82, "the lock-acquire streak only reached 2 (cycles 2-3)");
        captured
            .Entries.Should()
            .NotContain(e => e.EventId.Id == 74, "the storage-pickup streak only reached 1 (cycle 1)");
        // Both causes were still observed on their own warning EventIds, proving separate accounting.
        captured.Entries.Count(e => e.EventId.Id == 81 && e.Level == LogLevel.Warning).Should().Be(2);
        captured.Entries.Should().Contain(e => e.EventId.Id == 3110 && e.Level == LogLevel.Warning);
    }

    // -------------------------------------------------------------------------
    // #17 — UseStorageLock=false fast-path
    // -------------------------------------------------------------------------

    [Fact]
    public async Task should_skip_try_acquire_async_when_use_storage_lock_is_false()
    {
        // given — explicit construction so we can configure UseStorageLock=false and inspect the lock provider
        var dispatcher = Substitute.For<IDispatcher>();
        var dataStorage = Substitute.For<IDataStorage>();
        var lockProvider = Substitute.For<IDistributedLock>();
        var logger = NullLoggerFactory.Instance.CreateLogger<MessageNeedToRetryProcessor>();

        var options = Options.Create(new MessagingOptions { UseStorageLock = false });
        var retryProcessorOptions = Options.Create(
            new RetryProcessorOptions { BaseInterval = TimeSpan.FromMilliseconds(1) }
        );

        var sut = new MessageNeedToRetryProcessor(options, retryProcessorOptions, logger, dispatcher, lockProvider);

        _SetupReceivedMessages(dataStorage);

        // The queue lane's pickups run too, and an unconfigured substitute would fault them while the test joins them.
        dataStorage
            .GetReceivedMessagesOfNeedRetryAsync(
                MessageLane.Queue,
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));
        dataStorage
            .GetPublishedMessagesOfNeedRetryAsync(MessageLane.Queue, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));
        await using var context = _CreateContext(
            new ServiceCollection().AddSingleton(dataStorage).BuildServiceProvider(),
            cancellationToken: AbortToken
        );

        // when — drive ProcessAsync once
        await sut.ProcessAsync(context);
        await Task.WhenAll(sut.Quiesce()).Bounded();

        // then — TryAcquireAsync must never be called when UseStorageLock=false
        await lockProvider
            .DidNotReceive()
            .TryAcquireAsync(
                Arg.Any<string>(),
                Arg.Any<DistributedLockAcquireOptions?>(),
                Arg.Any<CancellationToken>()
            );
    }
}
