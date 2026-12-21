// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Text;

namespace Headless.Testing.Database.Internal;

#pragma warning disable CA2100 // SQL text is generated strictly from catalog-discovered quoted identifiers and static templates.
internal sealed class SqliteDatabaseResetter : IDatabaseResetter
{
    // Stays comfortably below SQLITE_MAX_COMPOUND_SELECT (default 500).
    private const int _ProbeChunkSize = 250;

    // pragma_table_list (SQLite 3.37+) classifies shadow tables of FTS/R-Tree virtual tables directly as type='shadow',
    // avoiding suffix heuristics, and ESCAPE '\' prevents '_' from acting as a wildcard against user tables like sqlite1x.
    private const string _DiscoverTablesSql = """
        SELECT name
        FROM pragma_table_list
        WHERE schema = 'main'
          AND type IN ('table', 'virtual')
          AND name NOT LIKE 'sqlite\_%' ESCAPE '\'
        ORDER BY name;
        """;

    private readonly string[] _quotedTables;
    private readonly IReadOnlyList<string> _probeBatches;
    private readonly TimeSpan? _commandTimeout;

    private SqliteDatabaseResetter(string[] quotedTables, TimeSpan? commandTimeout)
    {
        _quotedTables = quotedTables;
        _probeBatches = BuildProbeBatches(quotedTables);
        _commandTimeout = commandTimeout;
    }

    public static async Task<(IDatabaseResetter Resetter, IReadOnlyList<DatabaseTable> Tables)> CreateAsync(
        DbConnection connection,
        DatabaseResetOptions options,
        IReadOnlyList<DatabaseTable> preservedTables,
        CancellationToken cancellationToken
    )
    {
        var tableNames = await _DiscoverTablesAsync(connection, options.CommandTimeout, cancellationToken)
            .ConfigureAwait(false);

        var discoveredTables = new List<DatabaseTable>(tableNames.Count);

        foreach (var name in tableNames)
        {
            discoveredTables.Add(new DatabaseTable(name));
        }

        // SQLite has no multi-schema namespace; schema-qualified preserved entries (such as SchemaContribution entries
        // with Schema = "main" or "app") match by table name case-insensitively.
        var tablesToReset = DatabaseResetSupport.FilterTables(
            discoveredTables,
            options,
            preservedTables,
            StringComparer.OrdinalIgnoreCase,
            ignoreSchema: true
        );

        var quoted = new string[tablesToReset.Count];

        for (var i = 0; i < tablesToReset.Count; i++)
        {
            quoted[i] = _QuoteIdentifier(tablesToReset[i].Name);
        }

        return (new SqliteDatabaseResetter(quoted, options.CommandTimeout), tablesToReset);
    }

    public async Task ResetAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        if (_quotedTables.Length == 0)
        {
            return;
        }

        var dirtyIndices = await _FindDirtyTableIndicesAsync(connection, cancellationToken).ConfigureAwait(false);

        if (dirtyIndices.Count == 0)
        {
            return;
        }

        var deleteSql = new StringBuilder();

        foreach (var index in dirtyIndices)
        {
            deleteSql.Append("DELETE FROM ").Append(_quotedTables[index]).AppendLine(";");
        }

        // CRITICAL: SQLite treats PRAGMA foreign_keys as a no-op inside any active transaction, so we must read and
        // toggle it OUTSIDE the transaction and restore its original value in finally.
        var foreignKeysEnabled = await _ReadForeignKeysEnabledAsync(connection, cancellationToken)
            .ConfigureAwait(false);

        if (foreignKeysEnabled)
        {
            await _ExecuteNonQueryAsync(connection, transaction: null, "PRAGMA foreign_keys = OFF;", cancellationToken)
                .ConfigureAwait(false);
        }

        Exception? primaryFailure = null;

        try
        {
            await using var transaction = await connection
                .BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);

            await _ExecuteNonQueryAsync(connection, transaction, deleteSql.ToString(), cancellationToken)
                .ConfigureAwait(false);

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            primaryFailure = ex;
            throw;
        }
        finally
        {
            if (foreignKeysEnabled)
            {
                try
                {
                    await _ExecuteNonQueryAsync(
                            connection,
                            transaction: null,
                            "PRAGMA foreign_keys = ON;",
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);
                }
                catch (Exception restoreEx) when (primaryFailure is not null)
                {
                    primaryFailure.Data["SqliteForeignKeysRestoreException"] = restoreEx;
                }
            }
        }
    }

    internal static List<string> BuildProbeBatches(string[] quotedTables)
    {
        if (quotedTables.Length == 0)
        {
            return [];
        }

        var batches = new List<string>((quotedTables.Length + _ProbeChunkSize - 1) / _ProbeChunkSize);

        for (var offset = 0; offset < quotedTables.Length; offset += _ProbeChunkSize)
        {
            var end = Math.Min(offset + _ProbeChunkSize, quotedTables.Length);
            var sql = new StringBuilder();

            for (var i = offset; i < end; i++)
            {
                if (i > offset)
                {
                    sql.Append(" UNION ALL ");
                }

                sql.Append(CultureInfo.InvariantCulture, $"SELECT {i} WHERE EXISTS (SELECT 1 FROM ")
                    .Append(quotedTables[i])
                    .Append(')');
            }

            sql.Append(';');
            batches.Add(sql.ToString());
        }

        return batches;
    }

    private async Task<List<int>> _FindDirtyTableIndicesAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        var dirty = new List<int>();

        foreach (var batchSql in _probeBatches)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = batchSql;
            DatabaseResetSupport.ApplyCommandTimeout(command, _commandTimeout);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                dirty.Add(reader.GetInt32(0));
            }
        }

        return dirty;
    }

    private async Task<bool> _ReadForeignKeysEnabledAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys;";
        DatabaseResetSupport.ApplyCommandTimeout(command, _commandTimeout);

        var scalar = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return scalar is not null and not DBNull && Convert.ToInt64(scalar, CultureInfo.InvariantCulture) != 0;
    }

    private async Task _ExecuteNonQueryAsync(
        DbConnection connection,
        DbTransaction? transaction,
        string sql,
        CancellationToken cancellationToken
    )
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        DatabaseResetSupport.ApplyCommandTimeout(command, _commandTimeout);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<string>> _DiscoverTablesAsync(
        DbConnection connection,
        TimeSpan? commandTimeout,
        CancellationToken cancellationToken
    )
    {
        var tables = new List<string>();
        await using var command = connection.CreateCommand();
        command.CommandText = _DiscoverTablesSql;
        DatabaseResetSupport.ApplyCommandTimeout(command, commandTimeout);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            tables.Add(reader.GetString(0));
        }

        return tables;
    }

    private static string _QuoteIdentifier(string identifier) =>
        "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}
#pragma warning restore CA2100
