// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Headless.Sql.SqlServer;
using Microsoft.Data.SqlClient;

namespace Headless.Messaging.Storage.SqlServer;

/// <summary>
/// The Messaging feature's schema contribution for SQL Server: the published and received message tables, the inbox operation receipt and audit history tables, and their indexes, as idempotent
/// steps the Headless schema runner applies.
/// </summary>
internal static class SqlServerMessagingSchemaContribution
{
    public const string Feature = "Messaging";
    public const string OutboxFeature = "MessagingOutbox";
    public const string TablesStepVersion = "1";
    public const string HistoryIndexesStepVersion = "2";
    public const string CorrelationStepVersion = "3";
    public const string SequenceIndexStepVersion = "4";
    public const string TrimIndexesStepVersion = "5";
    public const string RetryPickupStepVersion = "6";
    public const string BinaryKeyCollationStepVersion = "7";
    public const string KeyParkingStepVersion = "8";

    // The additional outbox's own history has one step before this, so its step is the second.
    public const string OutboxCorrelationStepVersion = "2";
    public const string OutboxTrimIndexesStepVersion = "3";
    public const string OutboxBinaryKeyCollationStepVersion = "4";

    private const string _TrimIndexesDescription =
        "Replace the status and added indexes with ones a finished message writes less to, and drop the indexes no query needs.";

    private const string _BinaryKeyCollationDescription =
        "Set Latin1_General_100_BIN2 collation on version, name, lease holder, failure fingerprint, and published message id columns for ordinal comparisons.";

    /// <summary>Creates the contribution of the primary storage: the inbox, its history, and the published table.</summary>
    public static SchemaContribution Create(SqlServerMessagingOptions options, MessagingStorageOptions storageOptions)
    {
        var schema = storageOptions.Schema;
        var connectionString = options.ConnectionString;

        return new SchemaContribution(
            feature: Feature,
            dialect: SqlServerSchemaDialect.Instance,
            createConnection: () => new SqlConnection(connectionString),
            schema: schema,
            steps:
            [
                new SchemaStep(
                    TablesStepVersion,
                    "Create the published, received, inbox receipt, and inbox audit tables with their constraints and indexes.",
                    _InboxTablesSql(schema, options.LeaseHolderMaxLength)
                        + _PublishedTableSql(schema, options.LeaseHolderMaxLength),
                    // Every release from 0.65.0 until this step was restored shipped this step with the sequence index
                    // led by [Version], an edit made in place, and databases they provisioned recorded that text. The
                    // sequence-index step builds that index everywhere else.
                    [
                        SchemaRunnerChecksum.ForSql(
                            _InboxTablesSql(schema, options.LeaseHolderMaxLength, versionLeadsSequenceIndex: true)
                                + _PublishedTableSql(schema, options.LeaseHolderMaxLength)
                        ),
                    ]
                ),
                new SchemaStep(
                    HistoryIndexesStepVersion,
                    "Create the inbox receipt and audit history-selection indexes.",
                    _HistoryIndexesSql(schema)
                ),
                new SchemaStep(
                    CorrelationStepVersion,
                    "Add the correlation and causation id columns to the published and received tables, with an index on the correlation id of each.",
                    _CorrelationSql(schema, inbox: true)
                ),
                new SchemaStep(
                    SequenceIndexStepVersion,
                    "Lead the received sequence index with the version column.",
                    _SequenceIndexSql(schema)
                ),
                new SchemaStep(TrimIndexesStepVersion, _TrimIndexesDescription, _TrimIndexesSql(schema, inbox: true)),
                new SchemaStep(
                    RetryPickupStepVersion,
                    "Key the received retry index on the orphan flag, so neither retry pickup reads the other's backlog.",
                    _RetryPickupSql(schema)
                ),
                new SchemaStep(
                    BinaryKeyCollationStepVersion,
                    _BinaryKeyCollationDescription,
                    _BinaryKeyCollationSql(schema, options.LeaseHolderMaxLength, inbox: true)
                ),
                new SchemaStep(
                    KeyParkingStepVersion,
                    "Add the received columns a parked sequential key needs, with an index on the rows that hold one and on replayed positions.",
                    _KeyParkingSql(schema)
                ),
            ],
            // Creation order: the audit table references the receipts table, so the reverse drops it first.
            objects:
            [
                SchemaObject.Table(_TableName("MessagingReceived")),
                SchemaObject.Table(_ReceiptsTable),
                SchemaObject.Table(_AuditTable),
                SchemaObject.Table(_TableName("MessagingPublished")),
            ]
        );
    }

    /// <summary>
    /// Creates the contribution of an additional outbox, whose database holds published rows only: the inbox, its
    /// history, and its readiness checks stay with the primary storage. It is its own feature because its steps differ
    /// from the primary's, and an outbox database never holds both. <paramref name="exportOnly"/> builds the copy the
    /// host's runner only exports; the outbox's own runner applies the other.
    /// </summary>
    public static SchemaContribution CreateOutbox(
        SqlServerMessagingOptions options,
        MessagingStorageOptions storageOptions,
        bool exportOnly = false
    )
    {
        var schema = storageOptions.Schema;
        var connectionString = options.ConnectionString;

        return new SchemaContribution(
            feature: OutboxFeature,
            dialect: SqlServerSchemaDialect.Instance,
            createConnection: () => new SqlConnection(connectionString),
            schema: schema,
            steps:
            [
                new SchemaStep(
                    TablesStepVersion,
                    "Create the published table with its indexes.",
                    _PublishedTableSql(schema, options.LeaseHolderMaxLength)
                ),
                new SchemaStep(
                    OutboxCorrelationStepVersion,
                    "Add the correlation and causation id columns to the published table, with an index on the correlation id.",
                    _CorrelationSql(schema, inbox: false)
                ),
                new SchemaStep(
                    OutboxTrimIndexesStepVersion,
                    _TrimIndexesDescription,
                    _TrimIndexesSql(schema, inbox: false)
                ),
                new SchemaStep(
                    OutboxBinaryKeyCollationStepVersion,
                    _BinaryKeyCollationDescription,
                    _BinaryKeyCollationSql(schema, options.LeaseHolderMaxLength, inbox: false)
                ),
            ],
            exportOnly: exportOnly,
            objects: [SchemaObject.Table(_TableName("MessagingPublished"))]
        );
    }

