// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Sql;

namespace Headless.Notifications;

/// <summary>Holds the configured relational dialect, connection factory, and table descriptor for one host.</summary>
internal sealed class RelationalNotificationsStorage(
    ISqlDialect dialect,
    string packageName,
    string connectionString,
    int commandTimeoutSeconds,
    NotificationLedgerTable table,
    Func<DbConnection>? createConnectionFactory = null
)
{
    public ISqlDialect Dialect { get; } = dialect;

    public string PackageName { get; } = packageName;

    public string ConnectionString { get; } = connectionString;

    public int CommandTimeoutSeconds { get; } = commandTimeoutSeconds;

    public NotificationLedgerTable Table { get; } = table;

    public DbConnection CreateConnection() =>
        createConnectionFactory is not null ? createConnectionFactory() : Dialect.CreateConnection(ConnectionString);
}
