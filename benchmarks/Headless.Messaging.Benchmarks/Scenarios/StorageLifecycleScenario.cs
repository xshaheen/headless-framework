// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Headless.Hosting.Schema;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

#pragma warning disable CA1303, MA0076 // Console report of a standalone scenario: not localized, and the invariant-culture numbers are only read by a person.
#pragma warning disable CA2100 // Every statement is a constant of this file; nothing is spliced from input.

namespace Headless.Messaging.Benchmarks.Scenarios;

/// <summary>
/// Runs one message's storage lifecycle on PostgreSQL and SQL Server, with no broker and no messaging host: store the
/// published row, mark it succeeded, store the received row, lease it with its attempt reserved, and mark it succeeded.
/// Each call commits on its own, so a lifecycle is five commits. Prints the rate, each call's mean latency, and where
/// each engine spent the time. Needs Docker or the two server variables:
/// <c>dotnet run -c Release --project benchmarks/Headless.Messaging.Benchmarks -- storage-lifecycle [seconds] [rounds] [relaxed]</c>.
/// </summary>
/// <remarks>
/// The engines take turns within a round, so a slow spell of the machine reaches both. The relaxed mode commits without
/// waiting for the log to reach the disk; it sizes the share of the time that is log flushes and is not a setting to run.
/// </remarks>
internal static class StorageLifecycleScenario
{
    // The images the integration fixtures pin (Headless.Testing.Testcontainers TestImages). SQL Server runs emulated on
    // an ARM64 host, so compare the two engines only on x86-64.
    private const string _PostgreSqlImage =
        "postgres:18.7@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328";

    private const string _SqlServerImage =
        "mcr.microsoft.com/mssql/server:2022-CU19-ubuntu-22.04@sha256:147ee765ff1db3b86ce6ec05908e51fd0dab2feda5dd85b2721f28c77ca305eb";

    private static readonly int[] _Workers = [1, 16, 64];

    private static readonly string[] _Operations =
    [
        "store pub",
        "pub succeeded",
        "store recv",
        "lease recv",
        "recv succeeded",
    ];

    public static async Task RunAsync(TimeSpan duration, int rounds, bool relaxed)
    {
        await using var postgreSql = await Engine.StartPostgreSqlAsync();
        await using var sqlServer = await Engine.StartSqlServerAsync();
        Engine[] engines = [postgreSql, sqlServer];

        foreach (var engine in engines)
        {
            Console.WriteLine($"{engine.Name}: {await engine.DescribeAsync()}");
            await _RunOnceAsync(engine, workers: 16, TimeSpan.FromSeconds(5)); // warm-up: pools, plans, JIT, file growth
        }

        Console.WriteLine();
        Console.WriteLine(
            $"{"engine", -11} {"commit", -8} {"workers", 7} {"round", 5} {"msgs/s", 8} {"errors", 6} "
                + string.Join(' ', _Operations.Select(static name => $"{name + " ms", 17}"))
        );

        var rates = new Dictionary<(string Engine, int Workers), List<double>>();
        foreach (var workers in _Workers)
        {
            for (var round = 1; round <= rounds; round++)
            {
                foreach (var engine in engines)
                {
                    await engine.SetRelaxedCommitAsync(relaxed);
                    await engine.ResetAsync();
                    var run = await _RunOnceAsync(engine, workers, duration);
                    var key = (engine.Name, workers);
                    rates.TryAdd(key, []);
                    rates[key].Add(run.Rate);
                    Console.WriteLine(
                        $"{engine.Name, -11} {(relaxed ? "relaxed" : "durable"), -8} {workers, 7} {round, 5} {run.Rate, 8:F0} {run.Errors, 6} "
                            + string.Join(' ', run.MeanMilliseconds.Select(static ms => $"{ms, 17:F2}"))
                    );

                    if (round == rounds)
                    {
                        await engine.ReportAsync(run.Completed);
                    }
                }
            }
        }

        Console.WriteLine();
        Console.WriteLine($"{"engine", -11} {"commit", -8} {"workers", 7} {"median/s", 9} {"min", 7} {"max", 7}");
        foreach (var ((engine, workers), values) in rates)
        {
            values.Sort();
            Console.WriteLine(
                $"{engine, -11} {(relaxed ? "relaxed" : "durable"), -8} {workers, 7} {values[values.Count / 2], 9:F0} {values[0], 7:F0} {values[^1], 7:F0}"
            );
        }
    }

    private sealed record Run(double Rate, long Completed, int Errors, double[] MeanMilliseconds);