    private static string _InboxTablesSql(
        string schema,
        int leaseHolderMaxLength,
        bool versionLeadsSequenceIndex = false
    )
    {
        var sequenceColumns = versionLeadsSequenceIndex
            ? "[Version] ASC,[ConsumerIdentity] ASC,[SequenceKey] ASC,[SequenceNo] ASC"
            : "[ConsumerIdentity] ASC,[SequenceKey] ASC,[SequenceNo] ASC";

        // Constraint names are unique per schema, so the table name alone keeps them distinct; every
        // existence probe below is scoped to its table because the same name exists in every schema.
        const string receivedPrefix = "MessagingReceived";
        var received = _Table(schema, "MessagingReceived");

        // Simplified SQL for Azure SQL Edge compatibility (no TEXTIMAGE_ON, simpler index options).

        return string.Create(
            CultureInfo.InvariantCulture,
            $"""
            IF OBJECT_ID(N'{received}',N'U') IS NULL
            BEGIN
                CREATE TABLE {received}(
                    [Id] [uniqueidentifier] NOT NULL,
                    [Version] [nvarchar](20) NOT NULL,
                    [Name] [nvarchar](200) NOT NULL,
                    [Content] [nvarchar](max) NULL,
                    [IntentType] [smallint] NOT NULL,
                    [Retries] [int] NOT NULL,
                    [InlineAttempts] [int] NOT NULL CONSTRAINT [DF_{receivedPrefix}_InlineAttempts] DEFAULT 0,
                    -- Attempts that failed before the handler ran; they spend this counter instead of the retry budget.
                    [PreEntryFailures] [int] NOT NULL CONSTRAINT [DF_{receivedPrefix}_PreEntryFailures] DEFAULT 0,
                    [Added] [datetimeoffset](7) NOT NULL,
                    [ExpiresAt] [datetimeoffset](7) NULL,
                    [NextRetryAt] [datetimeoffset](7) NULL,
                    [LeaseGeneration] [bigint] NOT NULL CONSTRAINT [DF_{receivedPrefix}_LeaseGeneration] DEFAULT 0,
                    [LeaseState] [smallint] NOT NULL CONSTRAINT [DF_{receivedPrefix}_LeaseState] DEFAULT 0,
                    [LeaseExpiresAt] [datetimeoffset](7) NULL,
                    [LeaseHolder] [nvarchar]({leaseHolderMaxLength}) NULL,
                    [LeaseTakeoverCount] [int] NOT NULL CONSTRAINT [DF_{receivedPrefix}_LeaseTakeoverCount] DEFAULT 0,
                    [StatusName] [nvarchar](50) NOT NULL,
                    [MessageId] [nvarchar](200) COLLATE Latin1_General_100_BIN2 NOT NULL,
                    [ExceptionInfo] [nvarchar](max) NULL,
                    -- The versioned fingerprint that groups failures by cause, written with the failure's text.
                    [FailureFingerprint] [nvarchar](64) NULL,
                    -- A sequential consumer's key (a hash of the routing affinity key), cleared once the row is
                    -- terminal, and the admission order the key's rows run in.
                    [SequenceKey] [nvarchar](64) COLLATE Latin1_General_100_BIN2 NULL,
                    [SequenceNo] [bigint] IDENTITY(1,1) NOT NULL,
                    [IsInboxRecord] [bit] NOT NULL CONSTRAINT [DF_{receivedPrefix}_IsInboxRecord] DEFAULT 0,
                    [TenantPresent] [bit] NOT NULL CONSTRAINT [DF_{receivedPrefix}_TenantPresent] DEFAULT 0,
                    [TenantId] [nvarchar](200) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [DF_{receivedPrefix}_TenantId] DEFAULT N'',
                    [ContractIdentity] [nvarchar](200) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [DF_{receivedPrefix}_ContractIdentity] DEFAULT N'',
                    [ContractVersion] [nvarchar](100) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [DF_{receivedPrefix}_ContractVersion] DEFAULT N'',
                    [ConsumerIdentity] [nvarchar](200) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [DF_{receivedPrefix}_ConsumerIdentity] DEFAULT N'',
                    [Generation] [bigint] NOT NULL CONSTRAINT [DF_{receivedPrefix}_Generation] DEFAULT 0,
                    [GenerationIncarnationId] [uniqueidentifier] NULL,
                    [LifecycleId] [uniqueidentifier] NULL,
                    [AttemptId] [uniqueidentifier] NULL,
                    [IsInboxOrphaned] [bit] NOT NULL CONSTRAINT [DF_{receivedPrefix}_IsInboxOrphaned] DEFAULT 0,
                    [IsCurrentGeneration] [bit] NOT NULL CONSTRAINT [DF_{receivedPrefix}_IsCurrentGeneration] DEFAULT 1,
                    [ReplayParentIncarnationId] [uniqueidentifier] NULL,
                    [ReplayOperationId] [uniqueidentifier] NULL,
                    [TerminalAt] [datetimeoffset](7) NULL,
                    [EffectiveExpiresAt] [datetimeoffset](7) NULL,
                    [IsHeld] [bit] NOT NULL CONSTRAINT [DF_{receivedPrefix}_IsHeld] DEFAULT 0,
                    [HeldAt] [datetimeoffset](7) NULL,
                    [HeldBy] [nvarchar](200) COLLATE Latin1_General_100_BIN2 NULL,
                    [HoldReason] [nvarchar](1000) NULL,
                    [HoldOperationId] [uniqueidentifier] NULL,
                    [InboxRetentionSeconds] [bigint] NOT NULL CONSTRAINT [DF_{receivedPrefix}_InboxRetentionSeconds] DEFAULT 2592000,
                    -- SHA-256 of an inbox generation's identity: the identity's text columns together exceed an
                    -- index key, so the root-key index is built on this hash.
                    [InboxKeyHash] [binary](32) NULL,
                    -- SHA-256 of a non-inbox row's identity: = and unique indexes pad the shorter string with
                    -- trailing spaces under every collation, so a key on the text columns would merge two ids
                    -- that differ only by trailing spaces; the hash compares bytes.
                    [ConsumerIdentityHash] [binary](32) NULL,
                    -- SHA-256 of the consumer identity alone. Failure groups key on it, because = and GROUP BY pad
                    -- trailing spaces and would merge two consumers.
                    [ConsumerKeyHash] [binary](32) NULL,
                    -- The change marker every state-changing statement stamps from the statement clock; the
                    -- default covers a row written outside the storage.
                    [ChangedAt] [datetimeoffset](7) NOT NULL CONSTRAINT [DF_{receivedPrefix}_ChangedAt] DEFAULT TODATETIMEOFFSET(SYSUTCDATETIME(), 0),
                    CONSTRAINT [PK_{receivedPrefix}] PRIMARY KEY CLUSTERED ([Id] ASC)
                );
            END;

            IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_{receivedPrefix}_InboxIdentity'
                AND parent_object_id = OBJECT_ID(N'{received}'))
                EXEC(N'ALTER TABLE {received} ADD CONSTRAINT [CK_{receivedPrefix}_InboxIdentity] CHECK (
                    [IsInboxRecord]=0 OR (
                        [Generation]>=0 AND [InboxRetentionSeconds] BETWEEN 1 AND 2147483647 AND [GenerationIncarnationId] IS NOT NULL AND [InboxKeyHash] IS NOT NULL
                        AND LEN([MessageId]) BETWEEN 1 AND 200
                        AND LEN([ContractIdentity]) BETWEEN 1 AND 200
                        AND LEN([ContractVersion]) BETWEEN 1 AND 100
                        AND LEN([ConsumerIdentity]) BETWEEN 1 AND 200
                        AND (([TenantPresent]=0 AND DATALENGTH([TenantId])=0) OR ([TenantPresent]=1 AND LEN([TenantId]) BETWEEN 1 AND 200))
                    )
                )');

            -- A unique filtered index treats NULLs as equal, so one unhashed non-inbox row would block every other.
            IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_{receivedPrefix}_NonInboxIdentity'
                AND parent_object_id = OBJECT_ID(N'{received}'))
                EXEC(N'ALTER TABLE {received} ADD CONSTRAINT [CK_{receivedPrefix}_NonInboxIdentity] CHECK (
                    [IsInboxRecord]=1 OR [ConsumerIdentityHash] IS NOT NULL
                )');

            IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_{receivedPrefix}_InboxLifecycle'
                AND parent_object_id = OBJECT_ID(N'{received}'))
                EXEC(N'ALTER TABLE {received} ADD CONSTRAINT [CK_{receivedPrefix}_InboxLifecycle] CHECK (
                    [IsInboxRecord]=0 OR ([LifecycleId] IS NOT NULL
                        AND ([ReplayParentIncarnationId] IS NOT NULL OR [LifecycleId]=[GenerationIncarnationId]))
                )');

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_{receivedPrefix}_InboxLifecycleGeneration' AND object_id = OBJECT_ID(N'{received}'))
                EXEC(N'CREATE UNIQUE NONCLUSTERED INDEX [UX_{receivedPrefix}_InboxLifecycleGeneration]
                    ON {received} ([LifecycleId],[Generation]) WHERE [IsInboxRecord]=1');

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_{receivedPrefix}_InboxRootKey' AND object_id = OBJECT_ID(N'{received}'))
                EXEC(N'CREATE UNIQUE NONCLUSTERED INDEX [UX_{receivedPrefix}_InboxRootKey] ON {received} ([InboxKeyHash] ASC) WHERE [IsInboxRecord]=1 AND [ReplayParentIncarnationId] IS NULL');

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_{receivedPrefix}_NonInboxConsumerIdentity' AND object_id = OBJECT_ID(N'{received}'))
                EXEC(N'CREATE UNIQUE NONCLUSTERED INDEX [UX_{receivedPrefix}_NonInboxConsumerIdentity]
                    ON {received} ([ConsumerIdentityHash]) WHERE [IsInboxRecord]=0');

            -- Finds the inbox rows of a redelivered message by identity alone: the root-key hash covers the contract
            -- version, which a redelivery that fails its contract check cannot supply.
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{receivedPrefix}_InboxMessageConsumer' AND object_id = OBJECT_ID(N'{received}'))
                EXEC(N'CREATE NONCLUSTERED INDEX [IX_{receivedPrefix}_InboxMessageConsumer]
                    ON {received} ([MessageId],[ContractIdentity],[ConsumerIdentity],[IntentType]) WHERE [IsInboxRecord]=1');

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_{receivedPrefix}_GenerationIncarnationId' AND object_id = OBJECT_ID(N'{received}'))
                EXEC(N'CREATE UNIQUE NONCLUSTERED INDEX [UX_{receivedPrefix}_GenerationIncarnationId] ON {received} ([GenerationIncarnationId] ASC) WHERE [GenerationIncarnationId] IS NOT NULL');

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{receivedPrefix}_InboxRetention' AND object_id = OBJECT_ID(N'{received}'))
                EXEC(N'CREATE NONCLUSTERED INDEX [IX_{receivedPrefix}_InboxRetention]
                    ON {received} ([EffectiveExpiresAt],[Id])
                    INCLUDE ([StatusName],[NextRetryAt],[IntentType],[IsInboxRecord],[GenerationIncarnationId]) WHERE [IsInboxRecord]=1 AND [IsHeld]=0');

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{receivedPrefix}_Version_ExpiresAt_StatusName' AND object_id = OBJECT_ID(N'{received}'))
                CREATE NONCLUSTERED INDEX [IX_{receivedPrefix}_Version_ExpiresAt_StatusName] ON {received} ([Version] ASC,[ExpiresAt] ASC,[StatusName] ASC);

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{receivedPrefix}_ExpiresAt_StatusName' AND object_id = OBJECT_ID(N'{received}'))
                CREATE NONCLUSTERED INDEX [IX_{receivedPrefix}_ExpiresAt_StatusName] ON {received} ([ExpiresAt] ASC,[StatusName] ASC);

            -- #508 — ([StatusName],[Added]) serves BOTH the dashboard hourly-timeline query
            -- (WHERE StatusName=@p AND Added BETWEEN … — a StatusName seek + Added range scan) and the
            -- per-status COUNT_BIGs in GetStatisticsAsync via its [StatusName] prefix. Every dashboard count
            -- and page also filters on [IntentType], so INCLUDE carries it and those counts read the index
            -- alone instead of a key lookup per row. The step creates the final schema directly; it does not
            -- carry migration DDL for superseded indexes.
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{receivedPrefix}_StatusName_Added' AND object_id = OBJECT_ID(N'{received}'))
                CREATE NONCLUSTERED INDEX [IX_{receivedPrefix}_StatusName_Added] ON {received} ([StatusName] ASC, [Added] ASC, [Id] ASC) INCLUDE ([IntentType]);

            -- The dashboard's unfiltered list reads newest first by (Added, Id); the StatusName-led index above cannot
            -- serve that order without a status filter, so this one does, scanned backward.
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{receivedPrefix}_Added_Id' AND object_id = OBJECT_ID(N'{received}'))
                CREATE NONCLUSTERED INDEX [IX_{receivedPrefix}_Added_Id] ON {received} ([Added] ASC, [Id] ASC) INCLUDE ([IntentType]);

            -- The failure groups read only failures that ended for good and are still current, grouped by cause and
            -- consumer, so the filtered index holds exactly those rows in group order.
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{receivedPrefix}_FailureGroups' AND object_id = OBJECT_ID(N'{received}'))
                EXEC(N'CREATE NONCLUSTERED INDEX [IX_{receivedPrefix}_FailureGroups] ON {received} ([FailureFingerprint],[ConsumerKeyHash])
                    INCLUDE ([ChangedAt],[IntentType],[ConsumerIdentity]) WHERE [StatusName]=N''Failed'' AND [NextRetryAt] IS NULL AND [IsCurrentGeneration]=1');

            -- The dashboard's change read pages by (ChangedAt, Id) on every poll of every node.
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{receivedPrefix}_ChangedAt_Id' AND object_id = OBJECT_ID(N'{received}'))
                CREATE NONCLUSTERED INDEX [IX_{receivedPrefix}_ChangedAt_Id] ON {received} ([ChangedAt] ASC, [Id] ASC) INCLUDE ([StatusName]);

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{receivedPrefix}_Version_NextRetryAt' AND object_id = OBJECT_ID(N'{received}'))
                CREATE NONCLUSTERED INDEX [IX_{receivedPrefix}_Version_NextRetryAt] ON {received} ([Version] ASC,[IntentType] ASC,[NextRetryAt] ASC) INCLUDE ([Retries],[LeaseState],[LeaseExpiresAt]) WHERE [NextRetryAt] IS NOT NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{receivedPrefix}_LeaseHolder_Active' AND object_id = OBJECT_ID(N'{received}'))
                CREATE NONCLUSTERED INDEX [IX_{receivedPrefix}_LeaseHolder_Active] ON {received} ([LeaseHolder] ASC) WHERE [LeaseState] = 1;

            -- A sequential consumer looks up the earliest unfinished row of its key before it runs a keyed row.
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{receivedPrefix}_Sequence' AND object_id = OBJECT_ID(N'{received}'))
                CREATE NONCLUSTERED INDEX [IX_{receivedPrefix}_Sequence] ON {received} ({sequenceColumns}) INCLUDE ([StatusName],[NextRetryAt]) WHERE [SequenceKey] IS NOT NULL;

            IF OBJECT_ID(N'{schema}.{_ReceiptsTable}',N'U') IS NULL
            BEGIN
                CREATE TABLE [{schema}].[{_ReceiptsTable}](
                    [OperationId] [uniqueidentifier] NOT NULL,
                    [TargetKind] [nvarchar](50) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [DF_MessagingInboxOperationReceipts_TargetKind] DEFAULT N'Inbox',
                    [GenerationIncarnationId] [uniqueidentifier] NULL,
                    [OperationType] [nvarchar](50) COLLATE Latin1_General_100_BIN2 NOT NULL,
                    [ExpectedStatus] [nvarchar](50) COLLATE Latin1_General_100_BIN2 NULL,
                    [ExpectedDueAt] [datetimeoffset](7) NULL,
                    [Actor] [nvarchar](200) COLLATE Latin1_General_100_BIN2 NOT NULL,
                    -- NULL when a single-row intervention gave no reason.
                    [Reason] [nvarchar](1000) NULL,
                    [Outcome] [nvarchar](50) COLLATE Latin1_General_100_BIN2 NOT NULL,
                    [StorageId] [uniqueidentifier] NULL,
                    -- The additional outbox that holds the row, or NULL when the primary storage holds it.
                    [OutboxName] [nvarchar](200) COLLATE Latin1_General_100_BIN2 NULL,
                    [MessageName] [nvarchar](200) NULL,
                    [MessageId] [nvarchar](200) COLLATE Latin1_General_100_BIN2 NULL,
                    [Lane] [nvarchar](50) COLLATE Latin1_General_100_BIN2 NULL,
                    [ChildStorageId] [uniqueidentifier] NULL,
                    [ChildGeneration] [bigint] NULL,
                    [ChildIncarnationId] [uniqueidentifier] NULL,
                    [CreatedAt] [datetimeoffset](7) NOT NULL,
                    CONSTRAINT [PK_MessagingInboxOperationReceipts] PRIMARY KEY CLUSTERED ([OperationId])
                );
            END;

            IF OBJECT_ID(N'{schema}.{_AuditTable}',N'U') IS NULL
            BEGIN
                CREATE TABLE [{schema}].[{_AuditTable}](
                    [AuditId] [uniqueidentifier] NOT NULL,
                    [OperationId] [uniqueidentifier] NOT NULL,
                    [TargetKind] [nvarchar](50) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT [DF_MessagingInboxAudit_TargetKind] DEFAULT N'Inbox',
                    [GenerationIncarnationId] [uniqueidentifier] NULL,
                    [OperationType] [nvarchar](50) COLLATE Latin1_General_100_BIN2 NOT NULL,
                    [Actor] [nvarchar](200) COLLATE Latin1_General_100_BIN2 NOT NULL,
                    [Reason] [nvarchar](1000) NULL,
                    [Outcome] [nvarchar](50) COLLATE Latin1_General_100_BIN2 NOT NULL,
                    [CreatedAt] [datetimeoffset](7) NOT NULL,
                    CONSTRAINT [PK_MessagingInboxAudit] PRIMARY KEY CLUSTERED ([AuditId]),
                    CONSTRAINT [FK_MessagingInboxAudit_Operation] FOREIGN KEY ([OperationId])
                        REFERENCES [{schema}].[{_ReceiptsTable}]([OperationId]) ON DELETE NO ACTION
                );
            END;

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name=N'IX_MessagingInboxAudit_Incarnation_CreatedAt' AND object_id=OBJECT_ID(N'{schema}.{_AuditTable}'))
                CREATE NONCLUSTERED INDEX [IX_MessagingInboxAudit_Incarnation_CreatedAt]
                    ON [{schema}].[{_AuditTable}] ([GenerationIncarnationId],[CreatedAt]);

            -- The IF OBJECT_ID guards skip a table that already exists in another shape (created by an older
            -- binary or by hand), so the inbox contract the runtime depends on is asserted here: a missing
            -- constraint or column fails the step instead of the first inbox write.
            IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name=N'CK_{receivedPrefix}_InboxIdentity' AND parent_object_id=OBJECT_ID(N'{received}'))
               OR COL_LENGTH(N'{received}',N'LifecycleId') IS NULL
               OR COL_LENGTH(N'{received}',N'ConsumerIdentityHash') IS NULL
               OR COL_LENGTH(N'{received}',N'SequenceKey') IS NULL
               OR COL_LENGTH(N'{received}',N'SequenceNo') IS NULL
               OR NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name=N'CK_{receivedPrefix}_NonInboxIdentity' AND parent_object_id=OBJECT_ID(N'{received}'))
               OR NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name=N'CK_{receivedPrefix}_InboxLifecycle' AND parent_object_id=OBJECT_ID(N'{received}'))
               OR COL_LENGTH(N'{schema}.{_ReceiptsTable}',N'ExpectedStatus') IS NULL
               OR COL_LENGTH(N'{schema}.{_ReceiptsTable}',N'Outcome') IS NULL
               OR COL_LENGTH(N'{schema}.{_ReceiptsTable}',N'TargetKind') IS NULL
               OR COL_LENGTH(N'{schema}.{_ReceiptsTable}',N'ExpectedDueAt') IS NULL
               OR COL_LENGTH(N'{schema}.{_ReceiptsTable}',N'OutboxName') IS NULL
               OR COL_LENGTH(N'{schema}.{_AuditTable}',N'TargetKind') IS NULL
                THROW 50004, N'Headless.Messaging inbox schema is incomplete: the lifecycle, retention or operation receipt contract is missing.', 1;
            """
        );
    }

