// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using Headless.Dashboard;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Streaming;

/// <summary>
/// Reading each module's changes from its store: only while a stream is open, once per object and version, and on
/// past a failing store without closing the stream.
/// </summary>
public sealed class ChangeReaderTests : TestBase
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 5, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeChangeStore _store;

    public ChangeReaderTests()
    {
        _store = new FakeChangeStore(_time);
    }

    [Fact]
    public async Task should_read_no_changes_while_no_stream_is_open_and_read_from_the_first_open_to_the_last_close()
    {
        await using var app = await StreamTestHost.StartDiagAsync(_time, _store, AbortToken);
        using var client = app.GetTestClient();

        await FakeClock.AdvanceByAsync(_time, TimeSpan.FromSeconds(10), AbortToken);
        _store.StartCount.Should().Be(0);
        _store.ReadCount.Should().Be(0);

        var first = await SseStream.OpenAsync(client, StreamTestHost.StreamPath("diag.run"), AbortToken);
        await FakeClock.WithinAsync(_store.Started(1), AbortToken);
        await FakeClock.AdvanceUntilAsync(_time, () => _store.ReadCount >= 1, AbortToken);

        // A second stream shares the running reader, and closing the first leaves it running.
        await using var second = await SseStream.OpenAsync(client, StreamTestHost.StreamPath("diag.run"), AbortToken);
        await first.DisposeAsync();
        var readsWithOneStream = _store.ReadCount;
        await FakeClock.AdvanceUntilAsync(_time, () => _store.ReadCount > readsWithOneStream, AbortToken);
        _store.StartCount.Should().Be(1);
        _store.Stopped(1).IsCompleted.Should().BeFalse();

        await second.DisposeAsync();
        await FakeClock.WithinAsync(_store.Stopped(1), AbortToken);
        var readsAtStop = _store.ReadCount;

        await FakeClock.AdvanceByAsync(_time, TimeSpan.FromSeconds(10), AbortToken);
        _store.ReadCount.Should().Be(readsAtStop);
        _store.StartCount.Should().Be(1);
    }

    [Fact]
    public async Task should_tell_modules_a_publish_reaches_a_stream_from_the_first_open_to_the_last_close()
    {
        await using var app = await StreamTestHost.StartDiagAsync(_time, _store, AbortToken);
        using var client = app.GetTestClient();
        var publisher = app.Services.GetRequiredService<IDashboardEventPublisher>();
        DashboardEventPublisher.ReachesNoStream(publisher).Should().BeTrue();

        var first = await SseStream.OpenAsync(client, StreamTestHost.StreamPath("diag.run"), AbortToken);
        await using var second = await SseStream.OpenAsync(client, StreamTestHost.StreamPath("diag.run"), AbortToken);
        DashboardEventPublisher.ReachesNoStream(publisher).Should().BeFalse();

        await FakeClock.WithinAsync(_store.Started(1), AbortToken);
        await first.DisposeAsync();
        DashboardEventPublisher.ReachesNoStream(publisher).Should().BeFalse("the second stream is still open");

        await second.DisposeAsync();
        await FakeClock.WithinAsync(_store.Stopped(1), AbortToken);
        DashboardEventPublisher.ReachesNoStream(publisher).Should().BeTrue();
    }

    [Fact]
    public async Task should_send_one_event_when_the_overlap_window_returns_the_same_object_and_version_twice()
    {
        _store.Script("diag", FakeChangeStore.Change("diag", "run", "r-1", "5"));
        _store.Script(
            "diag",
            FakeChangeStore.Change("diag", "run", "r-1", "5"),
            FakeChangeStore.Change("diag", "run", "r-2", "1")
        );

        await using var app = await StreamTestHost.StartDiagAsync(_time, _store, AbortToken);
        using var client = app.GetTestClient();
        await using var stream = await SseStream.OpenAsync(client, StreamTestHost.StreamPath("diag.run"), AbortToken);
        await stream.NextAsync(AbortToken);

        var first = await FakeClock.AdvanceUntilAsync(_time, stream.NextExceptHeartbeatAsync(AbortToken), AbortToken);
        var second = await FakeClock.AdvanceUntilAsync(_time, stream.NextExceptHeartbeatAsync(AbortToken), AbortToken);

        first.Json.GetProperty("id").GetString().Should().Be("r-1");
        second.Json.GetProperty("id").GetString().Should().Be("r-2");
    }

    [Fact]
    public async Task should_deliver_every_full_page_waiting_in_one_interval_when_the_source_reports_more()
    {
        _store.Script("diag", hasMore: true, FakeChangeStore.Change("diag", "run", "r-1", "1"));
        _store.Script("diag", hasMore: true, FakeChangeStore.Change("diag", "run", "r-2", "1"));
        _store.Script("diag", hasMore: false, FakeChangeStore.Change("diag", "run", "r-3", "1"));

        await using var app = await StreamTestHost.StartDiagAsync(_time, _store, AbortToken);
        using var client = app.GetTestClient();
        await using var stream = await SseStream.OpenAsync(client, StreamTestHost.StreamPath("diag.run"), AbortToken);
        await stream.NextAsync(AbortToken);

        var ids = new List<string?>();

        for (var i = 0; i < 3; i++)
        {
            var change = await FakeClock.AdvanceUntilAsync(
                _time,
                stream.NextExceptHeartbeatAsync(AbortToken),
                AbortToken
            );
            ids.Add(change.Json.GetProperty("id").GetString());
        }

        ids.Should().Equal("r-1", "r-2", "r-3");

        // The three pages were read at one clock time: no change-poll interval passed between them.
        _store.ReadTimes.Take(3).Distinct().Should().ContainSingle();
    }

    [Fact]
    public async Task should_stop_reading_at_the_per_interval_cap_while_the_source_still_reports_more()
    {
        for (var i = 0; i <= ChangeReader.MaxReadsPerTick; i++)
        {
            _store.Script("diag", hasMore: true);
        }

        await using var app = await StreamTestHost.StartDiagAsync(_time, _store, AbortToken);
        using var client = app.GetTestClient();
        await using var stream = await SseStream.OpenAsync(client, StreamTestHost.StreamPath("diag.run"), AbortToken);
        await stream.NextAsync(AbortToken);

        await FakeClock.AdvanceUntilAsync(_time, () => _store.ReadCount > ChangeReader.MaxReadsPerTick, AbortToken);

        var times = _store.ReadTimes;
        times.Take(ChangeReader.MaxReadsPerTick).Distinct().Should().ContainSingle();
        times[ChangeReader.MaxReadsPerTick].Should().BeAfter(times[0]);
    }

    [Fact]
    public async Task should_drop_an_older_version_that_arrives_after_a_newer_one()
    {
        // "10" after "9" is newer: versions that parse as integers compare as integers.
        _store.Script("diag", FakeChangeStore.Change("diag", "run", "r-1", "10"));
        _store.Script(
            "diag",
            FakeChangeStore.Change("diag", "run", "r-1", "9"),
            FakeChangeStore.Change("diag", "run", "r-2", "1")
        );

        await using var app = await StreamTestHost.StartDiagAsync(_time, _store, AbortToken);
        using var client = app.GetTestClient();
        await using var stream = await SseStream.OpenAsync(client, StreamTestHost.StreamPath("diag.run"), AbortToken);
        await stream.NextAsync(AbortToken);

        var first = await FakeClock.AdvanceUntilAsync(_time, stream.NextExceptHeartbeatAsync(AbortToken), AbortToken);
        var second = await FakeClock.AdvanceUntilAsync(_time, stream.NextExceptHeartbeatAsync(AbortToken), AbortToken);

        first.Json.GetProperty("version").GetString().Should().Be("10");
        second.Json.GetProperty("id").GetString().Should().Be("r-2");
    }

    [Fact]
    public async Task should_mark_the_module_stale_back_off_and_keep_the_stream_open_while_its_store_fails()
    {
        _store.Failing = true;

        await using var app = await StreamTestHost.StartDiagAsync(_time, _store, AbortToken);
        using var client = app.GetTestClient();
        await using var stream = await SseStream.OpenAsync(client, StreamTestHost.StreamPath("diag.run"), AbortToken);
        await stream.NextAsync(AbortToken);

        var stale = await FakeClock.AdvanceUntilAsync(_time, stream.NextExceptHeartbeatAsync(AbortToken), AbortToken);
        stale.Type.Should().Be("module.stale");
        stale.Json.GetProperty("module").GetString().Should().Be("diag");
        stale.Json.GetProperty("stale").GetBoolean().Should().BeTrue();

        // Without back-off the tries would be one interval apart; they are two, then four, intervals apart.
        var step = TimeSpan.FromMilliseconds(250);
        await FakeClock.AdvanceUntilAsync(_time, () => _store.FailureTimes.Count >= 3, step, AbortToken);
        var failures = _store.FailureTimes;
        var interval = TimeSpan.FromSeconds(2);
        (failures[1] - failures[0]).Should().BeGreaterThan(interval * 1.5);
        (failures[2] - failures[1]).Should().BeGreaterThan(interval * 3.5);

        // Still open: heartbeats keep coming while the module is stale.
        var heartbeat = await FakeClock.AdvanceUntilAsync(
            _time,
            stream.NextOfTypeAsync("heartbeat", AbortToken),
            step,
            AbortToken
        );
        heartbeat.Type.Should().Be("heartbeat");

        _store.Failing = false;
        var recovered = await FakeClock.AdvanceUntilAsync(_time, _NextFreshAsync(stream), step, AbortToken);
        recovered.Json.GetProperty("module").GetString().Should().Be("diag");
    }

    [Fact]
    public async Task should_tell_needs_you_to_refresh_when_a_read_change_affects_attention()
    {
        await using var app = await StreamTestHost.StartDiagAsync(_time, _store, AbortToken);
        using var client = app.GetTestClient();
        await using var stream = await SseStream.OpenAsync(client, StreamTestHost.StreamPath("diag.run"), AbortToken);
        await stream.NextAsync(AbortToken);
        await FakeClock.WithinAsync(_store.Started(1), AbortToken);

        _store.Write("diag", "run", "r-1", affectsAttention: true);

        var change = await FakeClock.AdvanceUntilAsync(_time, stream.NextExceptHeartbeatAsync(AbortToken), AbortToken);
        var attention = await FakeClock.AdvanceUntilAsync(
            _time,
            stream.NextExceptHeartbeatAsync(AbortToken),
            AbortToken
        );

        change.Type.Should().Be("change");
        attention.Type.Should().Be("attention.changed");
        attention.Json.GetProperty("module").GetString().Should().Be("diag");
    }

    [Fact]
    public async Task should_reset_a_reconnect_from_before_the_readers_stopped_and_then_send_the_change_made_meanwhile()
    {
        // The store re-reads a few sequences behind the start cursor, as a real store's overlap window does.
        _store.Overlap = 5;

        await using var app = await StreamTestHost.StartDiagAsync(_time, _store, AbortToken);
        using var client = app.GetTestClient();

        string lastSeen;
        await using (var first = await SseStream.OpenAsync(client, StreamTestHost.StreamPath("diag.run"), AbortToken))
        {
            await first.NextAsync(AbortToken);
            await FakeClock.WithinAsync(_store.Started(1), AbortToken);
            _store.Write("diag", "run", "r-1");

            var seen = await FakeClock.AdvanceUntilAsync(_time, first.NextExceptHeartbeatAsync(AbortToken), AbortToken);
            seen.Json.GetProperty("version").GetString().Should().Be("1");
            lastSeen = seen.Id!;
        }

        await FakeClock.WithinAsync(_store.Stopped(1), AbortToken);
        _store.Write("diag", "run", "r-1");

        await using var reconnected = await SseStream.OpenAsync(
            client,
            StreamTestHost.StreamPath("diag.run"),
            AbortToken,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Last-Event-ID"] = lastSeen }
        );

        (await reconnected.NextAsync(AbortToken))!.Type.Should().Be("subscribed");
        (await reconnected.NextAsync(AbortToken))!.Type.Should().Be("reset");

        var change = await FakeClock.AdvanceUntilAsync(
            _time,
            reconnected.NextExceptHeartbeatAsync(AbortToken),
            AbortToken
        );
        change.Json.GetProperty("id").GetString().Should().Be("r-1");
        change.Json.GetProperty("version").GetString().Should().Be("2");
    }

    [Fact]
    public async Task should_ignore_stale_report_from_a_stopped_reader_after_a_replacement_reader_starts()
    {
        var buffer = new EventRingBuffer();
        using var publisher = new DashboardEventPublisher(buffer, _time);

        using var failingLogger = new BlockingLogger();
        var failingSource = new ScriptedChangeSource
        {
            Start = _ => Task.FromException<string>(new InvalidOperationException("store down")),
        };

        var oldReader = new ChangeReader(
            "diag",
            failingSource,
            publisher,
            TimeSpan.FromSeconds(2),
            _time,
            failingLogger
        );
        await failingLogger.Entered.WaitAsync(AbortToken);

        oldReader.Dispose();

        var replacementStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var healthySource = new ScriptedChangeSource
        {
            Start = _ =>
            {
                replacementStarted.TrySetResult();
                return Task.FromResult("0");
            },
        };

        using var replacementReader = new ChangeReader(
            "diag",
            healthySource,
            publisher,
            TimeSpan.FromSeconds(2),
            _time,
            NullLogger.Instance
        );
        await replacementStarted.Task.WaitAsync(AbortToken);

        failingLogger.Release();
        await _LoopOf(oldReader).WaitAsync(AbortToken);

        publisher.IsStale("diag").Should().BeFalse();
        publisher.Health().Modules.Should().BeEmpty();
    }

    [Fact]
    public async Task should_ignore_unavailable_sources_reported_by_a_stopped_reader_after_dispose()
    {
        var buffer = new EventRingBuffer();
        using var publisher = new DashboardEventPublisher(buffer, _time);

        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReadReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readCalls = 0;

        var source = new ScriptedChangeSource
        {
            Start = _ => Task.FromResult("0"),
            Read = (_, _) =>
            {
                if (Interlocked.Increment(ref readCalls) == 1)
                {
                    return Task.FromResult(
                        new DashboardChangeBatch
                        {
                            Changes = new BlockingChangeList(paused, release),
                            Cursor = "1",
                            UnavailableSources = ["store-2"],
                            HasMore = true,
                        }
                    );
                }

                secondReadReached.TrySetResult();
                return Task.FromCanceled<DashboardChangeBatch>(new CancellationToken(canceled: true));
            },
        };

        var oldReader = new ChangeReader(
            "diag",
            source,
            publisher,
            TimeSpan.FromSeconds(2),
            _time,
            NullLogger.Instance
        );
        var advancing = _AdvanceOffThisThread(paused.Task);
        await FakeClock.WithinAsync(paused.Task, AbortToken);

        oldReader.Dispose();
        release.TrySetResult();
        await advancing;

        await secondReadReached.Task.WaitAsync(AbortToken);
        await _LoopOf(oldReader).WaitAsync(AbortToken);

        publisher.Health().Modules.Should().BeEmpty();
    }

    [Fact]
    public async Task should_ignore_recovery_report_from_a_stopped_reader_while_replacement_reader_is_failing()
    {
        var buffer = new EventRingBuffer();
        using var publisher = new DashboardEventPublisher(buffer, _time);

        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;

        var oldSource = new ScriptedChangeSource
        {
            Start = _ => Task.FromResult("0"),
            Read = (_, _) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    return Task.FromException<DashboardChangeBatch>(new InvalidOperationException("transient"));
                }

                return Task.FromResult(
                    new DashboardChangeBatch { Changes = new BlockingChangeList(paused, release), Cursor = "1" }
                );
            },
        };

        var oldReader = new ChangeReader(
            "diag",
            oldSource,
            publisher,
            TimeSpan.FromSeconds(2),
            _time,
            NullLogger.Instance
        );
        await FakeClock.AdvanceUntilAsync(_time, () => publisher.IsStale("diag"), AbortToken);
        var advancing = _AdvanceOffThisThread(paused.Task);
        await FakeClock.WithinAsync(paused.Task, AbortToken);

        oldReader.Dispose();

        var failingReplacement = new ScriptedChangeSource
        {
            Start = _ => Task.FromException<string>(new InvalidOperationException("still down")),
        };

        using var replacementReader = new ChangeReader(
            "diag",
            failingReplacement,
            publisher,
            TimeSpan.FromSeconds(2),
            _time,
            NullLogger.Instance
        );
        await FakeClock.AdvanceUntilAsync(_time, () => publisher.IsStale("diag"), AbortToken);

        release.TrySetResult();
        await advancing;
        await _LoopOf(oldReader).WaitAsync(AbortToken);

        publisher.IsStale("diag").Should().BeTrue();
    }

    [Fact]
    public async Task should_not_leave_an_unobserved_fault_when_a_store_error_coincides_with_dispose()
    {
        var abandoned = new InvalidOperationException("store fault during close");
        var control = new InvalidOperationException("control");
        var unobserved = new ConcurrentQueue<Exception>();

        void collect(object? _, UnobservedTaskExceptionEventArgs e)
        {
            foreach (var exception in e.Exception.InnerExceptions)
            {
                unobserved.Enqueue(exception);
            }
        }

        TaskScheduler.UnobservedTaskException += collect;

        try
        {
            await Task.Run(() => _DisposeDuringStoreFaultAsync(abandoned), AbortToken);

            await Task.Run(
                () =>
                {
                    _ = Task.FromException(control);
                },
                AbortToken
            );

            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= collect;
        }

        unobserved.Should().Contain(control).And.NotContain(abandoned);
    }

    private async Task _DisposeDuringStoreFaultAsync(Exception fault)
    {
        var buffer = new EventRingBuffer();
        using var publisher = new DashboardEventPublisher(buffer, _time);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingStart = new TaskCompletionSource<string>();

        var source = new ScriptedChangeSource
        {
            Start = ct =>
            {
                _ = ct.Register(() => cancelled.TrySetResult());
                started.TrySetResult();
                return pendingStart.Task;
            },
        };

        var reader = new ChangeReader("diag", source, publisher, TimeSpan.FromSeconds(2), _time, NullLogger.Instance);
        await started.Task.WaitAsync(AbortToken);

        reader.Dispose();
        await cancelled.Task.WaitAsync(AbortToken);

        // Synchronous continuation runs _RunAsync to completion before SetException returns.
        pendingStart.SetException(fault);
    }

    // The clock runs the reader's loop inline, so a read that blocks the loop would also block a test that advances it.
    private Task _AdvanceOffThisThread(Task reached)
    {
        return Task.Run(() => FakeClock.AdvanceUntilAsync(_time, () => reached.IsCompleted, AbortToken), AbortToken);
    }

    private static Task _LoopOf(ChangeReader reader)
    {
        return (Task)
            typeof(ChangeReader).GetField("_loop", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(reader)!;
    }

    // The module's stale state can arrive twice, from the stream's opening snapshot and from the ring.
    private static async Task<SseEvent> _NextFreshAsync(SseStream stream)
    {
        while (true)
        {
            var next = await stream.NextOfTypeAsync("module.stale", AbortToken);

            if (!next.Json.GetProperty("stale").GetBoolean())
            {
                return next;
            }
        }
    }

    private sealed class ScriptedChangeSource : IDashboardChangeSource
    {
        public Func<CancellationToken, Task<string>> Start { get; init; } = _ => Task.FromResult("0");

        public Func<string, CancellationToken, Task<DashboardChangeBatch>> Read { get; init; } =
            (cursor, _) => Task.FromResult(new DashboardChangeBatch { Changes = [], Cursor = cursor });

        public Task<string> GetStartCursorAsync(CancellationToken cancellationToken) => Start(cancellationToken);

        public Task<DashboardChangeBatch> ReadChangesAsync(string cursor, CancellationToken cancellationToken) =>
            Read(cursor, cancellationToken);
    }

    private sealed class BlockingLogger : ILogger, IDisposable
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _release = new();

        public Task Entered => _entered.Task;

        public void Release() => _release.Set();

        public void Dispose() => _release.Dispose();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            _entered.TrySetResult();
            _release.Wait();
        }
    }

    private sealed class BlockingChangeList(TaskCompletionSource paused, TaskCompletionSource release)
        : IReadOnlyList<DashboardChange>
    {
        public int Count => 0;

        public DashboardChange this[int index] => throw new ArgumentOutOfRangeException(nameof(index));

        public IEnumerator<DashboardChange> GetEnumerator()
        {
            paused.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            yield break;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
