// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class HybridCacheRecoveryQueueConcurrencyTests : TestBase
{
    private readonly FakeTimeProvider _timeProvider = new();

    [Fact]
    public async Task should_run_only_one_recovery_pass_when_process_calls_overlap()
    {
        using var queue = _CreateQueue();
        var replayStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReplay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        queue.Enqueue(
            "key",
            HybridCacheRecoveryKind.SetEntry,
            _timeProvider.GetUtcNow() + TimeSpan.FromMinutes(5),
            async cancellationToken =>
            {
                Interlocked.Increment(ref attempts);
                replayStarted.TrySetResult();
                await releaseReplay.Task.WaitAsync(cancellationToken);
                return HybridCacheRecoveryReplayOutcome.Replayed;
            }
        );

        var firstPass = queue.ProcessAsync(AbortToken);
        try
        {
            await replayStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

            await queue.ProcessAsync(AbortToken).WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
            attempts.Should().Be(1);
            queue.Count.Should().Be(1, "the in-flight replay still owns the queued item");
        }
        finally
        {
            releaseReplay.TrySetResult();
            await firstPass.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        }

        attempts.Should().Be(1);
        queue.Count.Should().Be(0);
    }

    [Fact]
    public async Task should_leave_items_queued_when_recovery_pass_is_cancelled_before_replay()
    {
        using var queue = _CreateQueue();
        var attempts = 0;
        queue.Enqueue("key", HybridCacheRecoveryKind.Remove, _timeProvider.GetUtcNow() + TimeSpan.FromMinutes(5), _ =>
        {
            Interlocked.Increment(ref attempts);
            return new ValueTask<HybridCacheRecoveryReplayOutcome>(HybridCacheRecoveryReplayOutcome.Replayed);
        });
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await queue.ProcessAsync(cancellation.Token);

        attempts.Should().Be(0);
        queue.Count.Should().Be(1, "cancellation must not lose pending recovery work");

        await queue.ProcessAsync(AbortToken);

        attempts.Should().Be(1, "a cancelled pass must release the process gate");
        queue.Count.Should().Be(0);
    }

    [Fact]
    public async Task should_not_replay_an_item_dropped_while_another_one_is_replayed()
    {
        // given - the dictionary behind the queue hands out a dropped entry only when it shares a hash bucket with the
        // entry before it, so one queue rarely shows the fault and a hundred do
        var replayedAfterDrop = new List<string>();

        for (var round = 0; round < 100; round++)
        {
            using var queue = _CreateQueue();
            var keys = Enumerable.Range(0, 64).Select(index => $"round-{round}-key-{index}").ToArray();
            var replays = 0;

            foreach (var key in keys)
            {
                queue.Enqueue(
                    key,
                    HybridCacheRecoveryKind.Remove,
                    _timeProvider.GetUtcNow() + TimeSpan.FromMinutes(5),
                    _ =>
                    {
                        if (++replays > 1)
                        {
                            replayedAfterDrop.Add(key);
                        }

                        // when - every other key gets a newer write during the first replay
                        foreach (var other in keys.Where(other => !string.Equals(other, key, StringComparison.Ordinal)))
                        {
                            queue.OnSuccessfulL2Operation(other);
                        }

                        return new ValueTask<HybridCacheRecoveryReplayOutcome>(
                            HybridCacheRecoveryReplayOutcome.Replayed
                        );
                    }
                );
            }

            await queue.ProcessAsync(AbortToken);
        }

        // then
        replayedAfterDrop.Should().BeEmpty("a replay that comes after a newer write would undo it");
    }

    [Fact]
    public async Task should_keep_dispose_token_alive_until_in_flight_recovery_pass_completes_on_dispose_async()
    {
        // given — a recovery queue whose timer tick starts a replay pass parked on a gate
        using var logs = new RecordingLoggerProvider();
        var options = new HybridCacheOptions { EnableAutoRecovery = true, AutoRecoveryDelay = TimeSpan.FromSeconds(5) };
        var queue = new HybridCacheRecoveryQueue(options, _timeProvider, logs.CreateLogger<HybridCache>());
        var replayStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReplay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accessedWaitHandleWithoutOde = false;

        queue.Enqueue(
            "key",
            HybridCacheRecoveryKind.SetEntry,
            _timeProvider.GetUtcNow() + TimeSpan.FromMinutes(5),
            async ct =>
            {
                replayStarted.TrySetResult();
                await releaseReplay.Task.ConfigureAwait(false);
                // Accessing WaitHandle on a CancellationToken whose owning CTS was already disposed throws
                // ObjectDisposedException even after cancellation.
                _ = ct.WaitHandle;
                accessedWaitHandleWithoutOde = true;
                ct.ThrowIfCancellationRequested();
                return HybridCacheRecoveryReplayOutcome.Replayed;
            }
        );

        // when — timer fires, pass enters replay, and shutdown begins while the pass is still active
        _timeProvider.Advance(options.AutoRecoveryDelay);
        await replayStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        async Task disposeAndDrainAsync()
        {
            if ((object)queue is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                return;
            }

            queue.Dispose();
            await queue.DrainAsync(CancellationToken.None).ConfigureAwait(false);
        }

        var disposeTask = disposeAndDrainAsync();
        try
        {
            disposeTask.IsCompleted.Should().BeFalse("shutdown must wait for the in-flight recovery pass to finish");
        }
        finally
        {
            releaseReplay.TrySetResult();
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        }

        // then — the token source stayed alive until the pass finished and no unexpected error was logged
        accessedWaitHandleWithoutOde
            .Should()
            .BeTrue(
                "the dispose CancellationTokenSource must not be disposed while an in-flight pass still holds its token"
            );
        logs.Entries.Should().NotContain(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error);
    }

    [Fact]
    public async Task should_not_drop_preserved_item_as_obsolete_when_process_runs_during_flush_preserving_pending()
    {
        // given — a queued SetEntry whose L1 presence is cleared by flushL1 and then restored by RestoreToL1
        using var queue = _CreateQueue();
        var l1Present = true;
        var replayed = false;
        var flushClearedL1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFlush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        ValueTask<bool> isCurrent(CancellationToken _) => new(Volatile.Read(ref l1Present));

        queue.Enqueue(
            "k",
            HybridCacheRecoveryKind.SetEntry,
            _timeProvider.GetUtcNow() + TimeSpan.FromMinutes(5),
            async ct =>
            {
                if (!await isCurrent(ct))
                {
                    return HybridCacheRecoveryReplayOutcome.Obsolete;
                }

                replayed = true;
                return HybridCacheRecoveryReplayOutcome.Replayed;
            },
            isCurrent: isCurrent,
            restoreToL1: _ =>
            {
                Volatile.Write(ref l1Present, true);
                return ValueTask.CompletedTask;
            }
        );

        // when — FlushPreservingPendingAsync clears L1 and pauses before RestoreToL1, while ProcessAsync ticks
        var flushTask = queue
            .FlushPreservingPendingAsync(
                async ct =>
                {
                    Volatile.Write(ref l1Present, false);
                    flushClearedL1.TrySetResult();
                    await releaseFlush.Task.WaitAsync(ct);
                },
                AbortToken
            )
            .AsTask();

        await flushClearedL1.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        var processTask = queue.ProcessAsync(AbortToken);
        await Task.Yield();
        releaseFlush.TrySetResult();

        await flushTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await processTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then — ProcessAsync must not observe the mid-flush empty L1 and drop the preserved item as obsolete
        replayed
            .Should()
            .BeTrue("ProcessAsync must serialize with FlushPreservingPendingAsync so preserved items replay");
        Volatile.Read(ref l1Present).Should().BeTrue();
        queue.Count.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_not_throw_object_disposed_when_disposed_during_flush_preserving_pending_and_process(
        bool useDisposeAsync
    )
    {
        // given — FlushPreservingPendingAsync holds _flushGate and direct ProcessAsync awaits it
        var queue = _CreateQueue();
        var flushEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFlush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        queue.Enqueue(
            "k",
            HybridCacheRecoveryKind.SetEntry,
            _timeProvider.GetUtcNow() + TimeSpan.FromMinutes(5),
            _ => new ValueTask<HybridCacheRecoveryReplayOutcome>(HybridCacheRecoveryReplayOutcome.Replayed),
            isCurrent: _ => new ValueTask<bool>(true),
            restoreToL1: _ => ValueTask.CompletedTask
        );

        var flushTask = queue
            .FlushPreservingPendingAsync(
                async ct =>
                {
                    flushEntered.TrySetResult();
                    await releaseFlush.Task.WaitAsync(ct);
                },
                AbortToken
            )
            .AsTask();

        await flushEntered.Task.WaitAsync(AbortToken);
        var processTask = queue.ProcessAsync(AbortToken);
        await Task.Yield();

        // when — concurrent Dispose/DisposeAsync runs while both callers are actively using _flushGate
        if (useDisposeAsync)
        {
            await queue.DisposeAsync();
        }
        else
        {
            queue.Dispose();
        }

        releaseFlush.TrySetResult();

        // then — neither in-flight caller throws ObjectDisposedException
        var act = async () =>
        {
            await flushTask.WaitAsync(AbortToken);
            await processTask.WaitAsync(AbortToken);
        };
        await act.Should().NotThrowAsync();
    }

    private HybridCacheRecoveryQueue _CreateQueue()
    {
        return new(
            new HybridCacheOptions { EnableAutoRecovery = true, AutoRecoveryMaxRetries = 2 },
            _timeProvider,
            NullLogger.Instance
        );
    }
}
