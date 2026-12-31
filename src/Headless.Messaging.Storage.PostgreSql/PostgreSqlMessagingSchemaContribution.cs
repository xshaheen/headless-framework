// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Headless.Sql.PostgreSql;

namespace Headless.Messaging.Storage.PostgreSql;

/// <summary>
/// The Messaging feature's schema contribution for PostgreSQL: the published and received message tables, the inbox
/// operation receipt and audit history tables, and their indexes, as idempotent steps the Headless schema runner
/// applies.
/// </summary>
internal static class PostgreSqlMessagingSchemaContribution
{
    public const string Feature = "Messaging";
    public const string OutboxFeature = "MessagingOutbox";
    public const string TablesStepVersion = "1";
    public const string PickupIndexesStepVersion = "2";
    public const string ContentSearchStepVersion = "3";
    public const string CorrelationStepVersion = "4";
    public const string SequenceIndexStepVersion = "5";
    public const string TrimIndexesStepVersion = "6";
    public const string ContentSearchRemovalStepVersion = "7";
    public const string RetryPickupStepVersion = "8";
    public const string KeyParkingStepVersion = "9";

    // The additional outbox has no sequence-index step, so its later steps are one number behind.
    public const string OutboxTrimIndexesStepVersion = "5";
    public const string OutboxContentSearchRemovalStepVersion = "6";

    /// <summary>Creates the contribution of the primary storage: the inbox, its history, and the published table.</summary>
    public static SchemaContribution Create(PostgreSqlMessagingOptions options, MessagingStorageOptions storageOptions)
    {
        return _Create(options, storageOptions, inbox: true, exportOnly: false);
    }

    /// <summary>
    /// Creates the contribution of an additional outbox, whose database holds published rows only: the inbox, its
    /// history, and its readiness checks stay with the primary storage. It is its own feature because its steps differ
    /// from the primary's, and an outbox database never holds both. <paramref name="exportOnly"/> builds the copy the
    /// host's runner only exports; the outbox's own runner applies the other.
    /// </summary>
    public static SchemaContribution CreateOutbox(
        PostgreSqlMessagingOptions options,
        MessagingStorageOptions storageOptions,
        bool exportOnly = false
    )
    {
        return _Create(options, storageOptions, inbox: false, exportOnly);
    }

    private static SchemaContribution _Create(
        PostgreSqlMessagingOptions options,
        MessagingStorageOptions storageOptions,
        bool inbox,
        bool exportOnly
    )
    {
        var schema = storageOptions.Schema;
        var tables = inbox
            ? _InboxTablesSql(schema, options.LeaseHolderMaxLength)
                + _PublishedTableSql(schema, options.LeaseHolderMaxLength)
            : _PublishedTableSql(schema, options.LeaseHolderMaxLength);

        // Creation order: the audit table references the receipts table, so the reverse drops it first.
        IReadOnlyList<SchemaObject> objects = inbox
            ?
            [
                SchemaObject.Table(_TableName("MessagingReceived")),
                SchemaObject.Table(_ReceiptsTable),
                SchemaObject.Table(_AuditTable),
                SchemaObject.Table(_TableName("MessagingPublished")),
            ]
            : [SchemaObject.Table(_TableName("MessagingPublished"))];

        var pickupIndexes = _PickupIndexesSql(schema, inbox);
        List<SchemaStep> steps =
        [
            new SchemaStep(
                TablesStepVersion,
                inbox
                    ? "Create the published, received, inbox receipt, and inbox audit tables with their constraints and indexes."
                    : "Create the published table and its indexes.",
                tables
            ),
            new SchemaStep(
                PickupIndexesStepVersion,
                inbox
                    ? "Create the retry-pickup, lease-holder, and history-selection indexes."
                    : "Create the published retry-pickup and lease-holder indexes.",
                pickupIndexes,
                // Every release from 0.65.0 until this step was restored shipped this step with the sequence index led
                // by "version", an edit made in place, and databases they provisioned recorded that text. The
                // sequence-index step builds that index everywhere else.
                inbox
                    ? [SchemaRunnerChecksum.ForSql(_PickupIndexesSql(schema, inbox, versionLeadsSequenceIndex: true))]
                    : null
            ),
            new SchemaStep(
                ContentSearchStepVersion,
                "Ensure pg_trgm when permitted and create the dashboard content trigram indexes when it is installed.",
                _ContentSearchSql(schema, inbox)
            ),
            new SchemaStep(
                CorrelationStepVersion,
                inbox
                    ? "Add the correlation and causation id columns to the published and received tables, with an index on the correlation id of each."
                    : "Add the correlation and causation id columns to the published table, with an index on the correlation id.",
                _CorrelationSql(schema, inbox)
            ),
        ];

        if (inbox)
        {
            steps.Add(
                new SchemaStep(
                    SequenceIndexStepVersion,
                    "Lead the received sequence index with the version column.",
                    _SequenceIndexSql(schema)
                )
            );
        }

        steps.Add(
            new SchemaStep(
                inbox ? TrimIndexesStepVersion : OutboxTrimIndexesStepVersion,
                "Replace the status, added, and expiry indexes with ones a finished message writes less to, and drop the indexes no query needs.",
                _TrimIndexesSql(schema, inbox)
            )
        );

        steps.Add(
            new SchemaStep(
                inbox ? ContentSearchRemovalStepVersion : OutboxContentSearchRemovalStepVersion,
                "Drop the dashboard content trigram indexes.",
                _ContentSearchRemovalSql(schema, inbox)
            )
        );

        if (inbox)
        {
            steps.Add(
                new SchemaStep(
                    RetryPickupStepVersion,
                    "Key the received retry index on the orphan flag, so neither retry pickup reads the other's backlog.",
                    _RetryPickupSql(schema)
                )
            );
            steps.Add(
                new SchemaStep(
                    KeyParkingStepVersion,
                    "Add the received columns a parked sequential key needs, with an index on the rows that hold one and on replayed positions.",
                    _KeyParkingSql(schema)
                )
            );
        }

        return new SchemaContribution(
            feature: inbox ? Feature : OutboxFeature,
            dialect: PostgreSqlSchemaDialect.Instance,
            createConnection: options.CreateConnection,
            schema: schema,
            steps: steps,
            exportOnly: exportOnly,
            objects: objects
        );
    }

