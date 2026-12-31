using System.Collections.Concurrent;
using System.Data.Common;
using System.Reflection;
using Headless.Fencing;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Processor;
using Headless.Messaging.Retry;
using Headless.Messaging.Transactions;
using Headless.Messaging.Transport;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Tests.Internal;

namespace Tests;

public sealed class DispatcherTests : TestBase
{
    private static readonly DateTimeOffset _FixedNow = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly ILogger<Dispatcher> _logger = Substitute.For<ILogger<Dispatcher>>();
    private readonly ISubscribeExecutor _executor = Substitute.For<ISubscribeExecutor>();
    private readonly IDataStorage _storage = Substitute.For<IDataStorage>();

    private readonly IServiceScopeFactory _scopeFactory = new ServiceCollection()
        .BuildServiceProvider()
        .GetRequiredService<IServiceScopeFactory>();

    public DispatcherTests()
    {
        _storage
            .ChangePublishStateAsync(default!, default, cancellationToken: AbortToken)
            .ReturnsForAnyArgs(new ValueTask<bool>(true));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task completed_retry_does_not_release_a_cleared_lease_again(bool isPublished, bool queued)
    {
        var completed = _Tcs();
        var sender = Substitute.For<IMessageSender>();
        if (isPublished)
        {
            _StubRetrySend(sender, state =>
            {
                state.RecordLeaseTransition(affected: true, keepLease: false);
                completed.TrySetResult();
            });
        }
        else
        {
            _StubRetryExecute(_executor, state =>
            {
                state.RecordLeaseTransition(affected: true, keepLease: false);
                completed.TrySetResult();
            });
        }

        var (storage, releaser) = _CreateLeaseStorage();
        await using var dispatcher = await _CreateStartedDispatcherAsync(
            sender: sender,
            storage: storage,
            configure: o =>
            {
                if (isPublished)
                {
                    o.EnablePublishParallelSend = queued;
                    o.PublishBatchSize = 1;
                }
                else
                {
                    o.EnableSubscriberParallelExecute = queued;
                    o.SubscriberParallelExecuteThreadCount = 1;
                }
            }
        );
        var message = _CreateRetryMessage();
        var retryDispatcher = (IRetryDispatcher)dispatcher;

        if (isPublished)
        {
            await retryDispatcher.DispatchPublishedAsync(message, AbortToken);
        }
        else
        {
            await retryDispatcher.DispatchReceivedAsync(message, AbortToken);
            if (!queued)
            {
                await dispatcher.WhenRetryQueuesIdleAsync().Bounded();
            }
        }

        if (queued)
        {
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
            await dispatcher.DisposeAsync(TimeSpan.FromSeconds(2), AbortToken);
        }

        if (isPublished)
        {
            await sender.ReceivedWithAnyArgs(1).SendRetryAsync(default!, default!, default!, AbortToken);
            await releaser.DidNotReceiveWithAnyArgs().ReleasePublishedLeaseAsync(default, AbortToken);
        }
        else
        {
            await _executor.ReceivedWithAnyArgs(1).ExecuteRetryAsync(default!, default!, default!, default, AbortToken);
            await releaser.DidNotReceiveWithAnyArgs().ReleaseReceivedLeaseAsync(default, AbortToken);
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task retry_lease_transition_keeps_completion_release_required(
        bool firstAffected,
        bool recordFollowUpKeepLease
    )
    {
        var sender = Substitute.For<IMessageSender>();
        _StubRetrySend(sender, state =>
        {
            state.RecordLeaseTransition(affected: firstAffected, keepLease: false);
            if (recordFollowUpKeepLease)
            {
                state.RecordLeaseTransition(affected: true, keepLease: true);
            }
        });
        var (storage, releaser) = _CreateLeaseStorage();
        await using var dispatcher = await _CreateStartedDispatcherAsync(sender: sender, storage: storage);
        var message = _CreateRetryMessage();

        await ((IRetryDispatcher)dispatcher).DispatchPublishedAsync(message, AbortToken);

        await releaser
            .Received(1)
            .ReleasePublishedLeaseAsync(
                Arg.Is<MessageLeaseIdentity>(identity =>
                    identity.StorageId == message.StorageId && identity.Generation == message.Lease.Generation
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_release_probe_exactly_once_when_queued_probe_retry_is_drained_during_shutdown()
    {
        var runningEntered = _Tcs();
        var releaseRunning = _Tcs();
        var executor = Substitute.For<ISubscribeExecutor>();
        _StubRetryExecute(executor, async _ =>
        {
            runningEntered.TrySetResult();
            await releaseRunning.Task.ConfigureAwait(false);
            return OperateResult.Success;
        });
        var storage = Substitute.For<IDataStorage, IGracefulLeaseReleaseStorage>();
        await using var dispatcher = await _CreateStartedDispatcherAsync(
            sender: Substitute.For<IMessageSender>(),
            executor: executor,
            storage: storage,
            configure: o =>
            {
                o.EnableSubscriberParallelExecute = true;
                o.SubscriberParallelExecuteThreadCount = 1;
                o.ShutdownTimeout = TimeSpan.FromSeconds(2);
            }
        );
        var retryDispatcher = (IRetryDispatcher)dispatcher;
        var running = _CreateRetryMessage();
        var probe = _CreateRetryMessage();
        var probeReleases = 0;

        (await retryDispatcher.DispatchReceivedAsync(running, AbortToken)).Should().BeTrue();
        await runningEntered.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        var transferred = await retryDispatcher.DispatchReceivedAsync(
            probe,
            () => Interlocked.Increment(ref probeReleases),
            AbortToken
        );
        transferred.Should().BeTrue("the probe row is queued behind the running worker");
        probeReleases.Should().Be(0, "a queued probe still owns its generation");

        var disposeTask = dispatcher.DisposeAsync(TimeSpan.FromSeconds(2), AbortToken).AsTask();
        releaseRunning.TrySetResult();
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // Whether the shutdown drain or the worker's post-quiesce refusal wins the queued attempt,
        // the pre-execution hook is the single owner of the probe generation.
        probeReleases.Should().Be(1, "the drained queued probe must release its generation exactly once");
    }

    [Fact]
    public async Task shutdown_releases_queued_retry_but_not_running_retry()
    {
        var timeProvider = new FakeTimeProvider();
        await using var clocks = _BackoffClockServices(timeProvider);
        var runningEntered = _Tcs();
        var releaseRunning = _Tcs();
        var leaseReleased = _Tcs<MessageLeaseIdentity>();
        var sender = Substitute.For<IMessageSender>();
        _StubRetrySend(sender, async state =>
        {
            state.RecordLeaseTransition(affected: true, keepLease: true);
            runningEntered.TrySetResult();
            await releaseRunning.Task.ConfigureAwait(false);
            return OperateResult.Success;
        });
        var (storage, releaser) = _CreateLeaseStorage();
        releaser
            .ReleasePublishedLeasesAsync(default!, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                leaseReleased.TrySetResult(call.Arg<IReadOnlyCollection<MessageLeaseIdentity>>().Single());
                return ValueTask.FromResult(1);
            });
        await using var dispatcher = await _CreateStartedDispatcherAsync(
            sender: sender,
            storage: storage,
            timeProvider: timeProvider,
            configure: o =>
            {
                o.EnablePublishParallelSend = true;
                o.PublishBatchSize = 1;
                o.ShutdownTimeout = TimeSpan.FromSeconds(2);
            },
            serviceProvider: clocks
        );
        var running = _CreateRetryMessage();
        var queued = _CreateRetryMessage();
        var retryDispatcher = (IRetryDispatcher)dispatcher;

        await retryDispatcher.DispatchPublishedAsync(running, AbortToken);
        await runningEntered.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        await retryDispatcher.DispatchPublishedAsync(queued, AbortToken);

        var disposeTask = dispatcher.DisposeAsync(TimeSpan.FromSeconds(2), AbortToken).AsTask();
        var releasedIdentity = await leaseReleased.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

        releasedIdentity.Should().Be(new MessageLeaseIdentity(queued.StorageId, queued.Lease.Generation, queued.Lane));
        await releaser
            .DidNotReceive()
            .ReleasePublishedLeaseAsync(
                Arg.Is<MessageLeaseIdentity>(identity => identity.StorageId == running.StorageId),
                Arg.Any<CancellationToken>()
            );

        timeProvider.Advance(TimeSpan.FromSeconds(2));
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        await releaser
            .DidNotReceive()
            .ReleasePublishedLeaseAsync(
                Arg.Is<MessageLeaseIdentity>(identity => identity.StorageId == running.StorageId),
                Arg.Any<CancellationToken>()
            );

        releaseRunning.TrySetResult();
        await dispatcher.DisposeAsync(TimeSpan.FromSeconds(2), AbortToken);

        await releaser
            .Received(1)
            .ReleasePublishedLeaseAsync(
                Arg.Is<MessageLeaseIdentity>(identity => identity.StorageId == running.StorageId),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task shutdown_deadline_includes_abandoned_retry_release()
    {
        var timeProvider = new FakeTimeProvider();
        await using var clocks = _BackoffClockServices(timeProvider);
        var releaseStarted = _Tcs();
        var releaseBlocked = _Tcs();
        var runningEntered = _Tcs();
        var runningBlocked = _Tcs();

        async ValueTask<int> blockReleaseAsync()
        {
            releaseStarted.TrySetResult();
            await releaseBlocked.Task.ConfigureAwait(false);
            return 1;
        }

        var (storage, releaser) = _CreateLeaseStorage();
        releaser.ReleasePublishedLeasesAsync(default!, AbortToken).ReturnsForAnyArgs(_ => blockReleaseAsync());
        var sender = Substitute.For<IMessageSender>();
        _StubRetrySend(sender, async _ =>
        {
            runningEntered.TrySetResult();
            await runningBlocked.Task.ConfigureAwait(false);
            return OperateResult.Success;
        });
        await using var dispatcher = await _CreateStartedDispatcherAsync(
            sender: sender,
            storage: storage,
            timeProvider: timeProvider,
            configure: o =>
            {
                o.EnablePublishParallelSend = true;
                o.PublishBatchSize = 1;
                o.ShutdownTimeout = TimeSpan.FromSeconds(2);
            },
            serviceProvider: clocks
        );
        var retryDispatcher = (IRetryDispatcher)dispatcher;

        await retryDispatcher.DispatchPublishedAsync(_CreateRetryMessage(), AbortToken);
        await runningEntered.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        await retryDispatcher.DispatchPublishedAsync(_CreateRetryMessage(), AbortToken);
        var disposeTask = dispatcher.DisposeAsync(TimeSpan.FromSeconds(2), AbortToken).AsTask();
        await releaseStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

        timeProvider.Advance(TimeSpan.FromSeconds(2));
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        releaseBlocked.Task.IsCompleted.Should().BeFalse("lease release may continue after the caller's deadline");

        releaseBlocked.TrySetResult();
        runningBlocked.TrySetResult();
        await dispatcher.DisposeAsync(TimeSpan.FromSeconds(2), AbortToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_dispatch_once_and_release_lease_once_when_sequential_retry_succeeds(bool isPublished)
    {
        var sender = new TestThreadSafeMessageSender();
        var (storage, releaser) = _CreateLeaseStorage();
        if (!isPublished)
        {
            _StubRetryExecute(_executor, state => state.RecordLeaseTransition(affected: true, keepLease: true));
        }

        await using var dispatcher = await _CreateStartedDispatcherAsync(sender: sender, storage: storage);
        var message = _CreateRetryMessage();
        message.Retries = 1;
        var expectedIdentity = new MessageLeaseIdentity(message.StorageId, message.Lease.Generation, message.Lane);

        if (isPublished)
        {
            await ((IRetryDispatcher)dispatcher).DispatchPublishedAsync(message, AbortToken);

            sender.Count.Should().Be(1);
            sender.ReceivedMessages[0].StorageId.Should().Be(message.StorageId);
            await releaser.Received(1).ReleasePublishedLeaseAsync(expectedIdentity, Arg.Any<CancellationToken>());
            await releaser.ReceivedWithAnyArgs(1).ReleasePublishedLeaseAsync(default, AbortToken);
        }
        else
        {
            await ((IRetryDispatcher)dispatcher).DispatchReceivedAsync(message, AbortToken);
            await dispatcher.WhenRetryQueuesIdleAsync().Bounded();

            await _executor
                .Received(1)
                .ExecuteRetryAsync(
                    message,
                    Arg.Any<IServiceProvider>(),
                    Arg.Any<RetryExecutionState>(),
                    Arg.Any<ConsumerExecutorDescriptor?>(),
                    Arg.Any<CancellationToken>()
                );
            await releaser.Received(1).ReleaseReceivedLeaseAsync(expectedIdentity, Arg.Any<CancellationToken>());
            await releaser.ReceivedWithAnyArgs(1).ReleaseReceivedLeaseAsync(default, AbortToken);
        }
    }

    [Fact]
    public async Task should_release_claimed_lease_without_sending_when_sequential_retry_publish_pre_canceled()
    {
        var sender = new TestThreadSafeMessageSender();
        var (storage, releaser) = _CreateLeaseStorage();
        await using var dispatcher = await _CreateStartedDispatcherAsync(sender: sender, storage: storage);
        var message = _CreateRetryMessage();
        message.Retries = 1;
        using var preCanceled = new CancellationTokenSource();
        await preCanceled.CancelAsync();

        await ((IRetryDispatcher)dispatcher).DispatchPublishedAsync(message, preCanceled.Token);

        sender.Count.Should().Be(0);
        await releaser
            .Received(1)
            .ReleasePublishedLeaseAsync(
                new MessageLeaseIdentity(message.StorageId, message.Lease.Generation, message.Lane),
                Arg.Any<CancellationToken>()
            );
        await releaser.ReceivedWithAnyArgs(1).ReleasePublishedLeaseAsync(default, AbortToken);
    }

    [Fact]
    public async Task should_invoke_send_when_enqueue_to_publish_parallel_send_disabled()
    {
        var sender = new TestThreadSafeMessageSender();
        await using var dispatcher = await _CreateStartedDispatcherAsync(sender: sender, configure: o =>
        {
            o.EnableSubscriberParallelExecute = true;
            o.SubscriberParallelExecuteThreadCount = 2;
            o.SubscriberParallelExecuteBufferFactor = 2;
        });
        var storageId = Guid.NewGuid();

        await dispatcher.EnqueueToPublish(_CreateTestMessage(storageId), AbortToken);

        sender.Count.Should().Be(1);
        sender.ReceivedMessages[0].StorageId.Should().Be(storageId);
    }

    [Fact]
    public async Task should_not_hold_other_sends_behind_one_slow_send_in_parallel_mode()
    {
        var slowId = Guid.NewGuid();
        var slowRelease = _Tcs<OperateResult>();
        var fastSent = 0;
        var fastDone = _Tcs();
        var sender = Substitute.For<IMessageSender>();
        sender
            .SendAsync(default!, default!, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                if (call.Arg<MediumMessage>().StorageId == slowId)
                {
                    return slowRelease.Task;
                }

                if (Interlocked.Increment(ref fastSent) == 5)
                {
                    fastDone.TrySetResult();
                }

                return Task.FromResult(OperateResult.Success);
            });
        await using var dispatcher = await _CreateStartedDispatcherAsync(sender: sender, configure: o =>
        {
            o.EnablePublishParallelSend = true;
            o.PublishBatchSize = 3;
        });

        await dispatcher.EnqueueToPublish(_CreateTestMessage(slowId), AbortToken);
        for (var i = 0; i < 5; i++)
        {
            await dispatcher.EnqueueToPublish(_CreateTestMessage(), AbortToken);
        }

        // A batch barrier would stall after the two sends that share the slow send's batch.
        await fastDone.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        slowRelease.SetResult(OperateResult.Success);
    }

    [Fact]
    public async Task should_wait_for_in_flight_parallel_sends_on_shutdown()
    {
        var entered = _Tcs();
        var release = _Tcs<OperateResult>();
        var sender = Substitute.For<IMessageSender>();
        sender
            .SendAsync(default!, default!, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                entered.TrySetResult();
                return release.Task;
            });
        await using var dispatcher = await _CreateStartedDispatcherAsync(sender: sender, configure: o =>
        {
            o.EnablePublishParallelSend = true;
            o.PublishBatchSize = 2;
            o.ShutdownTimeout = TimeSpan.FromSeconds(10);
        });
        await dispatcher.EnqueueToPublish(_CreateTestMessage(), AbortToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        var disposeTask = dispatcher.DisposeAsync(TimeSpan.FromSeconds(10), AbortToken).AsTask();

        disposeTask.IsCompleted.Should().BeFalse("shutdown must wait for the send that is still in flight");
        release.SetResult(OperateResult.Success);
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
    }

    [Fact]
    public async Task should_start_the_next_send_while_an_accepted_one_is_still_being_marked()
    {
        var sender = new MarkingMessageSender();
        await using var dispatcher = await _CreateStartedDispatcherAsync(sender: sender);

        await _EnqueueCommittedAsync(dispatcher, 1, 2);
        await sender.WaitForStartedAsync(1).Bounded();
        sender.Accept(1);

        // The first row is never marked before this point, so only the broker's answer can have started the second send.
        await sender.WaitForStartedAsync(2).Bounded();
        sender.Mark(1);
        sender.Accept(2);
        sender.Mark(2);
    }

    [Fact]
    public async Task should_hold_the_next_send_until_a_send_the_broker_never_accepted_has_ended()
    {
        var sender = new MarkingMessageSender();
        await using var dispatcher = await _CreateStartedDispatcherAsync(sender: sender);

        await _EnqueueCommittedAsync(dispatcher, 1, 2);
        await sender.WaitForStartedAsync(1).Bounded();
        sender.Fail(1);
        await sender.WaitForStartedAsync(2).Bounded();
        sender.Accept(2);
        sender.Mark(2);

        sender
            .Log.Should()
            .StartWith(["start 1", "end 1", "start 2"], "a later message must not overtake a failing one");
    }

    [Fact]
    public async Task should_keep_at_most_eight_sent_rows_waiting_to_be_marked()
    {
        const int window = 8;
        const int total = 20;
        var sender = new MarkingMessageSender();
        await using var dispatcher = await _CreateStartedDispatcherAsync(sender: sender);
        for (var id = 1; id <= total; id++)
        {
            sender.Accept(id);
        }

        await _EnqueueCommittedAsync(dispatcher, [.. Enumerable.Range(1, total)]);
        await sender.WaitForStartedAsync(window).Bounded();
        for (var id = 1; id <= total; id++)
        {
            sender.Mark(id);
            await sender.WaitForStartedAsync(Math.Min(id + window, total)).Bounded();
        }

        sender.PeakInFlight.Should().Be(window, "a host that dies leaves every unmarked row to be sent again");
    }

    [Fact]
    public async Task should_wait_for_a_row_still_being_marked_on_shutdown()
    {
        var sender = new MarkingMessageSender();
        await using var dispatcher = await _CreateStartedDispatcherAsync(sender: sender, configure: o =>
            o.ShutdownTimeout = TimeSpan.FromSeconds(10)
        );
        await using var idleDispatcher = await _CreateStartedDispatcherAsync();
        await _EnqueueCommittedAsync(dispatcher, 1);
        await sender.WaitForStartedAsync(1).Bounded();
        sender.Accept(1);

        // A single pending row leaves every other slot free, so a stop that waits for one slot too few ends at once. The
        // idle dispatcher stops later along the same path, so a stop that ends too early has ended by the time it does.
        var disposeTask = dispatcher.DisposeAsync(TimeSpan.FromSeconds(10), AbortToken).AsTask();
        await idleDispatcher.DisposeAsync(TimeSpan.FromSeconds(10), AbortToken).AsTask().Bounded();

        disposeTask.IsCompleted.Should().BeFalse("a sent row left unmarked is sent again by the relay");
        sender.Mark(1);
        await disposeTask.Bounded();
    }

    [Fact]
    public async Task should_be_thread_safe_when_enqueue_to_publish_parallel_send_disabled()
    {
        var sender = new TestThreadSafeMessageSender();
        await using var dispatcher = await _CreateStartedDispatcherAsync(sender: sender, configure: o =>
        {
            o.EnableSubscriberParallelExecute = true;
            o.SubscriberParallelExecuteThreadCount = 2;
            o.SubscriberParallelExecuteBufferFactor = 2;
        });
        var messages = Enumerable.Range(1, 100).Select(_CreateTestMessage).ToArray();

        var tasks = messages.Select(msg => Task.Run(() => dispatcher.EnqueueToPublish(msg, AbortToken), AbortToken));
        await Task.WhenAll(tasks);

        sender.Count.Should().Be(100);
        sender
            .ReceivedMessages.Select(m => m.StorageId)
            .Order()
            .Should()
            .Equal(messages.Select(m => m.StorageId).Order());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task should_be_thread_safe_when_enqueue_to_scheduler_delay_less_then_minute(
        bool parallelSend,
        bool parallelExecute
    )
    {
        // Frozen clock with every message due at its publish time: the scheduler loop drains while
        // producers are still enqueueing, and the test ends on the delivered count.
        var timeProvider = new FakeTimeProvider();
        var sender = new TestThreadSafeMessageSender();
        await using var dispatcher = await _CreateStartedDispatcherAsync(
            sender: sender,
            timeProvider: timeProvider,
            configure: o =>
            {
                o.EnableSubscriberParallelExecute = parallelExecute;
                o.EnablePublishParallelSend = parallelSend;
                o.SubscriberParallelExecuteThreadCount = 2;
                o.SubscriberParallelExecuteBufferFactor = 2;
                o.SchedulerBatchSize = 10000;
            }
        );
        var messages = Enumerable.Range(1, 10000).Select(_CreateTestMessage).ToArray();
        var publishTime = timeProvider.GetUtcNow();

        await Parallel.ForEachAsync(messages, AbortToken, async (m, ct) =>
            await dispatcher.EnqueueToScheduler(m, publishTime, null, ct)
        );
        await sender.WaitForCountAsync(10000, AbortToken);

        sender.Count.Should().Be(10000);
        sender
            .ReceivedMessages.Select(m => m.StorageId)
            .Order()
            .Should()
            .Equal(messages.Select(m => m.StorageId).Order());
    }

    [Fact]
    public async Task should_keep_scheduler_overflow_durable_as_delayed()
    {
        var clock = _FixedClock();
        await using var dispatcher = _CreateDispatcher(timeProvider: clock, configure: o => o.SchedulerBatchSize = 1);
        var first = _CreateTestMessage(1);
        var second = _CreateTestMessage(2);
        var publishTime = clock.GetUtcNow().AddSeconds(30);

        await dispatcher.EnqueueToScheduler(first, publishTime, cancellationToken: AbortToken);
        await dispatcher.EnqueueToScheduler(second, publishTime, cancellationToken: AbortToken);

        await _storage
            .Received(1)
            .ChangePublishStateAsync(
                second,
                StatusName.Delayed,
                MessageContentWrite.Preserve,
                null,
                null,
                cancellationToken: CancellationToken.None
            );
    }

    [Fact]
    public async Task should_not_mark_an_identical_scheduled_entry_as_delayed()
    {
        var clock = _FixedClock();
        await using var dispatcher = _CreateDispatcher(timeProvider: clock, configure: o => o.SchedulerBatchSize = 1);
        var message = _CreateTestMessage(1);
        var duplicate = _CreateTestMessage(1);
        var publishTime = clock.GetUtcNow().AddSeconds(30);

        await dispatcher.EnqueueToScheduler(message, publishTime, cancellationToken: AbortToken);
        await dispatcher.EnqueueToScheduler(duplicate, publishTime, cancellationToken: AbortToken);

        await _storage
            .DidNotReceive()
            .ChangePublishStateAsync(
                Arg.Any<MediumMessage>(),
                StatusName.Delayed,
                Arg.Any<MessageContentWrite>(),
                Arg.Any<DbTransaction?>(),
                Arg.Any<RetryDelay?>(),
                cancellationToken: Arg.Any<CancellationToken>()
            );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_send_messages_in_correct_order_when_enqueue_to_scheduler(bool parallelSend)
    {
        var sender = new TestThreadSafeMessageSender();
        var clock = _FixedClock();
        await using var dispatcher = _CreateDispatcher(sender, timeProvider: clock, configure: o =>
        {
            o.EnableSubscriberParallelExecute = true;
            o.EnablePublishParallelSend = parallelSend;
            o.SubscriberParallelExecuteThreadCount = 2;
            o.SubscriberParallelExecuteBufferFactor = 2;
        });
        var messages = Enumerable.Range(1, 3).Select(_CreateTestMessage).ToArray();
        var dateTime = clock.GetUtcNow();

        await dispatcher.EnqueueToScheduler(messages[0], dateTime.AddMilliseconds(400), cancellationToken: AbortToken);
        await dispatcher.EnqueueToScheduler(messages[1], dateTime.AddMilliseconds(200), cancellationToken: AbortToken);
        await dispatcher.EnqueueToScheduler(messages[2], dateTime.AddMilliseconds(100), cancellationToken: AbortToken);
        // All three are due before the scheduler first looks, so only their due times can decide the order.
        clock.Advance(TimeSpan.FromMilliseconds(400));
        await dispatcher.StartAsync(AbortToken);
        await sender.WaitForCountAsync(3, AbortToken).Bounded();

        sender
            .ReceivedMessages.Select(m => m.StorageId)
            .Should()
            .Equal([_StorageGuid(3), _StorageGuid(2), _StorageGuid(1)]);
    }

    [Fact]
    public async Task should_not_queue_message_when_enqueue_to_scheduler_state_change_is_rejected()
    {
        var sender = new TestThreadSafeMessageSender();
        var rejected = _CreateTestMessage(_StorageGuid(1));
        var sentinel = _CreateTestMessage(_StorageGuid(2));
        _storage
            .ChangePublishStateAsync(default!, default, cancellationToken: AbortToken)
            .ReturnsForAnyArgs(call => new ValueTask<bool>(!ReferenceEquals(call.Arg<MediumMessage>(), rejected)));
        var clock = _FixedClock();
        await using var dispatcher = _CreateDispatcher(sender, timeProvider: clock);

        // Sentinel is due after the rejected message, so a leaked rejected message would arrive first.
        var due = clock.GetUtcNow();
        await dispatcher.EnqueueToScheduler(rejected, due.AddMilliseconds(50), cancellationToken: AbortToken);
        await dispatcher.EnqueueToScheduler(sentinel, due.AddMilliseconds(100), cancellationToken: AbortToken);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        await dispatcher.StartAsync(AbortToken);
        await sender.WaitForCountAsync(1, AbortToken).Bounded();

        sender.ReceivedMessages.Should().ContainSingle().Which.Should().BeSameAs(sentinel);
    }

    [Fact]
    public async Task should_pass_scheduler_cancellation_token_to_non_terminal_storage_write()
    {
        var clock = _FixedClock();
        using var operationCts = new CancellationTokenSource();
        var operationToken = operationCts.Token;
        await using var dispatcher = await _CreateStartedDispatcherAsync(timeProvider: clock);

        await dispatcher.EnqueueToScheduler(
            _CreateTestMessage(),
            clock.GetUtcNow().AddMinutes(2),
            cancellationToken: operationToken
        );

        await _storage
            .Received(1)
            .ChangePublishStateAsync(
                Arg.Any<MediumMessage>(),
                StatusName.Delayed,
                Arg.Any<MessageContentWrite>(),
                Arg.Any<DbTransaction?>(),
                Arg.Any<RetryDelay?>(),
                cancellationToken: operationToken
            );
    }

    [Fact]
    public async Task should_cancel_blocked_non_terminal_scheduler_storage_write()
    {
        var clock = _FixedClock();
        var writeStarted = _Tcs();
        _storage
            .ChangePublishStateAsync(default!, default, cancellationToken: AbortToken)
            .ReturnsForAnyArgs(callInfo =>
            {
                writeStarted.TrySetResult();
                return new ValueTask<bool>(waitForCancellationAsync(callInfo.Arg<CancellationToken>()));
            });
        using var operationCts = new CancellationTokenSource();
        await using var dispatcher = await _CreateStartedDispatcherAsync(timeProvider: clock);

        var enqueue = dispatcher.EnqueueToScheduler(
            _CreateTestMessage(),
            clock.GetUtcNow().AddMinutes(2),
            cancellationToken: operationCts.Token
        );
        await writeStarted.Task.Bounded();
        await operationCts.CancelAsync();
        var act = async () => await enqueue;

        await act.Should().ThrowAsync<OperationCanceledException>();

        static async Task<bool> waitForCancellationAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return true;
        }
    }

    [Fact]
    public async Task should_queue_only_after_non_terminal_scheduler_storage_write_succeeds()
    {
        var clock = _FixedClock();
        var writeStarted = _Tcs();
        var commitWrite = _Tcs<bool>();
        _storage
            .ChangePublishStateAsync(default!, default, cancellationToken: AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                if (call.Arg<StatusName>() != StatusName.Queued)
                {
                    return new ValueTask<bool>(true);
                }

                writeStarted.TrySetResult();
                return new ValueTask<bool>(commitWrite.Task);
            });
        await using var dispatcher = await _CreateStartedDispatcherAsync(timeProvider: clock);

        var enqueue = dispatcher.EnqueueToScheduler(
            _CreateTestMessage(_StorageGuid(1)),
            clock.GetUtcNow().AddSeconds(50),
            cancellationToken: AbortToken
        );
        await writeStarted.Task.Bounded();
        enqueue.IsCompleted.Should().BeFalse();

        commitWrite.TrySetResult(true);
        await enqueue;
        await dispatcher.DisposeAsync();

        await _storage
            .Received(1)
            .ChangePublishStateToDelayedAsync(
                Arg.Is<IReadOnlyCollection<MediumMessage>>(messages =>
                    messages.Count == 1 && messages.Single().StorageId == _StorageGuid(1)
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Theory]
    [InlineData(50, 100)]
    [InlineData(null, 500)]
    public async Task should_process_all_messages_in_parallel_send_mode(int? batchSize, int messageCount)
    {
        var sender = new TestThreadSafeMessageSender();
        await using var dispatcher = await _CreateStartedDispatcherAsync(sender: sender, configure: o =>
        {
            o.EnablePublishParallelSend = true;
            o.PublishBatchSize = batchSize;
        });
        var messages = Enumerable.Range(1, messageCount).Select(_CreateTestMessage).ToArray();

        foreach (var message in messages)
        {
            await dispatcher.EnqueueToPublish(message, AbortToken);
        }

        await sender.WaitForCountAsync(messageCount, TimeSpan.FromSeconds(5), AbortToken);

        sender.Count.Should().Be(messageCount);
    }

    [Fact]
    public async Task should_signal_host_when_dispatcher_loop_faults()
    {
        using var lifetime = new TestHostApplicationLifetime();
        using var cts = new CancellationTokenSource();
        await using var dispatcher = await _CreateStartedDispatcherAsync(lifetime: lifetime, stoppingToken: cts.Token);

        var fault = new InvalidOperationException("synthetic loop fault — R2 regression");
        var signalMethod = typeof(Dispatcher).GetMethod(
            "_SignalLoopTermination",
            BindingFlags.Instance | BindingFlags.NonPublic,
            null,
            [typeof(string), typeof(Exception)],
            null
        );

        signalMethod
            .Should()
            .NotBeNull("Dispatcher must expose a single fault funnel for the three loop continuations");
        signalMethod!.Invoke(dispatcher, ["sending", fault]);

        await cts.CancelAsync();

        lifetime
            .StopRequested.Should()
            .BeTrue("dispatcher must request host shutdown when any loop fault continuation fires");
    }

    [Fact]
    public async Task should_not_request_host_stop_on_clean_dispatcher_shutdown()
    {
        using var lifetime = new TestHostApplicationLifetime();
        var sender = new TestThreadSafeMessageSender();
        using var cts = new CancellationTokenSource();
        await using var dispatcher = await _CreateStartedDispatcherAsync(
            sender: sender,
            lifetime: lifetime,
            stoppingToken: cts.Token
        );

        await dispatcher.EnqueueToPublish(_CreateTestMessage(_StorageGuid(1)), AbortToken);
        await sender.WaitForCountAsync(1, AbortToken).Bounded();
        await cts.CancelAsync();
        await dispatcher.DisposeAsync();

        lifetime.StopRequested.Should().BeFalse("clean shutdown of the dispatcher must not request host stop");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_keep_running_retries_when_the_store_cannot_release_a_finished_claim(bool storeTimesOut)
    {
        // given: one reader, and a store that fails the first release with an error or with its client's own timeout
        _logger.IsEnabled(LogLevel.Warning).Returns(true);
        var runs = 0;
        var secondRan = _Tcs();
        _StubRetryExecute(_executor, state =>
        {
            state.RecordLeaseTransition(affected: true, keepLease: true);
            if (Interlocked.Increment(ref runs) == 2)
            {
                secondRan.TrySetResult();
            }
        });
        var (storage, releaser) = _CreateLeaseStorage();
        releaser
            .ReleaseReceivedLeaseAsync(default, AbortToken)
            .ReturnsForAnyArgs(
                _ => ValueTask.FromException<bool>(StoreFailures.Create(storeTimesOut)),
                _ => new ValueTask<bool>(true)
            );
        using var lifetime = new TestHostApplicationLifetime();
        await using var dispatcher = await _CreateStartedDispatcherAsync(
            storage: storage,
            lifetime: lifetime,
            configure: o =>
            {
                o.EnableSubscriberParallelExecute = true;
                o.SubscriberParallelExecuteThreadCount = 1;
            }
        );

        // when
        await ((IRetryDispatcher)dispatcher).DispatchReceivedAsync(_CreateRetryMessage(), AbortToken);
        await ((IRetryDispatcher)dispatcher).DispatchReceivedAsync(_CreateRetryMessage(), AbortToken);
        await Task.WhenAny(secondRan.Task, lifetime.WhenStopRequested).Bounded();

        // then: the reader went on to the next retry, and the failed release is on record
        lifetime.StopRequested.Should().BeFalse("a claim ends with its lease, so losing its release is no loop fault");
        await secondRan.Task.Bounded();
        _CountLogged("RetryClaimReleaseFailed").Should().Be(1);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task should_keep_sending_retries_when_the_store_cannot_release_a_finished_claim(
        bool parallelSend,
        bool storeTimesOut
    )
    {
        // given: a window of one send, so the second send starts only once the first has cleaned up after itself
        _logger.IsEnabled(LogLevel.Warning).Returns(true);
        var sends = 0;
        var secondSent = _Tcs();
        var sender = Substitute.For<IMessageSender>();
        _StubRetrySend(sender, state =>
        {
            state.RecordLeaseTransition(affected: true, keepLease: true);
            if (Interlocked.Increment(ref sends) == 2)
            {
                secondSent.TrySetResult();
            }
        });
        var (storage, releaser) = _CreateLeaseStorage();
        releaser
            .ReleasePublishedLeaseAsync(default, AbortToken)
            .ReturnsForAnyArgs(
                _ => ValueTask.FromException<bool>(StoreFailures.Create(storeTimesOut)),
                _ => new ValueTask<bool>(true)
            );
        await using var dispatcher = await _CreateStartedDispatcherAsync(
            sender: sender,
            storage: storage,
            configure: o =>
            {
                o.EnablePublishParallelSend = parallelSend;
                o.PublishBatchSize = 1;
            }
        );

        // when: a fault that left the first call would end the pickup's hand-over of the rows behind it
        await ((IRetryDispatcher)dispatcher).DispatchPublishedAsync(_CreateRetryMessage(), AbortToken);
        await ((IRetryDispatcher)dispatcher).DispatchPublishedAsync(_CreateRetryMessage(), AbortToken);
        await secondSent.Task.Bounded();

        // then
        _CountLogged("RetryClaimReleaseFailed").Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_report_a_consumer_run_that_a_store_client_timeout_ended(bool parallelExecute)
    {
        // given: a first run that ends with a store client's own timeout, a cancellation nobody asked for
        _logger.IsEnabled(LogLevel.Error).Returns(true);
        var secondRan = _Tcs();
        _executor
            .ExecuteAsync(default!, default!, default, AbortToken)
            .ReturnsForAnyArgs(
                _ => Task.FromException<OperateResult>(StoreFailures.Create(timesOut: true)),
                _ =>
                {
                    secondRan.TrySetResult();
                    return Task.FromResult(OperateResult.Success);
                }
            );
        await using var dispatcher = await _CreateStartedDispatcherAsync(configure: o =>
        {
            o.EnableSubscriberParallelExecute = parallelExecute;
            o.SubscriberParallelExecuteThreadCount = 1;
        });

        // when
        await dispatcher.EnqueueToExecute(_CreateTestMessage(1), cancellationToken: AbortToken);
        await dispatcher.EnqueueToExecute(_CreateTestMessage(2), cancellationToken: AbortToken);
        await secondRan.Task.Bounded();

        // then
        _CountLogged("SubscriberInvocationFailed").Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_not_report_a_consumer_run_that_the_stop_cancelled(bool parallelExecute)
    {
        // given
        _logger.IsEnabled(LogLevel.Error).Returns(true);
        var entered = _Tcs();
        _executor
            .ExecuteAsync(default!, default!, default, AbortToken)
            .ReturnsForAnyArgs(async call =>
            {
                var cancelled = _Tcs<OperateResult>();
                var token = call.Arg<CancellationToken>();
                await using var registration = token.Register(() => cancelled.TrySetCanceled(token));
                entered.TrySetResult();
                return await cancelled.Task;
            });
        await using var dispatcher = await _CreateStartedDispatcherAsync(configure: o =>
        {
            o.EnableSubscriberParallelExecute = parallelExecute;
            o.SubscriberParallelExecuteThreadCount = 1;
        });
        var enqueue = dispatcher.EnqueueToExecute(_CreateTestMessage(1), cancellationToken: AbortToken).AsTask();
        await entered.Task.Bounded();

        // when
        await dispatcher.DisposeAsync().Bounded();
        await enqueue.Bounded();

        // then
        _CountLogged("SubscriberInvocationFailed").Should().Be(0);
    }

    [Theory]
    [InlineData(true, true, 2, 2)]
    [InlineData(false, false, 1, 1)]
    public async Task should_not_throw_when_enqueue_to_publish_after_dispose(
        bool parallelSend,
        bool parallelExecute,
        int threadCount,
        int bufferFactor
    )
    {
        await using var dispatcher = await _CreateStartedDispatcherAsync(configure: o =>
        {
            o.EnablePublishParallelSend = parallelSend;
            o.EnableSubscriberParallelExecute = parallelExecute;
            o.SubscriberParallelExecuteThreadCount = threadCount;
            o.SubscriberParallelExecuteBufferFactor = bufferFactor;
        });
        await dispatcher.DisposeAsync();

        var act = async () => await dispatcher.EnqueueToPublish(_CreateTestMessage(_StorageGuid(1)), AbortToken);

        await act.Should()
            .NotThrowAsync("post-dispose writes must unwind as cancellation, not InvalidOperationException");
    }

    [Fact]
    public async Task should_accelerate_committed_message_without_waiting_when_the_channel_has_room()
    {
        var sender = new TestThreadSafeMessageSender();
        await using var dispatcher = await _CreateStartedDispatcherAsync(sender: sender);
        var message = _CreateTestMessage(_StorageGuid(1));

        var committed = (ICommittedMessageDispatcher)dispatcher;
        var enqueue = committed.EnqueueCommittedMessageAsync(message, committed.StartCommittedCapacityWait());

        enqueue.IsCompletedSuccessfully.Should().BeTrue("a channel with room takes the signal without waiting");
        await enqueue;
        await sender.WaitForCountAsync(1, AbortToken).Bounded();

        sender.ReceivedMessages.Should().ContainSingle().Which.Should().BeSameAs(message);
    }

    [Fact]
    public async Task should_keep_sending_when_the_host_stop_cancels_one_send_before_the_dispatcher_stops()
    {
        // given: a host that has begun to stop, whose dispatcher still runs, and a sender its stop cancels once
        using var lifetime = new TestHostApplicationLifetime();
        lifetime.SignalStopping();
        var cancelledId = _StorageGuid(1);
        var nextId = _StorageGuid(2);
        var nextSent = _Tcs();
        var sender = Substitute.For<IMessageSender>();
        sender
            .SendAsync(default!, default!, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                if (call.Arg<MediumMessage>().StorageId == cancelledId)
                {
                    return Task.FromException<OperateResult>(new OperationCanceledException());
                }

                nextSent.TrySetResult();
                return Task.FromResult(OperateResult.Success);
            });
        await using var dispatcher = await _CreateStartedDispatcherAsync(sender: sender, lifetime: lifetime);
        var committed = (ICommittedMessageDispatcher)dispatcher;

        // when
        await committed.EnqueueCommittedMessageAsync(
            _CreateTestMessage(cancelledId),
            committed.StartCommittedCapacityWait()
        );
        await committed.EnqueueCommittedMessageAsync(
            _CreateTestMessage(nextId),
            committed.StartCommittedCapacityWait()
        );

        // then: the cancelled send did not end the sending loop
        await nextSent.Task.Bounded();
    }

    [Fact]
    public async Task should_drop_committed_acceleration_after_shutdown_without_throwing()
    {
        var sender = new TestThreadSafeMessageSender();
        await using var dispatcher = await _CreateStartedDispatcherAsync(sender: sender);
        await dispatcher.DisposeAsync();

        var committed = (ICommittedMessageDispatcher)dispatcher;
        var act = async () =>
            await committed.EnqueueCommittedMessageAsync(_CreateTestMessage(), committed.StartCommittedCapacityWait());

        await act.Should().NotThrowAsync("the committed row remains recoverable by the relay after shutdown");
        sender.Count.Should().Be(0);
    }

    [Fact]
    public async Task should_drop_standalone_delayed_acceleration_while_disposal_is_in_progress()
    {
        var clock = _FixedClock();
        var flushStarted = _Tcs();
        var releaseFlush = _Tcs();
        _storage
            .ChangePublishStateToDelayedAsync(default!, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                flushStarted.TrySetResult();
                return new ValueTask(releaseFlush.Task);
            });
        await using var dispatcher = await _CreateStartedDispatcherAsync(timeProvider: clock);
        await dispatcher.EnqueueToScheduler(
            _CreateTestMessage(_StorageGuid(1)),
            clock.GetUtcNow().AddSeconds(30),
            cancellationToken: AbortToken
        );
        var disposeTask = dispatcher.DisposeAsync(TimeSpan.FromSeconds(10), AbortToken).AsTask();
        await flushStarted.Task.Bounded();
        var delayed = _CreateTestMessage(_StorageGuid(2));
        delayed.ExpiresAt = clock.GetUtcNow().AddMinutes(1);

        var act = () => ((ICommittedDelayedMessageDispatcher)dispatcher).EnqueueCommittedDelayedMessage(delayed);

        act.Should().NotThrow();
        releaseFlush.TrySetResult();
        await disposeTask;
    }

    [Fact]
    public async Task should_report_a_committed_delayed_message_the_scheduler_refuses()
    {
        var clock = _FixedClock();
        await using var dispatcher = await _CreateStartedDispatcherAsync(timeProvider: clock, configure: o =>
            o.SchedulerBatchSize = 1
        );
        var committed = (ICommittedDelayedMessageDispatcher)dispatcher;
        var first = _CreateTestMessage(_StorageGuid(1));
        first.ExpiresAt = clock.GetUtcNow().AddMinutes(10);
        var second = _CreateTestMessage(_StorageGuid(2));
        second.ExpiresAt = clock.GetUtcNow().AddMinutes(10);

        var firstAccepted = committed.EnqueueCommittedDelayedMessage(first);
        var full = committed.IsSchedulerFull;
        var secondAccepted = committed.EnqueueCommittedDelayedMessage(second);
        await dispatcher.DisposeAsync();
        var acceptedAfterStop = committed.EnqueueCommittedDelayedMessage(second);

        firstAccepted.Should().BeTrue();
        full.Should().BeTrue();
        secondAccepted.Should().BeFalse("the scheduler queue is full");
        acceptedAfterStop.Should().BeFalse("the dispatcher is stopping");
    }

    [Fact]
    public async Task should_report_every_row_it_is_handed_to_the_work_observer()
    {
        // given: a host that observes the rows its dispatcher takes on
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var observer = new RecordingWorkObserver();
        await using var services = new ServiceCollection()
            .AddSingleton<IMessageWorkObserver>(observer)
            .BuildServiceProvider();
        await using var dispatcher = await _CreateStartedDispatcherAsync(
            timeProvider: clock,
            serviceProvider: services
        );
        var delayed = _CreateTestMessage(_StorageGuid(4));
        delayed.ExpiresAt = clock.GetUtcNow().AddSeconds(30);

        // when: a row arrives through each way into the dispatcher
        await dispatcher.EnqueueToPublish(_CreateTestMessage(_StorageGuid(1)), AbortToken);
        // The publish channel has room, so the hand-off never reads its wait budget's start.
        await ((ICommittedMessageDispatcher)dispatcher).EnqueueCommittedMessageAsync(
            _CreateTestMessage(_StorageGuid(2)),
            waitStartedAt: 0
        );
        await dispatcher.EnqueueToScheduler(
            _CreateTestMessage(_StorageGuid(3)),
            clock.GetUtcNow().AddSeconds(30),
            cancellationToken: AbortToken
        );
        ((ICommittedDelayedMessageDispatcher)dispatcher).HandOffCommittedDelayedMessage(delayed);
        await ((IRetryDispatcher)dispatcher).DispatchPublishedAsync(_CreateTestMessage(_StorageGuid(5)), AbortToken);
        await dispatcher.EnqueueToExecute(_CreateTestMessage(_StorageGuid(6)), descriptor: null, AbortToken);
        await ((IRetryDispatcher)dispatcher).DispatchReceivedAsync(_CreateTestMessage(_StorageGuid(7)), AbortToken);

        // then: each row is reported against its table
        observer
            .Taken.Distinct()
            .Should()
            .BeEquivalentTo([
                (MessageType.Publish, _StorageGuid(1)),
                (MessageType.Publish, _StorageGuid(2)),
                (MessageType.Publish, _StorageGuid(3)),
                (MessageType.Publish, _StorageGuid(4)),
                (MessageType.Publish, _StorageGuid(5)),
                (MessageType.Subscribe, _StorageGuid(6)),
                (MessageType.Subscribe, _StorageGuid(7)),
            ]);
    }

    [Fact]
    public async Task should_hand_off_a_committed_delayed_row_only_when_it_is_due_within_the_claim_lookahead()
    {
        var clock = _FixedClock();
        await using var dispatcher = await _CreateStartedDispatcherAsync(timeProvider: clock, configure: o =>
            o.SchedulerBatchSize = 1
        );
        var committed = (ICommittedDelayedMessageDispatcher)dispatcher;
        var later = _CreateTestMessage(_StorageGuid(1));
        later.ExpiresAt = clock.GetUtcNow().AddMinutes(10);
        var soon = _CreateTestMessage(_StorageGuid(2));
        soon.ExpiresAt = clock.GetUtcNow().AddSeconds(90);

        var laterAccepted = committed.HandOffCommittedDelayedMessage(later);
        var fullAfterLater = committed.IsSchedulerFull;
        var soonAccepted = committed.HandOffCommittedDelayedMessage(soon);

        laterAccepted.Should().BeFalse("the row is due after the claim lookahead");
        fullAfterLater.Should().BeFalse();
        soonAccepted.Should().BeTrue();
        committed.IsSchedulerFull.Should().BeTrue();
    }

    [Fact]
    public async Task should_drop_coordinated_delayed_acceleration_after_disposal()
    {
        var clock = _FixedClock();
        await using var dispatcher = _CreateDispatcher(timeProvider: clock);
        await dispatcher.DisposeAsync();
        await using var unitOfWork = new FakeUnitOfWork();
        var buffer = new MessageOutboxBuffer(dispatcher);
        var delayed = _CreateTestMessage(_StorageGuid(1));
        delayed.ExpiresAt = clock.GetUtcNow().AddMinutes(1);
        buffer.Add(unitOfWork, delayed);

        var act = async () => await unitOfWork.CompleteAsync(AbortToken);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_accept_multiple_concurrent_committed_publish_writers()
    {
        const int messageCount = 256;
        var sender = new TestThreadSafeMessageSender();
        await using var dispatcher = await _CreateStartedDispatcherAsync(sender: sender);
        var committed = (ICommittedMessageDispatcher)dispatcher;

        await Parallel.ForAsync(0, messageCount, AbortToken, async (index, _) =>
            await committed.EnqueueCommittedMessageAsync(
                _CreateTestMessage(index + 1),
                committed.StartCommittedCapacityWait()
            )
        );

        await sender.WaitForCountAsync(messageCount, TimeSpan.FromSeconds(10), AbortToken);
        sender.ReceivedMessages.Should().OnlyHaveUniqueItems(static message => message.StorageId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_return_from_committed_signal_before_a_synchronous_sender_unblocks(bool viaOutboxBuffer)
    {
        using var sender = new SynchronouslyBlockingMessageSender();
        await using var dispatcher = await _CreateStartedDispatcherAsync(sender: sender);
        var committed = (ICommittedMessageDispatcher)dispatcher;
        await using var unitOfWork = new FakeUnitOfWork();
        if (viaOutboxBuffer)
        {
            var buffer = new MessageOutboxBuffer(dispatcher);
            buffer.Add(unitOfWork, _CreateTestMessage());
        }

        var signalTask = viaOutboxBuffer
            ? Task.Run(async () => await unitOfWork.CompleteAsync(AbortToken), AbortToken)
            : Task.Run(
                async () =>
                    await committed.EnqueueCommittedMessageAsync(
                        _CreateTestMessage(),
                        committed.StartCommittedCapacityWait()
                    ),
                AbortToken
            );

        await sender.Entered.Task.Bounded();
        try
        {
            await signalTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        }
        finally
        {
            sender.Release();
        }
    }

    [Fact]
    public async Task should_enqueue_committed_message_when_the_sender_frees_channel_room_within_the_budget()
    {
        var sender = new GatedMessageSender();
        await using var dispatcher = await _CreateStartedDispatcherAsync(
            sender: sender,
            committedCapacityWait: TimeSpan.FromMinutes(5)
        );
        var (accepted, waitingMessage, waiting) = await _FillPublishChannelAsync(dispatcher, sender);

        sender.Release();
        await waiting.WaitAsync(TimeSpan.FromSeconds(30), AbortToken);

        await sender.Sent.WaitForCountAsync(accepted + 1, TimeSpan.FromSeconds(30), AbortToken);
        sender.Sent.ReceivedMessages.Should().ContainSingle(message => message.StorageId == waitingMessage.StorageId);
    }

    [Fact]
    public async Task should_drop_committed_message_without_throwing_when_the_channel_stays_full_past_the_budget()
    {
        var sender = new GatedMessageSender();
        // The app clock never moves and no back-off clock is registered, so only real time can end the wait.
        await using var dispatcher = await _CreateStartedDispatcherAsync(sender: sender, timeProvider: _FixedClock());
        var (accepted, waitingMessage, waiting) = await _FillPublishChannelAsync(dispatcher, sender);

        var failure = await Record.ExceptionAsync(() => waiting.WaitAsync(TimeSpan.FromSeconds(10), AbortToken));

        // Released before the assertion, because disposing the dispatcher waits for the held send.
        sender.Release();
        failure.Should().BeNull("the row is committed, so a dropped signal is not a publish failure");
        await sender.Sent.WaitForCountAsync(accepted, TimeSpan.FromSeconds(30), AbortToken);
        var sentinel = _CreateTestMessage();
        var committed = (ICommittedMessageDispatcher)dispatcher;
        await committed.EnqueueCommittedMessageAsync(sentinel, committed.StartCommittedCapacityWait());
        await sender.Sent.WaitForCountAsync(accepted + 1, TimeSpan.FromSeconds(30), AbortToken);
        // The sender drains in order, so a signal that had entered the channel would arrive before the sentinel.
        sender.Sent.ReceivedMessages.Should().HaveCount(accepted + 1).And.EndWith(sentinel);
        sender
            .Sent.ReceivedMessages.Should()
            .NotContain(message => message.StorageId == waitingMessage.StorageId, "the relay owns the dropped row");
    }

    [Fact]
    public async Task should_not_wait_again_when_the_shared_budget_is_already_spent()
    {
        var sender = new GatedMessageSender();
        var backoffClock = new TimerSignalingFakeTimeProvider();
        await using var services = _BackoffClockServices(backoffClock);
        await using var dispatcher = await _CreateStartedDispatcherAsync(sender: sender, serviceProvider: services);
        var committed = (ICommittedMessageDispatcher)dispatcher;
        var (_, _, waiting) = await _FillPublishChannelAsync(dispatcher, sender);
        var waitStartedAt = committed.StartCommittedCapacityWait();
        backoffClock.Advance(dispatcher.CommittedCapacityWait);

        var enqueue = committed.EnqueueCommittedMessageAsync(_CreateTestMessage(), waitStartedAt);

        enqueue.IsCompletedSuccessfully.Should().BeTrue("a later message of the same operation must not wait again");
        await enqueue;
        await waiting.WaitAsync(TimeSpan.FromSeconds(30), AbortToken);
        sender.Release();
    }

    [Fact]
    public async Task should_wait_only_for_what_is_left_of_the_shared_budget()
    {
        var sender = new GatedMessageSender();
        var backoffClock = new TimerSignalingFakeTimeProvider();
        await using var services = _BackoffClockServices(backoffClock);
        await using var dispatcher = await _CreateStartedDispatcherAsync(
            sender: sender,
            committedCapacityWait: TimeSpan.FromMilliseconds(100),
            serviceProvider: services
        );
        var committed = (ICommittedMessageDispatcher)dispatcher;
        _ = await _FillPublishChannelAsync(dispatcher, sender);
        var waitStartedAt = committed.StartCommittedCapacityWait();
        backoffClock.Advance(TimeSpan.FromMilliseconds(60));

        // The enqueue arms its budget timer before it first yields, so the advances below cannot miss it.
        var enqueue = committed.EnqueueCommittedMessageAsync(_CreateTestMessage(), waitStartedAt).AsTask();
        backoffClock.Advance(TimeSpan.FromMilliseconds(39));
        var waitingBeforeTheEnd = !enqueue.IsCompleted;
        backoffClock.Advance(TimeSpan.FromMilliseconds(1));

        waitingBeforeTheEnd.Should().BeTrue("40 ms of the 100 ms budget were left");
        await enqueue.Bounded();
        sender.Release();
    }

    [Fact]
    public async Task should_end_the_committed_capacity_wait_when_the_dispatcher_stops()
    {
        var sender = new GatedMessageSender();
        using var cts = new CancellationTokenSource();
        await using var dispatcher = await _CreateStartedDispatcherAsync(
            sender: sender,
            committedCapacityWait: TimeSpan.FromMinutes(5),
            stoppingToken: cts.Token
        );
        var (_, _, waiting) = await _FillPublishChannelAsync(dispatcher, sender);

        await cts.CancelAsync();

        var act = async () => await waiting.WaitAsync(TimeSpan.FromSeconds(30), AbortToken);
        await act.Should().NotThrowAsync("shutdown drops the signal and leaves the committed row to the relay");
        sender.Release();
    }

    [Fact]
    public async Task should_share_one_capacity_wait_budget_across_every_message_of_a_flush()
    {
        var dispatcher = Substitute.For<IDispatcher, ICommittedMessageDispatcher>();
        // A new timestamp per call: a budget started once per message would hand each message a different one.
        ((ICommittedMessageDispatcher)dispatcher).StartCommittedCapacityWait().Returns(1, 2, 3);
        await using var unitOfWork = new FakeUnitOfWork();
        var buffer = new MessageOutboxBuffer(dispatcher);
        buffer.Add(unitOfWork, _CreateTestMessage(1));
        buffer.Add(unitOfWork, _CreateTestMessage(2));
        buffer.Add(unitOfWork, _CreateTestMessage(3));

        await unitOfWork.CompleteAsync(AbortToken);

        var budgetStarts = ((ICommittedMessageDispatcher)dispatcher)
            .ReceivedCalls()
            .Where(call =>
                string.Equals(
                    call.GetMethodInfo().Name,
                    nameof(ICommittedMessageDispatcher.EnqueueCommittedMessageAsync),
                    StringComparison.Ordinal
                )
            )
            .Select(call => (long)call.GetArguments()[1]!)
            .ToList();
        budgetStarts.Should().HaveCount(3);
        budgetStarts.Should().AllBeEquivalentTo(budgetStarts[0], "a saturated channel must cost one flush one budget");
    }

    [Fact]
    public async Task should_flush_queued_scheduler_ids_back_to_delayed_when_dispose()
    {
        var clock = _FixedClock();
        var sender = new TestThreadSafeMessageSender();
        await using var dispatcher = await _CreateStartedDispatcherAsync(timeProvider: clock, sender: sender);
        var message = _CreateTestMessage(_StorageGuid(1));
        await dispatcher.EnqueueToScheduler(message, clock.GetUtcNow().AddSeconds(50), cancellationToken: AbortToken);

        await dispatcher.DisposeAsync();

        await _storage
            .Received(1)
            .ChangePublishStateToDelayedAsync(
                Arg.Is<IReadOnlyCollection<MediumMessage>>(messages =>
                    messages.Count == 1 && ReferenceEquals(messages.Single(), message)
                ),
                Arg.Any<CancellationToken>()
            );
        sender.Count.Should().Be(0);
    }

    [Fact]
    public async Task should_complete_when_dispose_scheduler_flush_fails()
    {
        var clock = _FixedClock();
        _storage
            .ChangePublishStateToDelayedAsync(default!, AbortToken)
            .ReturnsForAnyArgs(_ => throw new InvalidOperationException("storage down"));
        await using var dispatcher = await _CreateStartedDispatcherAsync(timeProvider: clock);
        await dispatcher.EnqueueToScheduler(
            _CreateTestMessage(_StorageGuid(1)),
            clock.GetUtcNow().AddSeconds(50),
            cancellationToken: AbortToken
        );

        var act = async () => await dispatcher.DisposeAsync();

        await act.Should().NotThrowAsync("scheduler-flush failures during shutdown are logged, not propagated");
    }

    [Fact]
    public async Task should_bound_scheduler_flush_by_remaining_shutdown_budget_when_dispose()
    {
        var flushStarted = _Tcs();
        var releaseFlush = _Tcs();
        var timeProvider = new FakeTimeProvider();
        await using var clocks = _BackoffClockServices(timeProvider);
        _storage
            .ChangePublishStateToDelayedAsync(default!, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                flushStarted.TrySetResult();
                return new ValueTask(releaseFlush.Task);
            });
        await using var dispatcher = await _CreateStartedDispatcherAsync(
            timeProvider: timeProvider,
            serviceProvider: clocks
        );
        await dispatcher.EnqueueToScheduler(
            _CreateTestMessage(_StorageGuid(1)),
            timeProvider.GetUtcNow().AddSeconds(50),
            cancellationToken: AbortToken
        );

        var dispose = dispatcher.DisposeAsync(TimeSpan.FromSeconds(2), AbortToken).AsTask();
        await flushStarted.Task.Bounded();
        dispose.IsCompleted.Should().BeFalse();

        timeProvider.Advance(TimeSpan.FromSeconds(2));
        await dispose.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

        releaseFlush.TrySetResult();
        await dispatcher.DisposeAsync(TimeSpan.FromSeconds(2), AbortToken);
    }

    [Fact]
    public async Task should_wait_for_inflight_processing_loop_when_dispose()
    {
        var (dispatcher, release) = await _StartBlockedExecutionAsync();
        await using (dispatcher)
        {
            var dispose = dispatcher.DisposeAsync().AsTask();
            dispose.IsCompleted.Should().BeFalse("the processing loop still owns an in-flight handler");
            release.TrySetResult();
            await dispose;
        }
    }

    [Fact]
    public async Task should_complete_via_timeout_path_when_dispose_handler_never_observes_cancellation()
    {
        _logger.IsEnabled(LogLevel.Error).Returns(true);
        var timeProvider = new TimerSignalingFakeTimeProvider(DateTimeOffset.UnixEpoch);
        await using var clocks = _BackoffClockServices(timeProvider);
        var (dispatcher, release) = await _StartBlockedExecutionAsync(serviceProvider: clocks);
        await using (dispatcher)
        {
            var firstDispose = dispatcher.DisposeAsync(TimeSpan.FromSeconds(2), AbortToken).AsTask();
            while (!firstDispose.IsCompleted)
            {
                // The shutdown wait arms its timer after it reads its remaining budget, so one advance can land
                // between the two; each armed timer gets an advance past the whole budget until dispose returns.
                _ = await Task.WhenAny(firstDispose, timeProvider.WaitForTimerAsync(AbortToken));
                if (firstDispose.IsCompleted)
                {
                    break;
                }

                timeProvider.Advance(TimeSpan.FromSeconds(2));
            }

            firstDispose.IsCompleted.Should().BeTrue("DisposeAsync must return once ShutdownTimeout expires");
            await firstDispose;

            var loggedStopFailure = _logger
                .ReceivedCalls()
                .Any(call =>
                    string.Equals(call.GetMethodInfo().Name, nameof(ILogger.Log), StringComparison.Ordinal)
                    && call.GetArguments().Length >= 2
                    && call.GetArguments()[1] is EventId eventId
                    && string.Equals(eventId.Name, "ProcessorStopFailed", StringComparison.Ordinal)
                );
            loggedStopFailure.Should().BeTrue("the timeout path logs ProcessorStopFailed");

            var secondDispose = dispatcher.DisposeAsync(TimeSpan.FromSeconds(1), AbortToken).AsTask();
            secondDispose.IsCompleted.Should().BeFalse("eventual cleanup still owns the in-flight handler");
            timeProvider.Advance(TimeSpan.FromSeconds(1));
            await secondDispose.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

            release.TrySetResult();
            await dispatcher.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        }
    }

    [Fact]
    public async Task should_throw_when_start_dispose_is_still_draining()
    {
        using var cts = new CancellationTokenSource();
        var (dispatcher, release) = await _StartBlockedExecutionAsync(stoppingToken: cts.Token);
        await using (dispatcher)
        {
            var dispose = dispatcher.DisposeAsync().AsTask();
            var act = async () => await dispatcher.StartAsync(cts.Token);

            await act.Should()
                .ThrowAsync<ProcessorStoppingException>()
                .WithMessage("Dispatcher shutdown is still in progress.");

            release.TrySetResult();
            await dispose;
        }
    }

    [Fact]
    public async Task should_refuse_a_start_that_lands_between_the_quiesce_and_the_shutdown()
    {
        await using var dispatcher = _CreateDispatcher();
        ((IProcessingServerShutdown)dispatcher).Quiesce();

        var act = async () => await dispatcher.StartAsync(AbortToken);

        await act.Should()
            .ThrowAsync<ProcessorStoppingException>()
            .WithMessage("Dispatcher shutdown is still in progress.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_refuse_a_start_after_a_completed_shutdown(bool startedBefore)
    {
        await using var dispatcher = _CreateDispatcher();

        if (startedBefore)
        {
            await dispatcher.StartAsync(AbortToken);
        }

        await dispatcher.DisposeAsync();

        var act = async () => await dispatcher.StartAsync(AbortToken);

        await act.Should()
            .ThrowAsync<ProcessorStoppingException>()
            .WithMessage("Dispatcher was shut down and cannot start again.");
    }

    [Fact]
    public async Task concurrent_quiesce_cannot_be_undone_by_dispatcher_start_publication()
    {
        var storage = Substitute.For<IDataStorage, IGracefulLeaseReleaseStorage>();
        await using var dispatcher = _CreateDispatcher(sender: Substitute.For<IMessageSender>(), storage: storage);
        using var releaseStart = new ManualResetEventSlim(initialState: false);
        var startPublishing = _Tcs();
        dispatcher.StartPublicationHookForTest = () =>
        {
            startPublishing.TrySetResult();
            releaseStart.Wait();
        };

        var startTask = Task
            .Factory.StartNew(
                () => dispatcher.StartAsync(AbortToken).AsTask(),
                AbortToken,
                TaskCreationOptions.DenyChildAttach | TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            )
            .Unwrap();
        await startPublishing.Task.Bounded();
        var quiesceTask = Task.Factory.StartNew(
            () => ((IProcessingServerShutdown)dispatcher).Quiesce(),
            AbortToken,
            TaskCreationOptions.DenyChildAttach | TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );

        releaseStart.Set();
        await Task.WhenAll(startTask, quiesceTask);

        var transferred = await ((IRetryDispatcher)dispatcher).DispatchReceivedAsync(_CreateRetryMessage(), AbortToken);

        transferred.Should().BeFalse("quiesce must remain authoritative after startup");
        await ((IProcessingServerShutdown)dispatcher).StopAsync(TimeSpan.FromSeconds(2));
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static TaskCompletionSource _Tcs() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource<T> _Tcs<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static (IDataStorage Storage, IGracefulLeaseReleaseStorage Releaser) _CreateLeaseStorage()
    {
        var storage = Substitute.For<IDataStorage, IGracefulLeaseReleaseStorage>();
        return (storage, (IGracefulLeaseReleaseStorage)storage);
    }

    private int _CountLogged(string eventName) =>
        _logger
            .ReceivedCalls()
            .Count(call =>
                string.Equals(call.GetMethodInfo().Name, nameof(ILogger.Log), StringComparison.Ordinal)
                && call.GetArguments()[1] is EventId eventId
                && string.Equals(eventId.Name, eventName, StringComparison.Ordinal)
            );

    private static FakeTimeProvider _FixedClock() => new(_FixedNow);

    private static ServiceProvider _BackoffClockServices(TimeProvider backoffClock) =>
        new ServiceCollection()
            .AddKeyedSingleton(MessagingOptions.BackoffClockServiceKey, backoffClock)
            .BuildServiceProvider();

    private Dispatcher _CreateDispatcher(
        IMessageSender? sender = null,
        Action<MessagingOptions>? configure = null,
        ISubscribeExecutor? executor = null,
        IDataStorage? storage = null,
        TimeProvider? timeProvider = null,
        IHostApplicationLifetime? lifetime = null,
        IServiceProvider? serviceProvider = null,
        MethodMatcherCache? methodMatcherCache = null
    )
    {
        var options = new MessagingOptions { EnablePublishParallelSend = false };
        configure?.Invoke(options);
        return new Dispatcher(
            _logger,
            sender ?? new TestThreadSafeMessageSender(),
            Options.Create(options),
            executor ?? _executor,
            storage ?? _storage,
            timeProvider ?? TimeProvider.System,
            _scopeFactory,
            lifetime,
            methodMatcherCache: methodMatcherCache,
            serviceProvider: serviceProvider
        );
    }

    private async Task<Dispatcher> _CreateStartedDispatcherAsync(
        IMessageSender? sender = null,
        ISubscribeExecutor? executor = null,
        IDataStorage? storage = null,
        TimeProvider? timeProvider = null,
        Action<MessagingOptions>? configure = null,
        IHostApplicationLifetime? lifetime = null,
        TimeSpan? committedCapacityWait = null,
        CancellationToken? stoppingToken = null,
        IServiceProvider? serviceProvider = null,
        MethodMatcherCache? methodMatcherCache = null
    )
    {
        var dispatcher = _CreateDispatcher(
            sender,
            configure,
            executor,
            storage,
            timeProvider,
            lifetime,
            serviceProvider,
            methodMatcherCache
        );
        if (committedCapacityWait.HasValue)
        {
            dispatcher.CommittedCapacityWait = committedCapacityWait.Value;
        }

        try
        {
            await dispatcher.StartAsync(stoppingToken ?? AbortToken).ConfigureAwait(false);
            return dispatcher;
        }
        catch
        {
            await dispatcher.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<(Dispatcher Dispatcher, TaskCompletionSource Release)> _StartBlockedExecutionAsync(
        IServiceProvider? serviceProvider = null,
        CancellationToken? stoppingToken = null
    )
    {
        var entered = _Tcs();
        var release = _Tcs();
        _executor
            .ExecuteAsync(default!, default!, default, AbortToken)
            .ReturnsForAnyArgs(async _ =>
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
                return OperateResult.Success;
            });
        var dispatcher = await _CreateStartedDispatcherAsync(
                serviceProvider: serviceProvider,
                configure: o =>
                {
                    o.EnableSubscriberParallelExecute = true;
                    o.SubscriberParallelExecuteThreadCount = 1;
                    o.SubscriberParallelExecuteBufferFactor = 1;
                    o.ShutdownTimeout = TimeSpan.FromSeconds(5);
                },
                stoppingToken: stoppingToken
            )
            .ConfigureAwait(false);
        try
        {
            await dispatcher
                .EnqueueToExecute(_CreateTestMessage(), cancellationToken: AbortToken)
                .ConfigureAwait(false);
            await entered.Task.Bounded().ConfigureAwait(false);
            return (dispatcher, release);
        }
        catch
        {
            await dispatcher.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static void _StubRetrySend(IMessageSender sender, Action<RetryExecutionState> onRetry)
    {
        sender
            .SendRetryAsync(default!, default!, default!, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                onRetry(call.Arg<RetryExecutionState>());
                return Task.FromResult(OperateResult.Success);
            });
    }

    private static void _StubRetrySend(IMessageSender sender, Func<RetryExecutionState, Task<OperateResult>> handler)
    {
        sender
            .SendRetryAsync(default!, default!, default!, AbortToken)
            .ReturnsForAnyArgs(call => handler(call.Arg<RetryExecutionState>()));
    }

    private static void _StubRetryExecute(ISubscribeExecutor executor, Action<RetryExecutionState> onRetry)
    {
        executor
            .ExecuteRetryAsync(default!, default!, default!, default, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                onRetry(call.Arg<RetryExecutionState>());
                return Task.FromResult(OperateResult.Success);
            });
    }

    private static void _StubRetryExecute(
        ISubscribeExecutor executor,
        Func<RetryExecutionState, Task<OperateResult>> handler
    )
    {
        executor
            .ExecuteRetryAsync(default!, default!, default!, default, AbortToken)
            .ReturnsForAnyArgs(call => handler(call.Arg<RetryExecutionState>()));
    }

    // Parks the sequential sender on its first message, then offers messages until one has to wait for room. Returns
    // how many entered the channel or the sender, the message left waiting, and its pending enqueue.
    private static async Task<(int Accepted, MediumMessage WaitingMessage, Task Waiting)> _FillPublishChannelAsync(
        Dispatcher dispatcher,
        GatedMessageSender sender
    )
    {
        var committed = (ICommittedMessageDispatcher)dispatcher;
        var fillStartedAt = committed.StartCommittedCapacityWait();
        await committed.EnqueueCommittedMessageAsync(_CreateTestMessage(), fillStartedAt).ConfigureAwait(false);
        await sender.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30), AbortToken).ConfigureAwait(false);

        var budget = dispatcher.CommittedCapacityWait;
        dispatcher.CommittedCapacityWait = TimeSpan.FromHours(1);
        int accepted;
        try
        {
            for (accepted = 1; accepted < 1_000_000; accepted++)
            {
                var enqueue = committed.EnqueueCommittedMessageAsync(_CreateTestMessage(), fillStartedAt);
                if (!enqueue.IsCompleted)
                {
                    _ = enqueue.AsTask();
                    break;
                }

                await enqueue.ConfigureAwait(false);
            }
        }
        finally
        {
            dispatcher.CommittedCapacityWait = budget;
        }

        if (accepted == 1_000_000)
        {
            throw new InvalidOperationException("The publish channel never filled.");
        }

        var message = _CreateTestMessage();
        var waiting = committed.EnqueueCommittedMessageAsync(message, committed.StartCommittedCapacityWait()).AsTask();
        return (accepted + 1, message, waiting);
    }

    private static async Task _EnqueueCommittedAsync(Dispatcher dispatcher, params int[] ids)
    {
        var committed = (ICommittedMessageDispatcher)dispatcher;
        foreach (var id in ids)
        {
            await committed
                .EnqueueCommittedMessageAsync(_CreateTestMessage(id), committed.StartCommittedCapacityWait())
                .ConfigureAwait(false);
        }
    }

    private static MediumMessage _CreateTestMessage(int storageId) => _CreateTestMessage(_StorageGuid(storageId));

    private static MediumMessage _CreateTestMessage(Guid? storageId = null)
    {
        var resolvedStorageId = storageId ?? Guid.NewGuid();
        var messageId = resolvedStorageId.ToString("D");
        var message = new Message(
            headers: new Dictionary<string, string?>(StringComparer.Ordinal) { { "headless-msg-id", messageId } },
            value: new MessageValue("test@test.com", "User")
        );

        return new MediumMessage
        {
            StorageId = resolvedStorageId,
            Origin = message,
            Content = JsonSerializer.Serialize(message),
            Lane = MessageLane.Bus,
        };
    }

    private static MediumMessage _CreateRetryMessage(string? owner = "node-a", DateTimeOffset? leaseExpiresAt = null)
    {
        var message = _CreateTestMessage();
        message.Lease = new RowLeaseSnapshot(
            1,
            RowLeaseState.Active,
            leaseExpiresAt ?? _FixedNow.AddMinutes(5),
            owner,
            0
        );
        return message;
    }

    [Theory]
    [InlineData(300, 300)]
    [InlineData(10, 60)]
    [InlineData(0, 60)]
    public async Task should_defer_blocked_sequenced_message_using_store_wait_regardless_of_application_clock_skew(
        int storeWaitSeconds,
        int expectedDeferSeconds
    )
    {
        // Skew the application clock far from wall time; the deferral must come purely from SequenceBlock.Wait.
        var skewedClock = new FakeTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var deferred = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var storage = Substitute.For<IDataStorage>();
        storage
            .GetSequenceBlockAsync(Arg.Any<MediumMessage>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<SequenceBlock?>(new SequenceBlock(TimeSpan.FromSeconds(storeWaitSeconds))));
        storage
            .DeferReceivedDispatchAsync(Arg.Any<MediumMessage>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                deferred.TrySetResult(call.ArgAt<TimeSpan>(1));
                return new ValueTask<bool>(true);
            });

        await using var dispatcher = await _CreateStartedDispatcherAsync(
            storage: storage,
            timeProvider: skewedClock,
            configure: o => o.RetryPolicy.InitialDispatchGrace = TimeSpan.FromSeconds(60)
        );
        var message = _CreateTestMessage();
        message.Origin.Headers[Headers.RoutingAffinityKey] = "order-42";
        var descriptor = new ConsumerExecutorDescriptor
        {
            Lane = MessageLane.Bus,
            ConsumerType = typeof(DispatcherTests),
            MessageName = "orders.created",
            SubscriptionName = "orders.sequential",
            ConsumerIdentity = "orders.sequential",
            Sequential = true,
            Concurrency = 1,
        };

        await dispatcher.EnqueueToExecute(message, descriptor, AbortToken);
        var actualWait = await deferred.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

        actualWait.Should().Be(TimeSpan.FromSeconds(expectedDeferSeconds));
        await _executor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default!, default, AbortToken);
    }

    [Fact]
    public async Task should_park_a_first_dispatch_blocked_behind_a_parked_key_after_putting_it_back()
    {
        // given
        var (storage, calls, parked) = _ParkedStorage(putBack: true);
        await using var dispatcher = await _CreateStartedDispatcherAsync(storage: storage);
        var message = _CreateTestMessage();
        message.Origin.Headers[Headers.RoutingAffinityKey] = "order-42";

        // when
        await dispatcher.EnqueueToExecute(message, _SequentialDescriptor(), AbortToken);
        var recheck = await parked.Task.Bounded();

        // then: the ordinary put-back came first, so a failed park still leaves the message waiting its turn
        recheck.Should().Be(TimeSpan.FromDays(1));
        calls.Should().Equal("defer", "park");
        await _executor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default!, default, AbortToken);
    }

    [Fact]
    public async Task should_not_park_a_message_whose_put_back_the_store_refused()
    {
        // given: another attempt touched the row since its block was read
        var (storage, calls, _) = _ParkedStorage(putBack: false);
        await using var dispatcher = await _CreateStartedDispatcherAsync(storage: storage);
        var message = _CreateTestMessage();
        message.Origin.Headers[Headers.RoutingAffinityKey] = "order-42";

        // when: the refused put-back ends the dispatch, which stopping the dispatcher waits for
        await dispatcher.EnqueueToExecute(message, _SequentialDescriptor(), AbortToken);
        await Eventually.UntilAsync(() => calls.Contains("defer"), cancellationToken: AbortToken);
        await dispatcher.DisposeAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        calls.Should().Equal("defer");
    }

    [Fact]
    public async Task should_keep_dispatching_when_parking_a_message_fails()
    {
        // given
        var (storage, calls, parked) = _ParkedStorage(putBack: true, new TimeoutException("store is down"));
        await using var dispatcher = await _CreateStartedDispatcherAsync(storage: storage);
        var first = _CreateTestMessage();
        var second = _CreateTestMessage();
        first.Origin.Headers[Headers.RoutingAffinityKey] = "order-42";
        second.Origin.Headers[Headers.RoutingAffinityKey] = "order-42";

        // when
        await dispatcher.EnqueueToExecute(first, _SequentialDescriptor(), AbortToken);
        await parked.Task.Bounded();
        await dispatcher.EnqueueToExecute(second, _SequentialDescriptor(), AbortToken);

        // then: the next message of the key is still checked and put back
        await Eventually.UntilAsync(() => calls.Count == 4, cancellationToken: AbortToken);
        calls.Should().Equal("defer", "park", "defer", "park");
    }

    [Theory]
    [InlineData(true, "defer-claim")]
    [InlineData(false, "release-claim")]
    public async Task should_park_a_claimed_retry_blocked_behind_a_parked_key_after_giving_its_claim_back(
        bool defersClaims,
        string givenBack
    )
    {
        // given
        var (storage, calls, parked) = _ParkedStorage(putBack: true, defersClaims: defersClaims);
        (storage as ICircuitRetryDeferralStorage)
            ?.DeferReceivedRetryAsync(Arg.Any<CircuitRetryDeferral>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                calls.Enqueue("defer-claim");
                return new ValueTask<bool>(true);
            });
        var selector = Substitute.For<IConsumerServiceSelector>();
        var descriptor = _SequentialDescriptor();
        selector.SelectCandidates().Returns([descriptor]);
        selector
            .SelectBestCandidate(Arg.Any<string>(), Arg.Any<IReadOnlyList<ConsumerExecutorDescriptor>>())
            .Returns(descriptor);
        await using var dispatcher = await _CreateStartedDispatcherAsync(
            storage: storage,
            methodMatcherCache: new MethodMatcherCache(selector)
        );
        var message = _CreateRetryMessage();
        message.Origin.Headers[Headers.RoutingAffinityKey] = "order-42";
        message.Origin.Headers[Headers.MessageName] = "orders.created";
        message.Origin.Headers[Headers.ConsumerIdentity] = "orders.sequential";

        // when
        await ((IRetryDispatcher)dispatcher).DispatchReceivedAsync(message, AbortToken);
        var recheck = await parked.Task.Bounded();
        await dispatcher.WhenRetryQueuesIdleAsync().Bounded();

        // then: the claim was given back before the park, which refuses a row an attempt holds
        recheck.Should().Be(TimeSpan.FromDays(1));
        calls.Should().Equal(givenBack, "park");
        await _executor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default!, default, AbortToken);
    }

    private static (
        IDataStorage Storage,
        ConcurrentQueue<string> Calls,
        TaskCompletionSource<TimeSpan> Parked
    ) _ParkedStorage(bool putBack, Exception? parkFailure = null, bool defersClaims = true)
    {
        var calls = new ConcurrentQueue<string>();
        var parked = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        // A store outside this repository cannot implement the internal retry deferral.
        var storage = (IDataStorage)
            Substitute.For(
                defersClaims
                    ?
                    [
                        typeof(IDataStorage),
                        typeof(IKeyParkingStorage),
                        typeof(IGracefulLeaseReleaseStorage),
                        typeof(ICircuitRetryDeferralStorage),
                    ]
                    : [typeof(IDataStorage), typeof(IKeyParkingStorage), typeof(IGracefulLeaseReleaseStorage)],
                []
            );
        ((IGracefulLeaseReleaseStorage)storage)
            .ReleaseReceivedLeaseAsync(Arg.Any<MessageLeaseIdentity>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                calls.Enqueue("release-claim");
                return new ValueTask<bool>(true);
            });
        storage
            .GetSequenceBlockAsync(Arg.Any<MediumMessage>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<SequenceBlock?>(new SequenceBlock(TimeSpan.Zero) { IsParked = true }));
        storage
            .DeferReceivedDispatchAsync(Arg.Any<MediumMessage>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                calls.Enqueue("defer");
                return new ValueTask<bool>(putBack);
            });
        ((IKeyParkingStorage)storage)
            .ParkReceivedMessageAsync(Arg.Any<MediumMessage>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                calls.Enqueue("park");
                parked.TrySetResult(call.ArgAt<TimeSpan>(1));
                return parkFailure is null ? new ValueTask<bool>(true) : ValueTask.FromException<bool>(parkFailure);
            });

        return (storage, calls, parked);
    }

    private static ConsumerExecutorDescriptor _SequentialDescriptor() =>
        new()
        {
            Lane = MessageLane.Bus,
            ConsumerType = typeof(DispatcherTests),
            MessageName = "orders.created",
            SubscriptionName = "orders.sequential",
            ConsumerIdentity = "orders.sequential",
            Sequential = true,
            Concurrency = 1,
        };

    [Fact]
    public async Task should_defer_waiting_sequenced_messages_in_bulk_not_one_by_one()
    {
        var clock = new TimerSignalingFakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var firstEntered = _Tcs();
        var releaseFirst = _Tcs();
        var deferredBatch = new TaskCompletionSource<Guid[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        var executor = Substitute.For<ISubscribeExecutor>();
        executor
            .ExecuteAsync(
                Arg.Any<MediumMessage>(),
                Arg.Any<IServiceProvider>(),
                Arg.Any<ConsumerExecutorDescriptor?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(async _ =>
            {
                firstEntered.TrySetResult();
                await releaseFirst.Task.ConfigureAwait(false);
                return OperateResult.Success;
            });

        var storage = Substitute.For<IDataStorage>();
        storage
            .GetSequenceBlockAsync(Arg.Any<MediumMessage>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<SequenceBlock?>((SequenceBlock?)null));
        storage
            .DeferReceivedDispatchesAsync(
                Arg.Any<IReadOnlyList<MediumMessage>>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                var batch = call.Arg<IReadOnlyList<MediumMessage>>();
                deferredBatch.TrySetResult([.. batch.Select(static m => m.StorageId)]);
                return ValueTask.FromResult<IReadOnlyList<ReceivedRowResult>>([
                    .. batch.Select(static m => new ReceivedRowResult
                    {
                        StorageId = m.StorageId,
                        Outcome = ReceivedRowOutcome.Applied,
                    }),
                ]);
            });

        var grace = TimeSpan.FromSeconds(40);
        var tick = TimeSpan.FromSeconds(10);
        await using var dispatcher = await _CreateStartedDispatcherAsync(
            executor: executor,
            storage: storage,
            timeProvider: clock,
            configure: o =>
            {
                o.RetryPolicy.InitialDispatchGrace = grace;
                o.RetryPolicy.DispatchTimeout = TimeSpan.FromSeconds(90);
                o.RetryPolicy.LeaseRenewalInterval = TimeSpan.FromSeconds(30);
            }
        );

        var descriptor = new ConsumerExecutorDescriptor
        {
            Lane = MessageLane.Bus,
            ConsumerType = typeof(DispatcherTests),
            MessageName = "orders.created",
            SubscriptionName = "orders.sequential",
            ConsumerIdentity = "orders.sequential",
            Sequential = true,
            Concurrency = 1,
        };

        var first = _CreateTestMessage();
        var second = _CreateTestMessage();
        var third = _CreateTestMessage();
        foreach (var msg in new[] { first, second, third })
        {
            msg.Origin.Headers[Headers.RoutingAffinityKey] = "order-99";
            await dispatcher.EnqueueToExecute(msg, descriptor, AbortToken);
        }

        await firstEntered.Task.Bounded();

        // WaitingRows holds unleased rows on the second pass that finds them waiting.
        await clock.AdvanceOnTimerAsync(tick, AbortToken);
        await clock.AdvanceOnTimerAsync(tick, AbortToken);
        var deferredIds = await deferredBatch.Task.Bounded();

        releaseFirst.TrySetResult();

        deferredIds.Should().BeEquivalentTo([second.StorageId, third.StorageId]);
        await storage.DidNotReceiveWithAnyArgs().DeferReceivedDispatchAsync(default!, default, AbortToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_not_drain_queued_ordinary_published_messages_during_shutdown(bool parallelSend)
    {
        var sender = new GatedMessageSender();
        var (storage, releaser) = _CreateLeaseStorage();
        var releaseStarted = _Tcs();
        releaser
            .ReleasePublishedLeasesAsync(default!, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                releaseStarted.TrySetResult();
                return new ValueTask<int>(1);
            });
        await using var dispatcher = await _CreateStartedDispatcherAsync(
            sender: sender,
            storage: storage,
            configure: o =>
            {
                o.EnablePublishParallelSend = parallelSend;
                o.PublishBatchSize = 1;
                o.ShutdownTimeout = TimeSpan.FromSeconds(5);
            }
        );

        var first = _CreateTestMessage(1);
        var second = _CreateTestMessage(2);
        var third = _CreateTestMessage(3);
        var committed = (ICommittedMessageDispatcher)dispatcher;
        await committed.EnqueueCommittedMessageAsync(first, waitStartedAt: 0);
        await sender.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        await committed.EnqueueCommittedMessageAsync(second, waitStartedAt: 0);
        await committed.EnqueueCommittedMessageAsync(third, waitStartedAt: 0);

        MediumMessage? queuedRetry = null;
        if (parallelSend)
        {
            queuedRetry = _CreateRetryMessage();
            await ((IRetryDispatcher)dispatcher).DispatchPublishedAsync(queuedRetry, AbortToken);
        }

        ((IProcessingServerShutdown)dispatcher).Quiesce();
        if (!parallelSend)
        {
            // Release while second/third are still in PublishedChannel so the sequential drain loop itself must stop on quiesce.
            sender.Release();
        }

        var disposeTask = dispatcher.DisposeAsync(TimeSpan.FromSeconds(5), AbortToken).AsTask();
        if (parallelSend)
        {
            await releaseStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
            sender.Release();
        }

        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        sender.Sent.ReceivedMessages.Should().ContainSingle(m => m.StorageId == first.StorageId);
        if (queuedRetry is not null)
        {
            await releaser
                .Received(1)
                .ReleasePublishedLeasesAsync(
                    Arg.Is<IReadOnlyList<MessageLeaseIdentity>>(ids =>
                        ids.Count == 1 && ids[0].StorageId == queuedRetry.StorageId
                    ),
                    Arg.Any<CancellationToken>()
                );
        }
    }

    [Fact]
    public async Task should_not_drain_queued_ordinary_received_messages_during_shutdown()
    {
        var entered = _Tcs();
        var release = _Tcs();
        var executed = new System.Collections.Concurrent.ConcurrentQueue<Guid>();
        _executor
            .ExecuteAsync(default!, default!, default, AbortToken)
            .ReturnsForAnyArgs(async call =>
            {
                var message = call.Arg<MediumMessage>();
                executed.Enqueue(message.StorageId);
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
                return OperateResult.Success;
            });

        var (storage, releaser) = _CreateLeaseStorage();
        var releaseStarted = _Tcs();
        releaser
            .ReleaseReceivedLeasesAsync(default!, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                releaseStarted.TrySetResult();
                return new ValueTask<int>(1);
            });
        await using var dispatcher = await _CreateStartedDispatcherAsync(storage: storage, configure: o =>
        {
            o.EnableSubscriberParallelExecute = true;
            o.SubscriberParallelExecuteThreadCount = 1;
            o.SubscriberParallelExecuteBufferFactor = 4;
            o.ShutdownTimeout = TimeSpan.FromSeconds(5);
        });

        var first = _CreateTestMessage(1);
        var second = _CreateTestMessage(2);
        var third = _CreateTestMessage(3);
        var queuedRetry = _CreateRetryMessage();
        await dispatcher.EnqueueToExecute(first, cancellationToken: AbortToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        await dispatcher.EnqueueToExecute(second, cancellationToken: AbortToken);
        await dispatcher.EnqueueToExecute(third, cancellationToken: AbortToken);
        await ((IRetryDispatcher)dispatcher).DispatchReceivedAsync(queuedRetry, AbortToken);

        ((IProcessingServerShutdown)dispatcher).Quiesce();
        var disposeTask = dispatcher.DisposeAsync(TimeSpan.FromSeconds(5), AbortToken).AsTask();
        await releaseStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

        release.TrySetResult();
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        executed.Should().ContainSingle().Which.Should().Be(first.StorageId);
        await _executor.DidNotReceiveWithAnyArgs().ExecuteRetryAsync(default!, default!, default!, default, AbortToken);
        await releaser
            .Received(1)
            .ReleaseReceivedLeasesAsync(
                Arg.Is<IReadOnlyList<MessageLeaseIdentity>>(ids =>
                    ids.Count == 1 && ids[0].StorageId == queuedRetry.StorageId
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_drain_queued_runtime_subscription_messages_during_shutdown()
    {
        var firstEntered = _Tcs();
        var releaseFirst = _Tcs();
        var executed = new System.Collections.Concurrent.ConcurrentQueue<(Guid StorageId, bool TokenCancelled)>();
        var first = _CreateTestMessage(1);
        var runtimeSecond = _CreateTestMessage(2);
        var durableQueued = _CreateTestMessage(3);
        var runtimeThird = _CreateTestMessage(4);
        var queuedRetry = _CreateRetryMessage();

        _executor
            .ExecuteAsync(default!, default!, default, AbortToken)
            .ReturnsForAnyArgs(async call =>
            {
                var message = call.Arg<MediumMessage>();
                var ct = call.ArgAt<CancellationToken>(3);
                executed.Enqueue((message.StorageId, ct.IsCancellationRequested));
                if (message.StorageId == first.StorageId)
                {
                    firstEntered.TrySetResult();
                    await releaseFirst.Task.ConfigureAwait(false);
                }

                return OperateResult.Success;
            });

        var (storage, releaser) = _CreateLeaseStorage();
        var releaseStarted = _Tcs();
        releaser
            .ReleaseReceivedLeasesAsync(default!, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                releaseStarted.TrySetResult();
                return new ValueTask<int>(1);
            });
        await using var dispatcher = await _CreateStartedDispatcherAsync(storage: storage, configure: o =>
        {
            o.EnableSubscriberParallelExecute = true;
            o.SubscriberParallelExecuteThreadCount = 1;
            o.SubscriberParallelExecuteBufferFactor = 8;
            o.ShutdownTimeout = TimeSpan.FromSeconds(5);
        });

        var runtimeDescriptor = new ConsumerExecutorDescriptor
        {
            ConsumerType = typeof(DispatcherTests),
            MessageName = "orders.runtime",
            SubscriptionName = "runtime.sub",
            HandlerId = "runtime-handler",
            Lane = MessageLane.Bus,
        };
        var durableDescriptor = new ConsumerExecutorDescriptor
        {
            ConsumerType = typeof(DispatcherTests),
            MessageName = "orders.durable",
            SubscriptionName = "durable.sub",
            ConsumerIdentity = "orders.durable",
            MessageContractVersion = "1.0",
            Lane = MessageLane.Bus,
        };

        await dispatcher.EnqueueToExecute(first, runtimeDescriptor, AbortToken);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        await dispatcher.EnqueueToExecute(runtimeSecond, runtimeDescriptor, AbortToken);
        await dispatcher.EnqueueToExecute(durableQueued, durableDescriptor, AbortToken);
        await dispatcher.EnqueueToExecute(runtimeThird, runtimeDescriptor, AbortToken);
        await ((IRetryDispatcher)dispatcher).DispatchReceivedAsync(queuedRetry, AbortToken);

        ((IProcessingServerShutdown)dispatcher).Quiesce();
        var disposeTask = dispatcher.DisposeAsync(TimeSpan.FromSeconds(5), AbortToken).AsTask();
        await releaseStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

        releaseFirst.TrySetResult();
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        executed
            .Select(static x => x.StorageId)
            .Should()
            .Equal(first.StorageId, runtimeSecond.StorageId, runtimeThird.StorageId);
        executed.Where(x => x.StorageId != first.StorageId).Should().OnlyContain(static x => !x.TokenCancelled);
        await _executor.DidNotReceiveWithAnyArgs().ExecuteRetryAsync(default!, default!, default!, default, AbortToken);
        await releaser
            .Received(1)
            .ReleaseReceivedLeasesAsync(
                Arg.Is<IReadOnlyList<MessageLeaseIdentity>>(ids =>
                    ids.Count == 1 && ids[0].StorageId == queuedRetry.StorageId
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_return_queued_scheduled_published_messages_to_delayed_during_shutdown()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var sender = new GatedMessageSender();
        var returnedToDelayed = new System.Collections.Concurrent.ConcurrentBag<Guid>();
        var storage = Substitute.For<IDataStorage>();
        storage
            .ChangePublishStateAsync(default!, default, cancellationToken: AbortToken)
            .ReturnsForAnyArgs(new ValueTask<bool>(true));
        storage
            .ChangePublishStateToDelayedAsync(default!, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                foreach (var message in call.ArgAt<IEnumerable<MediumMessage>>(0))
                {
                    returnedToDelayed.Add(message.StorageId);
                }

                return ValueTask.CompletedTask;
            });

        var scheduledInChannel = _CreateTestMessage(2);
        scheduledInChannel.ExpiresAt = timeProvider.GetUtcNow();
        var probeScheduled = _CreateTestMessage(3);
        probeScheduled.ExpiresAt = timeProvider.GetUtcNow();
        var trailingScheduled = _CreateTestMessage(4);
        trailingScheduled.ExpiresAt = timeProvider.GetUtcNow().AddMinutes(5);

        var scheduledInChannelQueued = _Tcs();
        var probeScheduledQueued = _Tcs();

        await using var dispatcher = await _CreateStartedDispatcherAsync(
            sender: sender,
            storage: storage,
            timeProvider: timeProvider,
            configure: o =>
            {
                o.EnablePublishParallelSend = true;
                o.PublishBatchSize = 1;
                o.SchedulerBatchSize = 3;
                o.ShutdownTimeout = TimeSpan.FromSeconds(5);
            }
        );
        dispatcher.OnScheduledMessageQueuedForPublishForTest = message =>
        {
            if (message.StorageId == scheduledInChannel.StorageId)
            {
                scheduledInChannelQueued.TrySetResult();
            }
            else if (message.StorageId == probeScheduled.StorageId)
            {
                probeScheduledQueued.TrySetResult();
            }
        };

        var inFlight = _CreateTestMessage(1);
        await ((ICommittedMessageDispatcher)dispatcher).EnqueueCommittedMessageAsync(inFlight, waitStartedAt: 0);
        await sender.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

        var committedDelayed = (ICommittedDelayedMessageDispatcher)dispatcher;
        committedDelayed.EnqueueCommittedDelayedMessage(scheduledInChannel).Should().BeTrue();
        await scheduledInChannelQueued.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

        committedDelayed.EnqueueCommittedDelayedMessage(probeScheduled).Should().BeTrue();
        await probeScheduledQueued.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

        committedDelayed.EnqueueCommittedDelayedMessage(trailingScheduled).Should().BeTrue();

        ((IProcessingServerShutdown)dispatcher).Quiesce();
        var disposeTask = dispatcher.DisposeAsync(TimeSpan.FromSeconds(5), AbortToken).AsTask();
        sender.Release();
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        sender.Sent.ReceivedMessages.Should().ContainSingle(m => m.StorageId == inFlight.StorageId);
        returnedToDelayed
            .Should()
            .BeEquivalentTo([scheduledInChannel.StorageId, probeScheduled.StorageId, trailingScheduled.StorageId]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_return_in_flight_scheduled_handoff_to_delayed_when_quiesced_after_dequeue(
        bool parallelSend
    )
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var sender = new TestThreadSafeMessageSender();
        var returnedToDelayed = new System.Collections.Concurrent.ConcurrentBag<Guid>();
        var storage = Substitute.For<IDataStorage>();
        storage
            .ChangePublishStateAsync(default!, default, cancellationToken: AbortToken)
            .ReturnsForAnyArgs(new ValueTask<bool>(true));
        storage
            .ChangePublishStateToDelayedAsync(default!, AbortToken)
            .ReturnsForAnyArgs(call =>
            {
                foreach (var message in call.ArgAt<IEnumerable<MediumMessage>>(0))
                {
                    returnedToDelayed.Add(message.StorageId);
                }

                return ValueTask.CompletedTask;
            });

        var dequeuedMessage = _CreateTestMessage(1);
        dequeuedMessage.ExpiresAt = timeProvider.GetUtcNow();
        var trailingMessage = _CreateTestMessage(2);
        trailingMessage.ExpiresAt = timeProvider.GetUtcNow().AddMinutes(5);

        var handoffEntered = _Tcs();
        var releaseHandoff = _Tcs();

        await using var dispatcher = await _CreateStartedDispatcherAsync(
            sender: sender,
            storage: storage,
            timeProvider: timeProvider,
            configure: o =>
            {
                o.EnablePublishParallelSend = parallelSend;
                o.PublishBatchSize = 1;
                o.SchedulerBatchSize = 2;
                o.ShutdownTimeout = TimeSpan.FromSeconds(5);
            }
        );
        dispatcher.OnScheduledMessageDequeuedForTest = async message =>
        {
            if (message.StorageId == dequeuedMessage.StorageId)
            {
                handoffEntered.TrySetResult();
                await releaseHandoff.Task.ConfigureAwait(false);
            }
        };

        var committedDelayed = (ICommittedDelayedMessageDispatcher)dispatcher;
        committedDelayed.EnqueueCommittedDelayedMessage(dequeuedMessage).Should().BeTrue();
        await handoffEntered.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        committedDelayed.EnqueueCommittedDelayedMessage(trailingMessage).Should().BeTrue();

        // Quiesce while dequeuedMessage has left _schedulerQueue and has not yet been written to PublishedChannel
        // (or sent directly); shutdown must return both the in-flight handoff and the queued row to Delayed.
        ((IProcessingServerShutdown)dispatcher).Quiesce();
        var disposeTask = dispatcher.DisposeAsync(TimeSpan.FromSeconds(5), AbortToken).AsTask();
        releaseHandoff.TrySetResult();
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        sender.Count.Should().Be(0);
        returnedToDelayed.Should().BeEquivalentTo([dequeuedMessage.StorageId, trailingMessage.StorageId]);
    }

    [Fact]
    public async Task should_not_drain_queued_ordinary_published_messages_when_parallel_window_has_free_slot_after_quiesce()
    {
        var first = _CreateTestMessage(1);
        var second = _CreateTestMessage(2);
        var third = _CreateTestMessage(3);
        var fourth = _CreateTestMessage(4);

        var firstEntered = _Tcs();
        var secondEntered = _Tcs();
        var releaseFirst = _Tcs();
        var releaseSecond = _Tcs();
        var firstFinished = _Tcs();
        var sent = new System.Collections.Concurrent.ConcurrentQueue<Guid>();

        var sender = Substitute.For<IMessageSender>();
        sender
            .SendAsync(default!, default!, AbortToken)
            .ReturnsForAnyArgs(async call =>
            {
                var id = call.Arg<MediumMessage>().StorageId;
                sent.Enqueue(id);
                if (id == first.StorageId)
                {
                    firstEntered.TrySetResult();
                    await releaseFirst.Task.ConfigureAwait(false);
                    firstFinished.TrySetResult();
                }
                else if (id == second.StorageId)
                {
                    secondEntered.TrySetResult();
                    await releaseSecond.Task.ConfigureAwait(false);
                }

                return OperateResult.Success;
            });

        await using var dispatcher = await _CreateStartedDispatcherAsync(sender: sender, configure: o =>
        {
            o.EnablePublishParallelSend = true;
            o.PublishBatchSize = 2;
            o.ShutdownTimeout = TimeSpan.FromSeconds(5);
        });

        var committed = (ICommittedMessageDispatcher)dispatcher;
        await committed.EnqueueCommittedMessageAsync(first, waitStartedAt: 0);
        await committed.EnqueueCommittedMessageAsync(second, waitStartedAt: 0);
        await Task.WhenAll(
            firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken),
            secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken)
        );
        await committed.EnqueueCommittedMessageAsync(third, waitStartedAt: 0);
        await committed.EnqueueCommittedMessageAsync(fourth, waitStartedAt: 0);

        // Quiesce while both window slots are occupied, then free one slot before DisposeAsync drains the channel.
        ((IProcessingServerShutdown)dispatcher).Quiesce();
        releaseFirst.TrySetResult();
        await firstFinished.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

        var disposeTask = dispatcher.DisposeAsync(TimeSpan.FromSeconds(5), AbortToken).AsTask();
        releaseSecond.TrySetResult();
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        sent.Should().BeEquivalentTo([first.StorageId, second.StorageId]);
    }

    private static Guid _StorageGuid(int value) => Guid.Parse($"00000000-0000-0000-0000-{value:000000000000}");

    private sealed class RecordingWorkObserver : IMessageWorkObserver
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<(MessageType, Guid)> _taken = new();

        public IReadOnlyCollection<(MessageType, Guid)> Taken => [.. _taken];

        public void OnWorkTaken(MessageType messageType, Guid storageId, IUnitOfWork? unitOfWork) =>
            _taken.Enqueue((messageType, storageId));
    }

    /// <summary>Holds every send until <see cref="Release"/>, without blocking a thread, then records it.</summary>
    private sealed class GatedMessageSender : IMessageSender
    {
        private readonly TaskCompletionSource _gate = _Tcs();

        internal TaskCompletionSource Entered { get; } = _Tcs();

        internal TestThreadSafeMessageSender Sent { get; } = new();

        public async Task<OperateResult> SendAsync(MediumMessage message)
        {
            Entered.TrySetResult();
            await _gate.Task.ConfigureAwait(false);
            return await Sent.SendAsync(message).ConfigureAwait(false);
        }

        public Task<OperateResult> SendAsync(
            MediumMessage message,
            IServiceProvider dispatchServices,
            CancellationToken stoppingToken
        ) => SendAsync(message);

        public Task<OperateResult> SendRetryAsync(
            MediumMessage message,
            IServiceProvider dispatchServices,
            RetryExecutionState executionState,
            CancellationToken stoppingToken
        ) => SendAsync(message);

        internal void Release() => _gate.TrySetResult();
    }

    /// <summary>Lets a test end the broker's part and the storage part of each send on its own.</summary>
    private sealed class MarkingMessageSender : IMessageSender
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, Send> _sends = new();
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _log = new();

        private int _inFlight;

        internal IReadOnlyList<string> Log => [.. _log];

        // Only the sending loop starts sends, one after the other, so nothing races this write.
        internal int PeakInFlight { get; private set; }

        public async Task<OperateResult> SendAsync(MediumMessage message)
        {
            var id = _Number(message.StorageId);
            var send = _Get(id);
            _log.Enqueue($"start {id}");
            PeakInFlight = Math.Max(PeakInFlight, Interlocked.Increment(ref _inFlight));
            send.Started.TrySetResult();

            if (!await send.Accepted.Task.ConfigureAwait(false))
            {
                _End(id);
                return OperateResult.Failed(new TimeoutException("the broker did not accept the send"));
            }

            message.BrokerAccepted?.TrySetResult();
            await send.Marked.Task.ConfigureAwait(false);
            _End(id);
            return OperateResult.Success;
        }

        public Task<OperateResult> SendAsync(
            MediumMessage message,
            IServiceProvider dispatchServices,
            CancellationToken stoppingToken
        ) => SendAsync(message);

        public Task<OperateResult> SendRetryAsync(
            MediumMessage message,
            IServiceProvider dispatchServices,
            RetryExecutionState executionState,
            CancellationToken stoppingToken
        ) => SendAsync(message);

        internal Task WaitForStartedAsync(int id) => _Get(id).Started.Task;

        internal void Accept(int id) => _Get(id).Accepted.TrySetResult(true);

        internal void Fail(int id) => _Get(id).Accepted.TrySetResult(false);

        internal void Mark(int id) => _Get(id).Marked.TrySetResult();

        private void _End(int id)
        {
            Interlocked.Decrement(ref _inFlight);
            _log.Enqueue($"end {id}");
        }

        private Send _Get(int id) =>
            _sends.GetOrAdd(_StorageGuid(id), static _ => new Send(_Tcs(), _Tcs<bool>(), _Tcs()));

        private static int _Number(Guid storageId) =>
            int.Parse(storageId.ToString("N"), System.Globalization.CultureInfo.InvariantCulture);

        private sealed record Send(
            TaskCompletionSource Started,
            TaskCompletionSource<bool> Accepted,
            TaskCompletionSource Marked
        );
    }

    private sealed class SynchronouslyBlockingMessageSender : IMessageSender, IDisposable
    {
        private readonly ManualResetEventSlim _release = new(initialState: false);

        internal TaskCompletionSource Entered { get; } = _Tcs();

        public Task<OperateResult> SendAsync(MediumMessage message)
        {
            Entered.TrySetResult();
            _release.Wait();
            return Task.FromResult(OperateResult.Success);
        }

        public Task<OperateResult> SendAsync(
            MediumMessage message,
            IServiceProvider dispatchServices,
            CancellationToken stoppingToken
        ) => SendAsync(message);

        public Task<OperateResult> SendRetryAsync(
            MediumMessage message,
            IServiceProvider dispatchServices,
            RetryExecutionState executionState,
            CancellationToken stoppingToken
        ) => SendAsync(message);

        internal void Release() => _release.Set();

        public void Dispose()
        {
            _release.Set();
            _release.Dispose();
        }
    }

    private sealed class TestHostApplicationLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _startedCts = new();
        private readonly CancellationTokenSource _stoppingCts = new();
        private readonly CancellationTokenSource _stoppedCts = new();
        private readonly TaskCompletionSource _stopRequested = _Tcs();

        public CancellationToken ApplicationStarted => _startedCts.Token;
        public CancellationToken ApplicationStopping => _stoppingCts.Token;
        public CancellationToken ApplicationStopped => _stoppedCts.Token;

        public bool StopRequested => _stopRequested.Task.IsCompleted;

        public Task WhenStopRequested => _stopRequested.Task;

        public void StopApplication() => _stopRequested.TrySetResult();

        public void SignalStopping() => _stoppingCts.Cancel();

        public void Dispose()
        {
            _startedCts.Dispose();
            _stoppingCts.Dispose();
            _stoppedCts.Dispose();
        }
    }

    [Fact]
    public async Task should_release_half_open_probe_when_retry_executor_throws()
    {
        var circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        var services = new ServiceCollection();
        services.AddSingleton(circuitBreaker);
        await using var sp = services.BuildServiceProvider();

        var (storage, _) = _CreateLeaseStorage();
        var executor = Substitute.For<ISubscribeExecutor>();
        executor
            .ExecuteRetryAsync(default!, default!, default!, default, AbortToken)
            .ReturnsForAnyArgs<Task<OperateResult>>(_ =>
                Task.FromException<OperateResult>(new InvalidOperationException("transient storage fault"))
            );

        await using var dispatcher = await _CreateStartedDispatcherAsync(
            executor: executor,
            storage: storage,
            serviceProvider: sp
        );

        var message = _CreateRetryMessage();
        message.Origin.Headers[Headers.ConsumerIdentity] = "orders.worker";
        message.ProbeEpoch = 7;

        var abandonedHookCalled = false;
        var dispatched = await ((IRetryDispatcher)dispatcher).DispatchReceivedAsync(
            message,
            onAbandonedBeforeExecution: () => abandonedHookCalled = true,
            AbortToken
        );

        dispatched.Should().BeTrue();
        await dispatcher.WhenRetryQueuesIdleAsync().Bounded();

        abandonedHookCalled.Should().BeFalse("execution started, so the pre-execution abandonment hook must not run");
        circuitBreaker.Received(1).ReleaseHalfOpenProbe(CircuitBreakerKeys.For(message), 7);
    }

    [Fact]
    public async Task should_release_half_open_probe_when_enqueue_to_execute_exits_on_cancellation_or_exception()
    {
        var circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        var services = new ServiceCollection();
        services.AddSingleton(circuitBreaker);
        await using var sp = services.BuildServiceProvider();

        var executor = Substitute.For<ISubscribeExecutor>();
        executor
            .ExecuteAsync(default!, default!, default, AbortToken)
            .ReturnsForAnyArgs<Task<OperateResult>>(_ =>
                Task.FromException<OperateResult>(new InvalidOperationException("executor failed"))
            );

        await using var dispatcher = await _CreateStartedDispatcherAsync(executor: executor, serviceProvider: sp);

        var cancelledMessage = _CreateTestMessage();
        cancelledMessage.Origin.Headers[Headers.ConsumerIdentity] = "orders.worker";
        cancelledMessage.ProbeEpoch = 11;
        using var cancelledCts = new CancellationTokenSource();
        await cancelledCts.CancelAsync();

        await dispatcher.EnqueueToExecute(cancelledMessage, descriptor: null, cancelledCts.Token);

        var faultedMessage = _CreateTestMessage();
        faultedMessage.Origin.Headers[Headers.ConsumerIdentity] = "orders.worker";
        faultedMessage.ProbeEpoch = 12;

        await dispatcher.EnqueueToExecute(faultedMessage, descriptor: null, AbortToken);

        circuitBreaker.Received(1).ReleaseHalfOpenProbe(CircuitBreakerKeys.For(cancelledMessage), 11);
        circuitBreaker.Received(1).ReleaseHalfOpenProbe(CircuitBreakerKeys.For(faultedMessage), 12);
    }

    [Fact]
    public async Task should_release_half_open_probe_when_first_dispatch_sequence_gate_is_cancelled()
    {
        var circuitBreaker = Substitute.For<ICircuitBreakerStateManager>();
        var services = new ServiceCollection();
        services.AddSingleton(circuitBreaker);
        await using var sp = services.BuildServiceProvider();

        var gateEntered = _Tcs();
        var storage = Substitute.For<IDataStorage>();
        storage
            .GetSequenceBlockAsync(Arg.Any<MediumMessage>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                gateEntered.TrySetResult();
                var ct = call.ArgAt<CancellationToken>(1);
                var tcs = new TaskCompletionSource<SequenceBlock?>(TaskCreationOptions.RunContinuationsAsynchronously);
                ct.Register(static state => ((TaskCompletionSource<SequenceBlock?>)state!).TrySetCanceled(), tcs);
                return new ValueTask<SequenceBlock?>(tcs.Task);
            });

        await using var dispatcher = await _CreateStartedDispatcherAsync(storage: storage, serviceProvider: sp);

        var message = _CreateTestMessage();
        message.Origin.Headers[Headers.ConsumerIdentity] = "orders.sequential";
        message.Origin.Headers[Headers.RoutingAffinityKey] = "order-99";
        message.ProbeEpoch = 19;
        var descriptor = new ConsumerExecutorDescriptor
        {
            Lane = MessageLane.Bus,
            ConsumerType = typeof(DispatcherTests),
            MessageName = "orders.created",
            SubscriptionName = "orders.sequential",
            ConsumerIdentity = "orders.sequential",
            Sequential = true,
            Concurrency = 1,
        };

        await dispatcher.EnqueueToExecute(message, descriptor, AbortToken);
        await gateEntered.Task.Bounded();

        await dispatcher.DisposeAsync(TimeSpan.FromSeconds(2), AbortToken);

        circuitBreaker.Received(1).ReleaseHalfOpenProbe(CircuitBreakerKeys.For(message), 19);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_not_release_another_deliverys_half_open_probe_after_executor_already_released_its_own(
        bool viaRetryQueue
    )
    {
        // given: a real CircuitBreakerStateManager in HalfOpen state and a real SubscribeExecutor
        var clock = new FakeTimeProvider(_FixedNow);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddKeyedSingleton<TimeProvider>(MessagingOptions.BackoffClockServiceKey, clock);
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
            setup.Options.CircuitBreaker.FailureThreshold = 1;
            setup.Options.CircuitBreaker.OpenDuration = TimeSpan.FromSeconds(5);
        });

        await using var sp = services.BuildServiceProvider();
        var circuitBreaker = sp.GetRequiredService<ICircuitBreakerStateManager>();
        var realExecutor = sp.GetRequiredService<ISubscribeExecutor>();
        var (storage, _) = _CreateLeaseStorage();

        var message = _CreateRetryMessage();
        message.Origin.Headers[Headers.MessageName] = "orders.created";
        message.Origin.Headers[Headers.ConsumerIdentity] = "orders.worker";
        var circuitKey = CircuitBreakerKeys.For(message);

        await circuitBreaker.ReportFailureAsync(
            circuitKey,
            admissionEpoch: 0,
            new TimeoutException("transient"),
            AbortToken
        );
        clock.Advance(TimeSpan.FromSeconds(5));

        var firstProbeEpoch = circuitBreaker.TryAcquireHalfOpenProbe(circuitKey);
        firstProbeEpoch.Should().NotBeNull("the circuit should be HalfOpen and grant the first probe");
        message.ProbeEpoch = firstProbeEpoch!.Value;

        // Intercept after the real SubscribeExecutor exits (its finally releases probe 1) and immediately acquire
        // probe 2 on the same HalfOpen epoch before returning control to Dispatcher's own finally.
        long? secondProbeEpoch = null;
        var wrapperExecutor = Substitute.For<ISubscribeExecutor>();
        wrapperExecutor
            .ExecuteAsync(default!, default!, default, AbortToken)
            .ReturnsForAnyArgs(async call =>
            {
                try
                {
                    return await realExecutor
                        .ExecuteAsync(
                            call.ArgAt<MediumMessage>(0),
                            call.ArgAt<IServiceProvider>(1),
                            call.ArgAt<ConsumerExecutorDescriptor?>(2),
                            call.ArgAt<CancellationToken>(3)
                        )
                        .ConfigureAwait(false);
                }
                finally
                {
                    secondProbeEpoch = circuitBreaker.TryAcquireHalfOpenProbe(circuitKey);
                }
            });
        wrapperExecutor
            .ExecuteRetryAsync(default!, default!, default!, default, AbortToken)
            .ReturnsForAnyArgs(async call =>
            {
                try
                {
                    return await realExecutor
                        .ExecuteRetryAsync(
                            call.ArgAt<MediumMessage>(0),
                            call.ArgAt<IServiceProvider>(1),
                            call.ArgAt<RetryExecutionState>(2),
                            call.ArgAt<ConsumerExecutorDescriptor?>(3),
                            call.ArgAt<CancellationToken>(4)
                        )
                        .ConfigureAwait(false);
                }
                finally
                {
                    secondProbeEpoch = circuitBreaker.TryAcquireHalfOpenProbe(circuitKey);
                }
            });

        await using var dispatcher = await _CreateStartedDispatcherAsync(
            executor: wrapperExecutor,
            storage: storage,
            timeProvider: clock,
            serviceProvider: sp
        );

        // when
        if (viaRetryQueue)
        {
            (await ((IRetryDispatcher)dispatcher).DispatchReceivedAsync(message, AbortToken)).Should().BeTrue();
            await dispatcher.WhenRetryQueuesIdleAsync().Bounded();
        }
        else
        {
            await dispatcher.EnqueueToExecute(message, descriptor: null, AbortToken);
        }

        // then: Dispatcher must not release again on the same HalfOpen epoch and clobber delivery 2's probe
        secondProbeEpoch.Should().Be(firstProbeEpoch, "probe 2 was acquired in the same HalfOpen epoch");
        circuitBreaker
            .HoldsHalfOpenProbe(circuitKey, secondProbeEpoch!.Value)
            .Should()
            .BeTrue("Dispatcher must not double-release a probe already released by the executor");
    }
}
