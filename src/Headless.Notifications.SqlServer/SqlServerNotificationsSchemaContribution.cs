// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Hosting.Schema;
using Headless.Sql.SqlServer;

namespace Headless.Notifications.SqlServer;

/// <summary>
/// Schema contribution for the SQL Server notification send ledger: the generation sequence,
/// <c>NotificationSends</c> table with <c>FencedRows</c> columns, unique natural/provider/callback indexes, and
/// sweep/inspection indexes.
/// </summary>
internal static class SqlServerNotificationsSchemaContribution
{
    public const string StepVersion = "1";
    public const string SendContextStepVersion = "2";
    public const string RetentionIndexStepVersion = "3";
    public const string FailureCodesAndReferenceStepVersion = "4";
    public const string ListIndexesStepVersion = "5";
    public const string DeliveryFailuresStepVersion = "6";
    public const string PendingFailuresIndexStepVersion = "7";
    public const string DueTimeAndCancelStepVersion = "8";
    public const string DueTimeIndexesStepVersion = "9";

    private const string _KeyCollation = "Latin1_General_100_BIN2";

    /// <summary>
    /// The ledger read through its reference index. On a small or freshly filled ledger the optimizer may scan instead,
    /// and a write to the sends of one reference would then wait for every send another worker is claiming.
    /// </summary>
    public static string ReferenceSeekSource(NotificationLedgerTable table)
    {
        var index = SqlServerDialect.Instance.Quote($"IX_{table.TableName}_Reference");

        return $"{table.Table} WITH (INDEX({index}), FORCESEEK)";
    }