    // One name for the DDL and for the declared objects, so clear and teardown act on the tables the steps create.
    private static readonly string _ReceiptsTable = _TableName("MessagingInboxOperationReceipts");
    private static readonly string _AuditTable = _TableName("MessagingInboxAudit");

    private static string _Table(string schema, string pascalName)
    {
        return SqlServerDialect.Instance.Qualify(schema, _TableName(pascalName));
    }

    private static string _TableName(string pascalName)
    {
        return SqlServerDialect.Instance.Name(pascalName);
    }

    private static string _PublishedTableSql(string schema, int leaseHolderMaxLength)
    {
        const string publishedPrefix = "MessagingPublished";
        var published = _Table(schema, "MessagingPublished");

        return string.Create(
            CultureInfo.InvariantCulture,
            $"""
            IF OBJECT_ID(N'{published}',N'U') IS NULL
            BEGIN
                CREATE TABLE {published}(
                    [Id] [uniqueidentifier] NOT NULL,
                    [Version] [nvarchar](20) NOT NULL,
                    [Name] [nvarchar](200) NOT NULL,
                    [Content] [nvarchar](max) NULL,
                    [IntentType] [smallint] NOT NULL,
                    [Retries] [int] NOT NULL,
                    [InlineAttempts] [int] NOT NULL CONSTRAINT [DF_{publishedPrefix}_InlineAttempts] DEFAULT 0,
                    [Added] [datetimeoffset](7) NOT NULL,
                    [ExpiresAt] [datetimeoffset](7) NULL,
                    [NextRetryAt] [datetimeoffset](7) NULL,
                    [LeaseGeneration] [bigint] NOT NULL CONSTRAINT [DF_{publishedPrefix}_LeaseGeneration] DEFAULT 0,
                    [LeaseState] [smallint] NOT NULL CONSTRAINT [DF_{publishedPrefix}_LeaseState] DEFAULT 0,
                    [LeaseExpiresAt] [datetimeoffset](7) NULL,
                    [LeaseHolder] [nvarchar]({leaseHolderMaxLength}) NULL,
                    [LeaseTakeoverCount] [int] NOT NULL CONSTRAINT [DF_{publishedPrefix}_LeaseTakeoverCount] DEFAULT 0,
                    [StatusName] [nvarchar](50) NOT NULL,
                    [MessageId] [nvarchar](200) NOT NULL,
                    [ExceptionInfo] [nvarchar](max) NULL,
                    -- See the received table's failure fingerprint.
                    [FailureFingerprint] [nvarchar](64) NULL,
                    -- The named transport that sends the row; NULL for the default transport.
                    [Transport] [nvarchar](64) NULL,
                    -- See the received table's change marker.
                    [ChangedAt] [datetimeoffset](7) NOT NULL CONSTRAINT [DF_{publishedPrefix}_ChangedAt] DEFAULT TODATETIMEOFFSET(SYSUTCDATETIME(), 0),
                    CONSTRAINT [PK_{publishedPrefix}] PRIMARY KEY CLUSTERED ([Id] ASC)
                );
            END;

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{publishedPrefix}_Version_ExpiresAt_StatusName' AND object_id = OBJECT_ID(N'{published}'))
                CREATE NONCLUSTERED INDEX [IX_{publishedPrefix}_Version_ExpiresAt_StatusName] ON {published} ([Version] ASC,[ExpiresAt] ASC,[StatusName] ASC);

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{publishedPrefix}_ExpiresAt_StatusName' AND object_id = OBJECT_ID(N'{published}'))
                CREATE NONCLUSTERED INDEX [IX_{publishedPrefix}_ExpiresAt_StatusName] ON {published} ([ExpiresAt] ASC,[StatusName] ASC);

            -- #508 — see the received-table note above; create the final dashboard timeline/statistics index.
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{publishedPrefix}_StatusName_Added' AND object_id = OBJECT_ID(N'{published}'))
                CREATE NONCLUSTERED INDEX [IX_{publishedPrefix}_StatusName_Added] ON {published} ([StatusName] ASC, [Added] ASC, [Id] ASC) INCLUDE ([IntentType]);

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{publishedPrefix}_Added_Id' AND object_id = OBJECT_ID(N'{published}'))
                CREATE NONCLUSTERED INDEX [IX_{publishedPrefix}_Added_Id] ON {published} ([Added] ASC, [Id] ASC) INCLUDE ([IntentType]);

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{publishedPrefix}_FailureGroups' AND object_id = OBJECT_ID(N'{published}'))
                EXEC(N'CREATE NONCLUSTERED INDEX [IX_{publishedPrefix}_FailureGroups] ON {published} ([FailureFingerprint])
                    INCLUDE ([ChangedAt],[IntentType]) WHERE [StatusName]=N''Failed'' AND [NextRetryAt] IS NULL');

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{publishedPrefix}_ChangedAt_Id' AND object_id = OBJECT_ID(N'{published}'))
                CREATE NONCLUSTERED INDEX [IX_{publishedPrefix}_ChangedAt_Id] ON {published} ([ChangedAt] ASC, [Id] ASC) INCLUDE ([StatusName]);

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{publishedPrefix}_Version_NextRetryAt' AND object_id = OBJECT_ID(N'{published}'))
                CREATE NONCLUSTERED INDEX [IX_{publishedPrefix}_Version_NextRetryAt] ON {published} ([Version] ASC,[IntentType] ASC,[NextRetryAt] ASC) INCLUDE ([Retries],[LeaseState],[LeaseExpiresAt]) WHERE [NextRetryAt] IS NOT NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{publishedPrefix}_LeaseHolder_Active' AND object_id = OBJECT_ID(N'{published}'))
                CREATE NONCLUSTERED INDEX [IX_{publishedPrefix}_LeaseHolder_Active] ON {published} ([LeaseHolder] ASC) WHERE [LeaseState] = 1;

            """
        );
    }

