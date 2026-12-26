// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Headless.EntityFramework.Benchmarks.RunCost;

public sealed class RunProbeRow
{
    public int Id { get; init; }

    public int Value { get; init; }
}

public sealed class RunProbeDb(DbContextOptions<RunProbeDb> options) : DbContext(options)
{
    public DbSet<RunProbeRow> Rows => Set<RunProbeRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<RunProbeRow>(row =>
        {
            row.ToTable("run_probe_rows");
            row.Property(x => x.Id).HasColumnName("id");
            row.Property(x => x.Value).HasColumnName("value");
        });
}

/// <summary>
/// Bytes per transaction of <c>RunAsync</c>, with a block that captures its values and with a static block that takes
/// them as a state, next to the same transaction written by hand. The empty block is the framework's own cost, and the
/// one-row insert shows how much of a real command that is. A block without a database and one that opens a connection
/// of its own have no state form, so they show only what the runner costs. The host has no environment, so nothing is
/// rehearsed.
/// </summary>
internal static class UnitOfWorkRunProbe
{
    private static readonly string? _Pg = Environment.GetEnvironmentVariable("HEADLESS_BENCH_POSTGRES");

    // Shared, so a call that opens a connection of its own meets the same table.
    private const string _Sqlite = "Data Source=run-probe;Mode=Memory;Cache=Shared";

    private static readonly int _Iterations = int.Parse(
        Environment.GetEnvironmentVariable("HEADLESS_PROBE_ITERS") ?? "3000",
        CultureInfo.InvariantCulture
    );

    public static async Task RunAsync()
    {
        if (_Pg is null)
        {
            await _RunAsync(postgres: null).ConfigureAwait(false);

            return;
        }

        // The variable names a server, so the run gets a database of its own there and leaves nothing behind.
        var postgres = new NpgsqlConnectionStringBuilder(_Pg) { Database = $"runprobe_{Guid.NewGuid():N}" };
        var options = new DbContextOptionsBuilder<RunProbeDb>().UseNpgsql(postgres.ConnectionString);
        await using var database = new RunProbeDb(options.Options);
        await database.GetService<IRelationalDatabaseCreator>().CreateAsync().ConfigureAwait(false);

        try
        {
            await _RunAsync(postgres.ConnectionString).ConfigureAwait(false);
        }
        finally
        {
            await database.Database.EnsureDeletedAsync().ConfigureAwait(false);
        }
    }

    private static async Task _RunAsync(string? postgres)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddUnitOfWork();
        services.AddEntityFrameworkUnitOfWork();
        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();

        await using var dataSource = postgres is null ? null : NpgsqlDataSource.Create(postgres);
        await using DbConnection connection = dataSource is null
            ? new SqliteConnection(_Sqlite)
            : dataSource.CreateConnection();
        await connection.OpenAsync().ConfigureAwait(false);
        var options = new DbContextOptionsBuilder<RunProbeDb>();

        if (connection is NpgsqlConnection npgsql)
        {
            options.UseNpgsql(npgsql);
        }
        else
        {
            options.UseSqlite(connection);
        }

        await using var db = new RunProbeDb(options.Options);
        await _CreateTableAsync(connection).ConfigureAwait(false);

#pragma warning disable CA1303 // Benchmark console output, not user-facing text to localize.
        Console.WriteLine(postgres is null ? "provider: SQLite in memory" : "provider: PostgreSQL");
#pragma warning restore CA1303

        await _ReportAsync("no database", "capture", insert: false, value =>
                factory.RunAsync((_, ct) => value < 0 ? Task.FromCanceled(ct) : Task.CompletedTask)
            )
            .ConfigureAwait(false);

