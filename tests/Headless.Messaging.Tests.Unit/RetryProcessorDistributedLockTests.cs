// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless;
using Headless.DistributedLocks;
using Headless.DistributedLocks.InMemory;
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

namespace Tests;

public sealed class RetryProcessorDistributedLockTests : TestBase
{
    private readonly IDistributedLock _realLockProvider = new DistributedLock(
        new InMemoryDistributedLockStorage(TimeProvider.System),
        Substitute.For<IDistributedLockReleaseSignal>(),
        new DistributedLockOptions(),
        new SequentialGuidGenerator(SequentialGuidType.SqlServer),
        TimeProvider.System,
        NullLogger<DistributedLock>.Instance
    );

    [Fact]
    public void should_use_a_distinct_retry_lock_resource_for_each_direction_and_lane()
    {
        var resources = new[]
        {
            MessagingKeys.PublishRetryResource("v1", MessageLane.Bus),
            MessagingKeys.PublishRetryResource("v1", MessageLane.Queue),
            MessagingKeys.ReceiveRetryResource("v1", MessageLane.Bus),
            MessagingKeys.ReceiveRetryResource("v1", MessageLane.Queue),
        };

        resources.Should().OnlyHaveUniqueItems();
        resources.Should().AllSatisfy(resource => resource.Should().Contain("v1"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_skip_pickup_when_another_holder_owns_the_lock(bool published)
    {
        // given — pre-acquire the direction's lock so the processor's try-once acquire returns null
        var resource = published
            ? MessagingKeys.PublishRetryResource("v1", MessageLane.Bus)
            : MessagingKeys.ReceiveRetryResource("v1", MessageLane.Bus);
        await using var externalLock = await _realLockProvider.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions { TimeUntilExpires = TimeSpan.FromMinutes(1) },
            AbortToken
        );
        externalLock.Should().NotBeNull("pre-condition: lock must be acquirable on empty store");

        await using var harness = _CreateHarness(useStorageLock: true);

        // when
        await harness.ProcessAndQuiesceAsync();

        // then — the locked direction must not be queried
        if (published)
        {
            await harness
                .Storage.DidNotReceive()
                .GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, Arg.Any<CancellationToken>());
        }
        else
        {
            await harness
                .Storage.DidNotReceive()
                .GetReceivedMessagesOfNeedRetryAsync(
                    MessageLane.Bus,
                    Arg.Any<IReadOnlyCollection<string>?>(),
                    Arg.Any<CancellationToken>()
                );
        }
    }

    [Fact]
    [Trait(
        "ScenarioNote",
        "uses TrackingLock because the real DisposableDistributedLock handle does not expose"
            + " RenewalCount, which this test must assert on; orthogonal to acquireTimeout semantics"
    )]
    public async Task should_not_manually_renew_received_retry_lock_when_consume_task_spans_polling_ticks()
    {
        // given — rely on LockMonitoringMode.AutoExtend instead of cross-tick RenewAsync calls
        var lockAcquiredTcs = new TaskCompletionSource<TrackingLock>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var storageBlocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TrackingLock? lastReceiveRetryLock = null;
        var trackingProvider = Substitute.For<IDistributedLock>();
        trackingProvider.TimeProvider.Returns(_realLockProvider.TimeProvider);
        trackingProvider
            .TryAcquireAsync(default!, default, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                var trackingLock = new TrackingLock();
                if (call.ArgAt<string>(0).Contains("receive-retry", StringComparison.Ordinal))
                {
                    lastReceiveRetryLock = trackingLock;
                }

                return Task.FromResult<IDistributedLease?>(trackingLock);
            });

        await using var harness = _CreateHarness(
            useStorageLock: true,
            lockProvider: trackingProvider,
            configureStorage: storage =>
                storage
                    .GetReceivedMessagesOfNeedRetryAsync(default, default, AbortToken)
                    .ReturnsForAnyArgs(_ =>
                    {
                        lockAcquiredTcs.TrySetResult(lastReceiveRetryLock!);
                        return _BlockedEmptyResult(storageBlocker);
                    })
        );

        try
        {
            // when — tick 1 starts the blocked pickup; tick 2 hits the in-progress guard
            await harness.Processor.ProcessAsync(harness.Context);
            var capturedLock = await lockAcquiredTcs.Task.Bounded();
            await harness.Processor.ProcessAsync(harness.Context);

            // then
            capturedLock
                .RenewalCount.Should()
                .Be(0, "auto-extension belongs to the distributed-lock lease monitor, not ProcessAsync ticks");
        }
        finally
        {
            storageBlocker.TrySetResult();
            await harness.QuiesceAsync();
        }
    }

