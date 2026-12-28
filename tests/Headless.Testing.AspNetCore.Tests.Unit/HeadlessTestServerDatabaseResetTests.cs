// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Net.Sockets;
using Headless.Testing.AspNetCore;
using Headless.Testing.Database;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;

namespace Tests;

public sealed class HeadlessTestServerDatabaseResetTests : TestBase
{
    private HeadlessTestServer<Program>? _server;

    protected override async ValueTask DisposeAsyncCore()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_throw_when_database_reset_not_configured()
    {
        _server = new HeadlessTestServer<Program>();
        await _server.InitializeAsync();

        var act = async () => await _server.ResetDatabaseAsync();

        await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("*not configured*");
    }

    [Fact]
    public async Task should_throw_when_connection_provider_is_null()
    {
        _server = new HeadlessTestServer<Program>();
        _server.ConfigureDatabaseReset(_ => { });
        await _server.InitializeAsync();

        var act = async () => await _server.ResetDatabaseAsync();

        await act.Should()
            .ThrowExactlyAsync<InvalidOperationException>()
            .WithMessage("*ConnectionProvider must be set*");
    }

    [Fact]
    public async Task should_throw_when_reset_after_dispose()
    {
        _server = new HeadlessTestServer<Program>();
        _server.ConfigureDatabaseReset(_ => { });
        await _server.InitializeAsync();
        await _server.DisposeAsync();

        var act = async () => await _server.ResetDatabaseAsync();

        await act.Should().ThrowExactlyAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task should_return_self_from_configure_database_reset()
    {
        _server = new HeadlessTestServer<Program>();

        var result = _server.ConfigureDatabaseReset(_ => { });

        result.Should().BeSameAs(_server);
    }

    public static TheoryData<string> TransientResetExceptions => ["database", "io", "socket", "wrapped-socket"];

    [Theory]
    [MemberData(nameof(TransientResetExceptions))]
    public async Task should_retry_on_transient_reset_exception(string exceptionKind)
    {
        // Use a real SQLite connection for CreateAsync to succeed
        await using var connection = await TestSqliteConnection.CreateAsync(AbortToken);

        var connectionProviderCalls = 0;
        _server = new HeadlessTestServer<Program>();
        _server.ConfigureDatabaseReset(opt =>
        {
            opt.ConnectionProvider = _ =>
            {
                connectionProviderCalls++;
                return connectionProviderCalls == 1 ? connection : new SqliteConnection("Data Source=:memory:");
            };
        });

        var callCount = 0;
        _server.ResetAction = (_, _, _) =>
        {
            callCount++;
            if (callCount < 3)
            {
                throw _CreateTransientException(exceptionKind);
            }

            return Task.CompletedTask;
        };

        await _server.InitializeAsync();
        await _server.ResetDatabaseAsync(AbortToken);

        callCount.Should().Be(3);
        connectionProviderCalls.Should().Be(3);
    }

    [Fact]
    public async Task should_retry_provider_specific_exception_when_configured()
    {
        await using var connection = await TestSqliteConnection.CreateAsync(AbortToken);
        var connectionProviderCalls = 0;
        _server = new HeadlessTestServer<Program>();
        _server.ConfigureDatabaseReset(options =>
        {
            options.ConnectionProvider = _ =>
            {
                connectionProviderCalls++;
                return connectionProviderCalls == 1 ? connection : new SqliteConnection("Data Source=:memory:");
            };
            options.AdditionalTransientExceptionFilter = exception => exception is InvalidOperationException;
        });

        var callCount = 0;
        _server.ResetAction = (_, _, _) =>
        {
            callCount++;
            return callCount == 1
                ? Task.FromException(new InvalidOperationException("Provider-specific connection failure."))
                : Task.CompletedTask;
        };

        await _server.InitializeAsync();
        await _server.ResetDatabaseAsync(AbortToken);

        callCount.Should().Be(2);
        connectionProviderCalls.Should().Be(2);
    }

    [Fact]
    public async Task should_not_retry_non_transient_exception()
    {
        await using var connection = await TestSqliteConnection.CreateAsync(AbortToken);
        _server = new HeadlessTestServer<Program>();
        _server.ConfigureDatabaseReset(options =>
        {
            options.ConnectionProvider = _ => connection;
        });

        var callCount = 0;
        _server.ResetAction = (_, _, _) =>
        {
            callCount++;
#pragma warning disable MA0015 // The reset action has no parameter; this simulates a dependency validation failure.
            return Task.FromException(new ArgumentException("Invalid reset configuration."));
#pragma warning restore MA0015
        };

        await _server.InitializeAsync();
        var act = async () => await _server.ResetDatabaseAsync(AbortToken);

        await act.Should().ThrowExactlyAsync<ArgumentException>();
        callCount.Should().Be(1);
    }

    [Fact]
    public async Task should_replace_closed_connection_through_public_reset_path()
    {
        var connectionString = _CreateSharedDatabaseConnectionString();
        await using var keeper = await _CreateSharedDatabaseAsync(connectionString);
        var connections = new List<SqliteConnection>();
        _server = new HeadlessTestServer<Program>();
        _server.ConfigureDatabaseReset(options =>
        {
            options.ConnectionProvider = _ =>
            {
                var connection = new SqliteConnection(connectionString);
                connections.Add(connection);
                return connection;
            };
        });

        await _server.InitializeAsync();
        await _server.ResetDatabaseAsync(AbortToken);
        await _InsertDummyAsync(keeper, 1);
        await connections[0].CloseAsync();

        await _server.ResetDatabaseAsync(AbortToken);

        connections.Should().HaveCount(2);
        (await _CountDummyAsync(keeper)).Should().Be(0);
    }

    [Fact]
    public void should_default_to_three_attempts_with_a_fixed_delay()
    {
        var options = new DatabaseResetOptions();

        options.MaxAttempts.Should().Be(3);
        options.RetryDelay(1).Should().Be(TimeSpan.FromMilliseconds(100));
        options.RetryDelay(2).Should().Be(TimeSpan.FromMilliseconds(100));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void should_reject_non_positive_attempt_counts(int maxAttempts)
    {
        var options = new DatabaseResetOptions();
        Action configure = () => options.MaxAttempts = maxAttempts;

        configure.Should().ThrowExactly<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void should_reject_a_null_retry_delay()
    {
        var options = new DatabaseResetOptions();
        Action configure = () => options.RetryDelay = null!;

        configure.Should().ThrowExactly<ArgumentNullException>();
    }

    [Fact]
    public async Task should_reject_a_negative_retry_delay_before_replacing_the_connection()
    {
        await using var connection = await TestSqliteConnection.CreateAsync(AbortToken);
        var providerCalls = 0;
        _server = new HeadlessTestServer<Program>();
        _server.ConfigureDatabaseReset(options =>
        {
            options.ConnectionProvider = _ =>
            {
                providerCalls++;
                return connection;
            };
            options.RetryDelay = _ => TimeSpan.FromTicks(-1);
        });
        _server.ResetAction = (_, _, _) => throw new IOException();

        await _server.InitializeAsync();
        var act = async () => await _server.ResetDatabaseAsync(AbortToken);

        await act.Should().ThrowExactlyAsync<ArgumentOutOfRangeException>();
        providerCalls.Should().Be(1);
    }

    [Fact]
    public async Task should_cancel_during_backoff_without_starting_another_attempt()
    {
        await using var connection = await TestSqliteConnection.CreateAsync(AbortToken);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        _server = new HeadlessTestServer<Program>();
        _server.ConfigureDatabaseReset(options =>
        {
            options.ConnectionProvider = _ => connection;
            options.RetryDelay = _ =>
            {
                cancellation.Cancel();
                return TimeSpan.FromSeconds(1);
            };
        });
        var resetCalls = 0;
        _server.ResetAction = (_, _, _) =>
        {
            resetCalls++;
            throw new IOException();
        };

        await _server.InitializeAsync();
        var act = async () => await _server.ResetDatabaseAsync(cancellation.Token);

        var exception = await act.Should().ThrowAsync<OperationCanceledException>();
        exception.Which.CancellationToken.Should().Be(cancellation.Token);
        resetCalls.Should().Be(1);
    }

    [Fact]
    public async Task should_preserve_cancellation_wrapping_a_transport_failure_on_the_last_attempt()
    {
        await using var connection = await TestSqliteConnection.CreateAsync(AbortToken);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        _server = new HeadlessTestServer<Program>();
        _server.ConfigureDatabaseReset(options =>
        {
            options.ConnectionProvider = _ => connection;
            options.MaxAttempts = 1;
        });
        var failure = new IOException();
        _server.ResetAction = (_, _, token) =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException("Reset cancelled.", failure, token);
        };

        await _server.InitializeAsync();
        var act = async () => await _server.ResetDatabaseAsync(cancellation.Token);

        var exception = await act.Should().ThrowExactlyAsync<OperationCanceledException>();
        exception.Which.InnerException.Should().BeSameAs(failure);
        exception.Which.CancellationToken.Should().Be(cancellation.Token);
    }

    [Theory]
    [InlineData(1, "Database reset failed after 1 attempt.")]
    [InlineData(null, "Database reset failed after 3 attempts.")]
    [InlineData(5, "Database reset failed after 5 attempts.")]
    public async Task should_wrap_final_transient_exception_after_retry_exhaustion(int? maxAttempts, string message)
    {
        var expectedAttempts = maxAttempts ?? 3;
        var connectionString = _CreateSharedDatabaseConnectionString();
        await using var keeper = await _CreateSharedDatabaseAsync(connectionString);
        var failedAttempts = new List<int>();
        _server = new HeadlessTestServer<Program>();
        _server.ConfigureDatabaseReset(options =>
        {
            options.ConnectionProvider = _ => new SqliteConnection(connectionString);
            if (maxAttempts.HasValue)
            {
                options.MaxAttempts = maxAttempts.Value;
            }

            options.RetryDelay = failedAttempt =>
            {
                failedAttempts.Add(failedAttempt);
                return TimeSpan.Zero;
            };
        });
        var resetCalls = 0;
        var transientException = Substitute.For<DbException>();
        _server.ResetAction = (_, _, _) =>
        {
            resetCalls++;
            return Task.FromException(resetCalls == expectedAttempts ? transientException : new IOException());
        };

        await _server.InitializeAsync();
        var act = async () => await _server.ResetDatabaseAsync(AbortToken);

        var exception = await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage(message);
        exception.Which.InnerException.Should().BeSameAs(transientException);
        resetCalls.Should().Be(expectedAttempts);
        failedAttempts.Should().Equal(Enumerable.Range(1, expectedAttempts - 1));
    }

    [Fact]
    public async Task should_dispose_failed_initial_connection_before_recovering()
    {
        var connectionString = _CreateSharedDatabaseConnectionString();
        await using var keeper = await _CreateSharedDatabaseAsync(connectionString);
        var failedConnection = Substitute.For<DbConnection>();
        failedConnection
            .OpenAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new IOException("Connection initialization failed.")));
        var providerCalls = 0;
        _server = new HeadlessTestServer<Program>();
        _server.ConfigureDatabaseReset(options =>
        {
            options.ConnectionProvider = _ =>
                ++providerCalls == 1 ? failedConnection : new SqliteConnection(connectionString);
        });

        await _server.InitializeAsync();
        var firstReset = async () => await _server.ResetDatabaseAsync(AbortToken);

        await firstReset.Should().ThrowExactlyAsync<IOException>();
        await _server.ResetDatabaseAsync(AbortToken);

        providerCalls.Should().Be(2);
        failedConnection
            .ReceivedCalls()
            .Count(call =>
                string.Equals(call.GetMethodInfo().Name, nameof(DbConnection.DisposeAsync), StringComparison.Ordinal)
            )
            .Should()
            .Be(1);
    }

