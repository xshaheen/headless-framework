// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Sql;

namespace Headless.Jobs.Internal;

/// <summary>
/// The connection, and transaction when there is one, that a store operation runs on. A session never opens, commits, or
/// disposes either; whoever created them owns them.
/// </summary>
internal sealed class JobsSession(
    DbConnection connection,
    DbTransaction? transaction,
    JobsRelationalTables tables,
    int commandTimeoutSeconds
)
{
    public DbConnection Connection { get; } = connection;

    public DbTransaction? Transaction { get; } = transaction;

    public JobsRelationalTables Tables { get; } = tables;

    public ISqlDialect Dialect => Tables.Dialect;

    public int CommandTimeoutSeconds { get; } = commandTimeoutSeconds;

    /// <summary>
    /// Creates a command on the session. A statement that names <see cref="SqlDialectTokens.Now" /> is rendered so the
    /// database judges it by one reading of its own clock.
    /// </summary>
    /// <param name="sql">One statement; identifiers come from the table descriptors and values from parameters.</param>
    public JobsCommand Command(string sql)
    {
        var command = Connection.CreateCommand();
        command.Transaction = Transaction;
        command.CommandTimeout = CommandTimeoutSeconds;
#pragma warning disable CA2100 // Identifiers are dialect-quoted table descriptors; every runtime value is a parameter.
        command.CommandText = sql.Contains(SqlDialectTokens.Now, StringComparison.Ordinal)
            ? Dialect.Render(new SqlClockedStatement(sql))
            : sql;
#pragma warning restore CA2100

        return new JobsCommand(command, Dialect);
    }
}
