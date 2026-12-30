// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Headless.DistributedLocks.PostgreSql;

#pragma warning disable MA0134 // The owned listener task is awaited on dispose; fanout is fire-and-forget with a fault-logging continuation.
/// <summary>
/// Implements <see cref="IReleaseSignal"/> using PostgreSQL <c>LISTEN/NOTIFY</c> so blocked acquirers
/// are woken promptly when a holder releases, rather than relying on the polling fallback alone.
/// </summary>
/// <remarks>
/// <para>
/// When <see cref="PostgreSqlDistributedLockOptions.EnablePushWakeup"/> is <see langword="true"/>, a
/// background <see cref="Task"/> runs a persistent <c>LISTEN</c> loop on a dedicated connection from the
/// shared lock connection source. Release notifications sent via <see cref="PublishAsync"/> call
/// <c>pg_notify</c> on the <c>headless_distributed_locks_release</c> channel. Each arriving notification
/// fans out to local waiters through the wrapped <see cref="PollingReleaseSignal"/>.
/// </para>
/// <para>
/// If the listener connection drops, the loop reconnects with exponential backoff and jitter (capped at 30
/// seconds) so a PostgreSQL restart does not produce a synchronized reconnect storm. During reconnect,
/// cross-process wake-ups degrade to the polling fallback interval; no acquirer is stuck.
/// </para>
/// <para>
/// <see cref="DisposeAsync"/> cancels the listener loop and awaits its completion. The shared data source
/// is not disposed here.
/// </para>
/// </remarks>
internal sealed class PostgresReleaseSignal : IReleaseSignal, IAsyncDisposable
{
    private const string _Channel = "headless_distributed_locks_release";

    // Bounds each listener wait when keepalive is off, so the driver never reads the socket without a timeout.
    private static readonly TimeSpan _IdleWaitTimeout = TimeSpan.FromSeconds(30);
    private readonly PollingReleaseSignal _local;
    private readonly ILogger<PostgresReleaseSignal> _logger;
    private readonly PostgresLockDataSource _dataSource;
    private readonly CancellationTokenSource _disposeTokenSource = new();
    private readonly Task? _listenerTask;
    private readonly int _commandTimeoutSeconds;
    private int _disposed;

    /// <summary>
    /// Initializes the release signal, wrapping a local <see cref="PollingReleaseSignal"/> and, when
    /// <see cref="PostgreSqlDistributedLockOptions.EnablePushWakeup"/> is set, starting a background
    /// LISTEN/NOTIFY listener that wakes waiters early.
    /// </summary>
    /// <param name="options">Provider options supplying command timeout and push-wakeup toggle.</param>
    /// <param name="dataSource">
    /// The provider's lock connection source injected by the DI registration, never the application's unkeyed
    /// <see cref="NpgsqlDataSource"/> itself. Not disposed here.
    /// </param>
    /// <param name="timeProvider">
    /// The app clock, which paces the local polling fallback alongside the waiter's acquire timeout. The reconnect
    /// back-off (<see cref="ReconnectBackoff"/>) does not use it: it waits for the database to come back in real time.
    /// </param>
    /// <param name="logger">Logger for listener reconnect and fanout-failure warnings.</param>
    public PostgresReleaseSignal(
        IOptions<PostgreSqlDistributedLockOptions> options,
        PostgresLockDataSource dataSource,
        TimeProvider timeProvider,
        ILogger<PostgresReleaseSignal> logger
    )
    {
        Options = options.Value;
        _logger = logger;
        _local = new PollingReleaseSignal(timeProvider);
        _commandTimeoutSeconds = PostgreSqlDistributedLockOptions.ToWholeSeconds(Options.CommandTimeout);
        // The data source is shared and owned by the DI registration; it is never disposed here.
        _dataSource = dataSource;

        if (Options.EnablePushWakeup)
        {
            _listenerTask = Task.Run(_ListenAsync);
        }
    }

    private PostgreSqlDistributedLockOptions Options { get; }