    private static string _CorrelationSql(string schema, bool inbox)
    {
        var received = _Table(schema, "MessagingReceived");
        var published = _Table(schema, "MessagingPublished");

        // Binary collation makes = ordinal on the column, and nvarchar keeps a trailing space significant to LIKE,
        // which the exact-text match relies on. Each statement runs through EXEC, so the batch compiles before the
        // column it names exists.
        var publishedSql = $"""
            IF COL_LENGTH(N'{published}',N'CorrelationId') IS NULL
                EXEC(N'ALTER TABLE {published} ADD [CorrelationId] [nvarchar](200) COLLATE Latin1_General_100_BIN2 NULL, [CausationId] [nvarchar](200) COLLATE Latin1_General_100_BIN2 NULL');

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_MessagingPublished_Correlation' AND object_id = OBJECT_ID(N'{published}'))
                EXEC(N'CREATE NONCLUSTERED INDEX [IX_MessagingPublished_Correlation] ON {published} ([CorrelationId] ASC,[Added] ASC,[Id] ASC)');

            """;

        if (!inbox)
        {
            return publishedSql;
        }

        return publishedSql
            + $"""
                IF COL_LENGTH(N'{received}',N'CorrelationId') IS NULL
                    EXEC(N'ALTER TABLE {received} ADD [CorrelationId] [nvarchar](200) COLLATE Latin1_General_100_BIN2 NULL, [CausationId] [nvarchar](200) COLLATE Latin1_General_100_BIN2 NULL');

                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_MessagingReceived_Correlation' AND object_id = OBJECT_ID(N'{received}'))
                    EXEC(N'CREATE NONCLUSTERED INDEX [IX_MessagingReceived_Correlation] ON {received} ([CorrelationId] ASC,[Added] ASC,[Id] ASC)');
                """;
    }