    private static string _KeyParkingSql(string schema)
    {
        // A failed row that parks its key is rare, so the operator list and the gauges read a small index of those rows
        // alone. A replayed row stands at the place it took over, which the sequence index does not hold, so the block
        // lookup reads those rows through their own.
        var received = _Table(schema, "MessagingReceived");

        return $"""
            ALTER TABLE {received} ADD COLUMN IF NOT EXISTS "parks_key" BOOLEAN NOT NULL DEFAULT FALSE;
            ALTER TABLE {received} ADD COLUMN IF NOT EXISTS "sequence_position" BIGINT NULL;
            CREATE INDEX IF NOT EXISTS "idx_messaging_received_parked_key" ON {received} ("terminal_at","id")
                INCLUDE ("version","consumer_identity","sequence_key")
                WHERE "parks_key" = TRUE AND "sequence_key" IS NOT NULL AND "status_name" = 'Failed' AND "next_retry_at" IS NULL;
            CREATE INDEX IF NOT EXISTS "idx_messaging_received_sequence_position" ON {received} ("version","consumer_identity","sequence_key","sequence_position")
                INCLUDE ("status_name","next_retry_at")
                WHERE "sequence_key" IS NOT NULL AND "sequence_position" IS NOT NULL;

            """;
    }

    private static string _RetryPickupSql(string schema)
    {
        // Ordinary and orphaned rows are claimed by separate pickups, each of which names the flag. Without the flag in
        // the key, a pickup looks up every due row of the other kind before it finds its own. The new index is built
        // before the old one is dropped for the reason the trim step gives.
        var received = _Table(schema, "MessagingReceived");
        var replaced = PostgreSqlDialect.Instance.Qualify(schema, "idx_messaging_received_version_next_retry_at");

        return $"""
            CREATE INDEX IF NOT EXISTS "idx_messaging_received_retry_pickup" ON {received} ("version","intent_type","is_inbox_orphaned","next_retry_at")
                INCLUDE ("retries","lease_state","lease_expires_at") WHERE "next_retry_at" IS NOT NULL;
            DROP INDEX IF EXISTS {replaced};

            """;
    }

    private static string _TrimIndexesSql(string schema, bool inbox)
    {
        // Every state change of a message writes a new row version, which adds an entry to each index it belongs to, so
        // an index that holds only the rows its readers want costs a finished message nothing.
        // The replacements have their own names and are built before the old ones are dropped: the build only blocks
        // writes, while dropping first would hold the drop's exclusive lock, which also blocks reads, for the whole
        // build. The received table goes first: a transactional consumer locks its received row before it publishes, so
        // the other order could deadlock with one.
        return (inbox ? _TrimTableIndexesSql(schema, received: true) : "")
            + _TrimTableIndexesSql(schema, received: false);
    }

    private static string _TrimTableIndexesSql(string schema, bool received)
    {
        var pascalName = received ? "MessagingReceived" : "MessagingPublished";
        var table = _Table(schema, pascalName);
        var prefix = $"idx_{_TableName(pascalName)}";
        string old(string suffix) => PostgreSqlDialect.Instance.Qualify(schema, $"{prefix}_{suffix}");

        // An inbox row has its own retention index, on the expiry that holds and replays move.
        var expiredScope = received ? """ AND "is_inbox_record" = FALSE""" : "";
        // Nothing writes the Delayed status to a received row; the delayed scheduler reads the published table alone.
        var dropDelayed = received ? $"DROP INDEX IF EXISTS {old("delayed")};\n" : "";

        return $"""
            -- The backlog, the failure counts, and the lists by status. The succeeded rows, most of a table, stay out:
            -- the dashboard reads those through the index below, newest first.
            CREATE INDEX IF NOT EXISTS "{prefix}_unsucceeded" ON {table} ("status_name","added","id")
                INCLUDE ("intent_type","expires_at","next_retry_at") WHERE "status_name" <> 'Succeeded';
            -- The unfiltered list, the succeeded list, and the hourly and total counts of succeeded messages.
            CREATE INDEX IF NOT EXISTS "{prefix}_added_status" ON {table} ("added","id") INCLUDE ("intent_type","status_name");
            -- The retention sweep deletes the rows that ended for good, oldest expiry first.
            CREATE INDEX IF NOT EXISTS "{prefix}_expired" ON {table} ("expires_at","id")
                WHERE "status_name" IN ('Succeeded','Failed') AND "next_retry_at" IS NULL{expiredScope};
            DROP INDEX IF EXISTS {old("status_name_added")};
            DROP INDEX IF EXISTS {old("added_id")};
            DROP INDEX IF EXISTS {old("expires_at_status_name")};
            DROP INDEX IF EXISTS {old("version_expires_at_status_name")};
            {dropDelayed}
            """;
    }

