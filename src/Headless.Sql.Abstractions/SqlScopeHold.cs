// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Globalization;

namespace Headless.Sql;

/// <summary>
/// Keeps every other transaction from writing to a scope until the current one ends, by incrementing the revision of
/// the scope's row.
/// </summary>
/// <remarks>
/// The hold is a write, not a named lock or a locking read, so it also protects a transaction whose snapshot is older
/// than the last hold of the scope: the engine fails that write, or finds no row to update, instead of letting the
/// transaction go on with the old rows its snapshot shows. Never delete a scope row, because a transaction with an old
/// snapshot could then insert it again.
/// </remarks>
internal static class SqlScopeHold
{
    /// <summary>
    /// Holds every scope in <paramref name="scopes" />, in one ordinal order whatever order the caller passes, so two
    /// transactions that hold the same scopes wait for each other instead of deadlocking.
    /// </summary>
    /// <param name="dialect">The dialect that renders the write.</param>
    /// <param name="connection">The connection <paramref name="transaction" /> runs on.</param>
    /// <param name="transaction">The transaction the hold lives as long as.</param>
    /// <param name="table">The quoted, schema-qualified scope table.</param>
    /// <param name="key">The quoted columns of the table's primary key, with their lengths.</param>
    /// <param name="revisionColumn">The quoted revision column.</param>
    /// <param name="scopes">The key values of each scope, in the order of <paramref name="key" />; null means empty.</param>
    /// <param name="commandTimeoutSeconds">The timeout of each statement, or null for the driver's default.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <exception cref="DBConcurrencyException">
    /// Another transaction created the scope's row after the current transaction's snapshot.
    /// </exception>
    public static async Task TakeAsync(
        ISqlDialect dialect,
        DbConnection connection,
        DbTransaction transaction,
        string table,
        IReadOnlyList<(string Column, int MaxLength)> key,
        string revisionColumn,
        IEnumerable<string?[]> scopes,
        int? commandTimeoutSeconds,
        CancellationToken cancellationToken
    )
    {
        var ordered = new SortedSet<string[]>(
            scopes.Select(static scope => Array.ConvertAll(scope, static value => value ?? "")),
            Comparer<string[]>.Create(_CompareOrdinal)
        );

        if (ordered.Count == 0)
        {
            return;
        }

        var sql = dialect.Render(
            new SqlUpsert(
                table,
                [.. key.Select(static (column, index) => new SqlKeyColumn(column.Column, _Parameter(index)))],
                [revisionColumn],
                ["1"],
                $"{revisionColumn} = {SqlDialectTokens.Stored}.{revisionColumn} + 1",
                Guard: null,
                Returning: []
            )
        );

        foreach (var scope in ordered)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
#pragma warning disable CA2100 // The dialect renders quoted identifiers; every key value is a parameter.
            command.CommandText = sql;
#pragma warning restore CA2100

            if (commandTimeoutSeconds is { } seconds)
            {
                command.CommandTimeout = seconds;
            }

            for (var i = 0; i < scope.Length; i++)
            {
                var type = SqlColumnType.LookupText(key[i].MaxLength, scope[i]);
                dialect.AddParameter(command, _Parameter(i), type, scope[i]);
            }

            if (await _ReadOutcomeAsync(command, cancellationToken).ConfigureAwait(false) is SqlUpsertOutcome.Refused)
            {
                // The write has no guard, so only a snapshot that hides the row can refuse it.
                throw new DBConcurrencyException("The scope was written after the transaction's snapshot began.");
            }
        }
    }

    private static async Task<SqlUpsertOutcome> _ReadOutcomeAsync(
        DbCommand command,
        CancellationToken cancellationToken
    )
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        // SQLite runs one statement per branch, and only the branch that applied returns a row.
        do
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return (SqlUpsertOutcome)reader.GetInt16(0);
            }
        } while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false));

        return SqlUpsertOutcome.Refused;
    }

    private static string _Parameter(int index) => "scope" + index.ToString(CultureInfo.InvariantCulture);

    private static int _CompareOrdinal(string[] left, string[] right)
    {
        for (var i = 0; i < left.Length; i++)
        {
            if (string.CompareOrdinal(left[i], right[i]) is var order and not 0)
            {
                return order;
            }
        }

        return 0;
    }
}