    private static string _KeyParkingSql(string schema)
    {
        // A failed row that parks its key is rare, so the operator list and the gauges read a small index of those rows
        // alone. A replayed row stands at the place it took over, which the sequence index does not hold, so the block
        // lookup reads those rows through their own. Each statement runs through EXEC, so the batch compiles before the
        // columns it names exist.
        var received = _Table(schema, "MessagingReceived");

        return $"""
            IF COL_LENGTH(N'{received}',N'ParksKey') IS NULL
                EXEC(N'ALTER TABLE {received} ADD [ParksKey] [bit] NOT NULL CONSTRAINT [DF_MessagingReceived_ParksKey] DEFAULT 0');

            IF COL_LENGTH(N'{received}',N'SequencePosition') IS NULL
                EXEC(N'ALTER TABLE {received} ADD [SequencePosition] [bigint] NULL');

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_MessagingReceived_ParkedKey' AND object_id = OBJECT_ID(N'{received}'))
                EXEC(N'CREATE NONCLUSTERED INDEX [IX_MessagingReceived_ParkedKey] ON {received} ([TerminalAt] ASC,[Id] ASC) INCLUDE ([Version],[ConsumerIdentity],[SequenceKey],[ParksKey],[StatusName],[NextRetryAt]) WHERE [ParksKey] = 1 AND [SequenceKey] IS NOT NULL AND [StatusName] = N''Failed'' AND [NextRetryAt] IS NULL');

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_MessagingReceived_SequencePosition' AND object_id = OBJECT_ID(N'{received}'))
                EXEC(N'CREATE NONCLUSTERED INDEX [IX_MessagingReceived_SequencePosition] ON {received} ([Version] ASC,[ConsumerIdentity] ASC,[SequenceKey] ASC,[SequencePosition] ASC) INCLUDE ([StatusName],[NextRetryAt]) WHERE [SequenceKey] IS NOT NULL AND [SequencePosition] IS NOT NULL');

            """;
    }

