// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Threading.Channels;
using Headless.Messaging.Transport;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;

namespace Tests.Transport;

/// <summary>
/// The supervisor keeps a reply channel open for the listener's whole life: it hands out the address a pass reports
/// ready, withdraws it when the pass ends, backs off before the next pass, and stops the pass when the listener closes.
/// </summary>
public sealed class ReplyListenerSupervisorTests : TestBase
{
    private const string _Address = "headless.reply.0f8fad5bd9cb469fa16570867728950e";
    private static readonly TimeSpan _Wait = TimeSpan.FromSeconds(10);

    private readonly FakeReplyListener _listener = new();
    private readonly TimerSignalingFakeTimeProvider _clock = new();
    private readonly RecordingLoggerProvider _logs = new();
    private readonly ScriptedPasses _passes = new();
    private readonly ReplyListenerSupervisor _supervisor;

    public ReplyListenerSupervisorTests()
    {
        // The minimum jitter pins every delay to the low edge of its band: 1s, then 1.5s, 3s, ...
        _supervisor = new ReplyListenerSupervisor(
            "Test",
            _listener,
            _passes.ServeOnceAsync,
            _logs.CreateLogger<ReplyListenerSupervisor>(),
            backoffClock: _clock,
            jitter: new MinimumRandom()
        );
    }

    [Fact]
    public async Task should_reopen_on_the_system_clock_when_no_backoff_clock_is_given()
    {
        // given — built the way the providers build it: no clock, so no faked app clock can reach the backoff
        var passes = new ScriptedPasses();
        await using var supervisor = new ReplyListenerSupervisor(
            "Test",
            _listener,
            passes.ServeOnceAsync,
            _logs.CreateLogger<ReplyListenerSupervisor>(),
            jitter: new MinimumRandom()
        );
        supervisor.Start();
        var first = await passes.NextAsync();

        // when — the pass fails, and nothing advances any clock
        first.Outcome.SetException(new InvalidOperationException("broker unreachable"));

        // then — the backoff waits real time and the next pass starts on its own
        await passes.NextAsync().WaitAsync(_Wait, AbortToken);
        passes.Started.Should().Be(2);
    }

