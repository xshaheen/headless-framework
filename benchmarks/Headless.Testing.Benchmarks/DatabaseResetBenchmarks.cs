// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text;
using BenchmarkDotNet.Attributes;
using Headless.Testing.AspNetCore;
using Npgsql;
using Respawn;
using Testcontainers.PostgreSql;

namespace Headless.Testing.Benchmarks;

public enum ResetAdapter
{
    /// <summary>Respawn's own PostgreSQL adapter: one truncate of every table.</summary>
    Postgres,

    /// <summary><see cref="HeadlessDbAdapter.PostgresDirtyTables"/>: a truncate of the tables holding rows.</summary>
    PostgresDirtyTables,
}

/// <summary>
/// One <see cref="DatabaseReset.ResetAsync"/> on a 150-table schema shaped like an application's: every table has a
/// primary key, a secondary index, and a text column that can spill to TOAST, and the last 100 tables each reference an
/// earlier one. Before each reset the iteration setup writes one row into <see cref="DirtyTables"/> tables, as a test
/// would; 3 is a typical integration test, 150 the worst case for the dirty-tables adapter.
/// </summary>
#pragma warning disable CA1001 // BenchmarkDotNet owns the lifecycle: GlobalCleanup disposes the connection and the token source.
[InvocationCount(1, 1)] // Each reset needs the rows its iteration setup wrote, under every job, --job included.
public class DatabaseResetBenchmarks
{
    private const int _Tables = 150;

    private const string _Image =
        "postgres:18.1-alpine3.23@sha256:aa6eb304ddb6dd26df23d05db4e5cb05af8951cda3e0dc57731b771e0ef4ab29";

    private PostgreSqlContainer? _container;
    private string _server = null!;
    private string _database = null!;
    private NpgsqlConnection _connection = null!;
    private DatabaseReset _reset = null!;
    private string _writeSql = null!;

    // DatabaseReset falls back to the xUnit test's token when given one that cannot cancel; outside a test run there
    // is none, so the benchmark passes a live token of its own.
    private readonly CancellationTokenSource _cancellation = new();

    [Params(ResetAdapter.Postgres, ResetAdapter.PostgresDirtyTables)]
    public ResetAdapter Adapter { get; set; }

    [Params(0, 3, 30, 150)]
    public int DirtyTables { get; set; }

    [GlobalSetup]
    public async Task SetupAsync()
    {
        _server = Environment.GetEnvironmentVariable("HEADLESS_BENCH_POSTGRES") ?? "";

        if (_server.Length == 0)
        {
            _container = new PostgreSqlBuilder(_Image).Build();
            await _container.StartAsync();
            _server = _container.GetConnectionString();
        }

        _database = $"reset_bench_{Guid.NewGuid():N}";
        await _ExecuteAsync(_server, $"CREATE DATABASE \"{_database}\"");

        var connectionString = new NpgsqlConnectionStringBuilder(_server) { Database = _database }.ConnectionString;
        _connection = new NpgsqlConnection(connectionString);
        await _connection.OpenAsync();
        await _ExecuteAsync(_connection, _SchemaSql());

        _reset = await DatabaseReset.CreateAsync(
            _connection,
            new DatabaseResetOptions
            {
                DbAdapter =
                    Adapter == ResetAdapter.Postgres ? DbAdapter.Postgres : HeadlessDbAdapter.PostgresDirtyTables,
            },
            _cancellation.Token
        );

        var write = new StringBuilder();

        for (var i = 0; i < DirtyTables; i++)
        {
            write.Append(CultureInfo.InvariantCulture, $"INSERT INTO bench.t{i:D3} (name) VALUES ('row');");
        }

        _writeSql = write.ToString();
    }

    [IterationSetup]
    public void WriteRows()
    {
        if (_writeSql.Length > 0)
        {
            _ExecuteAsync(_connection, _writeSql).GetAwaiter().GetResult();
        }
    }

    [Benchmark]
    public Task ResetAsync() => _reset.ResetAsync(_connection, _cancellation.Token);

    [GlobalCleanup]
    public async Task CleanupAsync()
    {
        await _connection.DisposeAsync();
        _cancellation.Dispose();
        NpgsqlConnection.ClearAllPools();
        await _ExecuteAsync(_server, $"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)");

        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    private static string _SchemaSql()
    {
        var sql = new StringBuilder("CREATE SCHEMA bench;");

        for (var i = 0; i < _Tables; i++)
        {
            // A nullable reference keeps every table writable on its own while still giving TRUNCATE a foreign-key graph.
            var reference =
                i >= 50
                    ? string.Create(
                        CultureInfo.InvariantCulture,
                        $", parent_id bigint REFERENCES bench.t{i - 50:D3} (id)"
                    )
                    : "";
            sql.Append(
                CultureInfo.InvariantCulture,
                $"""
                CREATE TABLE bench.t{i:D3} (
                    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                    name text NOT NULL,
                    created_at timestamptz NOT NULL DEFAULT now(){reference}
                );
                CREATE INDEX ix_t{i:D3}_name ON bench.t{i:D3} (name);
                """
            );
        }

        return sql.ToString();
    }

    private static async Task _ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await _ExecuteAsync(connection, sql);
    }

    private static async Task _ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // The text is this class's own DDL and generated names; nothing comes from input.
        command.CommandText = sql;
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync();
    }
}
#pragma warning restore CA1001
