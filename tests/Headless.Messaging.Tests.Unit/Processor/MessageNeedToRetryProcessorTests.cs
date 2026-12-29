// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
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
using NSubstitute.Core;

namespace Tests.Processor;

public sealed class MessageNeedToRetryProcessorTests : TestBase
{
    private const string _ConsumerIdentity = "test-consumer";
    private const string _StableInboxConsumer = "tests.retry.stable-consumer";
    private static readonly DateTimeOffset _ReferenceNow = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    // ProcessAsync waits real time (context uses TimeProvider.System), so tests asserting interval arithmetic
    // use a millisecond base to keep each call cheap.
    private static readonly TimeSpan _FastInterval = TimeSpan.FromMilliseconds(1);
    private readonly List<RetryProcessorHarness> _harnesses = [];

    protected override async ValueTask DisposeAsyncCore()
    {
        foreach (var harness in _harnesses)
        {
            await harness.DisposeAsync();
        }

        await base.DisposeAsyncCore();
    }

    private RetryProcessorHarness _Harness(
        TimeSpan? baseInterval = null,
        bool? adaptivePolling = null,
        TimeSpan? maxPollingInterval = null,
        double circuitOpenRateThreshold = 0.8,
        bool? useStorageLock = null,
        TimeSpan? dispatchTimeout = null,
        TimeSpan? leaseRenewalInterval = null,
        bool supportsDeferral = false,
        bool supportsRelease = false,
        bool supportsRetryDispatch = false,
        bool withMonitor = false,
        bool withStateManager = false,
        bool contendedLock = false,
        bool captureLogs = false,
        TimeProvider? timeProvider = null,
        MessagingCapabilityModel? capabilityModel = null,
        TimeSpan? startupDelayOverride = null,
        CancellationToken? cancellationToken = null
    )
    {
        var harness = new RetryProcessorHarness(
            baseInterval,
            adaptivePolling,
            maxPollingInterval,
            circuitOpenRateThreshold,
            useStorageLock,
            dispatchTimeout,
            leaseRenewalInterval,
            supportsDeferral,
            supportsRelease,
            supportsRetryDispatch,
            withMonitor,
            withStateManager,
            contendedLock,
            captureLogs,
            timeProvider,
            capabilityModel,
            startupDelayOverride,
            cancellationToken ?? AbortToken
        );
        _harnesses.Add(harness);
        return harness;
    }

    // -------------------------------------------------------------------------
    // Helpers & harness
    // -------------------------------------------------------------------------

    private static string _CircuitKey(string consumerIdentity) => $"{MessageLane.Bus:D}:{consumerIdentity}";

    private static RowLeaseSnapshot _RowLeaseSnapshot(DateTimeOffset? expiresAt = null, string? owner = "node-a") =>
        new(1, RowLeaseState.Active, expiresAt ?? _ReferenceNow.AddMinutes(5), owner, 0);

