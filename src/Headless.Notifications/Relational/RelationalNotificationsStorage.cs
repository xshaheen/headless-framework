// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Sql;

namespace Headless.Notifications;

/// <summary>Holds the configured relational dialect, connection factory, and table descriptor for one host.</summary>
internal sealed class RelationalNotificationsStorage(
    ISqlDialect dialect,
    string packageName,
    Func<DbConnection> createConnection,
    int commandTimeoutSeconds,
    NotificationLedgerTable table,
    string? referenceSeekSource = null
)
{
    public ISqlDialect Dialect { get; } = dialect;

    public string PackageName { get; } = packageName;

    public int CommandTimeoutSeconds { get; } = commandTimeoutSeconds;

    public NotificationLedgerTable Table { get; } = table;

    /// <summary>
    /// The ledger as a <c>FROM</c> source that makes the engine find the rows through the reference index, or
    /// <see langword="null"/> when its planner needs no hint.
    /// </summary>
    public string? ReferenceSeekSource { get; } = referenceSeekSource;

    public DbConnection CreateConnection() => createConnection();
}
