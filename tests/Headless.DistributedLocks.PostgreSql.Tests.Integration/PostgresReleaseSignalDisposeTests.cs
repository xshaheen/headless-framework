// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks.PostgreSql;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Tests;

[Collection<PostgreSqlDistributedLockFixture>]
public sealed class PostgresReleaseSignalDisposeTests(PostgreSqlDistributedLockFixture fixture) : TestBase
{
    [Fact]
    public async Task should_dispose_when_the_listener_is_cancelled_while_its_wait_starts()
    {
        // The driver can drop a cancellation only while the thread that starts the wait is preempted at one point, so the
        // race needs more busy workers than processors. Each worker holds at most one listener session at a time.
        var workers = Math.Min(Environment.ProcessorCount * 3, 32);

        await Task.WhenAll(Enumerable.Range(0, workers).Select(_ => Task.Run(_RaceAsync, AbortToken)));
    }

    [Fact]
    public async Task should_keep_the_listening_session_when_an_idle_wait_times_out()
    {
        // given
        await using var listener = new NpgsqlConnection(fixture.ConnectionString);
        await listener.OpenAsync(AbortToken);
        var channel = $"idle_{Guid.NewGuid():N}";
        var payloads = new List<string>();
        listener.Notification += (_, args) => payloads.Add(args.Payload);
        await _ExecuteAsync(listener, $"LISTEN {channel}");

        // when
        var received = await listener.WaitForServerMessageAsync(TimeSpan.FromMilliseconds(200), AbortToken);

        // then
        received.Should().BeFalse();
        await using var publisher = new NpgsqlConnection(fixture.ConnectionString);
        await publisher.OpenAsync(AbortToken);
        await _ExecuteAsync(publisher, $"NOTIFY {channel}, 'released'");

        (await listener.WaitForServerMessageAsync(TimeSpan.FromSeconds(10), AbortToken)).Should().BeTrue();
        payloads.Should().Equal("released");
    }

    private async Task _ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(AbortToken);
    }

    private async Task _RaceAsync()
    {
        // given — keepalive off, so nothing but the cancellation can end a wait whose socket read has no timeout
        var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { KeepAlive = 0 };
        using var loggerFactory = new WaitStartLoggerFactory();
        var dataSourceBuilder = new NpgsqlDataSourceBuilder(connectionString.ConnectionString);
        dataSourceBuilder.UseLoggerFactory(loggerFactory);
        await using var dataSource = dataSourceBuilder.Build();
        var options = Options.Create(new PostgreSqlDistributedLockOptions { DataSource = dataSource });
        await using var lockDataSource = new PostgresLockDataSource(options);

        for (var i = 0; i < 300; i++)
        {
            var started = new TaskCompletionSource<PostgresReleaseSignal>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            loggerFactory.OnNextWait(() =>
                _ = Task.Run(
                    async () =>
                    {
                        var listening = await started.Task;
                        // Spreads the cancellation across the few instructions between the wait's start and its read.
                        Thread.SpinWait(Random.Shared.Next(2_000));
                        await listening.DisposeAsync();
                        disposed.SetResult();
                    },
                    AbortToken
                )
            );

            var signal = new PostgresReleaseSignal(
                options,
                lockDataSource,
                TimeProvider.System,
                NullLogger<PostgresReleaseSignal>.Instance
            );

            // when
            started.SetResult(signal);

            // then (a dropped cancellation leaves the listener on its socket read, and disposal never returns)
            await disposed.Task.Bounded(TimeSpan.FromSeconds(5));
        }
    }

    // Npgsql logs "Starting to wait" and then, on the same thread, "Start user action" shortly before the wait's socket
    // read is pending, which places the cancellation next to the window the race needs.
    private sealed class WaitStartLoggerFactory : ILoggerFactory, ILogger
    {
        private Action? _onNextWait;
        private volatile bool _waitStarting;

        public void OnNextWait(Action action) => Volatile.Write(ref _onNextWait, action);

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider) { }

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
            var message = formatter(state, exception);

            if (message.StartsWith("Starting to wait", StringComparison.Ordinal))
            {
                _waitStarting = true;
            }
            else if (_waitStarting && string.Equals(message, "Start user action", StringComparison.Ordinal))
            {
                _waitStarting = false;
                Interlocked.Exchange(ref _onNextWait, value: null)?.Invoke();
            }
        }

        public void Dispose() { }
    }
}