    [Fact]
    public async Task should_request_auto_extend_without_release_wake_up_when_acquiring_retry_locks()
    {
        var captured = new ConcurrentBag<(string Resource, DistributedLockAcquireOptions Options)>();
        var lockProvider = _CreateAlwaysGrantedLock(
            (resource, options) =>
            {
                if (options is not null)
                {
                    captured.Add((resource, options));
                }
            }
        );
        await using var harness = _CreateHarness(useStorageLock: true, lockProvider: lockProvider);

        await harness.ProcessAndQuiesceAsync();

        captured.Should().HaveCount(4);
        captured
            .Select(call => call.Resource)
            .Should()
            .BeEquivalentTo(
                MessagingKeys.PublishRetryResource("v1", MessageLane.Bus),
                MessagingKeys.PublishRetryResource("v1", MessageLane.Queue),
                MessagingKeys.ReceiveRetryResource("v1", MessageLane.Bus),
                MessagingKeys.ReceiveRetryResource("v1", MessageLane.Queue)
            );
        captured
            .Should()
            .OnlyContain(call =>
                call.Options.Monitoring == LockMonitoringMode.AutoExtend
                && call.Options.AcquireTimeout == TimeSpan.Zero
                && call.Options.TimeUntilExpires == harness.Processor.CurrentPollingInterval
                // No acquirer of a retry lock ever waits, so a release broadcast could wake nobody.
                && !call.Options.NotifyWaitersOnRelease
            );
    }

    [Fact]
    public async Task should_skip_retry_pickup_when_acquired_lease_is_already_lost()
    {
        var lockProvider = Substitute.For<IDistributedLock>();
        lockProvider
            .TryAcquireAsync(default!, default, AbortToken)
            .ReturnsForAnyArgs(_ =>
                Task.FromResult<IDistributedLease?>(new TrackingLock(canObserveLoss: true, initiallyLost: true))
            );
        await using var harness = _CreateHarness(useStorageLock: true, lockProvider: lockProvider);

        await harness.ProcessAndQuiesceAsync();

        await lockProvider.ReceivedWithAnyArgs(4).TryAcquireAsync(default!, default, AbortToken);
        harness.Logs.Should().Contain(e => e.Level == LogLevel.Warning && e.EventId.Id == 79);
        await harness.Storage.DidNotReceiveWithAnyArgs().GetPublishedMessagesOfNeedRetryAsync(default, AbortToken);
        await harness.Storage.DidNotReceiveWithAnyArgs().GetReceivedMessagesOfNeedRetryAsync(default, null, AbortToken);
    }