        foreach (var insert in new[] { false, true })
        {
            var ef = new EfCalls(factory, db, insert);
            await _ReportAsync("EF Core", "by hand", insert, ef.ByHandAsync).ConfigureAwait(false);
            await _ReportAsync("EF Core", "capture", insert, ef.CaptureAsync).ConfigureAwait(false);
            await _ReportAsync("EF Core", "capture, result", insert, ef.CaptureResultAsync).ConfigureAwait(false);
            await _ReportAsync("EF Core", "state", insert, ef.StateAsync).ConfigureAwait(false);
            await _ReportAsync("EF Core", "state, result", insert, ef.StateResultAsync).ConfigureAwait(false);

            var raw = new ConnectionCalls(factory, connection, insert);
            await _ReportAsync("connection", "by hand", insert, raw.ByHandAsync).ConfigureAwait(false);
            await _ReportAsync("connection", "capture", insert, raw.CaptureAsync).ConfigureAwait(false);
            await _ReportAsync("connection", "capture, result", insert, raw.CaptureResultAsync).ConfigureAwait(false);
            await _ReportAsync("connection", "state", insert, raw.StateAsync).ConfigureAwait(false);
            await _ReportAsync("connection", "state, result", insert, raw.StateResultAsync).ConfigureAwait(false);

            var own = new OwnConnectionCalls(factory, dataSource, insert);
            await _ReportAsync("own conn", "by hand", insert, own.ByHandAsync).ConfigureAwait(false);
            await _ReportAsync("own conn", "capture", insert, own.CaptureAsync).ConfigureAwait(false);
        }
    }

    private static async Task _CreateTableAsync(DbConnection connection)
    {
        await using var command = connection.CreateCommand();

#pragma warning disable CA2100 // Both command texts are constants; the rule does not see through the conditional.
        command.CommandText =
            connection is NpgsqlConnection
                ? "CREATE UNLOGGED TABLE run_probe_rows (id INTEGER GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY, value INTEGER NOT NULL)"
                : "CREATE TABLE run_probe_rows (id INTEGER PRIMARY KEY, value INTEGER NOT NULL)";
#pragma warning restore CA2100

        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private static async Task _ReportAsync(string path, string form, bool insert, Func<int, Task> call)
    {
        for (var i = 0; i < Math.Max(500, _Iterations / 3); i++)
        {
            await call(i).ConfigureAwait(false);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        const int batches = 5;
        var perBatch = _Iterations / batches;
        var bytes = double.MaxValue;
        var microseconds = double.MaxValue;

        for (var batch = 0; batch < batches; batch++)
        {
            var before = GC.GetTotalAllocatedBytes(precise: true);
            var watch = Stopwatch.StartNew();

            for (var i = 0; i < perBatch; i++)
            {
                await call(i).ConfigureAwait(false);
            }

            watch.Stop();
            bytes = Math.Min(bytes, (GC.GetTotalAllocatedBytes(precise: true) - before) / (double)perBatch);
            microseconds = Math.Min(microseconds, watch.Elapsed.TotalMicroseconds / perBatch);
        }

        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"  {path, -11} {(insert ? "insert" : "empty"), -6} {form, -15} {bytes, 9:F0} B {microseconds, 8:F1} us"
            )
        );
    }

    private sealed class EfCalls(IUnitOfWorkFactory factory, RunProbeDb db, bool insert)
    {
        public async Task ByHandAsync(int value)
        {
            await using var transaction = await db.Database.BeginTransactionAsync().ConfigureAwait(false);
            await _WorkAsync(db, insert, value, CancellationToken.None).ConfigureAwait(false);
            await transaction.CommitAsync().ConfigureAwait(false);
        }

        public Task CaptureAsync(int value)
        {
            var (context, inserts) = (db, insert);

            return factory.RunAsync(context, (_, ct) => _WorkAsync(context, inserts, value, ct));
        }

        public Task<int> CaptureResultAsync(int value)
        {
            var (context, inserts) = (db, insert);

            return factory.RunAsync(context, (_, ct) => _WorkWithResultAsync(context, inserts, value, ct));
        }

        public Task StateAsync(int value) =>
            factory.RunAsync(db, (db, insert, value), static (_, state, ct) =>
                _WorkAsync(state.db, state.insert, state.value, ct)
            );

        public Task<int> StateResultAsync(int value) =>
            factory.RunAsync(db, (db, insert, value), static (_, state, ct) =>
                _WorkWithResultAsync(state.db, state.insert, state.value, ct)
            );

        private static async Task _WorkAsync(RunProbeDb db, bool insert, int value, CancellationToken ct)
        {
            if (insert)
            {
                db.Rows.Add(new RunProbeRow { Value = value });
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                db.ChangeTracker.Clear();
            }
        }

        private static async Task<int> _WorkWithResultAsync(RunProbeDb db, bool insert, int value, CancellationToken ct)
        {
            await _WorkAsync(db, insert, value, ct).ConfigureAwait(false);

            return 0;
        }
    }

    private sealed class ConnectionCalls(IUnitOfWorkFactory factory, DbConnection connection, bool insert)
    {
        public async Task ByHandAsync(int value)
        {
            await using var transaction = await connection.BeginTransactionAsync().ConfigureAwait(false);
            await _InsertAsync(connection, transaction, insert, value, CancellationToken.None).ConfigureAwait(false);
            await transaction.CommitAsync().ConfigureAwait(false);
        }

        public Task CaptureAsync(int value)
        {
            var inserts = insert;

            return connection is NpgsqlConnection npgsql
                ? factory.RunAsync(npgsql, (unit, ct) => _WorkAsync(unit, inserts, value, ct))
                : factory.RunAsync((SqliteConnection)connection, (unit, ct) => _WorkAsync(unit, inserts, value, ct));
        }

        public Task<int> CaptureResultAsync(int value)
        {
            var inserts = insert;

            return connection is NpgsqlConnection npgsql
                ? factory.RunAsync(npgsql, (unit, ct) => _WorkWithResultAsync(unit, inserts, value, ct))
                : factory.RunAsync((SqliteConnection)connection, (unit, ct) =>
                    _WorkWithResultAsync(unit, inserts, value, ct)
                );
        }

        public Task StateAsync(int value) =>
            connection is NpgsqlConnection npgsql
                ? factory.RunAsync(npgsql, (insert, value), static (unit, state, ct) =>
                    _WorkAsync(unit, state.insert, state.value, ct)
                )
                : factory.RunAsync((SqliteConnection)connection, (insert, value), static (unit, state, ct) =>
                    _WorkAsync(unit, state.insert, state.value, ct)
                );

        public Task<int> StateResultAsync(int value) =>
            connection is NpgsqlConnection npgsql
                ? factory.RunAsync(npgsql, (insert, value), static (unit, state, ct) =>
                    _WorkWithResultAsync(unit, state.insert, state.value, ct)
                )
                : factory.RunAsync((SqliteConnection)connection, (insert, value), static (unit, state, ct) =>
                    _WorkWithResultAsync(unit, state.insert, state.value, ct)
                );

        private static Task _WorkAsync(IUnitOfWork unit, bool insert, int value, CancellationToken ct)
        {
            var resource = (IRelationalUnitOfWorkResource)unit.Resource!;

            return _InsertAsync(resource.Connection, resource.Transaction, insert, value, ct);
        }

        private static async Task<int> _WorkWithResultAsync(
            IUnitOfWork unit,
            bool insert,
            int value,
            CancellationToken ct
        )
        {
            await _WorkAsync(unit, insert, value, ct).ConfigureAwait(false);

            return 0;
        }
    }

    private sealed class OwnConnectionCalls(IUnitOfWorkFactory factory, NpgsqlDataSource? dataSource, bool insert)
    {
        public async Task ByHandAsync(int value)
        {
            await using DbConnection connection = dataSource is null
                ? new SqliteConnection(_Sqlite)
                : dataSource.CreateConnection();
            await connection.OpenAsync().ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync().ConfigureAwait(false);
            await _InsertAsync(connection, transaction, insert, value, CancellationToken.None).ConfigureAwait(false);
            await transaction.CommitAsync().ConfigureAwait(false);
        }

        public Task CaptureAsync(int value)
        {
            var inserts = insert;

            return dataSource is null
                ? factory.RunAsync(
                    static _ => ValueTask.FromResult(new SqliteConnection(_Sqlite)),
                    (unit, connection, ct) => _InsertAsync(connection, _TransactionOf(unit), inserts, value, ct)
                )
                : factory.RunAsync(dataSource, (unit, connection, ct) =>
                    _InsertAsync(connection, _TransactionOf(unit), inserts, value, ct)
                );
        }

        private static DbTransaction _TransactionOf(IUnitOfWork unit) =>
            ((IRelationalUnitOfWorkResource)unit.Resource!).Transaction;
    }

    private static async Task _InsertAsync(
        DbConnection connection,
        DbTransaction transaction,
        bool insert,
        int value,
        CancellationToken ct
    )
    {
        if (insert)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO run_probe_rows (value) VALUES (@value)";
            var parameter = command.CreateParameter();
            parameter.ParameterName = "value";
            parameter.Value = value;
            command.Parameters.Add(parameter);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }
}
