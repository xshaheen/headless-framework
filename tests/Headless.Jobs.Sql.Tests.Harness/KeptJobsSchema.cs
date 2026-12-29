// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Hosting.Schema;
using Headless.Testing.Database;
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

    /// <summary>The tables a host works on: those of every feature it registered, which its schema contributions create.</summary>
    public sealed class Tables
    {
        private readonly HashSet<string> _features;

        private Tables(HashSet<string> features)
        {
            _features = features;
        }

        /// <summary>Reads them from the host's own registrations.</summary>
        public static Tables Of(IHost host, bool withProbeTable)
        {
            HashSet<string> features =
            [
                with(StringComparer.Ordinal),
                .. host.Services.GetServices<SchemaContribution>().Select(x => $"{x.Schema}.{x.Feature}"),
            ];

            if (withProbeTable)
            {
                features.Add("jobs_probe");
            }

            return new Tables(features);
        }

        /// <summary>
        /// Whether a host that needs <paramref name="needed" /> can work on these. Tables of a feature it does not use
        /// stay empty and unread.
        /// </summary>
        public bool Covers(Tables needed) => needed._features.IsSubsetOf(_features);
    }
}