    [Fact]
    public async Task should_log_lease_loss_without_cancelling_in_flight_retry_pickup()
    {
        await using var publishedLease = new TrackingLock();
        await using var receivedLease = new TrackingLock(canObserveLoss: true);
        var lockProvider = Substitute.For<IDistributedLock>();
#pragma warning disable AsyncFixer04 // Substitute setup returns leases owned by this awaited test scope.
        lockProvider
            .TryAcquireAsync(default!, default, AbortToken)
            .ReturnsForAnyArgs(call =>
                Task.FromResult<IDistributedLease?>(
                    call.ArgAt<string>(0) switch
                    {
                        var r
                            when string.Equals(
                                r,
                                MessagingKeys.PublishRetryResource("v1", MessageLane.Bus),
                                StringComparison.Ordinal
                            ) => publishedLease,
                        var r
                            when string.Equals(
                                r,
                                MessagingKeys.ReceiveRetryResource("v1", MessageLane.Bus),
                                StringComparison.Ordinal
                            ) => receivedLease,
                        _ => null,
                    }
                )
            );
#pragma warning restore AsyncFixer04

        var receivedCallStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var storageBlocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = _CreateHarness(
            useStorageLock: true,
            lockProvider: lockProvider,
            configureStorage: storage =>
                storage
                    .GetReceivedMessagesOfNeedRetryAsync(default, default, AbortToken)
                    .ReturnsForAnyArgs(_ =>
                    {
                        receivedCallStarted.TrySetResult();
                        return _BlockedEmptyResult(storageBlocker);
                    })
        );

        await harness.Processor.ProcessAsync(harness.Context);
        await receivedCallStarted.Task.Bounded();

        receivedLease.MarkLost();
        storageBlocker.TrySetResult();
        await harness.QuiesceAsync();

        harness.Logs.Should().Contain(e => e.Level == LogLevel.Warning && e.EventId.Id == 79);
        await harness
            .Storage.Received(1)
            .GetReceivedMessagesOfNeedRetryAsync(
                MessageLane.Bus,
                Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_call_storage_respecting_use_storage_lock_setting(bool useStorageLock)
    {
        var lockProvider = useStorageLock ? _CreateAlwaysGrantedLock() : Substitute.For<IDistributedLock>();
        await using var harness = _CreateHarness(useStorageLock: useStorageLock, lockProvider: lockProvider);

        await harness.ProcessAndQuiesceAsync();

        if (useStorageLock)
        {
            await lockProvider.ReceivedWithAnyArgs().TryAcquireAsync(default!, default, AbortToken);
        }
        else
        {
            await lockProvider.DidNotReceiveWithAnyArgs().TryAcquireAsync(default!, default, AbortToken);
        }

        await harness.Storage.ReceivedWithAnyArgs().GetPublishedMessagesOfNeedRetryAsync(default, AbortToken);
        await harness.Storage.ReceivedWithAnyArgs().GetReceivedMessagesOfNeedRetryAsync(default, null, AbortToken);
    }

    [Fact]
    public async Task should_skip_published_pickup_when_previous_task_is_in_progress()
    {
        var publishedCalls = 0;
        var publishedCallFired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var storageBlocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = _CreateHarness(
            useStorageLock: true,
            lockProvider: _CreateAlwaysGrantedLock(),
            configureStorage: storage =>
                storage
                    .GetPublishedMessagesOfNeedRetryAsync(default, AbortToken)
                    .ReturnsForAnyArgs(_ =>
                    {
                        if (Interlocked.Increment(ref publishedCalls) == 2)
                        {
                            publishedCallFired.TrySetResult();
                        }

                        return _BlockedEmptyResult(storageBlocker);
                    })
        );

        try
        {
            // tick 1 blocks both lanes' published pickups; tick 2 hits the in-progress guard
            await harness.Processor.ProcessAsync(harness.Context);
            await publishedCallFired.Task.Bounded();
            await harness.Processor.ProcessAsync(harness.Context);

            storageBlocker.TrySetResult();
            await harness.QuiesceAsync();

            await harness
                .Storage.Received(1)
                .GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, Arg.Any<CancellationToken>());
        }
        finally
        {
            storageBlocker.TrySetResult();
        }
    }

    [Fact]
    public async Task should_return_null_when_try_acquire_async_acquire_timeout_zero_and_lock_already_held()
    {
        await using var firstLock = await _realLockProvider.TryAcquireAsync(
            "pin-test-resource",
            new DistributedLockAcquireOptions { TimeUntilExpires = TimeSpan.FromMinutes(1) },
            AbortToken
        );
        firstLock.Should().NotBeNull("first acquire must succeed on an empty store");

        await using var secondLock = await _realLockProvider.TryAcquireAsync(
            "pin-test-resource",
            new DistributedLockAcquireOptions
            {
                TimeUntilExpires = TimeSpan.FromMinutes(1),
                AcquireTimeout = TimeSpan.Zero,
            },
            AbortToken
        );

        secondLock
            .Should()
            .BeNull("TimeSpan.Zero acquireTimeout must return null immediately when the lock is already held");
    }

    private RetryHarness _CreateHarness(
        bool useStorageLock,
        IDistributedLock? lockProvider = null,
        Action<IDataStorage>? configureStorage = null
    ) => new(useStorageLock, lockProvider ?? _realLockProvider, configureStorage);

    private static IDistributedLock _CreateAlwaysGrantedLock(
        Action<string, DistributedLockAcquireOptions?>? onAcquire = null
    )
    {
        var fakeLock = Substitute.For<IDistributedLease>();
        var lockProvider = Substitute.For<IDistributedLock>();
        lockProvider
            .TryAcquireAsync(default!, default, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                onAcquire?.Invoke(call.ArgAt<string>(0), call.ArgAt<DistributedLockAcquireOptions?>(1));
                return Task.FromResult<IDistributedLease?>(fakeLock);
            });
        return lockProvider;
    }