    private static string _SequenceIndexSql(string schema)
    {
        var received = _Table(schema, "MessagingReceived");
        var index = PostgreSqlDialect.Instance.Qualify(schema, "idx_messaging_received_sequence");
        var rebuilt = PostgreSqlDialect.Instance.Qualify(schema, "idx_messaging_received_sequence_rebuilt");

        // The sequence lookup filters on the consumer's version first. The catalog check keeps a database whose index
        // already leads with it (one an edited pickup-index step built) from rebuilding the index on a large table.
        // The new index is built before the old one is dropped: the build only blocks writes, while dropping first
        // would hold the drop's exclusive lock, which also blocks reads, for the whole build.
        return $"""
            DO $headless_sequence_index$
            BEGIN
                IF NOT EXISTS (
                    SELECT 1 FROM pg_index i
                    JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = i.indkey[0]
                    WHERE i.indexrelid = to_regclass('{index}') AND a.attname = 'version'
                ) THEN
                    CREATE INDEX "idx_messaging_received_sequence_rebuilt" ON {received} ("version","consumer_identity","sequence_key","sequence_no") INCLUDE ("status_name","next_retry_at") WHERE "sequence_key" IS NOT NULL;
                    DROP INDEX IF EXISTS {index};
                    ALTER INDEX {rebuilt} RENAME TO "idx_messaging_received_sequence";
                END IF;
            END
            $headless_sequence_index$;
            """;
    }

