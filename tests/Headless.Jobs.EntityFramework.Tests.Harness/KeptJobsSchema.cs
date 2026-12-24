// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Hosting.Schema;
using Headless.Testing.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// Keeps a fixture database's tables from one test to the next, so that the suite does not create them for every test.
/// A host that needs the tables already there starts on them emptied. A host that needs others, or one that follows a
/// test that changed the catalog, still starts on a database rebuilt from nothing.
/// </summary>
public sealed class KeptJobsSchema
{
    // Each part counts a catalog's rows and takes its newest change, so creating, altering, or dropping a table, index,
    // column, constraint, or trigger moves the text. 16384 is the first object id a user object can have.
    private const string _PostgreSqlCatalogVersion = """
        SELECT concat_ws(':',
            (SELECT concat(count(*), '/', max(xmin::text::bigint)) FROM pg_class WHERE oid >= 16384),
            (SELECT concat(count(*), '/', max(xmin::text::bigint)) FROM pg_attribute WHERE attrelid >= 16384),
            (SELECT concat(count(*), '/', max(xmin::text::bigint)) FROM pg_index WHERE indexrelid >= 16384),
            (SELECT concat(count(*), '/', max(xmin::text::bigint)) FROM pg_constraint WHERE oid >= 16384),
            (SELECT concat(count(*), '/', max(xmin::text::bigint)) FROM pg_trigger WHERE oid >= 16384));
        """;

    // A table's modify_date also moves when one of its indexes is created or altered, but not when one is dropped.
    private const string _SqlServerCatalogVersion = """
        SELECT CONCAT(
            (SELECT CONCAT(COUNT(*), '/', SUM(CAST(object_id AS bigint)), '/', CONVERT(varchar(23), MAX(modify_date), 121))
             FROM sys.objects WHERE is_ms_shipped = 0), ':',
            (SELECT CONCAT(COUNT(*), '/', SUM(CAST(i.is_disabled AS int)))
             FROM sys.indexes i JOIN sys.objects o ON o.object_id = i.object_id WHERE o.is_ms_shipped = 0));
        """;

    private Tables? _tables;
    private DatabaseReset? _reset;

    // Null until the tables a host asked for exist.
    private string? _catalogVersion;

    /// <summary>
    /// Empties the kept tables and returns true when they cover <paramref name="needed" /> and no test changed them.
    /// Otherwise the caller rebuilds the database for that host and calls <see cref="KeepAsync" />.
    /// </summary>
    public async Task<bool> TryEmptyAsync(
        IJobsCoordinationFixture fixture,
        Tables needed,
        CancellationToken cancellationToken
    )
    {
        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        if (
            _catalogVersion is null
            || !_tables!.Covers(needed)
            || !string.Equals(
                _catalogVersion,
                await _ReadCatalogVersionAsync(connection, _reset!.Engine, cancellationToken),
                StringComparison.Ordinal
            )
        )
        {
            _catalogVersion = null;
            _tables = needed;

            return false;
        }

        await _reset.ResetAsync(connection, cancellationToken);
        // The reset is a change too: PostgreSQL gives a truncated table new files, and SQL Server switches the constraints
        // of tables that reference each other off and on again.
        _catalogVersion = await _ReadCatalogVersionAsync(connection, _reset.Engine, cancellationToken);

        return true;
    }

    /// <summary>Keeps the tables just created for the host <see cref="TryEmptyAsync" /> was last asked about.</summary>
    public async Task KeepAsync(IJobsCoordinationFixture fixture, CancellationToken cancellationToken)
    {
        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        // Deleted rows leave their pages in a PostgreSQL table until a vacuum. The planner counts those pages, so a test
        // that checks an index choice would depend on the tests before it. A truncated table is as small as a new one.
        _reset = await DatabaseReset.CreateAsync(
            connection,
            new DatabaseResetOptions { PostgreSqlStrategy = PostgreSqlResetStrategy.DirtyTruncate },
            cancellationToken
        );
        _catalogVersion = await _ReadCatalogVersionAsync(connection, _reset.Engine, cancellationToken);
    }

    private static async Task<string?> _ReadCatalogVersionAsync(
        DbConnection connection,
        DatabaseResetEngine engine,
        CancellationToken cancellationToken
    )
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            engine == DatabaseResetEngine.PostgreSql ? _PostgreSqlCatalogVersion : _SqlServerCatalogVersion;

        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    /// <summary>The tables a host works on: its store's, and those its features create when it starts.</summary>
    public sealed class Tables
    {
        private readonly string _store;
        private readonly HashSet<string> _features;

        private Tables(string store, HashSet<string> features)
        {
            _store = store;
            _features = features;
        }

        /// <summary>
        /// Reads them from the host's own model and registrations. A host that is not started creates no feature tables.
        /// </summary>
        public static Tables Of<TDbContext>(IHost host, bool start, bool withProbeTable)
            where TDbContext : DbContext
        {
            using var scope = host.Services.CreateScope();
            var model = scope.ServiceProvider.GetRequiredService<TDbContext>().Model.GetRelationalModel();
            HashSet<string> features = [with(StringComparer.Ordinal)];
            if (start)
            {
                features.UnionWith(
                    host.Services.GetServices<SchemaContribution>().Select(x => $"{x.Schema}.{x.Feature}")
                );
            }

            if (withProbeTable)
            {
                features.Add("jobs_probe");
            }

            return new Tables(
                string.Join('\n', model.Tables.Select(_Describe).Order(StringComparer.Ordinal)),
                features
            );
        }

        /// <summary>
        /// Whether a host that needs <paramref name="needed" /> can work on these. Tables of a feature it does not use
        /// stay empty and unread.
        /// </summary>
        public bool Covers(Tables needed) =>
            string.Equals(_store, needed._store, StringComparison.Ordinal) && needed._features.IsSubsetOf(_features);

        // Two contexts of one type can still map different schemas, names, or columns.
        private static string _Describe(ITable table)
        {
            var columns = table.Columns.Select(x => $"{x.Name} {x.StoreType} {(x.IsNullable ? "null" : "not null")}");
            var indexes = table.Indexes.Select(x => x.IsUnique ? $"unique {x.Name}" : x.Name);

            return $"{table.Schema}.{table.Name} ({string.Join(", ", columns)}) [{string.Join(", ", indexes)}]";
        }
    }
}