    private static ValueTask<IEnumerable<MediumMessage>> _BlockedEmptyResult(TaskCompletionSource blocker) =>
        new(blocker.Task.ContinueWith(_ => (IEnumerable<MediumMessage>)[], TaskScheduler.Default));

    private sealed class RetryHarness : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly RecordingLoggerProvider _loggerProvider = new();

        public RetryHarness(bool useStorageLock, IDistributedLock lockProvider, Action<IDataStorage>? configureStorage)
        {
            Storage = Substitute.For<IDataStorage>();
            Storage
                .GetReceivedInboxOrphansOfNeedRetryAsync(default, null, AbortToken)
                .ReturnsForAnyArgs(ValueTask.FromResult<IEnumerable<MediumMessage>>([]));
            Storage
                .GetPublishedMessagesOfNeedRetryAsync(default, AbortToken)
                .ReturnsForAnyArgs(new ValueTask<IEnumerable<MediumMessage>>([]));
            Storage
                .GetReceivedMessagesOfNeedRetryAsync(default, null, AbortToken)
                .ReturnsForAnyArgs(new ValueTask<IEnumerable<MediumMessage>>([]));
            configureStorage?.Invoke(Storage);

            Processor = new MessageNeedToRetryProcessor(
                Options.Create(new MessagingOptions { Version = "v1", UseStorageLock = useStorageLock }),
                Options.Create(
                    new RetryProcessorOptions { BaseInterval = TimeSpan.FromMilliseconds(1), AdaptivePolling = false }
                ),
                _loggerProvider.CreateLogger<MessageNeedToRetryProcessor>(),
                Substitute.For<IDispatcher>(),
                lockProvider
            );
            _services = new ServiceCollection().AddSingleton(Storage).BuildServiceProvider();
            Context = new ProcessingContext(_services, TimeProvider.System, AbortToken);
        }

        public MessageNeedToRetryProcessor Processor { get; }
        public IDataStorage Storage { get; }
        public ProcessingContext Context { get; }
        public IReadOnlyList<RecordedLogEntry> Logs => _loggerProvider.Entries;

        public Task QuiesceAsync() => Task.WhenAll(Processor.Quiesce()).Bounded();

        public async Task ProcessAndQuiesceAsync()
        {
            await Processor.ProcessAsync(Context).ConfigureAwait(false);
            await QuiesceAsync().ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            await Context.DisposeAsync().ConfigureAwait(false);
            await _services.DisposeAsync().ConfigureAwait(false);
            _loggerProvider.Dispose();
        }
    }

    private sealed class TrackingLock : IDistributedLease
    {
        private readonly CancellationTokenSource? _lostTokenSource;
        private int _renewalCount;

        public TrackingLock(bool canObserveLoss = false, bool initiallyLost = false)
        {
            if (canObserveLoss)
            {
                _lostTokenSource = new CancellationTokenSource();
                if (initiallyLost)
                {
                    _lostTokenSource.Cancel();
                }
            }
        }

        public string LeaseId => "tracking-lock-id";
        public LockFencingToken? FencingToken => null;
        public string Resource => "tracking-lock-resource";
        public int RenewalCount => Volatile.Read(ref _renewalCount);
        public DateTimeOffset AcquiredAt => DateTimeOffset.UtcNow;
        public TimeSpan TimeWaitedForLock => TimeSpan.Zero;
        public CancellationToken LostToken => _lostTokenSource?.Token ?? CancellationToken.None;
        public bool CanObserveLoss => _lostTokenSource is not null;

        public void MarkLost() => _lostTokenSource?.Cancel();

        public Task ReleaseAsync() => Task.CompletedTask;

        public Task<bool> RenewAsync(TimeSpan? timeUntilExpires = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _renewalCount);
            return Task.FromResult(true);
        }

        public ValueTask DisposeAsync()
        {
            _lostTokenSource?.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