    private static string _InboxTablesSql(string schema, int leaseHolderMaxLength)
    {
        var received = _Table(schema, "MessagingReceived");

        return string.Create(
            CultureInfo.InvariantCulture,
            $"""
            -- #507 — pg_trgm (required by the Content GIN trigram indexes for dashboard search) is NOT
            -- created here. CREATE EXTENSION needs a privilege managed PostgreSQL withholds, and a failure
            -- inside this step would roll back the whole schema batch. The content-search step ensures it
            -- best-effort instead, and skips the trigram indexes when it is absent.
            CREATE TABLE IF NOT EXISTS {received}(
                "id" UUID PRIMARY KEY NOT NULL,
                "version" VARCHAR(20) NOT NULL,
            	"name" VARCHAR(200) NOT NULL,
            	"content" TEXT NULL,
                "intent_type" SMALLINT NOT NULL,
                "retries" INT NOT NULL,
                "inline_attempts" INT NOT NULL DEFAULT 0,
                -- Attempts that failed before the handler ran; they spend this counter instead of the retry budget.
                "pre_entry_failures" INT NOT NULL DEFAULT 0,
            	"added" TIMESTAMPTZ NOT NULL,
                "expires_at" TIMESTAMPTZ NULL,
                "next_retry_at" TIMESTAMPTZ NULL,
                "lease_generation" BIGINT NOT NULL DEFAULT 0,
                "lease_state" SMALLINT NOT NULL DEFAULT 0,
                "lease_expires_at" TIMESTAMPTZ NULL,
                "lease_holder" VARCHAR({leaseHolderMaxLength}) NULL,
                "lease_takeover_count" INT NOT NULL DEFAULT 0,
            	"status_name" VARCHAR(50) NOT NULL,
                "message_id" VARCHAR(200) COLLATE "C" NOT NULL,
                "exception_info" text NULL,
                -- The versioned fingerprint that groups failures by cause, written with the failure's text.
                "failure_fingerprint" VARCHAR(64) NULL,
                -- A sequential consumer's key (a hash of the routing affinity key), cleared once the row is terminal,
                -- and the admission order the key's rows run in.
                "sequence_key" VARCHAR(64) COLLATE "C" NULL,
                "sequence_no" BIGINT GENERATED ALWAYS AS IDENTITY,
                "is_inbox_record" BOOLEAN NOT NULL DEFAULT FALSE,
                "tenant_present" BOOLEAN NOT NULL DEFAULT FALSE,
                "tenant_id" VARCHAR(200) COLLATE "C" NOT NULL DEFAULT '',
                "contract_identity" VARCHAR(200) COLLATE "C" NOT NULL DEFAULT '',
                "contract_version" VARCHAR(100) COLLATE "C" NOT NULL DEFAULT '',
                "consumer_identity" VARCHAR(200) COLLATE "C" NOT NULL DEFAULT '',
                "generation" BIGINT NOT NULL DEFAULT 0,
                "generation_incarnation_id" UUID NULL,
                "lifecycle_id" UUID NULL,
                "attempt_id" UUID NULL,
                "is_inbox_orphaned" BOOLEAN NOT NULL DEFAULT FALSE,
                "is_current_generation" BOOLEAN NOT NULL DEFAULT TRUE,
                "replay_parent_incarnation_id" UUID NULL,
                "replay_operation_id" UUID NULL,
                "terminal_at" TIMESTAMPTZ NULL,
                "effective_expires_at" TIMESTAMPTZ NULL,
                "is_held" BOOLEAN NOT NULL DEFAULT FALSE,
                "held_at" TIMESTAMPTZ NULL,
                "held_by" VARCHAR(200) COLLATE "C" NULL,
                "hold_reason" VARCHAR(1000) NULL,
                "hold_operation_id" UUID NULL,
                "inbox_retention_seconds" BIGINT NOT NULL DEFAULT 2592000,
                -- SHA-256 of an inbox generation's identity: the identity's text columns together are too wide for
                -- a portable index key, so the root-key index is built on this hash.
                "inbox_key_hash" BYTEA NULL,
                -- SHA-256 of a non-inbox row's identity. The text columns compare exactly here, but SQL Server pads
                -- trailing spaces, so both engines key the row on this hash to treat every identity the same way.
                "consumer_identity_hash" BYTEA NULL,
                -- SHA-256 of the consumer identity alone. Failure groups key on it, so both engines tell consumers
                -- apart by their bytes rather than by padded text.
                "consumer_key_hash" BYTEA NULL,
                -- The change marker every state-changing statement stamps from the statement clock; the default
                -- covers a row written outside the storage.
                "changed_at" TIMESTAMPTZ NOT NULL DEFAULT clock_timestamp()
            );

            DO $headless$
            BEGIN
                IF NOT EXISTS (
                    SELECT 1 FROM pg_constraint WHERE conname = 'ck_messaging_received_inbox_identity'
                    AND conrelid = '{received}'::regclass
                ) THEN
                    ALTER TABLE {received} ADD CONSTRAINT "ck_messaging_received_inbox_identity" CHECK (
                        NOT "is_inbox_record" OR (
                            "generation" >= 0
                            AND "inbox_retention_seconds" BETWEEN 1 AND 2147483647
                            AND "generation_incarnation_id" IS NOT NULL
                            AND length("message_id") BETWEEN 1 AND 200
                            AND length("contract_identity") BETWEEN 1 AND 200
                            AND length("contract_version") BETWEEN 1 AND 100
                            AND length("consumer_identity") BETWEEN 1 AND 200
                            AND ((NOT "tenant_present" AND "tenant_id" = '') OR ("tenant_present" AND length("tenant_id") BETWEEN 1 AND 200))
                        )
                    );
                END IF;
            END
            $headless$;

            -- The non-inbox identity index skips NULL hashes, so an unhashed non-inbox row would escape it.
            DO $headless$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ck_messaging_received_non_inbox_identity'
                    AND conrelid = '{received}'::regclass) THEN
                    ALTER TABLE {received} ADD CONSTRAINT "ck_messaging_received_non_inbox_identity" CHECK (
                        "is_inbox_record" OR "consumer_identity_hash" IS NOT NULL
                    );
                END IF;
            END
            $headless$;

            DO $headless$
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ck_messaging_received_inbox_lifecycle'
                    AND conrelid = '{received}'::regclass) THEN
                    ALTER TABLE {received} ADD CONSTRAINT "ck_messaging_received_inbox_lifecycle" CHECK (
                        NOT "is_inbox_record" OR ("lifecycle_id" IS NOT NULL
                            AND ("replay_parent_incarnation_id" IS NOT NULL OR "lifecycle_id" = "generation_incarnation_id"))
                    );
                END IF;
            END
            $headless$;

            -- The predicates are written as the storage writes them in its conflict targets, so PostgreSQL infers
            -- these partial indexes from its INSERT ... ON CONFLICT.
            CREATE UNIQUE INDEX IF NOT EXISTS "uq_messaging_received_inbox_root_key" ON {received} ("inbox_key_hash")
                WHERE "is_inbox_record" = TRUE AND "replay_parent_incarnation_id" IS NULL;
            CREATE UNIQUE INDEX IF NOT EXISTS "uq_messaging_received_inbox_lifecycle_generation" ON {received}
                ("lifecycle_id","generation") WHERE "is_inbox_record";
            CREATE UNIQUE INDEX IF NOT EXISTS "uq_messaging_received_generation_incarnation" ON {received} ("generation_incarnation_id")
                WHERE "generation_incarnation_id" IS NOT NULL;
            CREATE UNIQUE INDEX IF NOT EXISTS "uq_messaging_received_non_inbox_consumer_identity" ON {received}
                ("consumer_identity_hash") WHERE "is_inbox_record" = FALSE;
            -- Finds the inbox rows of a redelivered message by identity alone: the root-key hash covers the contract
            -- version, which a redelivery that fails its contract check cannot supply.
            CREATE INDEX IF NOT EXISTS "idx_messaging_received_inbox_message_consumer" ON {received}
                ("message_id","contract_identity","consumer_identity","intent_type") WHERE "is_inbox_record";
            CREATE INDEX IF NOT EXISTS "idx_messaging_received_inbox_retention" ON {received} ("effective_expires_at","id")
                INCLUDE ("status_name","next_retry_at","intent_type") WHERE "is_inbox_record" AND NOT "is_held";
            CREATE INDEX IF NOT EXISTS "idx_messaging_received_expires_at_status_name" ON {received} ("expires_at","status_name");
            CREATE INDEX IF NOT EXISTS "idx_messaging_received_version_expires_at_status_name" ON {received} ("version","expires_at","status_name");
            CREATE INDEX IF NOT EXISTS "idx_messaging_received_delayed" ON {received} ("status_name","expires_at") WHERE "status_name" = 'Delayed';
            -- #508 — ("status_name","added") serves BOTH the dashboard hourly-timeline query
            -- (WHERE "status_name"=$1 AND "added" BETWEEN … — a status_name seek + added range scan) and the
            -- per-status COUNTs in GetStatisticsAsync via its "status_name" prefix. Every dashboard count and page
            -- also filters on "intent_type", so INCLUDE carries it and those counts read the index alone instead of
            -- fetching each heap row of a status that retention keeps in the millions. The step creates the final
            -- schema directly; it does not carry migration DDL for superseded index shapes.
            -- The id key column makes the index serve the dashboard's status-filtered keyset list on (added, id) too.
            CREATE INDEX IF NOT EXISTS "idx_messaging_received_status_name_added" ON {received} ("status_name","added","id") INCLUDE ("intent_type");
            -- The dashboard's unfiltered list reads newest first by (added, id); the status-led index above cannot serve
            -- that order without a status filter, so this one does, scanned backward.
            CREATE INDEX IF NOT EXISTS "idx_messaging_received_added_id" ON {received} ("added","id") INCLUDE ("intent_type");
            -- The failure groups read only failures that ended for good and are still current, grouped by cause and
            -- consumer, so the partial index holds exactly those rows in group order.
            CREATE INDEX IF NOT EXISTS "idx_messaging_received_failure_groups" ON {received} ("failure_fingerprint","consumer_key_hash")
                INCLUDE ("changed_at","intent_type","consumer_identity") WHERE "status_name" = 'Failed' AND "next_retry_at" IS NULL AND "is_current_generation" = TRUE;
            -- The dashboard's change read pages by (changed_at, id) on every poll of every node.
            CREATE INDEX IF NOT EXISTS "idx_messaging_received_changed_at_id" ON {received} ("changed_at","id") INCLUDE ("status_name");

            CREATE TABLE IF NOT EXISTS "{schema}"."{_ReceiptsTable}"(
                "operation_id" UUID PRIMARY KEY NOT NULL,
                "target_kind" VARCHAR(50) COLLATE "C" NOT NULL DEFAULT 'Inbox',
                "generation_incarnation_id" UUID NULL,
                "operation_type" VARCHAR(50) COLLATE "C" NOT NULL,
                "expected_status" VARCHAR(50) COLLATE "C" NULL,
                "expected_due_at" TIMESTAMPTZ NULL,
                "actor" VARCHAR(200) COLLATE "C" NOT NULL,
                -- NULL when a single-row intervention gave no reason.
                "reason" VARCHAR(1000) NULL,
                "outcome" VARCHAR(50) COLLATE "C" NOT NULL,
                "storage_id" UUID NULL,
                -- The additional outbox that holds the row, or NULL when the primary storage holds it.
                "outbox_name" VARCHAR(200) COLLATE "C" NULL,
                "message_name" VARCHAR(200) NULL,
                "message_id" VARCHAR(200) COLLATE "C" NULL,
                "lane" VARCHAR(50) COLLATE "C" NULL,
                "child_storage_id" UUID NULL,
                "child_generation" BIGINT NULL,
                "child_incarnation_id" UUID NULL,
                "created_at" TIMESTAMPTZ NOT NULL
            );

            CREATE TABLE IF NOT EXISTS "{schema}"."{_AuditTable}"(
                "audit_id" UUID PRIMARY KEY NOT NULL,
                "operation_id" UUID NOT NULL,
                "target_kind" VARCHAR(50) COLLATE "C" NOT NULL DEFAULT 'Inbox',
                "generation_incarnation_id" UUID NULL,
                "operation_type" VARCHAR(50) COLLATE "C" NOT NULL,
                "actor" VARCHAR(200) COLLATE "C" NOT NULL,
                "reason" VARCHAR(1000) NULL,
                "outcome" VARCHAR(50) COLLATE "C" NOT NULL,
                "created_at" TIMESTAMPTZ NOT NULL,
                CONSTRAINT "fk_messaging_inbox_audit_operation" FOREIGN KEY ("operation_id")
                    REFERENCES "{schema}"."{_ReceiptsTable}"("operation_id") ON DELETE RESTRICT
            );
            CREATE INDEX IF NOT EXISTS "idx_messaging_inbox_audit_incarnation_created" ON "{schema}"."{_AuditTable}" ("generation_incarnation_id","created_at");


            -- CREATE TABLE IF NOT EXISTS skips a table that already exists in another shape (created by an
            -- older binary or by hand), so the inbox contract the runtime depends on is asserted here: a
            -- missing key index, constraint, or column fails the step instead of the first inbox write.
            DO $inbox_readiness$
            BEGIN
                IF (
                    SELECT COUNT(1) FROM pg_indexes
                    WHERE schemaname = '{schema}'
                      AND indexname IN ('uq_messaging_received_inbox_root_key','uq_messaging_received_inbox_lifecycle_generation')
                ) <> 2 THEN
                    RAISE EXCEPTION 'Headless.Messaging inbox schema is incomplete: the final inbox key index is missing.';
                END IF;

                IF NOT (
                    EXISTS (SELECT 1 FROM pg_constraint WHERE conname='ck_messaging_received_inbox_identity'
                        AND conrelid = '{received}'::regclass)
                    AND EXISTS (SELECT 1 FROM pg_constraint WHERE conname='ck_messaging_received_inbox_lifecycle'
                        AND conrelid = '{received}'::regclass)
                    AND EXISTS (SELECT 1 FROM information_schema.columns
                        WHERE table_schema='{schema}' AND table_name='messaging_received' AND column_name='lifecycle_id')
                    AND EXISTS (SELECT 1 FROM pg_constraint WHERE conname='ck_messaging_received_non_inbox_identity'
                        AND conrelid = '{received}'::regclass)
                    AND EXISTS (SELECT 1 FROM information_schema.columns
                        WHERE table_schema='{schema}' AND table_name='messaging_received' AND column_name='consumer_identity_hash')
                    AND EXISTS (SELECT 1 FROM information_schema.columns
                        WHERE table_schema='{schema}' AND table_name='messaging_received' AND column_name='sequence_key')
                    AND EXISTS (SELECT 1 FROM information_schema.columns
                        WHERE table_schema='{schema}' AND table_name='messaging_received' AND column_name='sequence_no')
                    AND EXISTS (SELECT 1 FROM information_schema.columns
                        WHERE table_schema='{schema}' AND table_name='{_ReceiptsTable}' AND column_name='expected_status')
                    AND EXISTS (SELECT 1 FROM information_schema.columns
                        WHERE table_schema='{schema}' AND table_name='{_ReceiptsTable}' AND column_name='outcome')
                    AND EXISTS (SELECT 1 FROM information_schema.columns
                        WHERE table_schema='{schema}' AND table_name='{_ReceiptsTable}' AND column_name='target_kind')
                    AND EXISTS (SELECT 1 FROM information_schema.columns
                        WHERE table_schema='{schema}' AND table_name='{_ReceiptsTable}' AND column_name='expected_due_at')
                    AND EXISTS (SELECT 1 FROM information_schema.columns
                        WHERE table_schema='{schema}' AND table_name='{_ReceiptsTable}' AND column_name='outbox_name')
                    AND EXISTS (SELECT 1 FROM information_schema.columns
                        WHERE table_schema='{schema}' AND table_name='{_AuditTable}' AND column_name='target_kind')
                ) THEN
                    RAISE EXCEPTION 'Headless.Messaging inbox schema is incomplete: the lifecycle, retention or operation receipt contract is missing.';
                END IF;
            END
            $inbox_readiness$;
            """
        );
    }

