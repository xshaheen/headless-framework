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
    NotificationLedgerTable table
)
{
    public ISqlDialect Dialect { get; } = dialect;

    public string PackageName { get; } = packageName;

    public int CommandTimeoutSeconds { get; } = commandTimeoutSeconds;

    public NotificationLedgerTable Table { get; } = table;

    public DbConnection CreateConnection() => createConnection();
}