    /// <inheritdoc/>
    /// <remarks>
    /// Delegates entirely to the wrapped <see cref="PollingReleaseSignal"/>. The background LISTEN loop
    /// feeds notifications into it so a push-based wake-up also completes this wait early.
    /// </remarks>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is cancelled before the wait elapses.
    /// </exception>
    public async ValueTask WaitAsync(
        string resource,
        TimeSpan pollingFallback,
        CancellationToken cancellationToken = default
    )
    {
        await _local.WaitAsync(resource, pollingFallback, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// When <see cref="PostgreSqlDistributedLockOptions.EnablePushWakeup"/> is <see langword="true"/>,
    /// publishes a <c>pg_notify</c> on the <c>headless_distributed_locks_release</c> channel in addition
    /// to notifying local waiters. Cross-process waiters listening on the channel are woken promptly.
    /// Underlying Npgsql errors from the <c>pg_notify</c> command propagate to the caller.
    /// </remarks>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is cancelled before the publish command completes.
    /// </exception>
    public async ValueTask PublishAsync(string resource, CancellationToken cancellationToken = default)
    {
        await _local.PublishAsync(resource, cancellationToken).ConfigureAwait(false);

        if (!Options.EnablePushWakeup)
        {
            return;
        }

        await using var connection = await _OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = _commandTimeoutSeconds;
        command.CommandText = $"SELECT pg_catalog.pg_notify('{_Channel}', @resource)";
        command.Parameters.AddWithValue(nameof(resource), resource);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Cancels and awaits the background LISTEN loop (suppressing any faulted/cancelled exception), then
    /// disposes the cancellation token source. The shared connection source is not disposed.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _disposeTokenSource.CancelAsync().ConfigureAwait(false);

        if (_listenerTask is not null)
        {
            await _listenerTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        _disposeTokenSource.Dispose();
    }

    private async Task _ListenAsync()
    {
        var cancellationToken = _disposeTokenSource.Token;
        var backoff = new ReconnectBackoff();
        var consecutiveFailures = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var connection = await _dataSource
                    .OpenConnectionAsync(cancellationToken)
                    .ConfigureAwait(false);
                connection.Notification += onNotification;

                await using (var listen = connection.CreateCommand())
                {
                    listen.CommandTimeout = _commandTimeoutSeconds;
                    listen.CommandText = $"LISTEN {_Channel}";
                    await listen.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                // Listener is established; clear the backoff so a future transient failure restarts
                // from the base delay rather than the previous (possibly capped) interval.
                backoff.Reset();
                consecutiveFailures = 0;

                // Npgsql sends its keepalive probe from inside a wait only when the wait outlasts the Keepalive interval,
                // so a bound at or below it would leave a silently dead listener undetected. Ending just after the probe
                // also limits how long a cancellation the driver drops between its own reads can delay disposal.
                var keepAlive = new NpgsqlConnectionStringBuilder(connection.ConnectionString).KeepAlive;
                var waitTimeout = keepAlive > 0 ? TimeSpan.FromSeconds(keepAlive + 1) : _IdleWaitTimeout;

                while (!cancellationToken.IsCancellationRequested)
                {
                    await connection.WaitForServerMessageAsync(waitTimeout, cancellationToken).ConfigureAwait(false);
                }

                connection.Notification -= onNotification;
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                // Disposal interrupted the listener; whatever that surfaced is not a connection to reconnect.
                return;
            }
            catch (Exception exception)
            {
                _logger.LogReleaseListenerReconnecting(exception, consecutiveFailures + 1);
                consecutiveFailures++;

                // Jittered, so a PostgreSQL restart does not set off a synchronized reconnect storm across every
                // instance; the wait runs on the system clock.
                if (!await backoff.WaitAsync(cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
            }
        }

        return;

        void onNotification(object sender, NpgsqlNotificationEventArgs args)
        {
            var resource = args.Payload;

            _local
                .PublishAsync(resource, CancellationToken.None)
                .AsTask()
                .ContinueWith(
                    task => _logger.LogReleaseNotificationFanoutFailed(task.Exception!, resource),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default
                );
        }
    }

    private async ValueTask<NpgsqlConnection> _OpenConnectionAsync(CancellationToken cancellationToken)
    {
        return await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
    }
}
#pragma warning restore MA0134
