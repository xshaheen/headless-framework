// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Threading.Channels;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;
using Tests.Fakes;

namespace Tests;

public sealed class ConnectionMonitorTests : TestBase
{
    private const int _CommandTimeoutSeconds = 7;
    private readonly TimerSignalingFakeTimeProvider _timeProvider = new();

    [Fact]
    public async Task should_start_monitoring_and_probe_the_connection_when_a_monitoring_handle_is_registered()
    {
        // given
        var (connection, fake) = _CreateConnection();
        await using var _ = connection;

        // when (registering a handle moves Idle -> Active and starts the worker)
        using var handle = connection.GetConnectionMonitoringHandle();

        // then (the active worker runs the monitoring probe against the connection)
        await fake.FirstProbe.Bounded();
        fake.ExecuteNonQueryCount.Should().BePositive();
        handle.ConnectionLostToken.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task should_return_an_already_cancelled_handle_when_the_connection_is_already_closed()
    {
        // given
        await using var fake = new FakeDbConnection();
        fake.SetState(ConnectionState.Closed);
        await using var connection = new TestDatabaseConnection(fake, _timeProvider, _CommandTimeoutSeconds);

        // when
        using var handle = connection.GetConnectionMonitoringHandle();

        // then
        handle.ConnectionLostToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task should_cancel_every_registered_handle_when_the_connection_transitions_open_to_closed()
    {
        // given
        var (connection, fake) = _CreateConnection();
        await using var _ = connection;

        using var handleA = connection.GetConnectionMonitoringHandle();
        using var handleB = connection.GetConnectionMonitoringHandle();
        using var handleC = connection.GetConnectionMonitoringHandle();

        handleA.ConnectionLostToken.IsCancellationRequested.Should().BeFalse();

        // when (the connection dies)
        fake.SetState(ConnectionState.Closed);

        // then (every outstanding handle's token is cancelled — the cancel runs on background tasks)
        await _WhenCancelled(handleA.ConnectionLostToken).Bounded();
        await _WhenCancelled(handleB.ConnectionLostToken).Bounded();
        await _WhenCancelled(handleC.ConnectionLostToken).Bounded();

        handleA.ConnectionLostToken.IsCancellationRequested.Should().BeTrue();
        handleB.ConnectionLostToken.IsCancellationRequested.Should().BeTrue();
        handleC.ConnectionLostToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task should_run_a_keepalive_probe_at_the_configured_cadence()
    {
        // given
        var (connection, fake) = _CreateConnection();
        await using var _ = connection;

        var cadence = TimeSpan.FromSeconds(30);
        connection.SetKeepaliveCadence(cadence);

        // then (the worker is now asleep on the keepalive delay; no probe yet)
        await _timeProvider.WaitForTimerAsync(dueTime => dueTime == cadence, AbortToken);
        fake.ExecuteNonQueryCount.Should().Be(0);

        // when (the cadence elapses). The advance happens only after the worker armed its delay: an advance that lands
        // before that fires nothing.
        _timeProvider.Advance(cadence);
        await fake.FirstProbe.Bounded();

        // then (a keepalive probe runs)
        fake.ExecuteNonQueryCount.Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task should_apply_a_bounded_command_timeout_to_the_monitoring_probe()
    {
        // given (capture the command timeout the monitor sets on its probe)
        var (connection, fake) = _CreateConnection();
        await using var _ = connection;

        var observedTimeout = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.ExecuteNonQueryHandler = (command, _) =>
        {
            observedTimeout.TrySetResult(command.CommandTimeout);

            return Task.FromResult(0);
        };

        // when (registering a handle drives the monitoring probe)
        using var handle = connection.GetConnectionMonitoringHandle();

        // then (the probe carries the configured bounded timeout so a silent half-open connection cannot hang it)
        var timeout = await observedTimeout.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        timeout.Should().Be(_CommandTimeoutSeconds);
    }

    [Fact]
    public async Task should_unsubscribe_and_stop_the_worker_without_throwing_when_disposed()
    {
        // given
        var (connection, fake) = _CreateConnection();
        using var handle = connection.GetConnectionMonitoringHandle();
        await fake.FirstProbe.Bounded();

        // when (DisposeAsync awaits the worker task, so no probe is in flight once it returns)
        await connection.DisposeAsync();
        var countAfterDispose = fake.ExecuteNonQueryCount;

        // then (no new probes run after dispose; a subsequent state change does not re-cancel/throw)
        fake.ExecuteNonQueryCount.Should().Be(countAfterDispose);

        var act = () => fake.SetState(ConnectionState.Closed);
        act.Should().NotThrow();
    }

    [Fact]
    public async Task should_end_the_idle_wait_without_cancelling_a_command_when_an_acquirer_needs_the_connection()
    {
        // given (the monitor is in its idle wait and holds the connection lock until that wait is cancelled)
        var (connection, fake) = _CreateConnection();
        await using var _ = connection;

        var waitEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.WaitWhileIdleHandler = cancellationToken =>
        {
            waitEntered.TrySetResult();

            return Task.Delay(Timeout.Infinite, cancellationToken);
        };

        using var handle = connection.GetConnectionMonitoringHandle();
        await waitEntered.Task.Bounded();

        // when
        using var releaser = await connection
            .ConnectionMonitor.AcquireConnectionLockAsync(AbortToken)
            .AsTask()
            .Bounded();

        // then (no query was in flight to cancel: a server ignores a cancel request that arrives before the command
        // starts, which would leave this acquirer waiting for the driver to break the connection)
        releaser.Should().NotBeNull();
        fake.ExecuteNonQueryCount.Should().Be(0);
        handle.ConnectionLostToken.IsCancellationRequested.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_not_dispose_the_interrupt_source_when_it_interrupts_the_worker(bool isStop)
    {
        // given (a registration that races the cancellation and disposal of its source is silently dropped, so the worker
        // would sleep through the interrupt and the release behind it would stall for a full idle wait)
        var (connection, _) = _CreateConnection();
        await using var __ = connection;

        var waitToken = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.WaitWhileIdleHandler = cancellationToken =>
        {
            waitToken.TrySetResult(cancellationToken);

            return Task.Delay(Timeout.Infinite, cancellationToken);
        };

        using var handle = connection.GetConnectionMonitoringHandle();
        var token = await waitToken.Task.Bounded();

        // when
        if (isStop)
        {
            await connection.ConnectionMonitor.StopAsync().AsTask().Bounded();
        }
        else
        {
            using var releaser = await connection
                .ConnectionMonitor.AcquireConnectionLockAsync(AbortToken)
                .AsTask()
                .Bounded();
        }

        // then (a disposed source throws when its wait handle is read)
        token.IsCancellationRequested.Should().BeTrue();
        await _DrainUntilAsync(() => _IsSourceDisposed(token), iterations: 500);
        _IsSourceDisposed(token).Should().BeFalse();
    }

    [Fact]
    public async Task should_not_pass_a_cancellable_token_to_the_monitoring_probe()
    {
        // given
        var (connection, fake) = _CreateConnection();
        await using var _ = connection;

        var canBeCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.ExecuteNonQueryHandler = (_, cancellationToken) =>
        {
            canBeCancelled.TrySetResult(cancellationToken.CanBeCanceled);

            return Task.FromResult(0);
        };

        // when
        using var handle = connection.GetConnectionMonitoringHandle();

        // then
        (await canBeCancelled.Task.Bounded()).Should().BeFalse();
    }

    [Fact]
    public async Task should_not_prepare_the_monitoring_probe()
    {
        // given (a provider that prepares its commands. Npgsql bounds preparation by the connection's command timeout,
        // which can be unlimited, so a prepared probe on a silently dead connection could hold the lock forever)
        var (connection, fake) = _CreateConnection();
        await using var _ = connection;

        var isPrepared = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.ExecuteNonQueryHandler = (command, _) =>
        {
            isPrepared.TrySetResult(command.IsPrepared);

            return Task.FromResult(0);
        };

        // when
        using var handle = connection.GetConnectionMonitoringHandle();

        // then
        (await isPrepared.Task.Bounded()).Should().BeFalse();
    }

    [Fact]
    public async Task should_not_cancel_token_on_non_terminal_command_failure_when_keepalive_probe()
    {
        // given
        var (connection, fake) = _CreateConnection();
        await using var _ = connection;

        // register handle to get connection lost token
        using var handle = connection.GetConnectionMonitoringHandle();

        var cadence = TimeSpan.FromSeconds(30);
        connection.SetKeepaliveCadence(cadence);

        // simulate command failure
        var probeFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.ExecuteNonQueryHandler = (_, _) =>
        {
            probeFailed.TrySetResult();

            throw new InvalidOperationException("Non-terminal database error");
        };

        // when (advancing past cadence)
        _timeProvider.Advance(cadence);

        // then (probe ran and failed, but since connection state remains Open, token is NOT cancelled)
        await probeFailed.Task.Bounded();
        handle.ConnectionLostToken.IsCancellationRequested.Should().BeFalse();

        // when (terminal loss occurs and connection state is set to Closed)
        fake.SetState(ConnectionState.Closed);

        // then (the token is cancelled)
        await _WhenCancelled(handle.ConnectionLostToken).Bounded();
        handle.ConnectionLostToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task should_not_fire_a_handle_registered_after_reactivation_when_the_monitor_is_cleanly_stopped()
    {
        // Regression for #403: the contested worker-start race (Active flip at _StartMonitorWorkerIfNeededNoLock vs. the
        // worker continuation actually running). Drives the AutoStopped -> reactivate -> register-handle -> StopAsync
        // interleaving and asserts the registered handle's token is NOT fired. A clean StopAsync is proper disposal, not
        // connection loss: the only path that may fire ConnectionLostToken is a real Open -> closed state change (proven
        // by the sibling _on_connection_loss test below), so there is no firing obligation to strand here.

        // given (Idle)
        var (connection, fake) = _CreateConnection();
        await using var _ = connection;

        // when (Idle -> AutoStopped on connection loss, then AutoStopped -> Idle on reactivation)
        fake.SetState(ConnectionState.Closed);
        fake.SetState(ConnectionState.Open);

        // register a handle in the reactivated window: Idle -> Active, starting the worker
        using var handle = connection.GetConnectionMonitoringHandle();
        handle.ConnectionLostToken.IsCancellationRequested.Should().BeFalse();

        // close the worker-start window deterministically: wait until the worker has actually issued a probe
        await fake.FirstProbe.Bounded();

        // a clean stop tears down registrations without cancelling them (isCancel: false)
        await connection.ConnectionMonitor.StopAsync();

        // then (the token never fired — clean stop is not a connection loss; give any racing cancel a chance to surface)
        await _DrainUntilAsync(() => false, iterations: 50);
        handle.ConnectionLostToken.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task should_fire_a_handle_registered_after_reactivation_when_the_connection_is_actually_lost()
    {
        // Sibling to the clean-stop regression above: the same AutoStopped -> reactivate -> register-handle window, but
        // here the connection is genuinely lost (Open -> closed) instead of cleanly stopped. This proves the reactivated
        // worker still wires the handle to the real connection-loss path, so a handle from that window is never stranded.

        // given (Idle)
        var (connection, fake) = _CreateConnection();
        await using var _ = connection;

        // when (Idle -> AutoStopped -> Idle reactivation, then register in the reactivated window: Idle -> Active)
        fake.SetState(ConnectionState.Closed);
        fake.SetState(ConnectionState.Open);

        using var handle = connection.GetConnectionMonitoringHandle();
        await fake.FirstProbe.Bounded();
        handle.ConnectionLostToken.IsCancellationRequested.Should().BeFalse();

        // the connection actually dies
        fake.SetState(ConnectionState.Closed);

        // then (the handle's token is cancelled — the reactivated worker honored the real connection-loss path)
        await _WhenCancelled(handle.ConnectionLostToken).Bounded();
        handle.ConnectionLostToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task should_handle_keepalive_cadence_above_timer_max_without_faulting_on_stop()
    {
        // given — 50 days exceeds Timer.MaxSupportedTimeout (~49.71 days)
        var (connection, fake) = _CreateConnection();
        await using var _ = connection;
        var cadence = TimeSpan.FromDays(50);

        // when
        connection.SetKeepaliveCadence(cadence);

        try
        {
            await _timeProvider.WaitForTimerAsync(_ => true, AbortToken).WaitAsync(TimeSpan.FromSeconds(1), AbortToken);
        }
        catch (TimeoutException)
        {
            // Worker faulted before arming a timer; StopAsync below will surface the worker exception.
        }

        // then — StopAsync drains the worker without rethrowing ArgumentOutOfRangeException
        var act = async () => await connection.ConnectionMonitor.StopAsync();
        await act.Should().NotThrowAsync();
        fake.ExecuteNonQueryCount.Should().Be(0);
    }

    [Fact]
    public async Task should_honor_caller_cancellation_while_waiting_for_connection_lock_during_stalled_probe()
    {
        // given — stall the monitoring probe while it holds _connectionLock
        var (connection, fake) = _CreateConnection();
        await using var _ = connection;
        var probeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.ExecuteNonQueryHandler = async (_, _) =>
        {
            await probeGate.Task.ConfigureAwait(false);
            return 0;
        };

        using var handle = connection.GetConnectionMonitoringHandle();
        await fake.FirstProbe.Bounded();

        using var command = connection.CreateCommand();
        command.SetCommandText("SELECT 1");
        using var cts = new CancellationTokenSource();

        try
        {
            // when — start a command that must wait on _connectionLock, then cancel caller token
            var executeTask = command.ExecuteNonQueryAsync(cts.Token).AsTask();
            await cts.CancelAsync();

            // then — command must cancel immediately while the probe is still stalled
            var act = async () => await executeTask.WaitAsync(TimeSpan.FromSeconds(1), AbortToken);
            await act.Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            probeGate.TrySetResult();
        }
    }

    [Fact]
    public async Task should_apply_configured_command_timeout_to_created_commands_and_set_timeout()
    {
        // given — configured timeout is 7s, while the underlying driver defaults CommandTimeout to 0 (unbounded)
        var (connection, fake) = _CreateConnection();
        await using var _ = connection;

        var observedTimeouts = new List<int>();
        fake.ExecuteNonQueryHandler = (cmd, _) =>
        {
            observedTimeouts.Add(cmd.CommandTimeout);
            return Task.FromResult(0);
        };

        // when — CreateCommand() without SetTimeout, then SetTimeout(Zero), SetTimeout(5s), SetTimeout(Infinite)
        using var defaultCmd = connection.CreateCommand();
        defaultCmd.SetCommandText("SELECT 1");
        await defaultCmd.ExecuteNonQueryAsync(AbortToken);

        using var tryCmd = connection.CreateCommand();
        tryCmd.SetCommandText("SELECT 1");
        tryCmd.SetTimeout(TimeSpan.Zero);
        await tryCmd.ExecuteNonQueryAsync(AbortToken);

        using var boundedCmd = connection.CreateCommand();
        boundedCmd.SetCommandText("SELECT 1");
        boundedCmd.SetTimeout(TimeSpan.FromSeconds(5));
        await boundedCmd.ExecuteNonQueryAsync(AbortToken);

        using var infiniteCmd = connection.CreateCommand();
        infiniteCmd.SetCommandText("SELECT 1");
        infiniteCmd.SetTimeout(Timeout.InfiniteTimeSpan);
        await infiniteCmd.ExecuteNonQueryAsync(AbortToken);

        // then
        observedTimeouts.Should().Equal(_CommandTimeoutSeconds, _CommandTimeoutSeconds, 5 + _CommandTimeoutSeconds, 0);
    }

    private (TestDatabaseConnection Connection, FakeDbConnection Fake) _CreateConnection()
    {
        var fake = new FakeDbConnection();
        var connection = new TestDatabaseConnection(fake, _timeProvider, _CommandTimeoutSeconds);

        return (connection, fake);
    }

    private static bool _IsSourceDisposed(CancellationToken token)
    {
        try
        {
            _ = token.WaitHandle;

            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    /// <summary>
    /// A task that completes when <paramref name="token"/> is cancelled. The monitor cancels handle tokens on a
    /// background task, so a test awaits this instead of reading <c>IsCancellationRequested</c> straight away.
    /// </summary>
    private static Task _WhenCancelled(CancellationToken token)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = token.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), cancelled);

        return cancelled.Task;
    }

    /// <summary>
    /// Gives queued background work a short, bounded chance to run, stopping early once <paramref name="condition"/>
    /// holds. Use it only before asserting that something did <em>not</em> happen; the budget is a fixed number of
    /// scheduler turns, so it can end before slow work finishes.
    /// </summary>
    private static async Task _DrainUntilAsync(Func<bool> condition, int iterations)
    {
        for (var i = 0; i < iterations && !condition(); i++)
        {
            if (i % 100 == 0)
            {
                // real-wait: lets timer callbacks run before a negative check; absent work raises no signal
                await TimeProvider.System.Delay(TimeSpan.FromMilliseconds(1), AbortToken);
            }
            else
            {
                await Task.Yield();
            }
        }
    }
}
