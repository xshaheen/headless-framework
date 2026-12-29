// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using Headless.Sql;
using Headless.Sql.Sqlite;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;

namespace Tests;

/// <summary>
/// What SQLite's dialect does that the shared conformance suite cannot see: its text instants and their arithmetic,
/// and the database write lock it uses in place of row locks.
/// </summary>
public sealed class SqliteDialectTests : TestBase
{
    private static readonly SqliteDialect _Dialect = SqliteDialect.Instance;
    private readonly SqliteTestDatabase _database = SqliteTestDatabase.Create();

    public static TheoryData<DateTimeOffset, long> Shifts =>
        new()
        {
            { new DateTimeOffset(2026, 10, 1, 10, 0, 0, TimeSpan.Zero).AddTicks(1_234_560), 1 },
            { new DateTimeOffset(2026, 10, 1, 23, 59, 59, TimeSpan.Zero).AddTicks(9_999_990), 10 },
            { DateTimeOffset.UnixEpoch.AddTicks(10), -2_000_000 },
            { new DateTimeOffset(1969, 12, 31, 23, 59, 59, TimeSpan.Zero).AddTicks(5_000_000), 7_500_000 },
            { new DateTimeOffset(2000, 2, 28, 12, 0, 0, TimeSpan.FromHours(-5)), TimeSpan.FromDays(10_000).Ticks / 10 },
        };

    [Theory]
    [MemberData(nameof(Shifts))]
    public async Task should_shift_an_instant_by_a_duration_to_the_microsecond(DateTimeOffset instant, long micros)
    {
        var duration = TimeSpan.FromMicroseconds(micros);

        var forward = await _ShiftAsync(instant, duration, subtract: false);
        var backward = await _ShiftAsync(instant, duration, subtract: true);

        forward.Should().Be(instant.ToUniversalTime() + duration);
        backward.Should().Be(instant.ToUniversalTime() - duration);
    }

    [Fact]
    public async Task should_store_instants_so_text_order_is_instant_order()
    {
        await _ExecuteAsync("CREATE TABLE stamps (id INTEGER PRIMARY KEY, stamp TEXT NOT NULL)");
        var origin = new DateTimeOffset(2026, 10, 1, 10, 0, 0, TimeSpan.Zero);
        DateTimeOffset[] instants =
        [
            origin.AddTicks(10),
            origin.ToOffset(TimeSpan.FromHours(3)),
            origin.AddSeconds(-1),
            origin.AddMilliseconds(1),
            origin.AddTicks(1_000_000 - 10),
            new DateTimeOffset(1969, 7, 20, 20, 17, 40, TimeSpan.Zero),
        ];

        foreach (var instant in instants)
        {
            await _ExecuteAsync("INSERT INTO stamps (stamp) VALUES (@s)", command =>
                _Dialect.AddParameter(command, "s", SqlColumnType.Timestamp, instant)
            );
        }

        var read = await _QueryAsync<DateTimeOffset>("SELECT stamp FROM stamps ORDER BY stamp");

        read.Should().Equal(instants.Select(i => i.ToUniversalTime()).Order());
    }

    [Fact]
    public async Task should_read_the_clock_only_after_the_previous_writer_released_the_database()
    {
        await _ExecuteAsync("CREATE TABLE stamps (id INTEGER PRIMARY KEY, stamp TEXT NOT NULL)");
        var released = DateTimeOffset.MinValue;

        await using var holder = await _OpenAsync();
        await using (var holding = await holder.BeginTransactionAsync(AbortToken))
        {
            var waiter = Task.Run(
                async () =>
                {
                    await using var connection = await _OpenAsync();
                    await using var transaction = await connection.BeginTransactionAsync(AbortToken);
                    await using var command = connection.CreateCommand();
                    command.Transaction = (SqliteTransaction)transaction;
                    command.CommandText = _Dialect.Render(
                        new SqlClockedStatement($"INSERT INTO stamps (stamp) VALUES ({SqlDialectTokens.Now})")
                    );
                    await command.ExecuteNonQueryAsync(AbortToken);
                    await transaction.CommitAsync(AbortToken);
                },
                AbortToken
            );

            // real-wait: a negative check: the waiter stays blocked on SQLite's write lock, which raises no signal
            await Task.Delay(TimeSpan.FromMilliseconds(300), AbortToken);
            waiter.IsCompleted.Should().BeFalse("the waiter's transaction cannot begin while another holds the lock");
            released = await _ReadEngineClockAsync();
            await holding.CommitAsync(AbortToken);
            await waiter;
        }

        var after = await _ReadEngineClockAsync();
        var stamp = await _ScalarAsync<DateTimeOffset>("SELECT stamp FROM stamps");

        // All three readings are SQLite's clock cut to its milliseconds, so they compare without a tolerance.
        stamp.Should().BeOnOrAfter(released, "the clock is read after the lock wait").And.BeOnOrBefore(after);
    }