    private static string _RetryPickupSql(string schema)
    {
        // Ordinary and orphaned rows are claimed by separate pickups, each of which names the flag. Without the flag in
        // the key, a pickup looks up every due row of the other kind before it finds its own, and keeps an update lock
        // on each until it ends. The new index is built before the old one is dropped for the reason the trim step gives.
        var received = _Table(schema, "MessagingReceived");

        return $"""
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_MessagingReceived_RetryPickup' AND object_id = OBJECT_ID(N'{received}'))
                CREATE NONCLUSTERED INDEX [IX_MessagingReceived_RetryPickup] ON {received} ([Version] ASC,[IntentType] ASC,[IsInboxOrphaned] ASC,[NextRetryAt] ASC) INCLUDE ([Retries],[LeaseState],[LeaseExpiresAt]) WHERE [NextRetryAt] IS NOT NULL;

            DROP INDEX IF EXISTS [IX_MessagingReceived_Version_NextRetryAt] ON {received};

            """;
    }

    private static string _BinaryKeyCollationSql(string schema, int leaseHolderMaxLength, bool inbox)
    {
        // Binary collation makes =, LIKE, and GROUP BY strictly ordinal under SQL Server's default case-insensitive
        // database collation. Received goes before Published to match the transactional lock order. Each column alter
        // drops only its dependent indexes and recreates them idempotently so a partial rerun converges cleanly.
        var received = _Table(schema, "MessagingReceived");
        var published = _Table(schema, "MessagingPublished");

        var receivedSql = !inbox
            ? string.Empty
            : string.Create(
                CultureInfo.InvariantCulture,
                $"""
                IF EXISTS (
                    SELECT 1 FROM sys.columns
                    WHERE object_id = OBJECT_ID(N'{received}') AND name = N'Version' AND collation_name <> N'Latin1_General_100_BIN2'
                )
                BEGIN
                    DROP INDEX IF EXISTS [IX_MessagingReceived_RetryPickup] ON {received};
                    DROP INDEX IF EXISTS [IX_MessagingReceived_Sequence] ON {received};
                    DROP INDEX IF EXISTS [IX_MessagingReceived_Version_NextRetryAt] ON {received};
                    DROP INDEX IF EXISTS [IX_MessagingReceived_Version_ExpiresAt_StatusName] ON {received};
                    ALTER TABLE {received} ALTER COLUMN [Version] [nvarchar](20) COLLATE Latin1_General_100_BIN2 NOT NULL;
                END;

                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_MessagingReceived_RetryPickup' AND object_id = OBJECT_ID(N'{received}'))
                    CREATE NONCLUSTERED INDEX [IX_MessagingReceived_RetryPickup] ON {received} ([Version] ASC,[IntentType] ASC,[IsInboxOrphaned] ASC,[NextRetryAt] ASC) INCLUDE ([Retries],[LeaseState],[LeaseExpiresAt]) WHERE [NextRetryAt] IS NOT NULL;

                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_MessagingReceived_Sequence' AND object_id = OBJECT_ID(N'{received}'))
                    CREATE NONCLUSTERED INDEX [IX_MessagingReceived_Sequence] ON {received} ([Version] ASC,[ConsumerIdentity] ASC,[SequenceKey] ASC,[SequenceNo] ASC) INCLUDE ([StatusName],[NextRetryAt]) WHERE [SequenceKey] IS NOT NULL;

                IF EXISTS (
                    SELECT 1 FROM sys.columns
                    WHERE object_id = OBJECT_ID(N'{received}') AND name = N'Name' AND collation_name <> N'Latin1_General_100_BIN2'
                )
                    ALTER TABLE {received} ALTER COLUMN [Name] [nvarchar](200) COLLATE Latin1_General_100_BIN2 NOT NULL;

                IF EXISTS (
                    SELECT 1 FROM sys.columns
                    WHERE object_id = OBJECT_ID(N'{received}') AND name = N'LeaseHolder' AND collation_name <> N'Latin1_General_100_BIN2'
                )
                BEGIN
                    DROP INDEX IF EXISTS [IX_MessagingReceived_LeaseHolder_Active] ON {received};
                    ALTER TABLE {received} ALTER COLUMN [LeaseHolder] [nvarchar]({leaseHolderMaxLength}) COLLATE Latin1_General_100_BIN2 NULL;
                END;

                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_MessagingReceived_LeaseHolder_Active' AND object_id = OBJECT_ID(N'{received}'))
                    CREATE NONCLUSTERED INDEX [IX_MessagingReceived_LeaseHolder_Active] ON {received} ([LeaseHolder] ASC) WHERE [LeaseState] = 1;

                IF EXISTS (
                    SELECT 1 FROM sys.columns
                    WHERE object_id = OBJECT_ID(N'{received}') AND name = N'FailureFingerprint' AND collation_name <> N'Latin1_General_100_BIN2'
                )
                BEGIN
                    DROP INDEX IF EXISTS [IX_MessagingReceived_FailureGroups] ON {received};
                    ALTER TABLE {received} ALTER COLUMN [FailureFingerprint] [nvarchar](64) COLLATE Latin1_General_100_BIN2 NULL;
                END;

                IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_MessagingReceived_FailureGroups' AND object_id = OBJECT_ID(N'{received}'))
                    EXEC(N'CREATE NONCLUSTERED INDEX [IX_MessagingReceived_FailureGroups] ON {received} ([FailureFingerprint],[ConsumerKeyHash])
                        INCLUDE ([ChangedAt],[IntentType],[ConsumerIdentity]) WHERE [StatusName]=N''Failed'' AND [NextRetryAt] IS NULL AND [IsCurrentGeneration]=1');

                """
            );

        var publishedSql = string.Create(
            CultureInfo.InvariantCulture,
            $"""
            IF EXISTS (
                SELECT 1 FROM sys.columns
                WHERE object_id = OBJECT_ID(N'{published}') AND name = N'Version' AND collation_name <> N'Latin1_General_100_BIN2'
            )
            BEGIN
                DROP INDEX IF EXISTS [IX_MessagingPublished_Version_NextRetryAt] ON {published};
                DROP INDEX IF EXISTS [IX_MessagingPublished_Version_ExpiresAt_StatusName] ON {published};
                ALTER TABLE {published} ALTER COLUMN [Version] [nvarchar](20) COLLATE Latin1_General_100_BIN2 NOT NULL;
            END;

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_MessagingPublished_Version_NextRetryAt' AND object_id = OBJECT_ID(N'{published}'))
                CREATE NONCLUSTERED INDEX [IX_MessagingPublished_Version_NextRetryAt] ON {published} ([Version] ASC,[IntentType] ASC,[NextRetryAt] ASC) INCLUDE ([Retries],[LeaseState],[LeaseExpiresAt]) WHERE [NextRetryAt] IS NOT NULL;

            IF EXISTS (
                SELECT 1 FROM sys.columns
                WHERE object_id = OBJECT_ID(N'{published}') AND name = N'Name' AND collation_name <> N'Latin1_General_100_BIN2'
            )
                ALTER TABLE {published} ALTER COLUMN [Name] [nvarchar](200) COLLATE Latin1_General_100_BIN2 NOT NULL;

            IF EXISTS (
                SELECT 1 FROM sys.columns
                WHERE object_id = OBJECT_ID(N'{published}') AND name = N'LeaseHolder' AND collation_name <> N'Latin1_General_100_BIN2'
            )
            BEGIN
                DROP INDEX IF EXISTS [IX_MessagingPublished_LeaseHolder_Active] ON {published};
                ALTER TABLE {published} ALTER COLUMN [LeaseHolder] [nvarchar]({leaseHolderMaxLength}) COLLATE Latin1_General_100_BIN2 NULL;
            END;

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_MessagingPublished_LeaseHolder_Active' AND object_id = OBJECT_ID(N'{published}'))
                CREATE NONCLUSTERED INDEX [IX_MessagingPublished_LeaseHolder_Active] ON {published} ([LeaseHolder] ASC) WHERE [LeaseState] = 1;

            IF EXISTS (
                SELECT 1 FROM sys.columns
                WHERE object_id = OBJECT_ID(N'{published}') AND name = N'MessageId' AND collation_name <> N'Latin1_General_100_BIN2'
            )
                ALTER TABLE {published} ALTER COLUMN [MessageId] [nvarchar](200) COLLATE Latin1_General_100_BIN2 NOT NULL;

            IF EXISTS (
                SELECT 1 FROM sys.columns
                WHERE object_id = OBJECT_ID(N'{published}') AND name = N'FailureFingerprint' AND collation_name <> N'Latin1_General_100_BIN2'
            )
            BEGIN
                DROP INDEX IF EXISTS [IX_MessagingPublished_FailureGroups] ON {published};
                ALTER TABLE {published} ALTER COLUMN [FailureFingerprint] [nvarchar](64) COLLATE Latin1_General_100_BIN2 NULL;
            END;

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_MessagingPublished_FailureGroups' AND object_id = OBJECT_ID(N'{published}'))
                EXEC(N'CREATE NONCLUSTERED INDEX [IX_MessagingPublished_FailureGroups] ON {published} ([FailureFingerprint])
                    INCLUDE ([ChangedAt],[IntentType]) WHERE [StatusName]=N''Failed'' AND [NextRetryAt] IS NULL');

            """
        );

        return receivedSql + publishedSql;
    }

