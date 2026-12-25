// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Npgsql;
using StackExchange.Redis;
using StackExchange.Redis.Profiling;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;

namespace Headless.Request.Benchmarks;

/// <summary>
/// A throwaway PostgreSQL database and a throwaway Redis server for one run. The database lives on the server
/// <c>HEADLESS_BENCH_POSTGRES</c> names (an admin connection string, with <c>pg_stat_statements</c> preloaded) or on a
/// container started for the run. Redis is always a container, because a cold pass empties it.
/// </summary>
internal sealed class BenchmarkServers : IAsyncDisposable
{
    // The images the integration fixtures pin (Headless.Testing.Testcontainers TestImages).
    private const string _PostgreSqlImage =
        "postgres:18.7@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328";

    private const string _RedisImage =
        "redis:7-alpine@sha256:6ab0b6e7381779332f97b8ca76193e45b0756f38d4c0dcda72dbb3c32061ab99";

    private readonly string _database = $"request_bench_{Guid.NewGuid():N}";
    private readonly RedisContainer _redis = new RedisBuilder(_RedisImage).Build();
    private PostgreSqlContainer? _postgres;
    private string _server = "";
    private ProfilingSession? _session;

    public string ConnectionString { get; private set; } = "";

    public IConnectionMultiplexer Redis { get; private set; } = null!;

    public async Task StartAsync()
    {
        await _redis.StartAsync();
        Redis = await ConnectionMultiplexer.ConnectAsync(_redis.GetConnectionString());
        Redis.RegisterProfiler(() => _session);
        _server = Environment.GetEnvironmentVariable("HEADLESS_BENCH_POSTGRES") ?? "";

        if (_server.Length == 0)
        {
            _postgres = new PostgreSqlBuilder(_PostgreSqlImage)
                .WithCommand("-c", "shared_preload_libraries=pg_stat_statements")
                .Build();
            await _postgres.StartAsync();
            _server = _postgres.GetConnectionString();
        }

        await _ExecuteAsync(_server, $"CREATE DATABASE \"{_database}\"");
        ConnectionString = new NpgsqlConnectionStringBuilder(_server) { Database = _database }.ConnectionString;
        await _ExecuteAsync(ConnectionString, "CREATE EXTENSION pg_stat_statements");
    }

    public async Task FlushRedisAsync()
    {
        // Through the container, because the shared connection is the host's and does not allow admin commands.
        var result = await _redis.ExecAsync(["redis-cli", "FLUSHALL"]);

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"FLUSHALL failed: {result.Stderr}");
        }
    }

    /// <summary>Runs <paramref name="action"/> and returns what reached each server because of it.</summary>
    public async Task<(Dictionary<string, long> Sql, Dictionary<string, long> Redis)> CountAsync(Action action)
    {
        var before = await _ReadStatementsAsync();
        _session = new ProfilingSession();
        action();
        var commands = _session.FinishProfiling();
        _session = null;
        var sql = await _ReadStatementsAsync();

        // Totals only grow, and only this run uses the database, so the difference is the action's own work. Resetting
        // them instead would clear the counts of every other database on a shared server.
        foreach (var (statement, calls) in before)
        {
            sql[statement] -= calls;
        }

        return (
            sql.Where(x => x.Value > 0).ToDictionary(StringComparer.Ordinal),
            commands
                .GroupBy(x => x.Command, StringComparer.Ordinal)
                .ToDictionary(x => x.Key, x => (long)x.Count(), StringComparer.Ordinal)
        );
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();

        if (_server.Length > 0)
        {
            await _ExecuteAsync(_server, $"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)");
        }

        if (_postgres is not null)
        {
            await _postgres.DisposeAsync();
        }

        if (Redis is not null)
        {
            await Redis.DisposeAsync();
        }

        await _redis.DisposeAsync();
    }

    private async Task<Dictionary<string, long>> _ReadStatementsAsync()
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT query, sum(calls)::bigint
            FROM pg_stat_statements
            WHERE dbid = (SELECT oid FROM pg_database WHERE datname = current_database())
              AND query NOT LIKE '%pg_stat_statements%'
            GROUP BY query
            """,
            connection
        );
        var statements = new Dictionary<string, long>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            statements[reader.GetString(0)] = reader.GetInt64(1);
        }

        return statements;
    }

    private static async Task _ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
#pragma warning disable CA2100 // The only interpolated value is the database name this class generated from a Guid.
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync();
    }
}
