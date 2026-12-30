// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sql;

namespace Headless.Jobs.Internal;

/// <summary>The table hints SQL Server needs; every other engine gets an empty string.</summary>
internal static class JobsSqlHints
{
    /// <summary>
    /// Seeks <paramref name="index" />, so a read never scans into rows another transaction holds. SQL Server takes the
    /// hint on a <c>FROM</c> source only, never on the target of an <c>UPDATE</c>.
    /// </summary>
    public static string Seek(JobsRelationalTables tables, string index)
    {
        return tables.IsSqlServer ? $"WITH (INDEX({index}), FORCESEEK)" : string.Empty;
    }

    /// <summary>
    /// The head of a delete by id list. SQL Server scans a small table for such a delete and locks every row it passes,
    /// so it waits for, and can deadlock with, a transaction that holds a row outside the list.
    /// </summary>
    public static string DeleteBySeek(JobsRelationalTables tables, string table, string index)
    {
        return tables.IsSqlServer
            ? $"DELETE target FROM {table} AS target {Seek(tables, index)}"
            : $"DELETE FROM {table}";
    }

    /// <summary>
    /// The <c>FROM</c> source of a peek, which never waits for a row another transaction holds. With read committed
    /// snapshot on, SQL Server reads that row's last committed version, so the peek does not sleep past it.
    /// </summary>
    public static string PeekSource(JobsRelationalTables tables, ISqlDialect dialect, string table)
    {
        return tables.IsSqlServer ? $"{table} {SkipLocked(tables)}" : dialect.ReadWithoutWaiting(table);
    }

    /// <summary>Takes only rows nobody else has locked, optionally through <paramref name="index" />.</summary>
    public static string SkipLocked(JobsRelationalTables tables, string? index = null)
    {
        if (!tables.IsSqlServer)
        {
            return string.Empty;
        }

        return index is null
            ? "WITH (READPAST, ROWLOCK, READCOMMITTED)"
            : $"WITH (INDEX({index}), FORCESEEK, READPAST, ROWLOCK, READCOMMITTED)";
    }
}