    [Fact]
    public async Task should_hand_out_the_address_once_the_pass_is_ready()
    {
        // given
        _supervisor.Start();
        var pass = await _passes.NextAsync();
        var wait = _supervisor.WaitForAddressAsync(AbortToken).AsTask();
        wait.IsCompleted.Should().BeFalse();

        // when
        _supervisor.Ready(_Address);

        // then
        (await wait.WaitAsync(_Wait, AbortToken)).Should().Be(_Address);
        _logs.Entries.Select(e => e.EventId.Name).Should().Equal("ReplyListenerReady");

        await _supervisor.DisposeAsync();
        pass.Released.Task.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public void should_reject_a_null_address_or_liveness_check_when_a_pass_reports_ready()
    {
        // A public building block for outside transports: a null slips past the compiler from a nullable-oblivious
        // caller, and handing out a null address would fail every later reply far from the bug.
        var nullAddress = () => _supervisor.Ready(null!, static () => true);
        var nullLiveness = () => _supervisor.Ready(_Address, null!);
        var nullAddressOnly = () => _supervisor.Ready(null!);

        nullAddress.Should().Throw<ArgumentNullException>();
        nullLiveness.Should().Throw<ArgumentNullException>();
        nullAddressOnly.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task should_withdraw_the_address_and_back_off_before_the_next_pass_when_the_channel_is_lost()
    {
        // given
        _supervisor.Start();
        var first = await _passes.NextAsync();
        _supervisor.Ready(_Address);

        // when
        first.Outcome.SetResult("the subscription ended");

        // then — the next pass waits exactly the backoff
        var delay = await _clock.WaitForTimerAsync(AbortToken);
        delay.Should().Be(TimeSpan.FromSeconds(1));
        _supervisor.WaitForAddressAsync(AbortToken).IsCompleted.Should().BeFalse();

        _clock.Advance(delay - TimeSpan.FromTicks(1));
        _passes.Started.Should().Be(1);
        _clock.Advance(TimeSpan.FromTicks(1));
        await _passes.NextAsync();

        var lost = _logs.Entries.Single(e =>
            string.Equals(e.EventId.Name, "ReplyListenerLost", StringComparison.Ordinal)
        );
        lost.Level.Should().Be(LogLevel.Warning);
        lost["Transport"].Should().Be("Test");
        lost["ReplyAddress"].Should().Be(_Address);
        lost["Reason"].Should().Be("the subscription ended");
        lost["RetryDelay"].Should().Be(TimeSpan.FromSeconds(1));

        await _supervisor.DisposeAsync();
    }

    [Fact]
    public async Task should_not_reset_backoff_or_log_ready_when_conditional_ready_is_not_live()
    {
        // given — first pass fails so backoff advances past the 1s initial delay
        _supervisor.Start();
        var first = await _passes.NextAsync();
        first.Outcome.SetException(new InvalidOperationException("broker unreachable"));
        var firstDelay = await _clock.WaitForTimerAsync(AbortToken);
        firstDelay.Should().Be(TimeSpan.FromSeconds(1));
        _clock.Advance(firstDelay);

        // when — second pass calls Ready(address, isLive: false) and exits because the connection already dropped
        var second = await _passes.NextAsync();
        _supervisor.Ready(_Address, static () => false);
        second.Outcome.SetResult("connection dropped before ready");

        var secondDelay = await _clock.WaitForTimerAsync(AbortToken);

        // then — address was withheld, backoff did not reset, Ready was never logged, and Lost has no ready address
        _supervisor.WaitForAddressAsync(AbortToken).IsCompleted.Should().BeFalse();
        secondDelay.Should().BeGreaterThan(firstDelay, "a pass that was never live must not reset reconnect backoff");
        _logs
            .Entries.Should()
            .NotContain(e => string.Equals(e.EventId.Name, "ReplyListenerReady", StringComparison.Ordinal));
        var lost = _logs.Entries.Single(e =>
            string.Equals(e.EventId.Name, "ReplyListenerLost", StringComparison.Ordinal)
        );
        lost["ReplyAddress"].Should().BeNull();

        await _supervisor.DisposeAsync();
    }

    [Fact]
    public async Task should_double_the_delay_across_failed_passes_and_restart_it_once_a_pass_is_ready()
    {
        // given
        _supervisor.Start();
        var delays = new List<TimeSpan>();

        // when — two passes fail before ready, then one is ready and is lost
        foreach (var ready in new[] { false, false, true })
        {
            var pass = await _passes.NextAsync();
            if (ready)
            {
                _supervisor.Ready(_Address);
                pass.Outcome.SetResult("the subscription ended");
            }
            else
            {
                pass.Outcome.SetException(new InvalidOperationException("broker unreachable"));
            }

            var delay = await _clock.WaitForTimerAsync(AbortToken);
            delays.Add(delay);
            _clock.Advance(delay);
        }

        await _passes.NextAsync();

        // then
        delays.Should().Equal(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(1));

        var failures = _logs
            .Entries.Where(e => string.Equals(e.EventId.Name, "ReplyListenerFailed", StringComparison.Ordinal))
            .ToList();
        failures.Should().HaveCount(2);
        failures.Should().AllSatisfy(e => e.Exception.Should().BeOfType<InvalidOperationException>());
        failures.Select(e => e["RetryDelay"]).Should().Equal(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1.5));

        await _supervisor.DisposeAsync();
    }

    [Fact]
    public async Task should_stop_the_pass_and_fail_waiting_callers_when_disposed()
    {
        // given
        _supervisor.Start();
        var pass = await _passes.NextAsync();
        var wait = _supervisor.WaitForAddressAsync(AbortToken).AsTask();

        // when
        await _supervisor.DisposeAsync();

        // then — the pass released its broker objects before the close returned, and nothing reports a loss
        pass.ClosingToken.IsCancellationRequested.Should().BeTrue();
        pass.Released.Task.IsCompleted.Should().BeTrue();
        _supervisor.IsClosed.Should().BeTrue();
        _supervisor.ClosingToken.IsCancellationRequested.Should().BeTrue();
        _logs.Entries.Should().BeEmpty();

        (await wait.Awaiting(t => t).Should().ThrowAsync<ObjectDisposedException>())
            .Which.ObjectName.Should()
            .Be(nameof(FakeReplyListener));
        (
            await _supervisor
                .Awaiting(s => s.WaitForAddressAsync(AbortToken))
                .Should()
                .ThrowAsync<ObjectDisposedException>()
        )
            .Which.ObjectName.Should()
            .Be(typeof(FakeReplyListener).FullName);
    }

    [Fact]
    public async Task should_stop_during_the_backoff_when_disposed()
    {
        // given
        _supervisor.Start();
        var pass = await _passes.NextAsync();
        pass.Outcome.SetException(new InvalidOperationException("broker unreachable"));
        await _clock.WaitForTimerAsync(AbortToken);

        // when
        await _supervisor.DisposeAsync().AsTask().WaitAsync(_Wait, AbortToken);

        // then
        _passes.Started.Should().Be(1);
    }

    [Fact]
    public async Task should_return_from_every_concurrent_close_only_after_the_pass_released()
    {
        // given
        _supervisor.Start();
        var pass = await _passes.NextAsync();
        pass.HoldRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // when
        var first = _supervisor.DisposeAsync().AsTask();
        var second = _supervisor.DisposeAsync().AsTask();
        await pass.ReleaseStarted.Task.WaitAsync(_Wait, AbortToken);

        // then
        first.IsCompleted.Should().BeFalse();
        second.IsCompleted.Should().BeFalse();

        pass.HoldRelease.SetResult();
        await Task.WhenAll(first, second).WaitAsync(_Wait, AbortToken);
        pass.Released.Task.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task should_close_a_supervisor_that_never_started()
    {
        // when
        await _supervisor.DisposeAsync();

        // then
        _passes.Started.Should().Be(0);
        await _supervisor
            .Awaiting(s => s.WaitForAddressAsync(AbortToken))
            .Should()
            .ThrowAsync<ObjectDisposedException>();
    }

    /// <summary>A serve-once callback whose passes the test ends by hand.</summary>
    private sealed class ScriptedPasses
    {
        private readonly Channel<Pass> _started = Channel.CreateUnbounded<Pass>();
        private int _count;

        public int Started => Volatile.Read(ref _count);

        public async Task<string> ServeOnceAsync(CancellationToken closingToken)
        {
            var pass = new Pass(closingToken);
            Interlocked.Increment(ref _count);
            _started.Writer.TryWrite(pass);

            try
            {
                return await pass.Outcome.Task.WaitAsync(closingToken);
            }
            finally
            {
                // Stands in for unsubscribing or closing the connection.
                pass.ReleaseStarted.TrySetResult();
                if (pass.HoldRelease is not null)
                {
                    await pass.HoldRelease.Task.Bounded();
                }

                pass.Released.TrySetResult();
            }
        }

        public async Task<Pass> NextAsync()
        {
            return await _started.Reader.ReadAsync(AbortToken).AsTask().WaitAsync(_Wait, AbortToken);
        }
    }

    private sealed class Pass(CancellationToken closingToken)
    {
        public CancellationToken ClosingToken { get; } = closingToken;

        public TaskCompletionSource<string> Outcome { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource? HoldRelease { get; set; }
    }

    private sealed class MinimumRandom : Random
    {
        public override int Next(int minValue, int maxValue)
        {
            return minValue;
        }
    }

    private sealed class FakeReplyListener : IReplyListener
    {
        public ValueTask<string> WaitForAddressAsync(CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }
}