    private static string _TrimIndexesSql(string schema, bool inbox)
    {
        // Every state change of a message rewrites its entry in each index that names a changed column, so an index that
        // holds only the rows its readers want costs a finished message nothing. The replacements have their own names
        // and are built before the old ones are dropped: the build only blocks writes, while dropping first would hold
        // the drop's schema-modification lock, which also blocks reads, for the whole build. The received table goes
        // first: a transactional consumer locks its received row before it publishes, so the other order could deadlock
        // with one.
        return (inbox ? _TrimTableIndexesSql(schema, "MessagingReceived") : "")
            + _TrimTableIndexesSql(schema, "MessagingPublished");
    }

    private static string _TrimTableIndexesSql(string schema, string tableName)
    {
        var table = _Table(schema, tableName);

        // The (ExpiresAt, StatusName) index stays, unlike on PostgreSQL: the delayed scheduler reads it here, while
        // PostgreSQL has partial indexes for that read.
        return $"""
            -- The backlog, the failure counts, and the lists by status. The succeeded rows, most of a table, stay out:
            -- the dashboard reads those through the index below, newest first.
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{tableName}_Unsucceeded' AND object_id = OBJECT_ID(N'{table}'))
                EXEC(N'CREATE NONCLUSTERED INDEX [IX_{tableName}_Unsucceeded] ON {table} ([StatusName] ASC,[Added] ASC,[Id] ASC)
                    INCLUDE ([IntentType],[ExpiresAt],[NextRetryAt]) WHERE [StatusName]<>N''Succeeded''');

            -- The unfiltered list, the succeeded list, and the hourly and total counts of succeeded messages.
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_{tableName}_Added_Status' AND object_id = OBJECT_ID(N'{table}'))
                CREATE NONCLUSTERED INDEX [IX_{tableName}_Added_Status] ON {table} ([Added] ASC,[Id] ASC) INCLUDE ([IntentType],[StatusName]);

            DROP INDEX IF EXISTS [IX_{tableName}_StatusName_Added] ON {table};
            DROP INDEX IF EXISTS [IX_{tableName}_Added_Id] ON {table};
            DROP INDEX IF EXISTS [IX_{tableName}_Version_ExpiresAt_StatusName] ON {table};

            """;
    }