    private static string _PublishedTableSql(string schema, int leaseHolderMaxLength)
    {
        var published = _Table(schema, "MessagingPublished");

        return string.Create(
            CultureInfo.InvariantCulture,
            $"""
            CREATE TABLE IF NOT EXISTS {published}(
                "id" UUID PRIMARY KEY NOT NULL,
                "version" VARCHAR(20) NOT NULL,
            	"name" VARCHAR(200) NOT NULL,
            	"content" TEXT NULL,
                "intent_type" SMALLINT NOT NULL,
                "retries" INT NOT NULL,
                "inline_attempts" INT NOT NULL DEFAULT 0,
            	"added" TIMESTAMPTZ NOT NULL,
                "expires_at" TIMESTAMPTZ NULL,
                "next_retry_at" TIMESTAMPTZ NULL,
                "lease_generation" BIGINT NOT NULL DEFAULT 0,
                "lease_state" SMALLINT NOT NULL DEFAULT 0,
                "lease_expires_at" TIMESTAMPTZ NULL,
                "lease_holder" VARCHAR({leaseHolderMaxLength}) NULL,
                "lease_takeover_count" INT NOT NULL DEFAULT 0,
            	"status_name" VARCHAR(50) NOT NULL,
                "message_id" VARCHAR(200) NOT NULL,
                "exception_info" text NULL,
                -- See the received table's failure fingerprint.
                "failure_fingerprint" VARCHAR(64) NULL,
                -- The named transport that sends the row; NULL for the default transport.
                "transport" VARCHAR(64) NULL,
                -- See the received table's change marker.
                "changed_at" TIMESTAMPTZ NOT NULL DEFAULT clock_timestamp()
            );

            CREATE INDEX IF NOT EXISTS "idx_messaging_published_expires_at_status_name" ON {published}("expires_at","status_name");
            CREATE INDEX IF NOT EXISTS "idx_messaging_published_version_expires_at_status_name" ON {published} ("version","expires_at","status_name");
            CREATE INDEX IF NOT EXISTS "idx_messaging_published_delayed" ON {published} ("status_name","expires_at") WHERE "status_name" = 'Delayed';
            -- #509 — partial index for the Queued branch of ScheduleMessagesOfDelayedAsync's OR predicate
            -- (WHERE "version"=$1 AND ("expires_at"<$2 AND "status_name"='Queued')). Leading with
            -- ("version","expires_at") gives a version seek + expires_at range scan, which the planner can
            -- bitmap-OR with the Delayed partial index above instead of sequentially scanning a large
            -- Queued backlog (e.g. accumulated during broker downtime).
            CREATE INDEX IF NOT EXISTS "idx_messaging_published_version_expires_at_queued" ON {published} ("version","expires_at") WHERE "status_name" = 'Queued';
            -- #508 — see the received-table note above; create the final dashboard timeline/statistics index.
            CREATE INDEX IF NOT EXISTS "idx_messaging_published_status_name_added" ON {published} ("status_name","added","id") INCLUDE ("intent_type");
            CREATE INDEX IF NOT EXISTS "idx_messaging_published_added_id" ON {published} ("added","id") INCLUDE ("intent_type");
            CREATE INDEX IF NOT EXISTS "idx_messaging_published_failure_groups" ON {published} ("failure_fingerprint")
                INCLUDE ("changed_at","intent_type") WHERE "status_name" = 'Failed' AND "next_retry_at" IS NULL;
            CREATE INDEX IF NOT EXISTS "idx_messaging_published_changed_at_id" ON {published} ("changed_at","id") INCLUDE ("status_name");
            """
        );
    }

