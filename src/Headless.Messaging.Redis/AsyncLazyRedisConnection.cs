// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Headless.Checks;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Headless.Messaging.Redis;

/// <summary>
/// A lazily-initialised, retrying Redis connection that establishes the <c>IConnectionMultiplexer</c>
/// on first await. Up to five connection attempts are made with a two-second delay between retries.
/// </summary>
internal sealed class AsyncLazyRedisConnection(
    RedisMessagingOptions redisOptions,
    ILogger<AsyncLazyRedisConnection> logger,
    TimeProvider? timeProvider = null,
    Func<ConfigurationOptions, TextWriter, Task<IConnectionMultiplexer>>? connectAsync = null,
    CancellationToken cancellationToken = default
)
    : Lazy<Task<RedisConnection>>(() =>
        _ConnectAsync(
            redisOptions,
            logger,
            timeProvider ?? TimeProvider.System,
            connectAsync
                ?? (
                    static async (config, log) =>
                        await ConnectionMultiplexer.ConnectAsync(config, log).ConfigureAwait(false)
                ),
            cancellationToken
        )
    )
{
    /// <summary>
    /// Returns the established <see cref="RedisConnection"/> when the lazy value has already been
    /// resolved; otherwise <see langword="null"/>.
    /// </summary>
    public RedisConnection? CreatedConnection => IsValueCreated && Value.IsCompletedSuccessfully ? Value.Result : null;

    /// <summary>Returns the connection task, cancelling only this caller's wait when requested.</summary>
    public async Task<RedisConnection> GetValueAsync(CancellationToken cancellationToken = default)
    {
        return await Value.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Returns an awaiter so the connection can be awaited directly.</summary>
    public TaskAwaiter<RedisConnection> GetAwaiter()
    {
        return Value.GetAwaiter();
    }

    private static async Task<RedisConnection> _ConnectAsync(
        RedisMessagingOptions redisOptions,
        ILogger<AsyncLazyRedisConnection> logger,
        TimeProvider timeProvider,
        Func<ConfigurationOptions, TextWriter, Task<IConnectionMultiplexer>> connectAsync,
        CancellationToken cancellationToken
    )
    {
        const int maxAttempts = 5;

        await using var redisLogger = new RedisLogger(logger);

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var connectTask = connectAsync(redisOptions.Configuration!, redisLogger);
            IConnectionMultiplexer connection;
            try
            {
                connection = await connectTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _DisposeLateConnection(connectTask);
                throw;
            }

            connection.LogEvents(logger);

            if (connection.IsConnected)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                }

                return new RedisConnection(connection);
            }

            logger.LogRedisConnectionAttemptFailed(attempt);

            // Every failed attempt builds its own multiplexer, including the final attempt, so it must be
            // disposed instead of leaking sockets and background timers until process exit.
            await connection.DisposeAsync().ConfigureAwait(false);

            if (attempt < maxAttempts)
            {
                await timeProvider.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Can't establish redis connection,after [{maxAttempts}] attempts."
            )
        );
    }

    private static void _DisposeLateConnection(Task<IConnectionMultiplexer> connectTask)
    {
        _ = connectTask.ContinueWith(
            static completed =>
            {
                if (completed.IsCompletedSuccessfully)
                {
                    try
                    {
                        completed.Result.Dispose();
                    }
#pragma warning disable ERP022 // Best-effort cleanup of a late connection after cancellation/disposal.
                    catch
                    {
                        // ignored
                    }
#pragma warning restore ERP022
                }
                else
                {
                    // Observe late connect faults so cancellation never leaks an UnobservedTaskException.
                    _ = completed.Exception;
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }
}

/// <summary>
/// Wraps an established <c>IConnectionMultiplexer</c> and owns its lifetime.
/// </summary>
internal sealed class RedisConnection(IConnectionMultiplexer connection) : IDisposable
{
    private int _isDisposed;

    /// <summary>The underlying StackExchange.Redis connection multiplexer.</summary>
    public IConnectionMultiplexer Connection { get; } = Argument.IsNotNull(connection);

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
        {
            return;
        }

        Connection.Dispose();
    }
}

internal static partial class AsyncLazyRedisConnectionLog
{
    [LoggerMessage(
        EventId = 3030,
        EventName = "RedisConnectionAttemptFailed",
        Level = LogLevel.Warning,
        Message = "Can't establish redis connection,trying to establish connection [attempt {Attempt}]."
    )]
    internal static partial void LogRedisConnectionAttemptFailed(this ILogger logger, int attempt);
}
