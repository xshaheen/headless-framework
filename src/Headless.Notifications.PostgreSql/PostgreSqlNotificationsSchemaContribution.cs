// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Hosting.Schema;
using Headless.Sql.PostgreSql;

namespace Headless.Notifications.PostgreSql;

/// <summary>
/// Schema contribution for the PostgreSQL notification send ledger: the generation sequence,
/// <c>notification_sends</c> table with <c>FencedRows</c> columns, unique natural/provider/callback indexes, and
/// sweep/inspection indexes.
/// </summary>
internal static class PostgreSqlNotificationsSchemaContribution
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

    public static SchemaContribution Create(
        RelationalNotificationsOptions options,
        NotificationsStorageOptions storageOptions
    )
    {
        var dialect = PostgreSqlDialect.Instance;
        var t = new NotificationLedgerTable(dialect, storageOptions.Schema);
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

        string name(string pascal) => dialect.Quote(dialect.Name(pascal));

        var sql = $"""
            CREATE SEQUENCE IF NOT EXISTS {t.Sequence} AS bigint START WITH 1 INCREMENT BY 1 NO CYCLE;

            CREATE TABLE IF NOT EXISTS {t.Table} (
                {t.Id} uuid NOT NULL,
                {t.TenantId} varchar({NotificationFieldLimits.TenantIdMaxLength}) COLLATE "C" NOT NULL,
                {t.EventId} varchar({NotificationFieldLimits.EventIdMaxLength}) COLLATE "C" NOT NULL,
                {t.NotificationType} varchar({NotificationFieldLimits.NotificationTypeMaxLength}) COLLATE "C" NOT NULL,
                {t.TemplateCode} varchar({NotificationFieldLimits.TemplateCodeMaxLength}) COLLATE "C" NOT NULL,
                {t.Channel} varchar({NotificationFieldLimits.ChannelMaxLength}) COLLATE "C" NOT NULL,
                {t.RecipientKind} varchar({NotificationFieldLimits.RecipientKindMaxLength}) COLLATE "C" NOT NULL,
                {t.RecipientId} varchar({NotificationFieldLimits.RecipientIdMaxLength}) COLLATE "C" NOT NULL,
                {t.Locale} varchar({NotificationFieldLimits.LocaleMaxLength}) COLLATE "C" NULL,
                {t.SendStatus} smallint NOT NULL,
                {t.DeliveryStatus} smallint NOT NULL DEFAULT 0,
                {t.DenialReason} varchar({NotificationFieldLimits.DenialReasonMaxLength}) NULL,
                {t.ProviderMessageId} varchar({NotificationFieldLimits.ProviderMessageIdMaxLength}) COLLATE "C" NULL,
                {t.CallbackToken} varchar({NotificationFieldLimits.CallbackTokenMaxLength}) COLLATE "C" NULL,
                {t.FailureKind} varchar({NotificationFieldLimits.FailureKindMaxLength}) NULL,
                {t.FailureError} varchar({NotificationFieldLimits.FailureErrorMaxLength}) NULL,
                {t.AttemptCount} integer NOT NULL DEFAULT 0,
                {t.CreatedAt} timestamptz NOT NULL,
                {t.UpdatedAt} timestamptz NOT NULL,
                {t.SentAt} timestamptz NULL,
                {t.DeliveredAt} timestamptz NULL,
                {t.LastCallbackAt} timestamptz NULL,
                {t.ExpiresAt} timestamptz NULL,
                {t.LeaseGeneration} bigint NOT NULL DEFAULT 0,
                {t.LeaseState} smallint NOT NULL DEFAULT {idle},
                {t.LeaseExpiresAt} timestamptz NULL,
                {t.LeaseHolder} varchar({FencingFieldLimits.HolderMaxLength}) COLLATE "C" NULL,
                {t.LeaseTakeoverCount} integer NOT NULL DEFAULT 0,
                CONSTRAINT {name("PK_NotificationSends")} PRIMARY KEY ({t.Id}),
                CONSTRAINT {name(
                "CK_NotificationSends_SendStatus"
            )} CHECK ({t.SendStatus} BETWEEN {pending} AND {denied}),
                CONSTRAINT {name("CK_NotificationSends_DeliveryStatus")} CHECK ({t.DeliveryStatus} >= 0),
                CONSTRAINT {name("CK_NotificationSends_AttemptCount")} CHECK ({t.AttemptCount} >= 0),
                CONSTRAINT {name(
                "CK_NotificationSends_LeaseState"
            )} CHECK ({t.LeaseState} BETWEEN {idle} AND {revoked}),
                CONSTRAINT {name("CK_NotificationSends_Lease")} CHECK (
                    {t.LeaseGeneration} >= 0
                    AND ({t.LeaseState} = {idle}) = ({t.LeaseGeneration} = 0)
                    AND ({t.LeaseState} <> {active} OR {t.LeaseExpiresAt} IS NOT NULL)
                    AND {t.LeaseTakeoverCount} >= 0
                )
            );

            CREATE UNIQUE INDEX IF NOT EXISTS {name("UX_NotificationSends_NaturalKey")}
                ON {t.Table} ({t.TenantId}, {t.EventId}, {t.Channel}, {t.RecipientKind}, {t.RecipientId});

            CREATE UNIQUE INDEX IF NOT EXISTS {name("UX_NotificationSends_ProviderMessageId")}
                ON {t.Table} ({t.TenantId}, {t.Channel}, {t.ProviderMessageId})
                WHERE {t.ProviderMessageId} IS NOT NULL;

            CREATE UNIQUE INDEX IF NOT EXISTS {name("UX_NotificationSends_CallbackToken")}
                ON {t.Table} ({t.CallbackToken})
                WHERE {t.CallbackToken} IS NOT NULL;

            CREATE INDEX IF NOT EXISTS {name("IX_NotificationSends_ActiveLease")}
                ON {t.Table} ({t.LeaseExpiresAt}, {t.Id})
                WHERE {t.LeaseState} = {active};

            CREATE INDEX IF NOT EXISTS {name("IX_NotificationSends_PendingAbandoned")}
                ON {t.Table} ({t.UpdatedAt}, {t.Id})
                WHERE {t.SendStatus} IN ({pending}, {retrying}) AND {t.LeaseState} <> {active};

            CREATE INDEX IF NOT EXISTS {name("IX_NotificationSends_Inspect")}
                ON {t.Table} ({t.CreatedAt} DESC, {t.Id} DESC);
            """;

        var sendContextSql = $"""
            ALTER TABLE {t.Table}
                ADD COLUMN IF NOT EXISTS {t.SenderName} varchar({NotificationFieldLimits.SenderNameMaxLength}) NULL,
                ADD COLUMN IF NOT EXISTS {t.IsCritical} boolean NOT NULL DEFAULT false;
            """;

        var retentionIndexSql = $"""
            CREATE INDEX IF NOT EXISTS {name("IX_NotificationSends_Retention")}
                ON {t.Table} ({t.UpdatedAt}, {t.Id})
                WHERE {t.SendStatus} IN ({sent}, {failed}, {unknown}, {denied}) AND {t.LeaseState} <> {active};
            """;

        var failureCodesAndReferenceSql = $"""
            ALTER TABLE {t.Table}
                ADD COLUMN IF NOT EXISTS {t.FailureCode} varchar({NotificationFieldLimits.FailureCodeMaxLength}) NULL,
                ADD COLUMN IF NOT EXISTS {t.DeliveryFailureCode} varchar({NotificationFieldLimits.FailureCodeMaxLength}) NULL,
                ADD COLUMN IF NOT EXISTS {t.ReferenceKind} varchar({NotificationFieldLimits.ReferenceKindMaxLength}) COLLATE "C" NULL,
                ADD COLUMN IF NOT EXISTS {t.ReferenceId} varchar({NotificationFieldLimits.ReferenceIdMaxLength}) COLLATE "C" NULL;
            """;

        // The reference leads, not the tenant, so a query across all tenants can seek too.
        // A tenant's list is otherwise read in date order across every tenant, so a tenant with only old sends would
        // pay for all the newer ones.
        // The status index lets a count stop at its cap and a list find a rare status without reading the rest. It
        // carries the tenant so neither has to open the row to filter by it.
        var listIndexesSql = $"""
            CREATE INDEX IF NOT EXISTS {name("IX_NotificationSends_Reference")}
                ON {t.Table} ({t.ReferenceKind}, {t.ReferenceId}, {t.TenantId}, {t.CreatedAt} DESC, {t.Id} DESC)
                WHERE {t.ReferenceId} IS NOT NULL;

            CREATE INDEX IF NOT EXISTS {name("IX_NotificationSends_TenantInspect")}
                ON {t.Table} ({t.TenantId}, {t.CreatedAt} DESC, {t.Id} DESC);

            CREATE INDEX IF NOT EXISTS {name("IX_NotificationSends_StatusInspect")}
                ON {t.Table} ({t.SendStatus}, {t.CreatedAt} DESC, {t.Id} DESC)
                INCLUDE ({t.TenantId});
            """;

        var deliveryFailuresSql = $"""
            ALTER TABLE {t.Table}
                ADD COLUMN IF NOT EXISTS {t.RaisedFailures} smallint NOT NULL DEFAULT 0,
                ADD COLUMN IF NOT EXISTS {t.PendingFailures} smallint NOT NULL DEFAULT 0,
                ADD COLUMN IF NOT EXISTS {t.FailureOccurredAt} timestamptz NULL;
            """;

        // Empty unless a failure waits, so the sweep's check every minute costs one read however large the ledger is.
        var pendingFailuresIndexSql = $"""
            CREATE INDEX IF NOT EXISTS {name("IX_NotificationSends_PendingFailures")}
                ON {t.Table} ({t.UpdatedAt}, {t.Id})
                WHERE {t.PendingFailures} > 0;
            """;

        // The default also gives a send written before this step a full abandonment window from now.
        var dueTimeAndCancelSql = $"""
            ALTER TABLE {t.Table}
                ADD COLUMN IF NOT EXISTS {t.DueAt} timestamptz NOT NULL DEFAULT now(),
                ADD COLUMN IF NOT EXISTS {t.CancelRequested} boolean NOT NULL DEFAULT false,
                DROP CONSTRAINT IF EXISTS {name("CK_NotificationSends_SendStatus")},
                ADD CONSTRAINT {name(
                "CK_NotificationSends_SendStatus"
            )} CHECK ({t.SendStatus} BETWEEN {pending} AND {cancelled});
            """;

        // A send planned for later sits behind the sweep's due-time bound, so the sweep never reads it.
        var dueTimeIndexesSql = $"""
            DROP INDEX IF EXISTS {dialect.Qualify(
                storageOptions.Schema,
                dialect.Name("IX_NotificationSends_PendingAbandoned")
            )};
            CREATE INDEX {name("IX_NotificationSends_PendingAbandoned")}
                ON {t.Table} ({t.DueAt}, {t.Id})
                WHERE {t.SendStatus} IN ({pending}, {retrying}) AND {t.LeaseState} <> {active};

            DROP INDEX IF EXISTS {dialect.Qualify(
                storageOptions.Schema,
                dialect.Name("IX_NotificationSends_Retention")
            )};
            CREATE INDEX {name("IX_NotificationSends_Retention")}
                ON {t.Table} ({t.UpdatedAt}, {t.Id})
                WHERE {t.SendStatus} IN ({sent}, {failed}, {unknown}, {denied}, {cancelled}) AND {t.LeaseState} <> {active};
            """;

        return new SchemaContribution(
            feature: "Notifications",
            dialect: PostgreSqlSchemaDialect.Instance,
            createConnection: () => options.CreateConnection(dialect),
            schema: storageOptions.Schema,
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