    // One name for the DDL and for the declared objects, so clear and teardown act on the tables the steps create.
    private static readonly string _ReceiptsTable = _TableName("MessagingInboxOperationReceipts");
    private static readonly string _AuditTable = _TableName("MessagingInboxAudit");

    private static string _Table(string schema, string pascalName)
    {
        return PostgreSqlDialect.Instance.Qualify(schema, _TableName(pascalName));
    }

    private static string _TableName(string pascalName)
    {
        return PostgreSqlDialect.Instance.Name(pascalName);
    }

    private static string _PickupIndexesSql(string schema, bool inbox, bool versionLeadsSequenceIndex = false)
    {
        var sequenceColumns = versionLeadsSequenceIndex
            ? "\"version\",\"consumer_identity\",\"sequence_key\",\"sequence_no\""
            : "\"consumer_identity\",\"sequence_key\",\"sequence_no\"";
        var received = _Table(schema, "MessagingReceived");
        var published = _Table(schema, "MessagingPublished");

        // #8 — the partial retry-pickup indexes serve the hot retry-pickup path, the owner indexes serve dead-owner
        // reclaim, and the history indexes serve retention selection and audit-reference lookups. They are built
        // with a plain CREATE INDEX inside the step transaction: the runner applies a step once, when the tables
        // are fresh, so the brief write lock a non-concurrent build takes never meets a large backlog.
        var publishedSql = $"""
            CREATE INDEX IF NOT EXISTS "idx_messaging_published_version_next_retry_at" ON {published} ("version","intent_type","next_retry_at") INCLUDE ("retries","lease_state","lease_expires_at") WHERE "next_retry_at" IS NOT NULL;
            CREATE INDEX IF NOT EXISTS "idx_messaging_published_lease_holder_active" ON {published} ("lease_holder") WHERE "lease_state" = 1;

            """;

        if (!inbox)
        {
            return publishedSql;
        }

        return publishedSql
            + $"""
                CREATE INDEX IF NOT EXISTS "idx_messaging_received_version_next_retry_at" ON {received} ("version","intent_type","next_retry_at") INCLUDE ("retries","lease_state","lease_expires_at") WHERE "next_retry_at" IS NOT NULL;
                CREATE INDEX IF NOT EXISTS "idx_messaging_received_lease_holder_active" ON {received} ("lease_holder") WHERE "lease_state" = 1;
                -- A sequential consumer looks up the earliest unfinished row of its key before it runs a keyed row.
                CREATE INDEX IF NOT EXISTS "idx_messaging_received_sequence" ON {received} ({sequenceColumns}) INCLUDE ("status_name","next_retry_at") WHERE "sequence_key" IS NOT NULL;

                CREATE INDEX IF NOT EXISTS "idx_messaging_inbox_receipts_type_created" ON "{schema}"."{_ReceiptsTable}" ("operation_type","created_at");
                -- The operator ledger reads receipts newest first by (created_at, operation_id).
                CREATE INDEX IF NOT EXISTS "idx_messaging_inbox_receipts_created" ON "{schema}"."{_ReceiptsTable}" ("created_at","operation_id");
                CREATE INDEX IF NOT EXISTS "idx_messaging_inbox_audit_type_created" ON "{schema}"."{_AuditTable}" ("operation_type","created_at");
                CREATE INDEX IF NOT EXISTS "idx_messaging_inbox_audit_operation" ON "{schema}"."{_AuditTable}" ("operation_id");
                """;
    }

