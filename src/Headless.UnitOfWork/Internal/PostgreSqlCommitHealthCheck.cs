// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Headless.UnitOfWork.Internal;

/// <summary>Refuses to commit a PostgreSQL transaction the server has already marked as failed.</summary>
/// <remarks>
/// PostgreSQL ends its answer to every statement with the transaction's state, and Npgsql keeps the last one it read.
/// When that state is a healthy open transaction there is nothing to ask. Any other state, or an Npgsql that no longer
/// keeps it where this class looks, costs a query that makes the server say.
/// </remarks>
internal static class PostgreSqlCommitHealthCheck
{
    private static StatusReader? _statusReader;

    public static void Verify(DbTransaction transaction)
    {
        using var command = _CreateCommand(transaction);
        command?.ExecuteNonQuery();
    }

    public static ValueTask VerifyAsync(DbTransaction transaction, CancellationToken cancellationToken)
    {
        var command = _CreateCommand(transaction);

        return command is null ? ValueTask.CompletedTask : _ExecuteAsync(command, cancellationToken);
    }

    private static async ValueTask _ExecuteAsync(DbCommand command, CancellationToken cancellationToken)
    {
        await using (command.ConfigureAwait(false))
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static DbCommand? _CreateCommand(DbTransaction transaction)
    {
        if (!string.Equals(transaction.GetType().FullName, "Npgsql.NpgsqlTransaction", StringComparison.Ordinal))
        {
            return null;
        }

        var connection = transaction.Connection
            ?? throw new InvalidOperationException("The PostgreSQL transaction is closed.");

        if (IsHealthy(connection))
        {
            return null;
        }

        var command = connection.CreateCommand();
        // PostgreSQL answers COMMIT on an aborted transaction with ROLLBACK, a command tag Npgsql's commit API
        // discards. A statement on that transaction surfaces SQLSTATE 25P02 before a COMMIT can be sent. Remove this
        // check once the Npgsql in use throws from Commit instead: https://github.com/npgsql/npgsql/issues/6775
        command.CommandText = "SELECT 1";
        command.Transaction = transaction;

        return command;
    }

    /// <summary>Whether the server last reported a healthy open transaction on <paramref name="connection"/>.</summary>
    internal static bool IsHealthy(DbConnection connection)
    {
        var type = connection.GetType();
        var reader = _statusReader;

        if (reader is null || reader.ConnectionType != type)
        {
            // A race only builds an equal reader twice.
            _statusReader = reader = StatusReader.Create(type);
        }

        return reader.IsInTransactionBlock(connection);
    }

    /// <summary>
    /// Reads <c>NpgsqlConnection.Connector.TransactionStatus</c>, which Npgsql keeps internal and offers no public
    /// equivalent of.
    /// </summary>
    private sealed class StatusReader(
        Type connectionType,
        MethodInvoker? getConnector,
        MethodInvoker? getStatus,
        object? inTransactionBlock
    )
    {
        private const BindingFlags _Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        public Type ConnectionType { get; } = connectionType;

        [UnconditionalSuppressMessage(
            "Trimming",
            "IL2070:UnrecognizedReflectionPattern",
            Justification = "Best-effort read of Npgsql's internal Connector property; when trimmed or moved, Create returns an inactive reader and Verify falls back to SELECT 1."
        )]
        [UnconditionalSuppressMessage(
            "Trimming",
            "IL2075:UnrecognizedReflectionPattern",
            Justification = "Best-effort read of Npgsql's internal TransactionStatus property; when trimmed or moved, Create returns an inactive reader and Verify falls back to SELECT 1."
        )]
        public static StatusReader Create(Type connectionType)
        {
            var connector = connectionType.GetProperty("Connector", _Instance)?.GetMethod;
            var status = connector?.ReturnType.GetProperty("TransactionStatus", _Instance)?.GetMethod;

            if (
                connector is null
                || status is not { ReturnType.IsEnum: true }
                || !Enum.TryParse(status.ReturnType, "InTransactionBlock", out var inTransactionBlock)
            )
            {
                return new(connectionType, getConnector: null, getStatus: null, inTransactionBlock: null);
            }

            return new(
                connectionType,
                MethodInvoker.Create(connector),
                MethodInvoker.Create(status),
                inTransactionBlock
            );
        }

        public bool IsInTransactionBlock(DbConnection connection)
        {
            return getConnector?.Invoke(connection) is { } connector
                && getStatus?.Invoke(connector) is { } status
                && status.Equals(inTransactionBlock);
        }
    }
}