    [Fact]
    public async Task should_retry_when_replacement_connection_open_fails_transiently()
    {
        var connectionString = _CreateSharedDatabaseConnectionString();
        await using var keeper = await _CreateSharedDatabaseAsync(connectionString);
        var failedReplacement = Substitute.For<DbConnection>();
        failedReplacement
            .OpenAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException(Substitute.For<DbException>()));
        var providerCalls = 0;
        _server = new HeadlessTestServer<Program>();
        _server.ConfigureDatabaseReset(options =>
        {
            options.ConnectionProvider = _ =>
                ++providerCalls switch
                {
                    1 => new SqliteConnection(connectionString),
                    2 => failedReplacement,
                    _ => new SqliteConnection(connectionString),
                };
        });
        var resetCalls = 0;
        _server.ResetAction = (_, _, _) =>
        {
            resetCalls++;
            return resetCalls == 1 ? Task.FromException(Substitute.For<DbException>()) : Task.CompletedTask;
        };

        await _server.InitializeAsync();
        await _server.ResetDatabaseAsync(AbortToken);

        providerCalls.Should().Be(3);
        resetCalls.Should().Be(2);
        failedReplacement
            .ReceivedCalls()
            .Count(call =>
                string.Equals(call.GetMethodInfo().Name, nameof(DbConnection.DisposeAsync), StringComparison.Ordinal)
            )
            .Should()
            .Be(1);
    }

    [Fact]
    public async Task should_reset_real_database_on_the_fourth_attempt_with_a_custom_schedule()
    {
        var connectionString = _CreateSharedDatabaseConnectionString();
        await using var keeper = await _CreateSharedDatabaseAsync(connectionString);
        await _InsertDummyAsync(keeper, 1);
        var providerCalls = 0;
        var failedAttempts = new List<int>();
        _server = new HeadlessTestServer<Program>();
        _server.ConfigureDatabaseReset(options =>
        {
            options.ConnectionProvider = _ =>
            {
                providerCalls++;
                return new SqliteConnection(connectionString);
            };
            options.MaxAttempts = 4;
            options.RetryDelay = failedAttempt =>
            {
                failedAttempts.Add(failedAttempt);
                return TimeSpan.Zero;
            };
        });
        var resetCalls = 0;
        _server.ResetAction = (reset, connection, cancellationToken) =>
        {
            resetCalls++;
            if (resetCalls < 4)
            {
                return Task.FromException(new IOException("Transport interrupted."));
            }

            return reset.ResetAsync(connection, cancellationToken);
        };

        await _server.InitializeAsync();
        await _server.ResetDatabaseAsync(AbortToken);

        providerCalls.Should().Be(4);
        resetCalls.Should().Be(4);
        failedAttempts.Should().Equal(1, 2, 3);
        (await _CountDummyAsync(keeper)).Should().Be(0);
    }

    [Fact]
    public async Task should_use_test_context_cancellation_token_by_default()
    {
        await using var connection = await TestSqliteConnection.CreateAsync(AbortToken);

        _server = new HeadlessTestServer<Program>();
        _server.ConfigureDatabaseReset(opt =>
        {
            opt.ConnectionProvider = _ => connection;
        });

        var capturedToken = CancellationToken.None;
        _server.ResetAction = (_, _, cancellationToken) =>
        {
            capturedToken = cancellationToken;
            return Task.CompletedTask;
        };

        await _server.InitializeAsync();
        await _server.ResetDatabaseAsync(CancellationToken.None);

        capturedToken.Should().Be(AbortToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_replace_connection_even_when_discarded_connection_dispose_throws(
        bool transientDisposeError
    )
    {
        var connectionString = _CreateSharedDatabaseConnectionString();
        await using var keeper = await _CreateSharedDatabaseAsync(connectionString);
        await _InsertDummyAsync(keeper, 1);

        var firstConnection = new FaultyDisposeSqliteConnection(
            connectionString,
            transientDisposeError ? Substitute.For<DbException>() : new InvalidOperationException("Broken dispose.")
        );
        var providerCalls = 0;
        _server = new HeadlessTestServer<Program>();
        _server.ConfigureDatabaseReset(options =>
        {
            options.ConnectionProvider = _ =>
                ++providerCalls == 1 ? firstConnection : new SqliteConnection(connectionString);
            options.RetryDelay = _ => TimeSpan.Zero;
        });
        var resetCalls = 0;
        _server.ResetAction = (reset, connection, cancellationToken) =>
        {
            resetCalls++;
            return resetCalls == 1
                ? Task.FromException(new IOException("Connection dropped."))
                : reset.ResetAsync(connection, cancellationToken);
        };

        await _server.InitializeAsync();
        await _server.ResetDatabaseAsync(AbortToken);

        providerCalls.Should().Be(2);
        resetCalls.Should().Be(2);
        firstConnection.DisposeAsyncCount.Should().Be(1);
        (await _CountDummyAsync(keeper)).Should().Be(0);
    }

    [Fact]
    public async Task should_not_retain_disposed_connection_when_provider_throws_during_replacement()
    {
        var connectionString = _CreateSharedDatabaseConnectionString();
        await using var keeper = await _CreateSharedDatabaseAsync(connectionString);
        await _InsertDummyAsync(keeper, 1);

        var firstConnection = new FaultyDisposeSqliteConnection(connectionString, disposeFailure: null);
        var providerCalls = 0;
        _server = new HeadlessTestServer<Program>();
        _server.ConfigureDatabaseReset(options =>
        {
            options.ConnectionProvider = _ =>
                ++providerCalls switch
                {
                    1 => firstConnection,
                    2 => throw new InvalidOperationException("Connection provider failed."),
                    _ => new SqliteConnection(connectionString),
                };
            options.RetryDelay = _ => TimeSpan.Zero;
        });
        var resetCalls = 0;
        _server.ResetAction = (reset, connection, cancellationToken) =>
        {
            resetCalls++;
            return resetCalls == 1
                ? Task.FromException(new IOException("Connection dropped."))
                : reset.ResetAsync(connection, cancellationToken);
        };

        await _server.InitializeAsync();
        var failedReset = async () => await _server.ResetDatabaseAsync(AbortToken);
        await failedReset
            .Should()
            .ThrowExactlyAsync<InvalidOperationException>()
            .WithMessage("Connection provider failed.");

        await _server.ResetDatabaseAsync(AbortToken);

        firstConnection.DisposeAsyncCount.Should().Be(1);
        providerCalls.Should().Be(3);
        (await _CountDummyAsync(keeper)).Should().Be(0);
    }

    [Fact]
    public async Task should_translate_cancelled_initial_open_driver_exception_to_operation_canceled()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var driverError = Substitute.For<DbException>();
        var connection = Substitute.For<DbConnection>();
        connection
            .OpenAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cancellation.Cancel();
                return Task.FromException(driverError);
            });

        _server = new HeadlessTestServer<Program>();
        _server.ConfigureDatabaseReset(options => options.ConnectionProvider = _ => connection);
        await _server.InitializeAsync();

        var act = async () => await _server.ResetDatabaseAsync(cancellation.Token);

        var thrown = await act.Should().ThrowExactlyAsync<OperationCanceledException>();
        thrown.Which.InnerException.Should().BeSameAs(driverError);
        thrown.Which.CancellationToken.Should().Be(cancellation.Token);
    }

    [Fact]
    public async Task should_translate_cancelled_replacement_open_driver_exception_to_operation_canceled()
    {
        var connectionString = _CreateSharedDatabaseConnectionString();
        await using var keeper = await _CreateSharedDatabaseAsync(connectionString);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var driverError = Substitute.For<DbException>();
        var cancelledReplacement = Substitute.For<DbConnection>();
        cancelledReplacement
            .OpenAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cancellation.Cancel();
                return Task.FromException(driverError);
            });

        var providerCalls = 0;
        _server = new HeadlessTestServer<Program>();
        _server.ConfigureDatabaseReset(options =>
        {
            options.ConnectionProvider = _ =>
                ++providerCalls == 1 ? new SqliteConnection(connectionString) : cancelledReplacement;
            options.MaxAttempts = 2;
            options.RetryDelay = _ => TimeSpan.Zero;
        });
        _server.ResetAction = (_, _, _) => Task.FromException(new IOException("Transient failure."));
        await _server.InitializeAsync();

        var act = async () => await _server.ResetDatabaseAsync(cancellation.Token);

        var thrown = await act.Should().ThrowExactlyAsync<OperationCanceledException>();
        thrown.Which.InnerException.Should().BeSameAs(driverError);
        thrown.Which.CancellationToken.Should().Be(cancellation.Token);
    }

    [Fact]
    public async Task should_not_retry_or_wrap_db_exception_wrapping_operation_canceled()
    {
        await using var connection = await TestSqliteConnection.CreateAsync(AbortToken);
        var wrappedCancel = new WrappedCancelDbException(new OperationCanceledException("Inner cancel."));
        _server = new HeadlessTestServer<Program>();
        _server.ConfigureDatabaseReset(options =>
        {
            options.ConnectionProvider = _ => connection;
            options.MaxAttempts = 2;
            options.RetryDelay = _ => TimeSpan.Zero;
        });
        var calls = 0;
        _server.ResetAction = (_, _, _) =>
        {
            calls++;
            return Task.FromException(wrappedCancel);
        };
        await _server.InitializeAsync();

        var act = async () => await _server.ResetDatabaseAsync(AbortToken);

        var thrown = await act.Should().ThrowExactlyAsync<WrappedCancelDbException>();
        thrown.Which.Should().BeSameAs(wrappedCancel);
        calls.Should().Be(1);
    }

    private sealed class WrappedCancelDbException(Exception inner) : DbException("Cancelled by driver.", inner);

    private sealed class FaultyDisposeSqliteConnection(string connectionString, Exception? disposeFailure)
        : DbConnection
    {
        private readonly SqliteConnection _inner = new(connectionString);

        public int DisposeAsyncCount { get; private set; }

        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString
        {
            get => _inner.ConnectionString;
            set => _inner.ConnectionString = value;
        }

        public override string Database => _inner.Database;

        public override string DataSource => _inner.DataSource;

        public override string ServerVersion => _inner.ServerVersion;

        public override System.Data.ConnectionState State => _inner.State;

        internal DbConnection InnerConnection => _inner;

        public override void ChangeDatabase(string databaseName) => _inner.ChangeDatabase(databaseName);

        public override void Close() => _inner.Close();

        public override void Open() => _inner.Open();

        public override Task OpenAsync(CancellationToken cancellationToken) => _inner.OpenAsync(cancellationToken);

        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) =>
            _inner.BeginTransaction(isolationLevel);

        protected override DbCommand CreateDbCommand() => _inner.CreateCommand();

        public override async ValueTask DisposeAsync()
        {
            DisposeAsyncCount++;
            try
            {
                await _inner.DisposeAsync();
            }
            finally
            {
                await base.DisposeAsync();
            }

            if (disposeFailure is not null)
            {
                throw disposeFailure;
            }
        }
    }

    private static string _CreateSharedDatabaseConnectionString()
    {
        return new SqliteConnectionStringBuilder
        {
            DataSource = $"headless-reset-{Guid.NewGuid():N}",
            Mode = SqliteOpenMode.Memory,
            Cache = SqliteCacheMode.Shared,
            DefaultTimeout = 1,
        }.ToString();
    }

    private static Exception _CreateTransientException(string exceptionKind)
    {
        return exceptionKind switch
        {
            "database" => Substitute.For<DbException>(),
            "io" => new IOException("Transport interrupted."),
            "socket" => new SocketException((int)SocketError.ConnectionReset),
            "wrapped-socket" => new InvalidOperationException(
                "The connection is broken.",
                new SocketException((int)SocketError.ConnectionReset)
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(exceptionKind), exceptionKind, null),
        };
    }

    private static async Task<SqliteConnection> _CreateSharedDatabaseAsync(string connectionString)
    {
        var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(AbortToken);

        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE Dummy (Id INTEGER PRIMARY KEY);";
        await command.ExecuteNonQueryAsync(AbortToken);
        return connection;
    }

    private static async Task _InsertDummyAsync(SqliteConnection connection, int id)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO Dummy (Id) VALUES ($id);";
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(AbortToken);
    }

    private static async Task<long> _CountDummyAsync(SqliteConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Dummy;";
        return (long)(await command.ExecuteScalarAsync(AbortToken))!;
    }
}