    public static SchemaContribution Create(
        RelationalNotificationsOptions options,
        NotificationsStorageOptions storageOptions
    )
    {
        var dialect = SqlServerDialect.Instance;
        var schema = storageOptions.Schema;
        var t = new NotificationLedgerTable(dialect, schema);
        var idle = NotificationLedgerTable.LeaseStateLiteral(RowLeaseState.Idle);
        var active = NotificationLedgerTable.LeaseStateLiteral(RowLeaseState.Active);
        var revoked = NotificationLedgerTable.LeaseStateLiteral(RowLeaseState.Revoked);
        var pending = NotificationLedgerTable.SendStatusLiteral(NotificationSendStatus.Pending);
        var sent = NotificationLedgerTable.SendStatusLiteral(NotificationSendStatus.Sent);
        var retrying = NotificationLedgerTable.SendStatusLiteral(NotificationSendStatus.Retrying);
        var failed = NotificationLedgerTable.SendStatusLiteral(NotificationSendStatus.Failed);
        var unknown = NotificationLedgerTable.SendStatusLiteral(NotificationSendStatus.Unknown);
        var denied = NotificationLedgerTable.SendStatusLiteral(NotificationSendStatus.Denied);
        var cancelled = NotificationLedgerTable.SendStatusLiteral(NotificationSendStatus.Cancelled);
        var tableName = $"{schema}.{t.TableName}";
        var sequenceName = $"{schema}.{t.SequenceName}";
        const string collation = _KeyCollation;

        string name(string pascal) => dialect.Quote(dialect.Name(pascal));

        var uxNatural = $"UX_{t.TableName}_NaturalKey";
        var uxProvider = $"UX_{t.TableName}_ProviderMessageId";
        var uxToken = $"UX_{t.TableName}_CallbackToken";
        var ixActiveLease = $"IX_{t.TableName}_ActiveLease";
        var ixPendingAbandoned = $"IX_{t.TableName}_PendingAbandoned";
        var ixInspect = $"IX_{t.TableName}_Inspect";
        var ixRetention = $"IX_{t.TableName}_Retention";
        var ixReference = $"IX_{t.TableName}_Reference";
        var ixTenantInspect = $"IX_{t.TableName}_TenantInspect";
        var ixStatusInspect = $"IX_{t.TableName}_StatusInspect";
        var ixPendingFailures = $"IX_{t.TableName}_PendingFailures";

        var sql = $"""
            IF OBJECT_ID(N'{sequenceName}', N'SO') IS NULL
                CREATE SEQUENCE {t.Sequence} AS bigint START WITH 1 INCREMENT BY 1 NO CYCLE;

            IF OBJECT_ID(N'{tableName}', N'U') IS NULL
                CREATE TABLE {t.Table} (
                    {t.Id} uniqueidentifier NOT NULL,
                    {t.TenantId} nvarchar({NotificationFieldLimits.TenantIdMaxLength}) COLLATE {collation} NOT NULL,
                    {t.EventId} nvarchar({NotificationFieldLimits.EventIdMaxLength}) COLLATE {collation} NOT NULL,
                    {t.NotificationType} nvarchar({NotificationFieldLimits.NotificationTypeMaxLength}) COLLATE {collation} NOT NULL,
                    {t.TemplateCode} nvarchar({NotificationFieldLimits.TemplateCodeMaxLength}) COLLATE {collation} NOT NULL,
                    {t.Channel} nvarchar({NotificationFieldLimits.ChannelMaxLength}) COLLATE {collation} NOT NULL,
                    {t.RecipientKind} nvarchar({NotificationFieldLimits.RecipientKindMaxLength}) COLLATE {collation} NOT NULL,
                    {t.RecipientId} nvarchar({NotificationFieldLimits.RecipientIdMaxLength}) COLLATE {collation} NOT NULL,
                    {t.Locale} nvarchar({NotificationFieldLimits.LocaleMaxLength}) COLLATE {collation} NULL,
                    {t.SendStatus} smallint NOT NULL,
                    {t.DeliveryStatus} smallint NOT NULL DEFAULT 0,
                    {t.DenialReason} nvarchar({NotificationFieldLimits.DenialReasonMaxLength}) NULL,
                    {t.ProviderMessageId} nvarchar({NotificationFieldLimits.ProviderMessageIdMaxLength}) COLLATE {collation} NULL,
                    {t.CallbackToken} nvarchar({NotificationFieldLimits.CallbackTokenMaxLength}) COLLATE {collation} NULL,
                    {t.FailureKind} nvarchar({NotificationFieldLimits.FailureKindMaxLength}) NULL,
                    {t.FailureError} nvarchar({NotificationFieldLimits.FailureErrorMaxLength}) NULL,
                    {t.AttemptCount} int NOT NULL DEFAULT 0,
                    {t.CreatedAt} datetimeoffset(7) NOT NULL,
                    {t.UpdatedAt} datetimeoffset(7) NOT NULL,
                    {t.SentAt} datetimeoffset(7) NULL,
                    {t.DeliveredAt} datetimeoffset(7) NULL,
                    {t.LastCallbackAt} datetimeoffset(7) NULL,
                    {t.ExpiresAt} datetimeoffset(7) NULL,
                    {t.LeaseGeneration} bigint NOT NULL DEFAULT 0,
                    {t.LeaseState} smallint NOT NULL DEFAULT {idle},
                    {t.LeaseExpiresAt} datetimeoffset(7) NULL,
                    {t.LeaseHolder} nvarchar({FencingFieldLimits.HolderMaxLength}) NULL,
                    {t.LeaseTakeoverCount} int NOT NULL DEFAULT 0,
                    CONSTRAINT {name("PK_NotificationSends")} PRIMARY KEY CLUSTERED ({t.Id} ASC),
                    CONSTRAINT {name(
                "CK_NotificationSends_SendStatus"
            )} CHECK ({t.SendStatus} BETWEEN {pending} AND {denied}),
                    CONSTRAINT {name("CK_NotificationSends_DeliveryStatus")} CHECK ({t.DeliveryStatus} >= 0),
                    CONSTRAINT {name("CK_NotificationSends_AttemptCount")} CHECK ({t.AttemptCount} >= 0),
                    CONSTRAINT {name(
                "CK_NotificationSends_LeaseState"
            )} CHECK ({t.LeaseState} BETWEEN {idle} AND {revoked}),
                    CONSTRAINT {name("CK_NotificationSends_Lease")} CHECK (
                        {t.LeaseTakeoverCount} >= 0
                        AND (
                            ({t.LeaseState} = {idle} AND {t.LeaseGeneration} = 0)
                            OR ({t.LeaseState} = {active} AND {t.LeaseGeneration} > 0 AND {t.LeaseExpiresAt} IS NOT NULL)
                            OR ({t.LeaseState} > {active} AND {t.LeaseGeneration} > 0)
                        )
                    )
                );

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{tableName}') AND name = N'{uxNatural}')
                CREATE UNIQUE NONCLUSTERED INDEX {dialect.Quote(uxNatural)}
                    ON {t.Table} ({t.TenantId}, {t.EventId}, {t.Channel}, {t.RecipientKind}, {t.RecipientId});

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{tableName}') AND name = N'{uxProvider}')
                CREATE UNIQUE NONCLUSTERED INDEX {dialect.Quote(uxProvider)}
                    ON {t.Table} ({t.TenantId}, {t.Channel}, {t.ProviderMessageId})
                    WHERE {t.ProviderMessageId} IS NOT NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{tableName}') AND name = N'{uxToken}')
                CREATE UNIQUE NONCLUSTERED INDEX {dialect.Quote(uxToken)}
                    ON {t.Table} ({t.CallbackToken})
                    WHERE {t.CallbackToken} IS NOT NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{tableName}') AND name = N'{ixActiveLease}')
                CREATE NONCLUSTERED INDEX {dialect.Quote(ixActiveLease)}
                    ON {t.Table} ({t.LeaseExpiresAt}, {t.Id})
                    WHERE {t.LeaseState} = {active};

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{tableName}') AND name = N'{ixPendingAbandoned}')
                CREATE NONCLUSTERED INDEX {dialect.Quote(ixPendingAbandoned)}
                    ON {t.Table} ({t.UpdatedAt}, {t.Id})
                    WHERE {t.SendStatus} IN ({pending}, {retrying}) AND {t.LeaseState} <> {active};

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{tableName}') AND name = N'{ixInspect}')
                CREATE NONCLUSTERED INDEX {dialect.Quote(ixInspect)}
                    ON {t.Table} ({t.CreatedAt} DESC, {t.Id} DESC);
            """;

        var sendContextSql = $"""
            IF COL_LENGTH(N'{tableName}', N'{dialect.Name("SenderName")}') IS NULL
                ALTER TABLE {t.Table} ADD {t.SenderName} nvarchar({NotificationFieldLimits.SenderNameMaxLength}) NULL;

            IF COL_LENGTH(N'{tableName}', N'{dialect.Name("IsCritical")}') IS NULL
                ALTER TABLE {t.Table} ADD {t.IsCritical} bit NOT NULL DEFAULT 0;
            """;

        var retentionIndexSql = $"""
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{tableName}') AND name = N'{ixRetention}')
                CREATE NONCLUSTERED INDEX {dialect.Quote(ixRetention)}
                    ON {t.Table} ({t.UpdatedAt}, {t.Id})
                    WHERE {t.SendStatus} IN ({sent}, {failed}, {unknown}, {denied}) AND {t.LeaseState} <> {active};
            """;

        var failureCodesAndReferenceSql = $"""
            IF COL_LENGTH(N'{tableName}', N'{dialect.Name("FailureCode")}') IS NULL
                ALTER TABLE {t.Table} ADD {t.FailureCode} nvarchar({NotificationFieldLimits.FailureCodeMaxLength}) NULL;

            IF COL_LENGTH(N'{tableName}', N'{dialect.Name("DeliveryFailureCode")}') IS NULL
                ALTER TABLE {t.Table} ADD {t.DeliveryFailureCode} nvarchar({NotificationFieldLimits.FailureCodeMaxLength}) NULL;

            IF COL_LENGTH(N'{tableName}', N'{dialect.Name("ReferenceKind")}') IS NULL
                ALTER TABLE {t.Table} ADD {t.ReferenceKind} nvarchar({NotificationFieldLimits.ReferenceKindMaxLength}) COLLATE {collation} NULL;

            IF COL_LENGTH(N'{tableName}', N'{dialect.Name("ReferenceId")}') IS NULL
                ALTER TABLE {t.Table} ADD {t.ReferenceId} nvarchar({NotificationFieldLimits.ReferenceIdMaxLength}) COLLATE {collation} NULL;
            """;

        // The reference leads, not the tenant, so a query across all tenants can seek too.
        // A tenant's list is otherwise read in date order across every tenant, so a tenant with only old sends would
        // pay for all the newer ones.
        // The status index lets a count stop at its cap and a list find a rare status without reading the rest. It
        // carries the tenant so neither has to open the row to filter by it.
        var listIndexesSql = $"""
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{tableName}') AND name = N'{ixReference}')
                CREATE NONCLUSTERED INDEX {dialect.Quote(ixReference)}
                    ON {t.Table} ({t.ReferenceKind}, {t.ReferenceId}, {t.TenantId}, {t.CreatedAt} DESC, {t.Id} DESC)
                    WHERE {t.ReferenceId} IS NOT NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{tableName}') AND name = N'{ixTenantInspect}')
                CREATE NONCLUSTERED INDEX {dialect.Quote(ixTenantInspect)}
                    ON {t.Table} ({t.TenantId}, {t.CreatedAt} DESC, {t.Id} DESC);

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{tableName}') AND name = N'{ixStatusInspect}')
                CREATE NONCLUSTERED INDEX {dialect.Quote(ixStatusInspect)}
                    ON {t.Table} ({t.SendStatus}, {t.CreatedAt} DESC, {t.Id} DESC)
                    INCLUDE ({t.TenantId});
            """;

        var deliveryFailuresSql = $"""
            IF COL_LENGTH(N'{tableName}', N'{dialect.Name("RaisedFailures")}') IS NULL
                ALTER TABLE {t.Table} ADD {t.RaisedFailures} smallint NOT NULL DEFAULT 0;

            IF COL_LENGTH(N'{tableName}', N'{dialect.Name("PendingFailures")}') IS NULL
                ALTER TABLE {t.Table} ADD {t.PendingFailures} smallint NOT NULL DEFAULT 0;

            IF COL_LENGTH(N'{tableName}', N'{dialect.Name("FailureOccurredAt")}') IS NULL
                ALTER TABLE {t.Table} ADD {t.FailureOccurredAt} datetimeoffset(7) NULL;
            """;

        // Empty unless a failure waits, so the sweep's check every minute costs one read however large the ledger is.
        var pendingFailuresIndexSql = $"""
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{tableName}') AND name = N'{ixPendingFailures}')
                CREATE NONCLUSTERED INDEX {dialect.Quote(ixPendingFailures)}
                    ON {t.Table} ({t.UpdatedAt}, {t.Id})
                    WHERE {t.PendingFailures} > 0;
            """;

        // The default also gives a send written before this step a full abandonment window from now.
        var dueTimeAndCancelSql = $"""
            IF COL_LENGTH(N'{tableName}', N'{dialect.Name("DueAt")}') IS NULL
                ALTER TABLE {t.Table} ADD {t.DueAt} datetimeoffset(7) NOT NULL DEFAULT SYSDATETIMEOFFSET();

            IF COL_LENGTH(N'{tableName}', N'{dialect.Name("CancelRequested")}') IS NULL
                ALTER TABLE {t.Table} ADD {t.CancelRequested} bit NOT NULL DEFAULT 0;

            ALTER TABLE {t.Table} DROP CONSTRAINT IF EXISTS {name("CK_NotificationSends_SendStatus")};
            ALTER TABLE {t.Table} ADD CONSTRAINT {name(
                "CK_NotificationSends_SendStatus"
            )} CHECK ({t.SendStatus} BETWEEN {pending} AND {cancelled});
            """;

        // A send planned for later sits behind the sweep's due-time bound, so the sweep never reads it.
        var dueTimeIndexesSql = $"""
            DROP INDEX IF EXISTS {dialect.Quote(ixPendingAbandoned)} ON {t.Table};
            CREATE NONCLUSTERED INDEX {dialect.Quote(ixPendingAbandoned)}
                ON {t.Table} ({t.DueAt}, {t.Id})
                WHERE {t.SendStatus} IN ({pending}, {retrying}) AND {t.LeaseState} <> {active};

            DROP INDEX IF EXISTS {dialect.Quote(ixRetention)} ON {t.Table};
            CREATE NONCLUSTERED INDEX {dialect.Quote(ixRetention)}
                ON {t.Table} ({t.UpdatedAt}, {t.Id})
                WHERE {t.SendStatus} IN ({sent}, {failed}, {unknown}, {denied}, {cancelled}) AND {t.LeaseState} <> {active};
            """;

        return new SchemaContribution(
            feature: "Notifications",
            dialect: SqlServerSchemaDialect.Instance,
            createConnection: () => dialect.CreateConnection(options.ConnectionString),
            schema: schema,
            steps:
            [
                new SchemaStep(
                    StepVersion,
                    "Create the notification send-ledger sequence, table, unique constraints, and sweep/inspect indexes.",
                    sql
                ),
                new SchemaStep(
                    SendContextStepVersion,
                    "Add the sender name and critical flag a send reads from its row.",
                    sendContextSql
                ),
                new SchemaStep(
                    RetentionIndexStepVersion,
                    "Create the filtered retention index on terminal notification sends.",
                    retentionIndexSql
                ),
                new SchemaStep(
                    FailureCodesAndReferenceStepVersion,
                    "Add the provider failure codes and the application record a send is about.",
                    failureCodesAndReferenceSql
                ),
                new SchemaStep(
                    ListIndexesStepVersion,
                    "Create the indexes that list sends by reference, by tenant, and by status.",
                    listIndexesSql
                ),
                new SchemaStep(
                    DeliveryFailuresStepVersion,
                    "Add the hard failures a send raised for the application's handler.",
                    deliveryFailuresSql
                ),
                new SchemaStep(
                    PendingFailuresIndexStepVersion,
                    "Create the index that finds raised failures still to be queued.",
                    pendingFailuresIndexSql
                ),
                new SchemaStep(
                    DueTimeAndCancelStepVersion,
                    "Add when a send may go out and whether it was cancelled while held, and allow the cancelled status.",
                    dueTimeAndCancelSql
                ),
                new SchemaStep(
                    DueTimeIndexesStepVersion,
                    "Order the sweep index by due time and let the retention index find cancelled sends.",
                    dueTimeIndexesSql
                ),
            ],
            objects: [SchemaObject.Sequence(t.SequenceName), SchemaObject.Table(t.TableName)]
        );
    }
}