    private static async Task<Run> _RunOnceAsync(Engine engine, int workers, TimeSpan duration)
    {
        var ticks = new long[_Operations.Length];
        long completed = 0;
        var errors = 0;
        var started = Stopwatch.GetTimestamp();

        await Task.WhenAll(
            Enumerable
                .Range(0, workers)
                .Select(_ =>
                    Task.Run(async () =>
                    {
                        while (Stopwatch.GetElapsedTime(started) < duration)
                        {
                            try
                            {
                                await _LifecycleAsync(engine.Storage, ticks);
                                Interlocked.Increment(ref completed);
                            }
                            catch (DbException)
                            {
                                Interlocked.Increment(ref errors);
                            }
                        }
                    })
                )
        );

        var elapsed = Stopwatch.GetElapsedTime(started);

        return new Run(
            completed / elapsed.TotalSeconds,
            completed,
            errors,
            [.. ticks.Select(total => total * 1000d / Stopwatch.Frequency / Math.Max(1, completed))]
        );
    }

    private static async Task _LifecycleAsync(IDataStorage storage, long[] ticks)
    {
        var id = Guid.NewGuid().ToString();
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = id,
            [Headers.MessageName] = "bench.lifecycle",
        };
        var message = new Message(headers, new { Data = new string('x', 512) });

        var mark = Stopwatch.GetTimestamp();
        var published = await storage.StoreMessageAsync("bench.lifecycle", message);
        lap(0);
        ensure(await storage.ChangePublishStateAsync(published, StatusName.Succeeded));
        lap(1);
        var received = await storage.StoreReceivedMessageAsync("bench.lifecycle", "bench.consumer", message);
        lap(2);
        received.InlineAttempts = 1;
        ensure(
            await storage.LeaseReceiveAndReserveAttemptAsync(
                received,
                TimeSpan.FromMinutes(5),
                originalInlineAttempts: 0
            )
        );
        lap(3);
        ensure(await storage.ChangeReceiveStateAsync(received, StatusName.Succeeded));
        lap(4);

        void lap(int operation)
        {
            var now = Stopwatch.GetTimestamp();
            Interlocked.Add(ref ticks[operation], now - mark);
            mark = now;
        }