    private static string _CorrelationSql(string schema, bool inbox)
    {
        var received = _Table(schema, "MessagingReceived");
        var published = _Table(schema, "MessagingPublished");

        // The columns are binary-collated like the other key columns, so equality is ordinal. The index ends in the
        // (added, id) order the trace and the list read, so a lookup returns its oldest rows without a sort.
        var publishedSql = $"""
            ALTER TABLE {published} ADD COLUMN IF NOT EXISTS "correlation_id" VARCHAR(200) COLLATE "C" NULL;
            ALTER TABLE {published} ADD COLUMN IF NOT EXISTS "causation_id" VARCHAR(200) COLLATE "C" NULL;
            CREATE INDEX IF NOT EXISTS "idx_messaging_published_correlation" ON {published} ("correlation_id","added","id");

            """;

        if (!inbox)
        {
            return publishedSql;
        }

        return publishedSql
            + $"""
                ALTER TABLE {received} ADD COLUMN IF NOT EXISTS "correlation_id" VARCHAR(200) COLLATE "C" NULL;
                ALTER TABLE {received} ADD COLUMN IF NOT EXISTS "causation_id" VARCHAR(200) COLLATE "C" NULL;
                CREATE INDEX IF NOT EXISTS "idx_messaging_received_correlation" ON {received} ("correlation_id","added","id");
                """;
    }