    private static string _SequenceIndexSql(string schema)
    {
        var received = _Table(schema, "MessagingReceived");

        // The sequence lookup filters on the consumer's version first. The catalog check keeps a database whose index
        // already leads with it (one an edited table step built) from rebuilding the index on a large table.
        // The new index is built before the old one is dropped: the build only blocks writes, while dropping first
        // would hold the drop's schema-modification lock, which also blocks reads, for the whole build.
        // An exported script run outside a transaction can stop after the build, so a rerun first drops that leftover.
        return $"""
            IF NOT EXISTS (
                SELECT 1 FROM sys.indexes i
                JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal = 1
                JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                WHERE i.name = N'IX_MessagingReceived_Sequence' AND i.object_id = OBJECT_ID(N'{received}') AND c.name = N'Version'
            )
            BEGIN
                DROP INDEX IF EXISTS [IX_MessagingReceived_Sequence_Rebuilt] ON {received};
                CREATE NONCLUSTERED INDEX [IX_MessagingReceived_Sequence_Rebuilt] ON {received} ([Version] ASC,[ConsumerIdentity] ASC,[SequenceKey] ASC,[SequenceNo] ASC) INCLUDE ([StatusName],[NextRetryAt]) WHERE [SequenceKey] IS NOT NULL;
                DROP INDEX IF EXISTS [IX_MessagingReceived_Sequence] ON {received};
                EXEC sp_rename N'{received}.[IX_MessagingReceived_Sequence_Rebuilt]', N'IX_MessagingReceived_Sequence', N'INDEX';
            END
            """;
    }

    private static string _HistoryIndexesSql(string schema)
    {
        // The history tables grow without bound, so these selection and audit-reference indexes are their own step
        // rather than part of the table batch. The runner applies the step once, while the tables are still fresh.
        // ONLINE = ON is edition-dependent, so the builds stay offline.
        return $"""
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name=N'IX_MessagingInboxOperationReceipts_Type_CreatedAt' AND object_id=OBJECT_ID(N'{schema}.{_ReceiptsTable}'))
                CREATE NONCLUSTERED INDEX [IX_MessagingInboxOperationReceipts_Type_CreatedAt] ON [{schema}].[{_ReceiptsTable}] ([OperationType],[CreatedAt]);

            -- The operator ledger reads receipts newest first by (CreatedAt, OperationId).
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name=N'IX_MessagingInboxOperationReceipts_CreatedAt' AND object_id=OBJECT_ID(N'{schema}.{_ReceiptsTable}'))
                CREATE NONCLUSTERED INDEX [IX_MessagingInboxOperationReceipts_CreatedAt] ON [{schema}].[{_ReceiptsTable}] ([CreatedAt],[OperationId]);

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name=N'IX_MessagingInboxAudit_Type_CreatedAt' AND object_id=OBJECT_ID(N'{schema}.{_AuditTable}'))
                CREATE NONCLUSTERED INDEX [IX_MessagingInboxAudit_Type_CreatedAt] ON [{schema}].[{_AuditTable}] ([OperationType],[CreatedAt]);

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name=N'IX_MessagingInboxAudit_Operation' AND object_id=OBJECT_ID(N'{schema}.{_AuditTable}'))
                CREATE NONCLUSTERED INDEX [IX_MessagingInboxAudit_Operation] ON [{schema}].[{_AuditTable}] ([OperationId]);
            """;
    }
}