        static void ensure(bool applied)
        {
            if (!applied)
            {
                throw new InvalidOperationException("A lifecycle step was refused, so the run measured nothing.");
            }
        }
    }

    /// <summary>One database server with the messaging schema applied to a database of its own.</summary>
    private sealed class Engine : IAsyncDisposable
    {
        private readonly IAsyncDisposable? _container;
        private readonly Func<DbConnection> _connect;
        private readonly bool _isSqlServer;
        private readonly IHost _host;
        private readonly string _server;
        private readonly string _database;

        private Engine(
            IAsyncDisposable? container,
            bool isSqlServer,
            string server,
            string connectionString,
            string database
        )
        {
            _server = server;
            _container = container;
            _isSqlServer = isSqlServer;
            _database = database;
            _connect = isSqlServer
                ? () => new SqlConnection(connectionString)
                : () => new NpgsqlConnection(connectionString);

            var builder = Host.CreateApplicationBuilder();
            builder.Logging.SetMinimumLevel(LogLevel.Error);
            builder.Services.AddHeadlessMessaging(setup =>
            {
                setup.UseInMemory();
                if (isSqlServer)
                {
                    setup.UseSqlServer(connectionString);
                }
                else
                {
                    setup.UsePostgreSql(connectionString);
                }
            });
            _host = builder.Build(); // never started: only the storage runs
            Storage = _host.Services.GetRequiredService<IDataStorage>();
        }

        public string Name => _isSqlServer ? "SQL Server" : "PostgreSQL";

        public IDataStorage Storage { get; }

        public static async Task<Engine> StartPostgreSqlAsync()
        {
            var database = $"lifecycle_bench_{Guid.NewGuid():N}";
            var server = Environment.GetEnvironmentVariable("HEADLESS_BENCH_POSTGRES") ?? "";
            IAsyncDisposable? container = null;
            if (server.Length == 0)
            {
                var postgreSql = new PostgreSqlBuilder(_PostgreSqlImage)
                    .WithCommand("-c", "shared_preload_libraries=pg_stat_statements", "-c", "track_wal_io_timing=on")
                    .Build();
                container = postgreSql;
                await postgreSql.StartAsync();
                server = postgreSql.GetConnectionString();
            }

            await using (var connection = new NpgsqlConnection(server))
            {
                await _ExecuteAsync(connection, $"CREATE DATABASE {database}");
            }

            var engine = new Engine(
                container,
                isSqlServer: false,
                server,
                new NpgsqlConnectionStringBuilder(server) { Database = database }.ConnectionString,
                database
            );
            await engine._ExecuteAsync("CREATE EXTENSION IF NOT EXISTS pg_stat_statements");
            await engine._host.Services.GetRequiredService<SchemaRunner>().ApplyAsync();

            return engine;
        }

        public static async Task<Engine> StartSqlServerAsync()
        {
            var database = $"lifecycle_bench_{Guid.NewGuid():N}";
            var server = Environment.GetEnvironmentVariable("HEADLESS_BENCH_SQLSERVER") ?? "";
            IAsyncDisposable? container = null;
            if (server.Length == 0)
            {
                var sqlServer = new MsSqlBuilder(_SqlServerImage).Build();
                container = sqlServer;
                await sqlServer.StartAsync();
                server = sqlServer.GetConnectionString();
            }

            var settings = new SqlConnectionStringBuilder(server) { TrustServerCertificate = true };
            await using (var connection = new SqlConnection(settings.ConnectionString))
            {
                await _ExecuteAsync(connection, $"CREATE DATABASE [{database}]");
            }

            settings.InitialCatalog = database;
            var engine = new Engine(container, isSqlServer: true, server, settings.ConnectionString, database);
            await engine._host.Services.GetRequiredService<SchemaRunner>().ApplyAsync();

            return engine;
        }

        public async Task<string> DescribeAsync()
        {
            var rows = await _QueryAsync(
                _isSqlServer
                    ? """
                    SELECT LEFT(@@VERSION, 60), 'compat', d.compatibility_level, 'rcsi', d.is_read_committed_snapshot_on,
                        'durability', d.delayed_durability_desc
                    FROM sys.databases AS d WHERE d.database_id = DB_ID()
                    """
                    : """
                    SELECT split_part(version(), ',', 1), 'fsync', current_setting('fsync'), 'synchronous_commit',
                        current_setting('synchronous_commit'), 'wal_sync_method', current_setting('wal_sync_method'),
                        'pg_trgm', EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'pg_trgm')
                    """
            );

            return string.Join(' ', rows[0]).ReplaceLineEndings(" ");
        }

        public Task SetRelaxedCommitAsync(bool relaxed)
        {
            // ALTER DATABASE applies to new sessions only on PostgreSQL, so the server-wide setting carries it.
            return _isSqlServer
                ? _ExecuteAsync(
                    $"ALTER DATABASE [{_database}] SET DELAYED_DURABILITY = {(relaxed ? "FORCED" : "DISABLED")}"
                )
                : _ExecuteAsync(
                    $"ALTER SYSTEM SET synchronous_commit = {(relaxed ? "off" : "on")}",
                    "SELECT pg_reload_conf()"
                );
        }

        /// <summary>Empties the message tables and the engine's counters, so each report covers one run.</summary>
        public Task ResetAsync()
        {
            return _isSqlServer
                ? _ExecuteAsync(
                    "TRUNCATE TABLE headless.MessagingPublished; TRUNCATE TABLE headless.MessagingReceived;",
                    "CHECKPOINT",
                    "DBCC FREEPROCCACHE WITH NO_INFOMSGS",
                    "DBCC SQLPERF('sys.dm_os_wait_stats', CLEAR) WITH NO_INFOMSGS"
                )
                : _ExecuteAsync(
                    "TRUNCATE headless.messaging_published, headless.messaging_received",
                    "CHECKPOINT",
                    "SELECT pg_stat_statements_reset()",
                    "SELECT pg_stat_reset_shared()"
                );
        }

        public async Task ReportAsync(long lifecycles)
        {
            if (!_isSqlServer)
            {
                await _PrintAsync(
                    "WAL flushes: count, mean ms, per lifecycle",
                    $"""
                    SELECT sum(fsyncs), round((sum(fsync_time) / nullif(sum(fsyncs), 0))::numeric, 3),
                        round(sum(fsyncs) / {lifecycles}.0, 2)
                    FROM pg_stat_io WHERE object = 'wal'
                    """
                );
                await _PrintAsync(
                    "statements: calls, mean ms, text",
                    """
                    SELECT calls, round(mean_exec_time::numeric, 3), left(regexp_replace(query, '\s+', ' ', 'g'), 110)
                    FROM pg_stat_statements WHERE query LIKE '%messaging_%' OR query IN ('COMMIT', 'BEGIN')
                    ORDER BY total_exec_time DESC LIMIT 8
                    """
                );

                return;
            }

            await _PrintAsync(
                "waits: type, count, total ms, mean ms, signal ms, ms per lifecycle",
                $"""
                SELECT TOP (8) wait_type, waiting_tasks_count, wait_time_ms,
                    CAST(wait_time_ms * 1.0 / waiting_tasks_count AS decimal(12, 3)), signal_wait_time_ms,
                    CAST(wait_time_ms * 1.0 / {lifecycles} AS decimal(12, 3))
                FROM sys.dm_os_wait_stats
                WHERE waiting_tasks_count > 0 AND wait_type NOT LIKE N'SLEEP%' AND wait_type NOT LIKE N'%QUEUE%'
                    AND wait_type NOT LIKE N'XE%' AND wait_type NOT LIKE N'HADR%' AND wait_type NOT LIKE N'QDS%'
                    AND wait_type NOT LIKE N'BROKER%' AND wait_type NOT LIKE N'%SLEEP' AND wait_type NOT LIKE N'PVS%'
                    AND wait_type NOT IN (N'DIRTY_PAGE_POLL', N'SOS_WORK_DISPATCHER', N'LAZYWRITER_SLEEP')
                ORDER BY wait_time_ms DESC
                """
            );
            await _PrintAsync(
                "statements: calls, mean elapsed us, mean cpu us, reads, text",
                """
                SELECT TOP (8) SUM(q.execution_count), SUM(q.total_elapsed_time) / SUM(q.execution_count),
                    SUM(q.total_worker_time) / SUM(q.execution_count), SUM(q.total_logical_reads) / SUM(q.execution_count),
                    MAX(LEFT(REPLACE(REPLACE(SUBSTRING(t.text, q.statement_start_offset / 2 + 1, 200), CHAR(13), ''), CHAR(10), ' '), 110))
                FROM sys.dm_exec_query_stats AS q CROSS APPLY sys.dm_exec_sql_text(q.sql_handle) AS t
                WHERE t.text LIKE N'%Messaging%' AND t.text NOT LIKE N'%dm_exec_query_stats%'
                GROUP BY q.query_hash
                ORDER BY SUM(q.total_elapsed_time) DESC
                """
            );
            await _PrintAsync(
                "log file since start: writes, mean write ms",
                """
                SELECT num_of_writes, CAST(io_stall_write_ms * 1.0 / NULLIF(num_of_writes, 0) AS decimal(12, 3))
                FROM sys.dm_io_virtual_file_stats(DB_ID(), 2)
                """
            );
            await _PrintAsync(
                "index waits: table, index, latch waits, latch ms, lock waits, lock ms",
                """
                SELECT TOP (8) OBJECT_NAME(s.object_id), i.name, s.page_latch_wait_count, s.page_latch_wait_in_ms,
                    s.row_lock_wait_count, s.row_lock_wait_in_ms
                FROM sys.dm_db_index_operational_stats(DB_ID(), NULL, NULL, NULL) AS s
                JOIN sys.indexes AS i ON i.object_id = s.object_id AND i.index_id = s.index_id
                WHERE OBJECT_NAME(s.object_id) LIKE N'Messaging%' AND s.page_latch_wait_count + s.row_lock_wait_count > 0
                ORDER BY s.page_latch_wait_in_ms + s.row_lock_wait_in_ms DESC
                """
            );
            await _PrintAsync(
                "server counters since start",
                """
                SELECT RTRIM(counter_name), cntr_value FROM sys.dm_os_performance_counters
                WHERE counter_name IN (N'Batch Requests/sec', N'SQL Compilations/sec', N'SQL Re-Compilations/sec')
                    OR (counter_name = N'Number of Deadlocks/sec' AND instance_name = N'_Total')
                """
            );
        }

        private async Task _PrintAsync(string title, string sql)
        {
            Console.WriteLine($"    {title}");
            foreach (var row in await _QueryAsync(sql))
            {
                Console.WriteLine("      " + string.Join(" | ", row));
            }
        }

        private async Task<List<string[]>> _QueryAsync(string sql)
        {
            await using var connection = _connect();
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await using var reader = await command.ExecuteReaderAsync();
            var rows = new List<string[]>();
            while (await reader.ReadAsync())
            {
                var row = new string[reader.FieldCount];
                for (var i = 0; i < row.Length; i++)
                {
                    row[i] = Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture) ?? "";
                }

                rows.Add(row);
            }

            return rows;
        }

        private async Task _ExecuteAsync(params string[] statements)
        {
            await using var connection = _connect();
            foreach (var statement in statements)
            {
                await _ExecuteAsync(connection, statement);
            }
        }

        private static async Task _ExecuteAsync(DbConnection connection, string sql)
        {
            if (connection.State is System.Data.ConnectionState.Closed)
            {
                await connection.OpenAsync();
            }

            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            _host.Dispose();
            if (_container is not null)
            {
                await _container.DisposeAsync();

                return;
            }

            // A server the caller named keeps running, so the scenario drops only the database it created there and puts
            // the server-wide commit setting back.
            if (_isSqlServer)
            {
                await _ExecuteAsync(
                    $"USE master; ALTER DATABASE [{_database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_database}]"
                );

                return;
            }

            await _ExecuteAsync("ALTER SYSTEM RESET synchronous_commit", "SELECT pg_reload_conf()");
            NpgsqlConnection.ClearAllPools();
            await using var admin = new NpgsqlConnection(_server);
            await _ExecuteAsync(admin, $"DROP DATABASE {_database} WITH (FORCE)");
        }
    }
}