    private static string _ContentSearchSql(string schema, bool inbox)
    {
        var received = _Table(schema, "MessagingReceived");
        var published = _Table(schema, "MessagingPublished");
        var receivedIndex = inbox
            ? $"""CREATE INDEX IF NOT EXISTS "idx_messaging_received_content_trgm" ON {received} USING gin ("content" gin_trgm_ops);"""
            : "";

        // The removal step drops these indexes again; this step stays because released databases recorded it.
        // #507 — CREATE EXTENSION needs superuser or an elevated role that managed PostgreSQL (RDS, Azure, Neon,
        // Supabase) withholds, and a self-hosted server may not ship the pg_trgm contrib package at all. The
        // extension only powers the dashboard trigram (ILIKE) content search, never a write or retry-pickup path, so
        // its failure must not fail the step: the exception block runs it in a subtransaction, which rolls back only
        // the CREATE EXTENSION and leaves the step transaction usable. The index block then checks pg_extension,
        // because a DBA may have pre-installed pg_trgm even when this role cannot create it. When it is absent the
        // trigram indexes are skipped, and this step is recorded either way.
        return $"""
            DO $headless_trgm$
            BEGIN
                CREATE EXTENSION IF NOT EXISTS pg_trgm;
            EXCEPTION WHEN OTHERS THEN
                RAISE WARNING 'Headless.Messaging could not ensure the pg_trgm extension (SQLSTATE %: %). Dashboard content (ILIKE) search is unavailable until a DBA installs pg_trgm; messaging write and retry paths are unaffected.', SQLSTATE, SQLERRM;
            END
            $headless_trgm$;

            DO $headless_trgm_indexes$
            BEGIN
                IF EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'pg_trgm') THEN
                    {receivedIndex}
                    CREATE INDEX IF NOT EXISTS "idx_messaging_published_content_trgm" ON {published} USING gin ("content" gin_trgm_ops);
                ELSE
                    RAISE WARNING 'pg_trgm is not installed; Headless.Messaging skipped the dashboard content trigram indexes. Messaging write and retry paths are unaffected.';
                END IF;
            END
            $headless_trgm_indexes$;
            """;
    }

    private static string _ContentSearchRemovalSql(string schema, bool inbox)
    {
        var receivedIndex = PostgreSqlDialect.Instance.Qualify(schema, "idx_messaging_received_content_trgm");
        var publishedIndex = PostgreSqlDialect.Instance.Qualify(schema, "idx_messaging_published_content_trgm");

        // Every state change of a message writes a new row version, and each one paid for the trigrams of the whole
        // content again: more than half of the pages a message touched, for a search an operator runs now and then and
        // that scans within the dashboard's search timeout. The pg_trgm extension stays, because the application may
        // use it. The received index goes first: a transactional consumer locks its received row before it publishes,
        // so dropping in the other order could deadlock with one.
        return (inbox ? $"DROP INDEX IF EXISTS {receivedIndex};\n" : "") + $"DROP INDEX IF EXISTS {publishedIndex};";
    }
}