    private static MediumMessage _CreateMessage(
        string? consumerIdentity = _ConsumerIdentity,
        MessageLane lane = MessageLane.Bus
    )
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
            Lane = lane,
        };
    }

    private static MediumMessage _LeasedMessage(
        string? consumerIdentity = _ConsumerIdentity,
        MessageLane lane = MessageLane.Bus,
        DateTimeOffset? expiresAt = null,
        string? owner = "node-a"
    )
    {
        var message = _CreateMessage(consumerIdentity, lane);
        message.Lease = _RowLeaseSnapshot(expiresAt, owner);
        return message;
    }

    private static MediumMessage _InboxMessage(
        string consumerIdentity = _StableInboxConsumer,
        string originalConsumer = "obsolete-consumer",
        string version = "v1",
        bool orphaned = false
    )
    {
        var message = _LeasedMessage(originalConsumer, expiresAt: _ReferenceNow.AddMinutes(1));
        message.IsInboxOrphaned = orphaned;
        message.InboxKey = new InboxKey(
            TenantId: null,
            message.Origin.Id,
            MessageLane.Bus,
            message.Origin.Name,
            version,
            consumerIdentity,
            Generation: 0
        );
        return message;
    }

    private static ConsumerExecutorDescriptor _CreateInboxDescriptor(
        string group = "renamed-group",
        string consumerIdentity = _StableInboxConsumer
    ) =>
        new()
        {
            ConsumerType = typeof(object),
            MessageName = "test.messageName",
            SubscriptionName = group,
            ConsumerIdentity = consumerIdentity,
            MessageContractVersion = "v1",
            Lane = MessageLane.Bus,
        };

    private static ConsumerExecutorDescriptor _CreateRateLimitedDescriptor(string consumerIdentity) =>
        new()
        {
            ConsumerType = typeof(object),
            MessageName = "test.messageName",
            SubscriptionName = consumerIdentity,
            ConsumerIdentity = consumerIdentity,
            Lane = MessageLane.Bus,
            // One delivery an hour: the second can only wait, so a pickup that waited would never finish.
            RateLimit = ConsumerRateLimit.FixedWindow(1, TimeSpan.FromHours(1)),
        };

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

    private sealed class RetryProcessorHarness : IAsyncDisposable
    {
        private readonly CancellationToken _cancellationToken;
        private readonly TimeProvider _timeProvider;
        private readonly MessagingOptions _messagingOptions;
        private readonly RetryProcessorOptions _retryOptions;
        private readonly RecordingLoggerProvider? _logs;
        private readonly MessagingCapabilityModel? _capabilityModel;
        private MethodMatcherCache? _consumerResolver;
        private ConsumerRateLimiters? _rateLimiters;
        private ServiceProvider? _provider;
        private ProcessingContext? _context;

        public RetryProcessorHarness(
            TimeSpan? baseInterval = null,
            bool? adaptivePolling = null,
            TimeSpan? maxPollingInterval = null,
            double circuitOpenRateThreshold = 0.8,
            bool? useStorageLock = null,
            TimeSpan? dispatchTimeout = null,
            TimeSpan? leaseRenewalInterval = null,
            bool supportsDeferral = false,
            bool supportsRelease = false,
            bool supportsRetryDispatch = false,
            bool withMonitor = false,
            bool withStateManager = false,
            bool contendedLock = false,
            bool captureLogs = false,
            TimeProvider? timeProvider = null,
            MessagingCapabilityModel? capabilityModel = null,
            TimeSpan? startupDelayOverride = null,
            CancellationToken cancellationToken = default
        )
        {
            _cancellationToken = cancellationToken;
            _timeProvider = timeProvider ?? TimeProvider.System;
            _capabilityModel = capabilityModel;
            _logs = captureLogs ? new RecordingLoggerProvider() : null;

            _messagingOptions = new MessagingOptions();
            if (useStorageLock.HasValue)
            {
                _messagingOptions.UseStorageLock = useStorageLock.Value;
            }

            if (dispatchTimeout.HasValue)
            {
                _messagingOptions.RetryPolicy.DispatchTimeout = dispatchTimeout.Value;
            }

            if (leaseRenewalInterval.HasValue)
            {
                _messagingOptions.RetryPolicy.LeaseRenewalInterval = leaseRenewalInterval.Value;
            }

            var resolvedInterval = baseInterval ?? TimeSpan.Zero;
            _retryOptions = new RetryProcessorOptions
            {
                BaseInterval = resolvedInterval,
                AdaptivePolling = adaptivePolling ?? (resolvedInterval > TimeSpan.Zero),
                MaxPollingInterval = maxPollingInterval ?? TimeSpan.FromSeconds(900),
                CircuitOpenRateThreshold = circuitOpenRateThreshold,
                StartupDelayOverride = startupDelayOverride,
            };

            Storage = (supportsDeferral, supportsRelease) switch
            {
                (true, true) => Substitute.For<
                    IDataStorage,
                    ICircuitRetryDeferralStorage,
                    IGracefulLeaseReleaseStorage
                >(),
                (true, false) => Substitute.For<IDataStorage, ICircuitRetryDeferralStorage>(),
                (false, true) => Substitute.For<IDataStorage, IGracefulLeaseReleaseStorage>(),
                (false, false) => Substitute.For<IDataStorage>(),
            };
            Storage
                .GetReceivedInboxOrphansOfNeedRetryAsync(default, default, cancellationToken)
                .ReturnsForAnyArgs(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));
            Storage
                .GetReceivedMessagesOfNeedRetryAsync(default, default, cancellationToken)
                .ReturnsForAnyArgs(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));
            Storage
                .GetPublishedMessagesOfNeedRetryAsync(default, cancellationToken)
                .ReturnsForAnyArgs(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));

            Dispatcher = supportsRetryDispatch
                ? Substitute.For<IDispatcher, IRetryDispatcher>()
                : Substitute.For<IDispatcher>();
            LockProvider = Substitute.For<IDistributedLock>();
            if (contendedLock)
            {
                LockProvider
                    .TryAcquireAsync(default!, default, cancellationToken)
                    .ReturnsForAnyArgs(Task.FromResult<IDistributedLease?>(null));
            }

            if (withStateManager)
            {
                StateManager = Substitute.For<ICircuitBreakerStateManager>();
                Monitor = StateManager;
            }
            else if (withMonitor)
            {
                Monitor = Substitute.For<ICircuitBreakerMonitor>();
            }
        }

        public IDataStorage Storage { get; }
        public ICircuitRetryDeferralStorage DeferralStorage => (ICircuitRetryDeferralStorage)Storage;
        public IGracefulLeaseReleaseStorage ReleaseStorage => (IGracefulLeaseReleaseStorage)Storage;
        public IDispatcher Dispatcher { get; }
        public IRetryDispatcher RetryDispatcher => (IRetryDispatcher)Dispatcher;
        public IDistributedLock LockProvider { get; }
        public ICircuitBreakerMonitor? Monitor { get; }
        public ICircuitBreakerStateManager? StateManager { get; }

        public ConsumerRateLimiters RateLimiters =>
            _rateLimiters ?? throw new InvalidOperationException("Call WithRateLimited first.");

        public RecordingLoggerProvider Logs =>
            _logs ?? throw new InvalidOperationException("Enable captureLogs on the harness first.");

        public MessageNeedToRetryProcessor Sut => field ??= _BuildProcessor();
        public ProcessingContext Context => _context ??= _BuildContext();

        public static MessageNeedToRetryProcessor CreateStandalone(
            TimeSpan? baseInterval = null,
            bool adaptivePolling = true,
            TimeSpan? maxPollingInterval = null,
            double circuitOpenRateThreshold = 0.8
        ) =>
            new(
                Options.Create(new MessagingOptions()),
                Options.Create(
                    new RetryProcessorOptions
                    {
                        BaseInterval = baseInterval ?? TimeSpan.FromSeconds(1),
                        AdaptivePolling = adaptivePolling,
                        MaxPollingInterval = maxPollingInterval ?? TimeSpan.FromSeconds(900),
                        CircuitOpenRateThreshold = circuitOpenRateThreshold,
                    }
                ),
                NullLogger<MessageNeedToRetryProcessor>.Instance,
                Substitute.For<IDispatcher>(),
                Substitute.For<IDistributedLock>(),
                Substitute.For<ICircuitBreakerMonitor>()
            );

        public void WithReceived(params MediumMessage[] messages) => WithReceived(MessageLane.Bus, messages);

        public void WithReceived(MessageLane lane, params MediumMessage[] messages) =>
            Storage
                .GetReceivedMessagesOfNeedRetryAsync(
                    lane,
                    Arg.Any<ReceivedRetryFilter?>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>(messages));

        public void WithPublished(params MediumMessage[] messages) => WithPublished(MessageLane.Bus, messages);

        public void WithPublished(MessageLane lane, params MediumMessage[] messages) =>
            Storage
                .GetPublishedMessagesOfNeedRetryAsync(lane, Arg.Any<CancellationToken>())
                .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>(messages));

        public void WithOrphans(params MediumMessage[] messages) => WithOrphans(MessageLane.Bus, messages);

        public void WithOrphans(MessageLane lane, params MediumMessage[] messages) =>
            Storage
                .GetReceivedInboxOrphansOfNeedRetryAsync(
                    lane,
                    Arg.Any<IReadOnlyCollection<string>?>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(ValueTask.FromResult<IEnumerable<MediumMessage>>(messages));

        public void WithDeferralAccepted() =>
            DeferralStorage
                .DeferReceivedRetryAsync(default, _cancellationToken)
                .ReturnsForAnyArgs(ValueTask.FromResult(true));

        public void WithCircuitOpen(string consumerIdentity, bool isOpen = true) =>
            Monitor!.IsOpen(_CircuitKey(consumerIdentity)).Returns(isOpen);

        public void WithCircuitDecision(
            string consumerIdentity,
            CircuitRetryDecision decision,
            MessageLane lane = MessageLane.Bus
        ) => StateManager!.GetRetryDecision(lane, consumerIdentity).Returns(decision);

        public void WithInboxSelector(bool selectBest = true, params ConsumerExecutorDescriptor[] descriptors)
        {
            var selector = Substitute.For<IConsumerServiceSelector>();
            selector.SelectCandidates().Returns(descriptors);
            if (selectBest && descriptors.Length > 0)
            {
                selector
                    .SelectBestCandidate("test.messageName", Arg.Any<IReadOnlyList<ConsumerExecutorDescriptor>>())
                    .Returns(descriptors[0]);
            }

            _consumerResolver = new MethodMatcherCache(selector);
        }

        public ConsumerExecutorDescriptor WithRateLimited(
            string consumerIdentity = "limited-consumer",
            bool exhaustPermit = false
        )
        {
            var descriptor = _CreateRateLimitedDescriptor(consumerIdentity);
            _rateLimiters = new ConsumerRateLimiters();
            if (exhaustPermit)
            {
                _rateLimiters.TryAcquire(descriptor).Should().BeTrue();
            }

            var selector = Substitute.For<IConsumerServiceSelector>();
            selector.SelectCandidates().Returns([descriptor]);
            selector
                .SelectBestCandidate(Arg.Any<string>(), Arg.Any<IReadOnlyList<ConsumerExecutorDescriptor>>())
                .Returns(call =>
                    call.Arg<IReadOnlyList<ConsumerExecutorDescriptor>>() is [var first, ..] ? first : null
                );
            _consumerResolver = new MethodMatcherCache(selector);
            return descriptor;
        }

        public void WithLockOutcome(
            MessageType direction,
            Func<CallInfo, Task<IDistributedLease?>> handler,
            MessageLane lane = MessageLane.Bus
        )
        {
            var resource = Sut.GetLockResourceForTest(direction, lane);
            LockProvider
                .TryAcquireAsync(resource, Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
                .Returns(handler);
        }

        public void WithLockResult(
            MessageType direction,
            IDistributedLease? lease,
            MessageLane lane = MessageLane.Bus
        ) => WithLockOutcome(direction, _ => Task.FromResult(lease), lane);

        public Task VerifyEnqueuedAsync(MediumMessage message, int count = 1) =>
            Dispatcher.Received(count).EnqueueToExecute(message, null, Arg.Any<CancellationToken>()).AsTask();

        public Task VerifyNotEnqueuedAsync(MediumMessage message) =>
            Dispatcher.DidNotReceive().EnqueueToExecute(message, null, Arg.Any<CancellationToken>()).AsTask();

        public Task VerifyNothingEnqueuedAsync() =>
            Dispatcher.DidNotReceiveWithAnyArgs().EnqueueToExecute(default!, default, _cancellationToken).AsTask();

        public Task VerifyDeferredAsync(Guid storageId) =>
            DeferralStorage
                .Received(1)
                .DeferReceivedRetryAsync(
                    Arg.Is<CircuitRetryDeferral>(r => r.Identity.StorageId == storageId),
                    CancellationToken.None
                )
                .AsTask();

        public Task VerifyNotDeferredAsync() =>
            DeferralStorage.DidNotReceiveWithAnyArgs().DeferReceivedRetryAsync(default, _cancellationToken).AsTask();

        public Task VerifyNoLeaseReleasedAsync() =>
            ReleaseStorage.DidNotReceiveWithAnyArgs().ReleaseReceivedLeaseAsync(default, _cancellationToken).AsTask();

        // ProcessAsync returns once its wait elapses, which with a millisecond interval can be before the
        // background received-retry cycle it started has finished, so wait for it before asserting.
        public async Task ProcessAndSettleAsync()
        {
            await Sut.ProcessAsync(Context);
            await Sut.WaitForQuadrantIdleForTestAsync(MessageType.Subscribe, MessageLane.Bus);
        }

        public async Task RunQuadrantAsync(MessageType direction, MessageLane lane = MessageLane.Bus)
        {
            Sut.MarkQuadrantDueForTest(direction, lane);
            await Sut.ProcessAsync(Context);
            await Sut.WaitForQuadrantIdleForTestAsync(direction, lane);
        }

        /// <summary>
        /// Runs a cycle during which the test stops the host. The poll loop can leave before the cycle has, so this
        /// waits for the cycle itself.
        /// </summary>
        public async Task RunCancelledQuadrantAsync(MessageType direction, MessageLane lane = MessageLane.Bus)
        {
            Func<Task> run = () => RunQuadrantAsync(direction, lane);
            await run.Should().ThrowAsync<OperationCanceledException>();
            Func<Task> cycle = () => Sut.WaitForQuadrantIdleForTestAsync(direction, lane);
            await cycle.Should().ThrowAsync<OperationCanceledException>();
        }

        /// <summary>
        /// A cycle's end is logged before its lane is free again, which is shortly after the cycle's task ends.
        /// </summary>
        public Task WaitUntilReportedAsync(CancellationToken cancellationToken) =>
            Eventually.UntilAsync(() => Sut.Quiesce().Count == 0, cancellationToken: cancellationToken);

        public async Task RunLaneAsync(MessageLane lane = MessageLane.Bus)
        {
            Sut.MarkQuadrantDueForTest(MessageType.Publish, lane);
            Sut.MarkQuadrantDueForTest(MessageType.Subscribe, lane);
            await Sut.ProcessAsync(Context);
            await Task.WhenAll(
                Sut.WaitForQuadrantIdleForTestAsync(MessageType.Publish, lane),
                Sut.WaitForQuadrantIdleForTestAsync(MessageType.Subscribe, lane)
            );
        }

        public async ValueTask DisposeAsync()
        {
            if (_context is not null)
            {
                await _context.DisposeAsync();
            }

            if (_provider is not null)
            {
                await _provider.DisposeAsync();
            }

            _rateLimiters?.Dispose();
            _logs?.Dispose();
        }

        private MessageNeedToRetryProcessor _BuildProcessor() =>
            new(
                Options.Create(_messagingOptions),
                Options.Create(_retryOptions),
                _logs?.CreateLogger<MessageNeedToRetryProcessor>() ?? NullLogger<MessageNeedToRetryProcessor>.Instance,
                Dispatcher,
                LockProvider,
                Monitor,
                StateManager,
                _consumerResolver,
                capabilityModel: _capabilityModel,
                rateLimiters: _rateLimiters
            );

        private ProcessingContext _BuildContext()
        {
            _provider = new ServiceCollection().AddSingleton(Storage).BuildServiceProvider();
            return new ProcessingContext(_provider, _timeProvider, _cancellationToken);
        }
    }

    // -------------------------------------------------------------------------
    // Quiesce, handoff failure release, and waiting-row lease renewal
    // -------------------------------------------------------------------------

    [Fact]
    public async Task quiesce_prevents_new_retry_pickup_until_next_run()
    {
        var h = _Harness(withMonitor: true);

        h.Sut.Quiesce();
        await h.Sut.ProcessAsync(h.Context).WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

        await h.Storage.DidNotReceiveWithAnyArgs().GetPublishedMessagesOfNeedRetryAsync(default, AbortToken);
        await h.Storage.DidNotReceiveWithAnyArgs().GetReceivedMessagesOfNeedRetryAsync(default, default, AbortToken);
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
        var h = _Harness(supportsRelease: true, supportsRetryDispatch: true, withMonitor: true);
        MediumMessage[] messages = [_LeasedMessage(lane: lane), _LeasedMessage(lane: lane)];
        if (direction == MessageType.Publish)
        {
            h.WithPublished(lane, messages);
        }
        else
        {
            h.WithReceived(lane, messages);
        }

        h.RetryDispatcher.DispatchPublishedAsync(default!, AbortToken)
            .ReturnsForAnyArgs(ValueTask.FromException(new InvalidOperationException("handoff failed")));
        h.RetryDispatcher.DispatchReceivedAsync(default!, AbortToken)
            .ReturnsForAnyArgs(ValueTask.FromException<bool>(new InvalidOperationException("handoff failed")));

        var released = new TaskCompletionSource<IReadOnlyCollection<MessageLeaseIdentity>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        ValueTask<int> captureRelease(CallInfo call)
        {
            var ids = call.Arg<IReadOnlyCollection<MessageLeaseIdentity>>();
            released.TrySetResult(ids);
            return ValueTask.FromResult(ids.Count);
        }

        if (direction == MessageType.Publish)
        {
            h.ReleaseStorage.ReleasePublishedLeasesAsync(default!, AbortToken).ReturnsForAnyArgs(captureRelease);
        }
        else
        {
            h.ReleaseStorage.ReleaseReceivedLeasesAsync(default!, AbortToken).ReturnsForAnyArgs(captureRelease);
        }

        var act = () => h.RunQuadrantAsync(direction, lane);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("handoff failed");

        var identities = await released.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        identities.Select(i => i.StorageId).Should().BeEquivalentTo(messages.Select(m => m.StorageId));
        identities.Should().OnlyContain(i => i.Lane == lane && i.Generation == 1);
    }

    [Theory]
    [InlineData(MessageType.Publish)]
    [InlineData(MessageType.Subscribe)]
    public async Task should_keep_the_claim_of_rows_waiting_behind_a_slow_dispatch_live_until_their_turn(
        MessageType direction
    )
    {
        var dispatchTimeout = TimeSpan.FromSeconds(30);
        var renewalInterval = TimeSpan.FromSeconds(10);
        var clock = new TimerSignalingFakeTimeProvider(_ReferenceNow);
        var claimedUntil = clock.GetUtcNow() + dispatchTimeout;
        var rows = Enumerable.Range(0, 3).Select(_ => _LeasedMessage(expiresAt: claimedUntil)).ToArray();

        var h = _Harness(
            dispatchTimeout: dispatchTimeout,
            leaseRenewalInterval: renewalInterval,
            supportsRelease: true,
            supportsRetryDispatch: true,
            withMonitor: true,
            timeProvider: clock
        );
        if (direction == MessageType.Publish)
        {
            h.WithPublished(rows);
        }
        else
        {
            h.WithReceived(rows);
        }

        var renewed = new ConcurrentQueue<Guid>();
        var batchSizes = new ConcurrentQueue<int>();
        var renewalCalls = Channel.CreateUnbounded<bool>();
        ValueTask<IReadOnlyList<bool>> renewPublishedBatch(CallInfo call)
        {
            var batch = call.Arg<IReadOnlyList<MediumMessage>>();
            var duration = call.Arg<TimeSpan>();
            batchSizes.Enqueue(batch.Count);
            var results = new bool[batch.Count];
            for (var i = 0; i < batch.Count; i++)
            {
                batch[i].Lease = _RowLeaseSnapshot(clock.GetUtcNow() + duration, owner: null);
                renewed.Enqueue(batch[i].StorageId);
                results[i] = true;
            }

            renewalCalls.Writer.TryWrite(true);
            return ValueTask.FromResult<IReadOnlyList<bool>>(results);
        }

        ValueTask<IReadOnlyList<ReceivedRowResult>> renewReceivedBatch(CallInfo call)
        {
            var batch = call.Arg<IReadOnlyList<MediumMessage>>();
            var duration = call.Arg<TimeSpan>();
            batchSizes.Enqueue(batch.Count);
            var results = new ReceivedRowResult[batch.Count];
            for (var i = 0; i < batch.Count; i++)
            {
                batch[i].Lease = _RowLeaseSnapshot(clock.GetUtcNow() + duration, owner: null);
                renewed.Enqueue(batch[i].StorageId);
                results[i] = new ReceivedRowResult
                {
                    StorageId = batch[i].StorageId,
                    Outcome = ReceivedRowOutcome.Applied,
                    Lease = batch[i].Lease,
                };
            }

            renewalCalls.Writer.TryWrite(true);
            return ValueTask.FromResult<IReadOnlyList<ReceivedRowResult>>(results);
        }

        h.Storage.RenewPublishLeasesAsync(default!, default, AbortToken).ReturnsForAnyArgs(renewPublishedBatch);
        h.Storage.RenewReceiveLeasesAsync(default!, default, AbortToken).ReturnsForAnyArgs(renewReceivedBatch);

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

        h.RetryDispatcher.DispatchPublishedAsync(default!, AbortToken)
            .ReturnsForAnyArgs(call => new ValueTask(dispatch(call.Arg<MediumMessage>())));
        h.RetryDispatcher.DispatchReceivedAsync(default!, AbortToken)
            .ReturnsForAnyArgs(call => dispatchReceived(call.Arg<MediumMessage>()));

        var cycle = h.RunQuadrantAsync(direction);
        await slowDispatchStarted.Task.Bounded();
        for (var tick = 0; tick < 4; tick++)
        {
            await clock.AdvanceOnTimerAsync(renewalInterval, AbortToken);
            await renewalCalls.Reader.ReadAsync(AbortToken).Bounded();
        }

        clock.GetUtcNow().Should().BeAfter(claimedUntil);
        slowDispatch.SetResult();
        await cycle.Bounded();

        batchSizes.Should().HaveCount(4).And.OnlyContain(static count => count == 2);
        renewed.Should().NotContain(rows[0].StorageId);
        leaseAtTurn.Should().HaveCount(3);
        leaseAtTurn[rows[1].StorageId].Should().BeAfter(clock.GetUtcNow());
        leaseAtTurn[rows[2].StorageId].Should().BeAfter(clock.GetUtcNow());
        await h.Storage.DidNotReceiveWithAnyArgs().RenewPublishLeaseAsync(default!, default, AbortToken);
        await h.Storage.DidNotReceiveWithAnyArgs().RenewReceiveLeaseAsync(default!, default, AbortToken);
    }

    // -------------------------------------------------------------------------
    // US-012: Circuit-state awareness & inbox orphan routing
    // -------------------------------------------------------------------------

    [Fact]
    public async Task process_async_skips_messages_when_circuit_is_open_for_consumer()
    {
        var h = _Harness(baseInterval: _FastInterval, withMonitor: true);
        var msg1 = _CreateMessage("consumer-a");
        var msg2 = _CreateMessage("consumer-b");
        var msg3 = _CreateMessage("consumer-a");
        h.WithCircuitOpen("consumer-a", true);
        h.WithCircuitOpen("consumer-b", false);
        h.WithReceived(msg1, msg2, msg3);

        await h.ProcessAndSettleAsync();

        await h.VerifyEnqueuedAsync(msg2);
        await h.VerifyNotEnqueuedAsync(msg1);
        await h.VerifyNotEnqueuedAsync(msg3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_release_unhanded_claims_when_orphan_classification_fails(bool canceled)
    {
        var h = _Harness(supportsRelease: true, withMonitor: true);
        var circuit = _LeasedMessage("open-consumer");
        var first = _LeasedMessage();
        var second = _LeasedMessage();
        first.InboxKey = new InboxKey(null, first.Origin.Id, MessageLane.Bus, first.Origin.Name, "v1", "missing", 0);
        h.WithReceived(circuit, first, second);
        h.WithCircuitOpen("open-consumer");
        h.Storage.DeferReceivedInboxOrphanAsync(first, Arg.Any<CancellationToken>())
            .Returns(_ =>
                canceled
                    ? ValueTask.FromException<bool>(new OperationCanceledException())
                    : ValueTask.FromException<bool>(new InvalidOperationException("classification failed"))
            );

        var act = () => h.RunQuadrantAsync(MessageType.Subscribe);
        if (canceled)
        {
            await act.Should().ThrowAsync<OperationCanceledException>();
        }
        else
        {
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("classification failed");
        }

        await h
            .ReleaseStorage.Received(1)
            .ReleaseReceivedLeasesAsync(
                Arg.Is<IReadOnlyCollection<MessageLeaseIdentity>>(ids =>
                    ids.Count == 2
                    && ids.Any(i => i.StorageId == first.StorageId)
                    && ids.Any(i => i.StorageId == second.StorageId)
                ),
                CancellationToken.None
            );
        await h.VerifyNothingEnqueuedAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task inbox_retry_should_mark_missing_stable_registration_orphaned_without_misrouting(
        bool mismatchedVersion
    )
    {
        var message = _InboxMessage(version: mismatchedVersion ? "v2" : "v1");
        var h = _Harness();
        h.WithReceived(message);
        h.Storage.DeferReceivedInboxOrphanAsync(message, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(true));
        ConsumerExecutorDescriptor[] descriptors = mismatchedVersion ? [_CreateInboxDescriptor()] : [];
        h.WithInboxSelector(selectBest: false, descriptors);

        await h.RunQuadrantAsync(MessageType.Subscribe);

        await h.Storage.Received(1).DeferReceivedInboxOrphanAsync(message, CancellationToken.None);
        await h.VerifyNothingEnqueuedAsync();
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
        var message = _InboxMessage(orphaned: true);
        var h = _Harness();
        if (orphanProbe)
        {
            h.WithOrphans(message);
        }
        else
        {
            h.WithReceived(message);
        }

        h.Storage.ConfirmReceivedInboxRoutableAsync(message, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(accepted));
        h.WithInboxSelector(selectBest: true, _CreateInboxDescriptor());

        await h.RunQuadrantAsync(MessageType.Subscribe);

        message.Origin.GetConsumerIdentity().Should().Be(accepted ? _StableInboxConsumer : "obsolete-consumer");
        await h.Storage.Received(1).ConfirmReceivedInboxRoutableAsync(message, CancellationToken.None);
        await h.VerifyEnqueuedAsync(message, accepted ? 1 : 0);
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
        var message = _InboxMessage(consumerIdentity: consumerIdentity, orphaned: wasOrphaned);
        var capabilityModel = MessagingCapabilityModel.Compose([
            MessagingProviderCapabilities.Storage(
                "TestStorage",
                [MessageLane.Bus, MessageLane.Queue],
                supportsDelayedScheduling: true,
                inboxGuarantee: InboxGuarantee.Transactional
            ),
        ]);
        var h = _Harness(capabilityModel: capabilityModel);
        h.WithReceived(message);
        h.Storage.ConfirmReceivedInboxRoutableAsync(message, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                message.IsInboxOrphaned = false;
                return ValueTask.FromResult(true);
            });
        h.WithInboxSelector(selectBest: true, _CreateInboxDescriptor(consumerIdentity: consumerIdentity));

        var measurements = new ConcurrentBag<(string Name, KeyValuePair<string, object?>[] Tags)>();
        using var listener = _StartInboxRecoveryListener(measurements, consumerIdentity);

        await h.RunQuadrantAsync(MessageType.Subscribe);

        measurements
            .Count(m =>
                string.Equals(m.Name, MessagingMetrics.InboxRecoveriesName, StringComparison.Ordinal)
                && m.Tags.Any(t =>
                    string.Equals(t.Key, MessagingTags.InboxOutcome, StringComparison.Ordinal)
                    && string.Equals(t.Value as string, "Routable", StringComparison.Ordinal)
                )
            )
            .Should()
            .Be(expectedRoutableRecoveries);
        await h
            .Storage.Received(wasOrphaned ? 1 : 0)
            .ConfirmReceivedInboxRoutableAsync(message, CancellationToken.None);
        await h.VerifyEnqueuedAsync(message);
    }

    [Fact]
    public async Task inbox_retry_should_dispatch_routable_row_without_confirming_it_when_it_is_not_orphaned()
    {
        var message = _InboxMessage();
        var h = _Harness();
        h.WithReceived(message);
        h.WithInboxSelector(selectBest: true, _CreateInboxDescriptor());

        await h.RunQuadrantAsync(MessageType.Subscribe);

        await h.Storage.DidNotReceiveWithAnyArgs().ConfirmReceivedInboxRoutableAsync(default!, AbortToken);
        message.Origin.GetConsumerIdentity().Should().Be(_StableInboxConsumer);
        await h.VerifyEnqueuedAsync(message);
    }

    // -------------------------------------------------------------------------
    // Circuit deferral & half-open probes
    // -------------------------------------------------------------------------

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
        var message = _LeasedMessage("open-consumer", expiresAt: now.AddMinutes(5));
        message.InboxAttemptFence = new InboxAttemptFence(
            message.StorageId,
            MessageLane.Bus,
            3,
            Guid.NewGuid(),
            Guid.NewGuid(),
            message.Lease.Generation
        );
        var healthy = _CreateMessage("healthy-consumer");

        var h = _Harness(supportsDeferral: true, withStateManager: true, timeProvider: timeProvider);
        h.WithReceived(message, healthy);
        h.WithDeferralAccepted();
        h.WithCircuitDecision("open-consumer", new(CircuitRetryDecisionKind.Defer, now.AddSeconds(37), null));
        h.WithCircuitDecision("healthy-consumer", CircuitRetryDecision.Closed);
        h.Dispatcher.EnqueueToExecute(healthy, null, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                timeProvider.Advance(TimeSpan.FromSeconds(healthyDispatchSeconds));
                return ValueTask.CompletedTask;
            });

        await h.RunQuadrantAsync(MessageType.Subscribe);

        await h
            .DeferralStorage.Received(1)
            .DeferReceivedRetryAsync(
                Arg.Is<CircuitRetryDeferral>(r =>
                    r.Identity
                        == new MessageLeaseIdentity(
                            message.StorageId,
                            message.Lease.Generation,
                            MessageLane.Bus,
                            message.InboxAttemptFence
                        )
                    && r.Delay == TimeSpan.FromSeconds(expectedDelaySeconds)
                ),
                CancellationToken.None
            );
        await h.VerifyNotEnqueuedAsync(message);
    }

    [Fact]
    public async Task failed_circuit_deferral_retains_claim_and_does_not_delay_healthy_dispatch()
    {
        var open = _LeasedMessage("open-consumer");
        var healthy = _CreateMessage("healthy-consumer");
        var transitionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var h = _Harness(
            supportsDeferral: true,
            supportsRelease: true,
            withStateManager: true,
            timeProvider: new FakeTimeProvider(_ReferenceNow)
        );
        h.WithReceived(open, healthy);
        h.DeferralStorage.DeferReceivedRetryAsync(default, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                transitionStarted.TrySetResult();
                return ValueTask.FromException<bool>(new InvalidOperationException("transition uncertain"));
            });
        h.WithCircuitDecision("open-consumer", new(CircuitRetryDecisionKind.Defer, _ReferenceNow.AddMinutes(1), null));
        h.WithCircuitDecision("healthy-consumer", CircuitRetryDecision.Closed);

        await h.RunQuadrantAsync(MessageType.Subscribe);

        transitionStarted.Task.IsCompleted.Should().BeTrue();
        await h.VerifyEnqueuedAsync(healthy);
        await h
            .ReleaseStorage.DidNotReceive()
            .ReleaseReceivedLeaseAsync(
                Arg.Is<MessageLeaseIdentity>(i => i.StorageId == open.StorageId),
                Arg.Any<CancellationToken>()
            );
        await h
            .ReleaseStorage.DidNotReceive()
            .ReleaseReceivedLeasesAsync(
                Arg.Is<IReadOnlyCollection<MessageLeaseIdentity>>(ids => ids.Any(i => i.StorageId == open.StorageId)),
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
        var nextProbeAt =
            outcomeKind is CircuitRetryProbeOutcomeKind.Reopened ? _ReferenceNow.AddMinutes(2) : (DateTimeOffset?)null;

        var h = _Harness(supportsDeferral: true, supportsRelease: true, withStateManager: true);
        h.WithReceived(_LeasedMessage("probe-consumer", owner: null));
        h.WithCircuitDecision(
            "probe-consumer",
            new(
                CircuitRetryDecisionKind.ProbePending,
                null,
                Task.FromResult(new CircuitRetryProbeOutcome(outcomeKind, nextProbeAt))
            )
        );

        await h.RunQuadrantAsync(MessageType.Subscribe);

        await h.VerifyNotDeferredAsync();
        await h.VerifyNoLeaseReleasedAsync();
    }

    [Fact]
    public async Task cancellation_while_probe_is_pending_retains_claim()
    {
        var outcome = new TaskCompletionSource<CircuitRetryProbeOutcome>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var classified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();

        var h = _Harness(
            supportsDeferral: true,
            supportsRelease: true,
            withStateManager: true,
            cancellationToken: cts.Token
        );
        h.WithReceived(_LeasedMessage("probe-consumer", owner: null));
        h.StateManager!.GetRetryDecision(MessageLane.Bus, "probe-consumer")
            .Returns(_ =>
            {
                classified.TrySetResult();
                return new CircuitRetryDecision(CircuitRetryDecisionKind.ProbePending, null, outcome.Task);
            });

        var run = h.RunQuadrantAsync(MessageType.Subscribe);
        await classified.Task.Bounded();
        await cts.CancelAsync();
        await run;

        await h.VerifyNotDeferredAsync();
        await h.VerifyNoLeaseReleasedAsync();
    }

    [Fact]
    public async Task abandoned_acquired_probe_releases_shared_probe_slot()
    {
        var message = _LeasedMessage("probe-consumer", owner: null);
        var h = _Harness(supportsRelease: true, supportsRetryDispatch: true, withStateManager: true);
        h.WithReceived(message);
        h.WithCircuitDecision("probe-consumer", new(CircuitRetryDecisionKind.ProbeAcquired, null, null, 91L));
        h.RetryDispatcher.DispatchReceivedAsync(message, Arg.Any<Action?>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(false));

        await h.RunQuadrantAsync(MessageType.Subscribe);

        h.StateManager!.Received(1)
            .ReleaseHalfOpenProbe(CircuitBreakerKeys.For(MessageLane.Bus, "probe-consumer"), 91L);
    }

    [Fact]
    public async Task cancellation_during_healthy_dispatch_releases_preclassified_probe_slot()
    {
        using var cts = new CancellationTokenSource();
        var h = _Harness(supportsRelease: true, withStateManager: true, cancellationToken: cts.Token);
        h.WithReceived(_CreateMessage("healthy-consumer"), _CreateMessage("probe-consumer"));
        h.WithCircuitDecision("healthy-consumer", CircuitRetryDecision.Closed);
        h.StateManager!.GetRetryDecision(MessageLane.Bus, "probe-consumer")
            .Returns(_ =>
            {
                cts.Cancel();
                return new CircuitRetryDecision(CircuitRetryDecisionKind.ProbeAcquired, null, null, 73L);
            });

        Func<Task> act = () => h.RunQuadrantAsync(MessageType.Subscribe);

        await act.Should().ThrowAsync<OperationCanceledException>();
        h.StateManager!.Received(1)
            .ReleaseHalfOpenProbe(CircuitBreakerKeys.For(MessageLane.Bus, "probe-consumer"), 73L);
        await h.VerifyNothingEnqueuedAsync();
    }

    [Fact]
    public async Task pending_probe_with_no_outcome_retains_exact_claim_without_blocking_next_healthy_pickup()
    {
        var message = _LeasedMessage("probe-consumer");
        var outcome = new TaskCompletionSource<CircuitRetryProbeOutcome>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        var h = _Harness(supportsDeferral: true, supportsRelease: true, withStateManager: true);
        h.WithReceived(message);
        h.WithCircuitDecision("probe-consumer", new(CircuitRetryDecisionKind.ProbePending, null, outcome.Task));
        h.WithCircuitDecision("healthy-consumer", CircuitRetryDecision.Closed);

        await h.RunQuadrantAsync(MessageType.Subscribe).WaitAsync(AbortToken).Bounded();

        outcome.Task.IsCompleted.Should().BeFalse("the probe holder never reported");
        await h.VerifyNotDeferredAsync();
        await h.VerifyNoLeaseReleasedAsync();
        await h
            .ReleaseStorage.DidNotReceive()
            .ReleaseReceivedLeasesAsync(
                Arg.Is<IReadOnlyCollection<MessageLeaseIdentity>>(ids =>
                    ids.Any(i => i.StorageId == message.StorageId)
                ),
                Arg.Any<CancellationToken>()
            );

        var healthy = _CreateMessage("healthy-consumer");
        h.WithReceived(healthy);
        await h.RunQuadrantAsync(MessageType.Subscribe).WaitAsync(AbortToken).Bounded();

        await h.VerifyEnqueuedAsync(healthy);
    }

    [Fact]
    public async Task should_defer_open_claim_while_retaining_pending_probe_claim()
    {
        var pending = _LeasedMessage("probe-consumer");
        var deferred = _LeasedMessage("open-consumer");
        var outcome = new TaskCompletionSource<CircuitRetryProbeOutcome>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        var h = _Harness(
            supportsDeferral: true,
            supportsRelease: true,
            withStateManager: true,
            timeProvider: new FakeTimeProvider(_ReferenceNow)
        );
        h.WithReceived(pending, deferred);
        h.WithDeferralAccepted();
        h.WithCircuitDecision("probe-consumer", new(CircuitRetryDecisionKind.ProbePending, null, outcome.Task));
        h.WithCircuitDecision("open-consumer", new(CircuitRetryDecisionKind.Defer, _ReferenceNow.AddMinutes(1), null));

        await h.RunQuadrantAsync(MessageType.Subscribe).WaitAsync(AbortToken).Bounded();

        outcome.Task.IsCompleted.Should().BeFalse();
        await h.VerifyDeferredAsync(deferred.StorageId);
        await h
            .ReleaseStorage.DidNotReceive()
            .ReleaseReceivedLeaseAsync(
                Arg.Is<MessageLeaseIdentity>(i => i.StorageId == pending.StorageId),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_retain_lease_when_only_monitor_available_and_circuit_open()
    {
        var open = _LeasedMessage("consumer-a");
        var h = _Harness(supportsDeferral: true, supportsRelease: true, withMonitor: true);
        h.WithCircuitOpen("consumer-a");
        h.WithReceived(open);

        await h.RunQuadrantAsync(MessageType.Subscribe);

        await h.VerifyNotEnqueuedAsync(open);
        await h.VerifyNotDeferredAsync();
        await h.VerifyNoLeaseReleasedAsync();
        await h.ReleaseStorage.DidNotReceiveWithAnyArgs().ReleaseReceivedLeasesAsync(default!, AbortToken);
    }

    // -------------------------------------------------------------------------
    // Consumer rate limiting on retry pickup
    // -------------------------------------------------------------------------

    [Fact]
    public async Task should_hand_over_a_rate_limited_row_without_taking_its_permit()
    {
        var limited = _LeasedMessage("limited-consumer");
        var other = _LeasedMessage("other-consumer");
        var h = _Harness(supportsDeferral: true);
        var descriptor = h.WithRateLimited();
        h.WithReceived(limited, other);

        await h.RunQuadrantAsync(MessageType.Subscribe);

        // Both rows are handed over, and the one permit is still there for the attempt to take when it starts.
        await h.VerifyEnqueuedAsync(limited);
        await h.VerifyEnqueuedAsync(other);
        h.RateLimiters.TryAcquire(descriptor).Should().BeTrue();
        await h.VerifyNotDeferredAsync();
    }

    [Fact]
    public async Task should_leave_a_row_to_its_waiting_delivery_without_taking_a_permit()
    {
        var limited = _LeasedMessage("limited-consumer");
        var h = _Harness(supportsDeferral: true);
        var descriptor = h.WithRateLimited();
        await h.RateLimiters.WaitAsync(descriptor, Guid.NewGuid(), AbortToken);
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var delivery = h.RateLimiters.WaitAsync(descriptor, limited.StorageId, shutdown.Token).AsTask();
        h.WithReceived(limited);
        h.WithDeferralAccepted();

        await h.RunQuadrantAsync(MessageType.Subscribe);

        await h.VerifyNotEnqueuedAsync(limited);
        await h.VerifyDeferredAsync(limited.StorageId);
        delivery.IsCompleted.Should().BeFalse();
        await shutdown.CancelAsync();
        var act = () => delivery.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_ask_whether_a_consumer_is_busy_on_the_lane_it_picks_up()
    {
        var poll = TimeSpan.FromMilliseconds(7);
        var busy = _LeasedMessage("busy-consumer", lane: MessageLane.Queue);
        var h = _Harness(
            baseInterval: poll,
            adaptivePolling: false,
            supportsDeferral: true,
            supportsRetryDispatch: true
        );
        h.WithReceived(MessageLane.Queue, busy);
        h.WithDeferralAccepted();
        h.RetryDispatcher.HasPendingRetries(MessageLane.Queue, "busy-consumer").Returns(true);
        h.Sut.SetCurrentIntervalForTest(MessageType.Subscribe, MessageLane.Queue, poll);

        await h.RunQuadrantAsync(MessageType.Subscribe, MessageLane.Queue);

        await h.RetryDispatcher.DidNotReceiveWithAnyArgs().DispatchReceivedAsync(default!, AbortToken);
        await h.VerifyDeferredAsync(busy.StorageId);
    }

    [Fact]
    public async Task should_defer_a_busy_consumers_rows_by_one_poll_and_hand_over_another_consumers_row()
    {
        var poll = TimeSpan.FromMilliseconds(7);
        var busy = _LeasedMessage("busy-consumer");
        var busyAgain = _LeasedMessage("busy-consumer");
        var other = _LeasedMessage("other-consumer");
        var h = _Harness(
            baseInterval: poll,
            adaptivePolling: false,
            supportsDeferral: true,
            supportsRetryDispatch: true
        );
        h.WithReceived(busy, other, busyAgain);
        h.WithDeferralAccepted();
        h.RetryDispatcher.HasPendingRetries(MessageLane.Bus, "busy-consumer").Returns(true);
        h.RetryDispatcher.DispatchReceivedAsync(Arg.Any<MediumMessage>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(true));
        h.Sut.SetCurrentIntervalForTest(MessageType.Subscribe, MessageLane.Bus, poll);

        await h.RunQuadrantAsync(MessageType.Subscribe);

        await h.RetryDispatcher.Received(1).DispatchReceivedAsync(other, Arg.Any<CancellationToken>());
        await h.RetryDispatcher.DidNotReceive().DispatchReceivedAsync(busy, Arg.Any<CancellationToken>());
        await h.RetryDispatcher.DidNotReceive().DispatchReceivedAsync(busyAgain, Arg.Any<CancellationToken>());

        foreach (var row in new[] { busy, busyAgain })
        {
            await h
                .DeferralStorage.Received(1)
                .DeferReceivedRetryAsync(
                    Arg.Is<CircuitRetryDeferral>(request =>
                        request.Identity.StorageId == row.StorageId
                        && request.Identity.Generation == row.Lease.Generation
                        && request.Delay == poll
                    ),
                    CancellationToken.None
                );
        }

        h.RetryDispatcher.Received(1).HasPendingRetries(MessageLane.Bus, "busy-consumer");
        h.RetryDispatcher.Received(1).HasPendingRetries(MessageLane.Bus, "other-consumer");
    }

    [Fact]
    public async Task should_hand_over_all_of_one_claims_rows_of_a_consumer_that_was_idle_when_the_pickup_began()
    {
        var first = _LeasedMessage("orders");
        var second = _LeasedMessage("orders");
        var h = _Harness(supportsDeferral: true, supportsRetryDispatch: true, withStateManager: true);
        h.WithReceived(first, second);
        var handedOver = false;
        h.RetryDispatcher.HasPendingRetries(MessageLane.Bus, "orders").Returns(_ => handedOver);
        h.RetryDispatcher.DispatchReceivedAsync(Arg.Any<MediumMessage>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                handedOver = true;
                return ValueTask.FromResult(true);
            });

        await h.RunQuadrantAsync(MessageType.Subscribe);

        Received.InOrder(() =>
        {
            _ = h.RetryDispatcher.DispatchReceivedAsync(first, Arg.Any<CancellationToken>());
            _ = h.RetryDispatcher.DispatchReceivedAsync(second, Arg.Any<CancellationToken>());
        });
        await h.VerifyNotDeferredAsync();
    }

    [Fact]
    public async Task should_release_a_busy_consumers_claim_when_the_store_cannot_defer_it()
    {
        var busy = _LeasedMessage("busy-consumer");
        var h = _Harness(supportsRelease: true, supportsRetryDispatch: true, withStateManager: true);
        h.WithReceived(busy);
        h.RetryDispatcher.HasPendingRetries(MessageLane.Bus, "busy-consumer").Returns(true);

        await h.RunQuadrantAsync(MessageType.Subscribe);

        await h.RetryDispatcher.DidNotReceive().DispatchReceivedAsync(busy, Arg.Any<CancellationToken>());
        await h
            .ReleaseStorage.Received(1)
            .ReleaseReceivedLeaseAsync(
                Arg.Is<MessageLeaseIdentity>(identity => identity.StorageId == busy.StorageId),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_hand_over_a_busy_consumers_acquired_probe()
    {
        var probe = _LeasedMessage("probe-consumer");
        var h = _Harness(supportsDeferral: true, supportsRetryDispatch: true, withStateManager: true);
        h.WithReceived(probe);
        h.WithCircuitDecision("probe-consumer", new(CircuitRetryDecisionKind.ProbeAcquired, null, null, 11L));
        h.RetryDispatcher.HasPendingRetries(MessageLane.Bus, "probe-consumer").Returns(true);
        h.RetryDispatcher.DispatchReceivedAsync(probe, Arg.Any<Action?>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(true));

        await h.RunQuadrantAsync(MessageType.Subscribe);

        await h
            .RetryDispatcher.Received(1)
            .DispatchReceivedAsync(probe, Arg.Any<Action?>(), Arg.Any<CancellationToken>());
        await h.VerifyNotDeferredAsync();
    }

    [Fact]
    public async Task should_warn_once_per_processor_when_monitor_only_fallback_retains_open_claims()
    {
        var h = _Harness(withMonitor: true, captureLogs: true);
        h.WithCircuitOpen("consumer-a");
        h.WithReceived(_CreateMessage("consumer-a"), _CreateMessage("consumer-a"));

        await h.RunQuadrantAsync(MessageType.Subscribe);
        await h.RunQuadrantAsync(MessageType.Subscribe);

        h.Logs.Entries.Count(e => e is { Level: LogLevel.Warning, EventId.Id: 3122 }).Should().Be(1);
    }

    [Fact]
    public async Task should_hand_probe_release_to_dispatcher_when_probe_row_is_transferred()
    {
        var message = _LeasedMessage("probe-consumer", owner: null);
        Action? onAbandoned = null;
        var h = _Harness(supportsRelease: true, supportsRetryDispatch: true, withStateManager: true);
        h.WithReceived(message);
        h.WithCircuitDecision("probe-consumer", new(CircuitRetryDecisionKind.ProbeAcquired, null, null, 97L));
        h.RetryDispatcher.DispatchReceivedAsync(message, Arg.Any<Action?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                onAbandoned = call.Arg<Action?>();
                return ValueTask.FromResult(true);
            });

        await h.RunQuadrantAsync(MessageType.Subscribe);

        h.StateManager!.DidNotReceiveWithAnyArgs().ReleaseHalfOpenProbe(default!, default);
        onAbandoned.Should().NotBeNull("a transferred probe row must carry its release for pre-execution abandonment");

        onAbandoned!();
        onAbandoned();

        h.StateManager!.Received(1)
            .ReleaseHalfOpenProbe(CircuitBreakerKeys.For(MessageLane.Bus, "probe-consumer"), 97L);
    }

    [Fact]
    public async Task unsupported_deferral_provider_warns_once_and_retains_claim()
    {
        var h = _Harness(
            supportsRelease: true,
            withStateManager: true,
            captureLogs: true,
            timeProvider: new FakeTimeProvider(_ReferenceNow)
        );
        h.WithReceived(_LeasedMessage("open-consumer", owner: null));
        h.WithCircuitDecision("open-consumer", new(CircuitRetryDecisionKind.Defer, _ReferenceNow.AddMinutes(1), null));

        await h.RunQuadrantAsync(MessageType.Subscribe);
        await h.RunQuadrantAsync(MessageType.Subscribe);

        h.Logs.Entries.Count(e => e.Level == LogLevel.Warning && e.EventId.Id == 3120).Should().Be(1);
        await h.VerifyNoLeaseReleasedAsync();
    }

    [Fact]
    public async Task process_async_enqueues_all_messages_when_no_circuit_breaker_registered()
    {
        var h = _Harness(baseInterval: _FastInterval);
        var msg1 = _CreateMessage("consumer-a");
        var msg2 = _CreateMessage("consumer-b");
        h.WithReceived(msg1, msg2);

        await h.ProcessAndSettleAsync();

        await h.VerifyEnqueuedAsync(msg1);
        await h.VerifyEnqueuedAsync(msg2);
    }

    [Fact]
    public async Task process_async_enqueues_message_when_consumer_identity_is_null()
    {
        var h = _Harness(baseInterval: _FastInterval, withMonitor: true);
        var msg = _CreateMessage(consumerIdentity: null);
        h.Monitor!.IsOpen(default!).ReturnsForAnyArgs(true);
        h.WithReceived(msg);

        await h.ProcessAndSettleAsync();

        await h.VerifyEnqueuedAsync(msg);
    }

    // -------------------------------------------------------------------------
    // US-011: Adaptive polling
    // -------------------------------------------------------------------------

    [Fact]
    public async Task process_async_doubles_interval_when_transient_rate_exceeds_threshold()
    {
        var h = _Harness(baseInterval: _FastInterval, circuitOpenRateThreshold: 0.7, withMonitor: true);
        h.WithCircuitOpen("open-consumer", true);
        h.WithCircuitOpen("healthy-consumer", false);
        h.WithReceived([
            .. Enumerable.Range(0, 4).Select(_ => _CreateMessage("open-consumer")),
            _CreateMessage("healthy-consumer"),
        ]);

        await h.ProcessAndSettleAsync();

        h.Sut.CurrentPollingInterval.Should().Be(_FastInterval * 2);
        await h
            .Dispatcher.Received(1)
            .EnqueueToExecute(
                Arg.Is<MediumMessage>(m => m.Origin.GetConsumerIdentity() == "healthy-consumer"),
                null,
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task process_async_resets_interval_after3_clean_cycles()
    {
        var h = _Harness(baseInterval: _FastInterval, withMonitor: true);
        h.Monitor!.IsOpen(default!).ReturnsForAnyArgs(false);

        await h.ProcessAndSettleAsync();
        await h.ProcessAndSettleAsync();
        await h.ProcessAndSettleAsync();

        h.Sut.CurrentPollingInterval.Should().Be(_FastInterval);
        await h.VerifyNothingEnqueuedAsync();
    }

    [Fact]
    public async Task process_async_does_not_adjust_interval_when_adaptive_polling_disabled()
    {
        var h = _Harness(baseInterval: _FastInterval, adaptivePolling: false, withMonitor: true);
        h.WithCircuitOpen("open-consumer");
        h.WithReceived([.. Enumerable.Range(0, 10).Select(_ => _CreateMessage("open-consumer"))]);

        await h.ProcessAndSettleAsync();
        await h.ProcessAndSettleAsync();

        await h.VerifyNothingEnqueuedAsync();
    }

    [Fact]
    public async Task process_async_interval_capped_at_max_after_many_doublings()
    {
        var maxPollingInterval = TimeSpan.FromMilliseconds(2);
        var h = _Harness(
            baseInterval: _FastInterval,
            maxPollingInterval: maxPollingInterval,
            circuitOpenRateThreshold: 0.5,
            withMonitor: true
        );
        h.WithCircuitOpen("open-consumer");
        h.WithReceived(_CreateMessage("open-consumer"));

        for (var i = 0; i < 10; i++)
        {
            await h.ProcessAndSettleAsync();
        }

        h.Sut.CurrentPollingInterval.Should().Be(maxPollingInterval);
        await h.VerifyNothingEnqueuedAsync();
    }

    [Fact]
    public async Task process_async_halves_interval_after2_healthy_cycles_with_elevated_interval()
    {
        var h = _Harness(
            baseInterval: _FastInterval,
            maxPollingInterval: TimeSpan.FromMilliseconds(60),
            circuitOpenRateThreshold: 0.5,
            withMonitor: true
        );

        h.WithCircuitOpen("open-consumer", true);
        h.WithCircuitOpen("healthy-consumer", false);
        h.WithReceived([
            .. Enumerable.Range(0, 3).Select(_ => _CreateMessage("open-consumer")),
            _CreateMessage("healthy-consumer"),
        ]);
        await h.ProcessAndSettleAsync();

        h.WithCircuitOpen("open-consumer", false);
        h.WithReceived(_CreateMessage("healthy-consumer"), _CreateMessage("healthy-consumer"));
        await h.ProcessAndSettleAsync();
        await h.ProcessAndSettleAsync();

        await h.Dispatcher.Received().EnqueueToExecute(Arg.Any<MediumMessage>(), null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void adjust_polling_interval_does_not_overflow_when_current_interval_is_near_max_value()
    {
        var sut = RetryProcessorHarness.CreateStandalone(
            baseInterval: TimeSpan.FromSeconds(1),
            maxPollingInterval: TimeSpan.FromSeconds(900),
            circuitOpenRateThreshold: 0.5
        );
        const long nearMaxTicks = (long.MaxValue / 2) + 1;
        sut.SetCurrentIntervalForTest(TimeSpan.FromTicks(nearMaxTicks));

        sut.AdjustPollingInterval(enqueued: 1, skippedCircuitOpen: 9);

        sut.CurrentPollingInterval.Ticks.Should().BePositive("interval must never overflow to negative");
        sut.CurrentPollingInterval.Should().Be(TimeSpan.FromSeconds(900));
    }

    [Fact]
    public async Task concurrent_reset_and_adjust_does_not_permanently_override_reset()
    {
        var baseInterval = TimeSpan.FromSeconds(1);
        var sut = RetryProcessorHarness.CreateStandalone(
            baseInterval: baseInterval,
            maxPollingInterval: TimeSpan.FromSeconds(900),
            circuitOpenRateThreshold: 0.5
        );
        sut.SetCurrentIntervalForTest(TimeSpan.FromSeconds(4));

        using var barrier = new Barrier(2);
        const int iterations = 10_000;

        var adjustTask = Task.Run(
            () =>
            {
                barrier.SignalAndWait();
                for (var i = 0; i < iterations; i++)
                {
                    sut.AdjustPollingInterval(enqueued: 1, skippedCircuitOpen: 9);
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

        await sut.ResetBackpressureAsync(AbortToken);
        sut.CurrentPollingInterval.Should().Be(baseInterval, "a reset after the race must restore the base interval");
    }

    [Fact]
    public async Task process_async_mid_range_rate_resets_counters_without_changing_interval()
    {
        var h = _Harness(baseInterval: _FastInterval, circuitOpenRateThreshold: 0.8, withMonitor: true);
        h.WithCircuitOpen("open-consumer", true);
        h.WithCircuitOpen("healthy-consumer", false);
        h.WithReceived([
            .. Enumerable.Range(0, 6).Select(_ => _CreateMessage("open-consumer")),
            .. Enumerable.Range(0, 4).Select(_ => _CreateMessage("healthy-consumer")),
        ]);

        await h.ProcessAndSettleAsync();

        await h
            .Dispatcher.Received(4)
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
        var baseInterval = TimeSpan.FromMilliseconds(5);
        var h = _Harness(baseInterval: baseInterval, withMonitor: true);
        h.Sut.SetCurrentIntervalForTest(baseInterval);
        h.Monitor!.IsOpen(default!).ReturnsForAnyArgs(false);
        h.Sut.StartupJitterApplied.Should().BeFalse();

        await h.Sut.ProcessAsync(h.Context);

        h.Sut.StartupJitterApplied.Should().BeTrue();
    }

    [Fact]
    public async Task process_async_first_poll_wait_does_not_exceed_base_interval()
    {
        var timeProvider = new FakeTimeProvider();
        var h = _Harness(baseInterval: TimeSpan.FromSeconds(1), withMonitor: true, timeProvider: timeProvider);
        h.Monitor!.IsOpen(default!).ReturnsForAnyArgs(false);

        var storageCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                storageCalled.TrySetResult();
                return ValueTask.FromResult<IEnumerable<MediumMessage>>([]);
            });

        var processTask = h.Sut.ProcessAsync(h.Context);
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await storageCalled.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await processTask.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        h.Sut.StartupJitterApplied.Should().BeTrue();
    }

    [Fact]
    public async Task should_wait_exact_startup_delay_override_before_first_poll_only()
    {
        var clock = new TimerSignalingFakeTimeProvider(_ReferenceNow);
        var baseInterval = TimeSpan.FromSeconds(5);
        var startupDelay = TimeSpan.FromMinutes(10);
        var h = _Harness(
            baseInterval: baseInterval,
            adaptivePolling: false,
            withMonitor: true,
            timeProvider: clock,
            startupDelayOverride: startupDelay
        );
        h.Monitor!.IsOpen(default!).ReturnsForAnyArgs(false);

        var firstPollCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPollCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pollCount = 0;
        h.Storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var call = Interlocked.Increment(ref pollCount);
                if (call == 1)
                {
                    firstPollCalled.TrySetResult();
                }
                else if (call == 2)
                {
                    secondPollCalled.TrySetResult();
                }

                return ValueTask.FromResult<IEnumerable<MediumMessage>>([]);
            });

        // First poll waits for the exact startup delay override before touching storage.
        var firstProcessTask = h.Sut.ProcessAsync(h.Context);
        (await clock.WaitForTimerAsync(AbortToken).Bounded()).Should().Be(startupDelay);

        clock.Advance(startupDelay - TimeSpan.FromMilliseconds(1));
        await Task.Yield();
        firstPollCalled.Task.IsCompleted.Should().BeFalse();
        h.Sut.StartupJitterApplied.Should().BeFalse();

        // Advancing the final millisecond triggers the first poll and arms the base-interval wait.
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await firstPollCalled.Task.WaitAsync(AbortToken).Bounded();
        h.Sut.StartupJitterApplied.Should().BeTrue();
        (await clock.WaitForTimerAsync(AbortToken).Bounded()).Should().Be(baseInterval);

        clock.Advance(baseInterval);
        await firstProcessTask.WaitAsync(AbortToken).Bounded();
        await _WaitForAllPrimaryQuadrantsIdleAsync(h.Sut);

        // Second poll runs immediately once due and waits baseInterval — never re-applying StartupDelayOverride.
        var secondProcessTask = h.Sut.ProcessAsync(h.Context);
        await secondPollCalled.Task.WaitAsync(AbortToken).Bounded();
        (await clock.WaitForTimerAsync(AbortToken).Bounded()).Should().Be(baseInterval);

        clock.Advance(baseInterval);
        await secondProcessTask.WaitAsync(AbortToken).Bounded();
        await _WaitForAllPrimaryQuadrantsIdleAsync(h.Sut);

        // Resetting backpressure leaves StartupJitterApplied intact.
        await h.Sut.ResetBackpressureAsync(AbortToken);
        h.Sut.StartupJitterApplied.Should().BeTrue();
    }

    [Fact]
    public async Task should_poll_immediately_when_startup_delay_override_is_zero()
    {
        var clock = new TimerSignalingFakeTimeProvider(_ReferenceNow);
        var baseInterval = TimeSpan.FromMinutes(10);
        var h = _Harness(
            baseInterval: baseInterval,
            adaptivePolling: false,
            withMonitor: true,
            timeProvider: clock,
            startupDelayOverride: TimeSpan.Zero
        );
        h.Monitor!.IsOpen(default!).ReturnsForAnyArgs(false);

        var storageCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                storageCalled.TrySetResult();
                return ValueTask.FromResult<IEnumerable<MediumMessage>>([]);
            });

        var processTask = h.Sut.ProcessAsync(h.Context);
        await storageCalled.Task.WaitAsync(AbortToken).Bounded();
        h.Sut.StartupJitterApplied.Should().BeTrue();
        (await clock.WaitForTimerAsync(AbortToken).Bounded()).Should().Be(baseInterval);

        clock.Advance(baseInterval);
        await processTask.WaitAsync(AbortToken).Bounded();
        await _WaitForAllPrimaryQuadrantsIdleAsync(h.Sut);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(86_400_001)]
    public void should_reject_out_of_range_startup_delay_override(int milliseconds)
    {
        var act = () =>
            new MessageNeedToRetryProcessor(
                Options.Create(new MessagingOptions()),
                Options.Create(
                    new RetryProcessorOptions { StartupDelayOverride = TimeSpan.FromMilliseconds(milliseconds) }
                ),
                NullLogger<MessageNeedToRetryProcessor>.Instance,
                Substitute.For<IDispatcher>(),
                Substitute.For<IDistributedLock>()
            );

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    private static async Task _WaitForAllPrimaryQuadrantsIdleAsync(MessageNeedToRetryProcessor sut)
    {
        foreach (var direction in (MessageType[])[MessageType.Publish, MessageType.Subscribe])
        {
            foreach (var lane in (MessageLane[])[MessageLane.Bus, MessageLane.Queue])
            {
                await sut.WaitForQuadrantIdleForTestAsync(direction, lane).WaitAsync(AbortToken).Bounded();
            }
        }
    }

    [Fact]
    public async Task reset_backpressure_concurrent_with_adjust_does_not_produce_invalid_counts()
    {
        var sut = RetryProcessorHarness.CreateStandalone(adaptivePolling: true);

        var tasks = Enumerable
            .Range(0, 50)
            .Select(i =>
                i % 2 == 0
                    ? Task.Run(() => sut.AdjustPollingInterval(0, 10), AbortToken)
                    : sut.ResetBackpressureAsync().AsTask()
            )
            .ToArray();

        await Task.WhenAll(tasks);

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
        var calls = 0;
        var h = _Harness(baseInterval: _FastInterval, captureLogs: true);
        h.WithReceived(message);
        h.Storage.GetReceivedInboxOrphansOfNeedRetryAsync(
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

        for (var cycle = 1; cycle <= 3; cycle++)
        {
            await h.RunQuadrantAsync(MessageType.Subscribe);
            await h.VerifyEnqueuedAsync(message, cycle);
            h.Sut.GetPickupFailureCountForTest(MessageType.Subscribe, MessageLane.Bus).Should().Be(cycle);
            h.Sut.CurrentPollingInterval.Should().BeGreaterThan(_FastInterval);
        }

        h.Logs.Entries.Count(e => e.EventId.Id == 3110).Should().Be(2);
        h.Logs.Entries.Count(e => e.EventId.Id == 74 && e.Level == LogLevel.Error).Should().Be(1);

        await h.RunQuadrantAsync(MessageType.Subscribe);
        await h.VerifyEnqueuedAsync(message, 4);
        h.Sut.GetPickupFailureCountForTest(MessageType.Subscribe, MessageLane.Bus).Should().Be(0);
    }

    [Fact]
    public async Task should_release_ordinary_claims_when_orphan_pickup_is_canceled()
    {
        using var hostShutdown = new CancellationTokenSource();
        var message = _LeasedMessage();
        var h = _Harness(supportsRelease: true, withMonitor: true, cancellationToken: hostShutdown.Token);
        h.WithReceived(message);
        h.Storage.GetReceivedInboxOrphansOfNeedRetryAsync(
                MessageLane.Bus,
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
            {
                hostShutdown.Cancel();
                return ValueTask.FromException<IEnumerable<MediumMessage>>(
                    new OperationCanceledException(hostShutdown.Token)
                );
            });

        await h.RunCancelledQuadrantAsync(MessageType.Subscribe);

        await h
            .ReleaseStorage.Received(1)
            .ReleaseReceivedLeasesAsync(
                Arg.Is<IReadOnlyCollection<MessageLeaseIdentity>>(ids =>
                    ids.Count == 1 && ids.Single().StorageId == message.StorageId
                ),
                CancellationToken.None
            );
        await h.VerifyNothingEnqueuedAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task process_async_escalates_to_error_after_three_consecutive_storage_failures_and_resets_after_success(
        bool storeTimesOut
    )
    {
        var receivedCalls = 0;
        var h = _Harness(baseInterval: _FastInterval, captureLogs: true);
        h.Storage.GetReceivedMessagesOfNeedRetryAsync(
                MessageLane.Bus,
                Arg.Any<ReceivedRetryFilter?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
                Interlocked.Increment(ref receivedCalls) <= 3
                    ? ValueTask.FromException<IEnumerable<MediumMessage>>(StoreFailures.Create(storeTimesOut))
                    : ValueTask.FromResult<IEnumerable<MediumMessage>>([])
            );

        await h.RunQuadrantAsync(MessageType.Subscribe);
        await h.RunQuadrantAsync(MessageType.Subscribe);
        var afterTwo = h.Logs.Entries;
        await h.RunQuadrantAsync(MessageType.Subscribe);
        var afterThree = h.Logs.Entries;
        await h.RunQuadrantAsync(MessageType.Subscribe);

        // EventId 3110 = GetMessagesFromStorageFailed (warning), 74 = RetryStoragePickupFailureEscalated (error)
        afterTwo.Count(e => e.EventId.Id == 3110).Should().Be(2);
        afterTwo.Should().OnlyContain(e => e.Level != LogLevel.Error || e.EventId.Id != 74);
        receivedCalls.Should().Be(4);
        h.Sut.GetPickupFailureCountForTest(MessageType.Subscribe, MessageLane.Bus).Should().Be(0);
        afterThree.Count(e => e.EventId.Id == 3110).Should().Be(2);
        afterThree.Count(e => e.EventId.Id == 74 && e.Level == LogLevel.Error).Should().Be(1);
        h.Logs.Entries.Count(e => e.EventId.Id is 74 or 3110).Should().Be(3);
    }

    [Fact]
    public async Task process_async_does_not_treat_storage_pickup_failure_as_clean_cycle()
    {
        var receivedCalls = 0;
        var h = _Harness(baseInterval: _FastInterval, withMonitor: true);
        h.Storage.GetReceivedMessagesOfNeedRetryAsync(
                MessageLane.Bus,
                Arg.Any<ReceivedRetryFilter?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
                Interlocked.Increment(ref receivedCalls) == 1
                    ? ValueTask.FromException<IEnumerable<MediumMessage>>(new InvalidOperationException("storage down"))
                    : ValueTask.FromResult<IEnumerable<MediumMessage>>([])
            );

        await h.ProcessAndSettleAsync();
        h.Sut.CurrentPollingInterval.Should().Be(_FastInterval * 2);

        await h.ProcessAndSettleAsync();
        h.Sut.CurrentPollingInterval.Should()
            .Be(
                _FastInterval * 2,
                "the successful empty poll after a storage failure should not count as a clean cycle"
            );
    }

    // EventIds 3107 (publish) and 3108 (received): a cycle that ended with a failure nothing inside it handled.
    [Theory]
    [InlineData(MessageType.Publish, 3107, false)]
    [InlineData(MessageType.Publish, 3107, true)]
    [InlineData(MessageType.Subscribe, 3108, false)]
    [InlineData(MessageType.Subscribe, 3108, true)]
    public async Task should_report_a_pickup_that_a_store_failure_ended(
        MessageType direction,
        int eventId,
        bool storeTimesOut
    )
    {
        var failure = StoreFailures.Create(storeTimesOut);
        var h = _Harness(supportsRetryDispatch: true, captureLogs: true);
        h.WithPublished(_LeasedMessage());
        h.WithReceived(_LeasedMessage());
        h.RetryDispatcher.DispatchPublishedAsync(default!, AbortToken)
            .ReturnsForAnyArgs(ValueTask.FromException(failure));
        h.RetryDispatcher.DispatchReceivedAsync(default!, AbortToken)
            .ReturnsForAnyArgs(ValueTask.FromException<bool>(failure));

        var act = () => h.RunQuadrantAsync(direction);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(failure);
        await h.WaitUntilReportedAsync(AbortToken);
        h.Logs.Entries.Should()
            .ContainSingle(e => e.EventId.Id == eventId && e.Level == LogLevel.Error)
            .Which.Exception!.GetBaseException()
            .Should()
            .BeSameAs(failure);
    }

    [Theory]
    [InlineData(MessageType.Publish)]
    [InlineData(MessageType.Subscribe)]
    public async Task should_not_report_a_pickup_that_the_host_stop_cancelled(MessageType direction)
    {
        using var hostShutdown = new CancellationTokenSource();
        var h = _Harness(captureLogs: true, cancellationToken: hostShutdown.Token);
        ValueTask<IEnumerable<MediumMessage>> stopWhileReading()
        {
            hostShutdown.Cancel();
            return ValueTask.FromException<IEnumerable<MediumMessage>>(
                new OperationCanceledException(hostShutdown.Token)
            );
        }

        h.Storage.GetPublishedMessagesOfNeedRetryAsync(default, AbortToken).ReturnsForAnyArgs(_ => stopWhileReading());
        h.Storage.GetReceivedMessagesOfNeedRetryAsync(default, default, AbortToken)
            .ReturnsForAnyArgs(_ => stopWhileReading());

        await h.RunCancelledQuadrantAsync(direction);

        await h.WaitUntilReportedAsync(AbortToken);
        h.Logs.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
    }

    // -------------------------------------------------------------------------
    // #3 — Lock-acquire exception escalation (EventIds 81–84)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(MessageType.Publish, 81, 82, false)]
    [InlineData(MessageType.Publish, 81, 82, true)]
    [InlineData(MessageType.Subscribe, 83, 84, false)]
    [InlineData(MessageType.Subscribe, 83, 84, true)]
    public async Task should_log_warning_when_retry_lock_acquire_throws(
        MessageType direction,
        int warningEventId,
        int errorEventId,
        bool storeTimesOut
    )
    {
        var h = _Harness(baseInterval: _FastInterval, useStorageLock: true, contendedLock: true, captureLogs: true);
        h.WithLockOutcome(direction, _ => throw StoreFailures.Create(storeTimesOut));

        await h.RunQuadrantAsync(direction);

        h.Logs.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.EventId.Id == warningEventId);
        h.Logs.Entries.Should().NotContain(e => e.EventId.Id == errorEventId);
        if (direction == MessageType.Publish)
        {
            h.Sut.CurrentPollingInterval.Should().Be(TimeSpan.FromMilliseconds(2));
        }
    }

    [Theory]
    [InlineData(MessageType.Publish, 81, 82)]
    [InlineData(MessageType.Subscribe, 83, 84)]
    public async Task should_escalate_to_error_after_three_consecutive_retry_lock_acquire_throws(
        MessageType direction,
        int warningEventId,
        int errorEventId
    )
    {
        var callCount = 0;
        var h = _Harness(baseInterval: _FastInterval, useStorageLock: true, contendedLock: true, captureLogs: true);
        h.WithLockOutcome(direction, _ =>
            Interlocked.Increment(ref callCount) <= 3
                ? throw new InvalidOperationException("lock store down")
                : Task.FromResult<IDistributedLease?>(Substitute.For<IDistributedLease>())
        );

        await h.RunQuadrantAsync(direction);
        await h.RunQuadrantAsync(direction);
        var beforeThird = h.Logs.Entries;
        await h.RunQuadrantAsync(direction);

        beforeThird.Count(e => e.EventId.Id == warningEventId && e.Level == LogLevel.Warning).Should().Be(2);
        beforeThird.Should().NotContain(e => e.EventId.Id == errorEventId);
        h.Logs.Entries.Count(e => e.EventId.Id == errorEventId && e.Level == LogLevel.Error).Should().Be(1);

        h.Logs.Clear();
        await h.RunQuadrantAsync(direction);

        h.Logs.Entries.Should()
            .NotContain(
                e => e.EventId.Id == errorEventId,
                "successful acquire (returning a handle) does not emit further escalation"
            );
    }

    [Fact]
    public async Task should_escalate_published_lock_acquire_failures_when_received_storage_pickup_succeeds_between_cycles()
    {
        var h = _Harness(baseInterval: _FastInterval, useStorageLock: true, contendedLock: true, captureLogs: true);
        h.WithLockOutcome(MessageType.Publish, _ => throw new InvalidOperationException("lock store down"));
        h.WithLockResult(MessageType.Subscribe, Substitute.For<IDistributedLease>());

        await h.RunLaneAsync();
        await h.RunLaneAsync();
        await h.RunLaneAsync();

        h.Logs.Entries.Count(e => e.EventId.Id == 82 && e.Level == LogLevel.Error).Should().Be(1);
        await h
            .Storage.Received(3)
            .GetReceivedMessagesOfNeedRetryAsync(
                MessageLane.Bus,
                Arg.Any<ReceivedRetryFilter?>(),
                Arg.Any<CancellationToken>()
            );
    }

    // Lock-acquire and storage-pickup failure streaks stay independent within a kind:
    // 1 storage failure + 2 lock failures must not reach the threshold of 3 for either escalation.
    [Fact]
    public async Task should_not_count_published_storage_failure_toward_published_lock_acquire_escalation()
    {
        var publishLockCall = 0;
        var h = _Harness(baseInterval: _FastInterval, useStorageLock: true, contendedLock: true, captureLogs: true);
        h.WithLockOutcome(MessageType.Publish, _ =>
            Interlocked.Increment(ref publishLockCall) == 1
                ? Task.FromResult<IDistributedLease?>(Substitute.For<IDistributedLease>())
                : throw new InvalidOperationException("lock store down")
        );
        h.Storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, Arg.Any<CancellationToken>())
            .Returns(_ =>
                ValueTask.FromException<IEnumerable<MediumMessage>>(new InvalidOperationException("storage down"))
            );

        await h.RunQuadrantAsync(MessageType.Publish);
        await h.RunQuadrantAsync(MessageType.Publish);
        await h.RunQuadrantAsync(MessageType.Publish);

        h.Logs.Entries.Should()
            .NotContain(e => e.EventId.Id == 82, "the lock-acquire streak only reached 2 (cycles 2-3)");
        h.Logs.Entries.Should()
            .NotContain(e => e.EventId.Id == 74, "the storage-pickup streak only reached 1 (cycle 1)");
        h.Logs.Entries.Count(e => e.EventId.Id == 81 && e.Level == LogLevel.Warning).Should().Be(2);
        h.Logs.Entries.Should().Contain(e => e.EventId.Id == 3110 && e.Level == LogLevel.Warning);
    }

    // -------------------------------------------------------------------------
    // #17 — UseStorageLock=false fast-path
    // -------------------------------------------------------------------------

    [Fact]
    public async Task should_skip_try_acquire_async_when_use_storage_lock_is_false()
    {
        var h = _Harness(baseInterval: _FastInterval, useStorageLock: false);

        await h.Sut.ProcessAsync(h.Context);
        await Task.WhenAll(h.Sut.Quiesce()).Bounded();

        await h.LockProvider.DidNotReceiveWithAnyArgs().TryAcquireAsync(default!, default, AbortToken);
    }
}