    [Fact]
    public async Task should_take_the_write_lock_in_a_locked_read_of_a_deferred_transaction()
    {
        await _ExecuteAsync("CREATE TABLE items (key TEXT NOT NULL PRIMARY KEY, value INTEGER NOT NULL)");
        var read = _Dialect.Render(new SqlLockedRead("items", [new SqlKeyColumn("key", "k")], ["value"]));

        await using var reader = await _OpenAsync();
        await using var deferred = reader.BeginTransaction(deferred: true);
        await using (var command = reader.CreateCommand())
        {
            command.Transaction = deferred;
            command.CommandText = read;
            _Dialect.AddParameter(command, "k", SqlColumnType.KeyText(64), "absent");
            await using var result = await command.ExecuteReaderAsync(AbortToken);
            (await result.ReadAsync(AbortToken)).Should().BeFalse();
        }

        await using var writer = new SqliteConnection(_database.ConnectionString + ";Default Timeout=1");
        await writer.OpenAsync(AbortToken);
        // wall-clock: SQLite enforces its busy timeout in real time
        var waited = Stopwatch.StartNew();
        var act = () => writer.BeginTransactionAsync(AbortToken).AsTask();

        var busy = (await act.Should().ThrowAsync<SqliteException>()).Which;

        waited.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(500), "the writer waited out its busy timeout");
        _Dialect.Classify(busy).Should().Be(SqlErrorKind.LockTimeout);
        RelationalTransientFaults.IsTransient(busy, AbortToken).Should().BeTrue("a fresh transaction can clear it");
    }

    [Fact]
    public async Task should_classify_a_duplicate_key_as_a_unique_violation_and_not_transient()
    {
        await _ExecuteAsync("CREATE TABLE items (key TEXT NOT NULL PRIMARY KEY)");
        await _ExecuteAsync("INSERT INTO items VALUES ('k')");

        var act = () => _ExecuteAsync("INSERT INTO items VALUES ('k')");

        var duplicate = (await act.Should().ThrowAsync<SqliteException>()).Which;
        _Dialect.Classify(duplicate).Should().Be(SqlErrorKind.UniqueViolation);
        RelationalTransientFaults.IsTransient(duplicate, AbortToken).Should().BeFalse();
    }

    [Fact]
    public async Task should_draw_version_4_identifiers_the_driver_reads_as_guids()
    {
        var drawn = await _QueryAsync<Guid>(
            $"SELECT {_Dialect.NewGuid()} FROM (SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3)"
        );

        drawn.Should().HaveCount(3).And.OnlyHaveUniqueItems("each row draws its own");
        drawn.Should().AllSatisfy(id => id.Version.Should().Be(4));
    }

    [Fact]
    public async Task should_prefix_the_schema_onto_qualified_names()
    {
        var table = _Dialect.Qualify("headless", "fencing_leases");
        await _ExecuteAsync($"CREATE TABLE {table} (id INTEGER PRIMARY KEY)");

        table.Should().Be("\"headless_fencing_leases\"");
        (await _ScalarAsync<long>("SELECT count(*) FROM sqlite_schema WHERE name = 'headless_fencing_leases'"))
            .Should()
            .Be(1);
    }

    [Fact]
    public async Task should_clear_pooled_schema_cache_when_dropping_sqlite_schema()
    {
        await using var database = SqliteTestDatabase.Create();
        var unpooled = new SqliteConnectionStringBuilder(database.ConnectionString) { Pooling = false }.ToString();

        // Prime a pooled connection whose cached SQLite schema does not include the table created after DropSchemaAsync.
        await using (var stale = new SqliteConnection(database.ConnectionString))
        {
            await stale.OpenAsync(AbortToken);
            await using var prime = stale.CreateCommand();
            prime.CommandText = "SELECT count(*) FROM sqlite_schema;";
            await prime.ExecuteScalarAsync(AbortToken);
        }

        await database.DropSchemaAsync("cache_reset", AbortToken);

        await using (var creator = new SqliteConnection(unpooled))
        {
            await creator.OpenAsync(AbortToken);
            await using var create = creator.CreateCommand();
            create.CommandText = """CREATE TABLE "cache_reset_items" (id INTEGER PRIMARY KEY);""";
            await create.ExecuteNonQueryAsync(AbortToken);
        }

        // Hold an exclusive lock on a separate connection; if DropSchemaAsync left stale handles in the pool,
        // sqlite3_prepare_v2 fails immediately with SQLITE_ERROR (1, "no such table") instead of honoring CommandTimeout
        // and reporting SQLITE_BUSY (5).
        await using var writer = new SqliteConnection(unpooled);
        await writer.OpenAsync(AbortToken);
        await using (var begin = writer.CreateCommand())
        {
            begin.CommandText = "BEGIN EXCLUSIVE;";
            await begin.ExecuteNonQueryAsync(AbortToken);
        }

        try
        {
            await using var reader = new SqliteConnection(database.ConnectionString);
            await reader.OpenAsync(AbortToken);
            await using var select = reader.CreateCommand();
            select.CommandTimeout = 1;
            select.CommandText = """SELECT count(*) FROM "cache_reset_items";""";

            var act = () => select.ExecuteScalarAsync(AbortToken);

            (await act.Should().ThrowAsync<SqliteException>()).Which.SqliteErrorCode.Should().Be(5);
        }
        finally
        {
            await using var commit = writer.CreateCommand();
            commit.CommandText = "COMMIT;";
            await commit.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task should_detach_sqlite_yields_from_single_threaded_synchronization_context()
    {
        await _ExecuteAsync("CREATE TABLE sync_probe (id INTEGER PRIMARY KEY)");
        var shortTimeoutConnectionString = _database.ConnectionString + ";Default Timeout=1";
        await using var session = RelationalUnitOfWorkFixtureSupport.CreateSession();
        using var syncContext = new _SingleThreadedSynchronizationContext();
        Task? driverTask = null;

        async Task RunOnSyncContextAsync()
        {
            try
            {
                SynchronizationContext.Current.Should().BeSameAs(syncContext);

                // 1. OpenAutonomousAsync must detach onto the ThreadPool without posting back to syncContext.
                var postsBeforeOpen = syncContext.PostCount;
                await using (var openConn = new SqliteConnection(shortTimeoutConnectionString))
                {
                    openConn.RequiresAutonomousThreadPoolDetach.Should().BeTrue();
                    var openTask = openConn.OpenAutonomousAsync(AbortToken);
                    syncContext.PostCount.Should().Be(postsBeforeOpen);
                    await openTask;
                }

                // 2. SqlAutonomousRead.RunAsync must execute on the ThreadPool without blocking syncContext while a
                // writer holds an exclusive lock.
                var unpooledConnectionString = new SqliteConnectionStringBuilder(_database.ConnectionString)
                {
                    Pooling = false,
                }.ToString();
                await using (var exclusiveHolder = new SqliteConnection(unpooledConnectionString))
                {
                    await exclusiveHolder.OpenAsync(AbortToken);
                    await using (var begin = exclusiveHolder.CreateCommand())
                    {
                        begin.CommandText = "BEGIN EXCLUSIVE;";
                        await begin.ExecuteNonQueryAsync(AbortToken);
                    }

                    var postsBeforeRead = syncContext.PostCount;
                    SynchronizationContext? readCallbackContext = syncContext;
                    var readTask = SqlAutonomousRead
                        .RunAsync(
                            "sync-ctx-read",
                            () => new SqliteConnection(shortTimeoutConnectionString),
                            (conn, ct) =>
                            {
                                readCallbackContext = SynchronizationContext.Current;
                                using var cmd = conn.CreateCommand();
                                cmd.CommandText = "SELECT count(*) FROM sync_probe";
                                return Task.FromResult(
                                    Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture)
                                );
                            },
                            TimeProvider.System,
                            AbortToken
                        )
                        .AsTask();
                    readTask.IsCompleted.Should().BeFalse();
                    syncContext.PostCount.Should().Be(postsBeforeRead);

                    await Task.Yield();
                    await using (var commit = exclusiveHolder.CreateCommand())
                    {
                        commit.CommandText = "COMMIT;";
                        await commit.ExecuteNonQueryAsync(AbortToken);
                    }

                    (await readTask).Should().Be(0);
                    readCallbackContext.Should().BeNull();
                }

                // 3. SqlAutonomousTransaction.RunAsync must detach onto the ThreadPool without blocking syncContext or retrying.
                await using (var holder = await _OpenAsync())
                await using (var holding = await holder.BeginTransactionAsync(AbortToken))
                {
                    var postsBeforeTx = syncContext.PostCount;
                    var attempts = 0;
                    SynchronizationContext? txCallbackContext = syncContext;
                    var txTask = SqlAutonomousTransaction
                        .RunAsync(
                            "sync-ctx-write",
                            () => new SqliteConnection(shortTimeoutConnectionString),
                            async (conn, tx, ct) =>
                            {
                                Interlocked.Increment(ref attempts);
                                txCallbackContext = SynchronizationContext.Current;
                                await using var cmd = conn.CreateCommand();
                                cmd.Transaction = tx;
                                cmd.CommandText = "INSERT INTO sync_probe VALUES (1)";
                                return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                            },
                            TimeProvider.System,
                            AbortToken
                        )
                        .AsTask();
                    txTask.IsCompleted.Should().BeFalse();
                    syncContext.PostCount.Should().Be(postsBeforeTx);

                    // Yield on syncContext: if SqlAutonomousTransaction used Task.Yield(), its continuation would be
                    // queued ahead of holding.CommitAsync() and block syncContext until SQLITE_BUSY.
                    await Task.Yield();
                    await holding.CommitAsync(AbortToken);
                    (await txTask).Should().Be(1);
                    attempts.Should().Be(1);
                    txCallbackContext.Should().BeNull();
                }

                // 4. UnitOfWorkFactorySqliteExtensions.BeginAsync must not self-deadlock on syncContext either.
                await using (var holder = await _OpenAsync())
                await using (var holding = await holder.BeginTransactionAsync(AbortToken))
                await using (var contending = new SqliteConnection(shortTimeoutConnectionString))
                {
                    var postsBeforeBegin = syncContext.PostCount;
                    var beginTask = session.Factory.BeginAsync(contending, AbortToken).AsTask();
                    beginTask.IsCompleted.Should().BeFalse();
                    syncContext.PostCount.Should().Be(postsBeforeBegin);

                    await Task.Yield();
                    await holding.CommitAsync(AbortToken);
                    await using var unit = await beginTask;
                    await unit.CompleteAsync(AbortToken);
                }
            }
            finally
            {
                syncContext.Complete();
            }
        }

        syncContext.Post(_ => driverTask = RunOnSyncContextAsync(), state: null);
        syncContext.RunUntilComplete();
        await driverTask!;

        (await _ScalarAsync<long>("SELECT count(*) FROM sync_probe")).Should().Be(1);
    }

    private sealed class _SingleThreadedSynchronizationContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];
        private int _postCount;

        public int PostCount => Volatile.Read(ref _postCount);

        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref _postCount);
            _queue.Add((d, state));
        }

        public void Complete() => _queue.CompleteAdding();

        public void RunUntilComplete()
        {
            var previous = Current;
            SetSynchronizationContext(this);

            try
            {
                foreach (var (callback, state) in _queue.GetConsumingEnumerable())
                {
                    callback(state);
                }
            }
            finally
            {
                SetSynchronizationContext(previous);
            }
        }

        public void Dispose() => _queue.Dispose();
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _database.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    private Task<DateTimeOffset> _ShiftAsync(DateTimeOffset instant, TimeSpan duration, bool subtract)
    {
        return _ScalarAsync<DateTimeOffset>($"SELECT {_Dialect.ShiftByDuration("@at", "by", subtract)}", command =>
        {
            _Dialect.AddParameter(command, "at", SqlColumnType.Timestamp, instant);
            _Dialect.AddDuration(command, "by", duration);
        });
    }

    private Task<DateTimeOffset> _ReadEngineClockAsync()
    {
        // SQLite's own SQL, not the dialect's rendering, so a wrong dialect clock cannot agree with itself.
        return _ScalarAsync<DateTimeOffset>("SELECT strftime('%Y-%m-%d %H:%M:%f', 'now') || '+00:00'");
    }

    private async Task<T> _ScalarAsync<T>(string sql, Action<SqliteCommand>? bind = null)
    {
        return (await _QueryAsync<T>(sql, bind))[0];
    }

    private async Task<List<T>> _QueryAsync<T>(string sql, Action<SqliteCommand>? bind = null)
    {
        await using var connection = await _OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        bind?.Invoke(command);

        List<T> results = [];
        await using var reader = await command.ExecuteReaderAsync(AbortToken);

        while (await reader.ReadAsync(AbortToken))
        {
            results.Add(await reader.GetFieldValueAsync<T>(0, AbortToken));
        }

        return results;
    }

    private async Task _ExecuteAsync(string sql, Action<SqliteCommand>? bind = null)
    {
        await using var connection = await _OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        bind?.Invoke(command);
        await command.ExecuteNonQueryAsync(AbortToken);
    }

    private async Task<SqliteConnection> _OpenAsync()
    {
        var connection = new SqliteConnection(_database.ConnectionString);
        await connection.OpenAsync(AbortToken);

        return connection;
    }
}
