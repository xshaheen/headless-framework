// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Hosting.Schema;
using Headless.Sql.PostgreSql;
using Headless.Tabular.Storage;

namespace Headless.Tabular.Imports.PostgreSql;

/// <summary>
/// PostgreSQL schema contribution for <c>Headless.Tabular</c>: generation sequence, <c>tabular_import_runs</c> table
/// with five <see cref="FencedRows" /> lease columns, and sweep / inspection indexes.
/// </summary>
internal static class PostgreSqlTabularSchemaContribution
{
    public const string StepVersion = "1";
    public const string RowResultsStepVersion = "2";
    public const string RetentionIndexStepVersion = "3";
    public const string SweepRetryAndOwnerCollationStepVersion = "4";
    public const string WorkflowCapabilitiesStepVersion = "5";

    public static SchemaContribution Create(RelationalTabularOptions options, TabularStorageOptions storageOptions)
    {
        var dialect = PostgreSqlDialect.Instance;
        var t = new TabularImportRunTable(dialect, storageOptions.Schema);
        var idle = TabularImportRunTable.LeaseStateLiteral(RowLeaseState.Idle);
        var active = TabularImportRunTable.LeaseStateLiteral(RowLeaseState.Active);
        var revoked = TabularImportRunTable.LeaseStateLiteral(RowLeaseState.Revoked);
        var staged = TabularImportRunTable.StatusLiteral(TabularImportStatus.Staged);
        var completed = TabularImportRunTable.StatusLiteral(TabularImportStatus.Completed);
        var failed = TabularImportRunTable.StatusLiteral(TabularImportStatus.Failed);
        var expired = TabularImportRunTable.StatusLiteral(TabularImportStatus.Expired);
        var cancelled = TabularImportRunTable.StatusLiteral(TabularImportStatus.Cancelled);
        var skip = TabularImportRunTable.OutcomeLiteral(TabularRowOutcome.Skip);
        var invalid = TabularImportRunTable.OutcomeLiteral(TabularRowOutcome.Invalid);

        string name(string pascal) => dialect.Quote(dialect.Name(pascal));

        var sql = $"""
            CREATE SEQUENCE IF NOT EXISTS {t.Sequence} AS bigint START WITH 1 INCREMENT BY 1 NO CYCLE;

            CREATE TABLE IF NOT EXISTS {t.Table} (
                {t.TenantId} varchar({TabularImportFieldLimits.TenantIdMaxLength}) COLLATE "C" NOT NULL,
                {t.ImportId} varchar({TabularImportFieldLimits.ImportIdMaxLength}) COLLATE "C" NOT NULL,
                {t.ImportType} varchar({TabularImportFieldLimits.ImportTypeMaxLength}) COLLATE "C" NOT NULL,
                {t.Format} smallint NOT NULL,
                {t.BlobContainer} varchar({TabularImportFieldLimits.BlobContainerMaxLength}) NOT NULL,
                {t.BlobPath} varchar({TabularImportFieldLimits.BlobPathMaxLength}) NOT NULL,
                {t.FileName} varchar({TabularImportFieldLimits.FileNameMaxLength}) NOT NULL,
                {t.ContentSha256} varchar({TabularImportFieldLimits.ContentSha256Length}) COLLATE "C" NOT NULL,
                {t.ByteLength} bigint NOT NULL,
                {t.OwnerId} varchar({TabularImportFieldLimits.OwnerIdMaxLength}) NULL,
                {t.CultureName} varchar({TabularImportFieldLimits.CultureNameMaxLength}) NOT NULL,
                {t.OptionsJson} text NULL,
                {t.Status} smallint NOT NULL DEFAULT {staged},
                {t.ConfirmMode} smallint NULL,
                {t.TotalRows} integer NOT NULL DEFAULT 0,
                {t.LastCommittedRow} integer NOT NULL DEFAULT 0,
                {t.PreviewNewCount} integer NOT NULL DEFAULT 0,
                {t.PreviewUpdateCount} integer NOT NULL DEFAULT 0,
                {t.PreviewSkipCount} integer NOT NULL DEFAULT 0,
                {t.PreviewInvalidCount} integer NOT NULL DEFAULT 0,
                {t.PreviewErrorCount} integer NOT NULL DEFAULT 0,
                {t.CommittedNewCount} integer NOT NULL DEFAULT 0,
                {t.CommittedUpdateCount} integer NOT NULL DEFAULT 0,
                {t.CommittedSkipCount} integer NOT NULL DEFAULT 0,
                {t.CommittedInvalidCount} integer NOT NULL DEFAULT 0,
                {t.FailureCode} varchar({TabularImportFieldLimits.FailureCodeMaxLength}) NULL,
                {t.FailureMessage} varchar({TabularImportFieldLimits.FailureMessageMaxLength}) NULL,
                {t.CreatedAt} timestamptz NOT NULL,
                {t.UpdatedAt} timestamptz NOT NULL,
                {t.PreviewedAt} timestamptz NULL,
                {t.ConfirmedAt} timestamptz NULL,
                {t.CompletedAt} timestamptz NULL,
                {t.ExpiresAt} timestamptz NOT NULL,
                {t.BlobDeleted} boolean NOT NULL DEFAULT FALSE,
                {t.LeaseGeneration} bigint NOT NULL DEFAULT 0,
                {t.LeaseState} smallint NOT NULL DEFAULT {idle},
                {t.LeaseExpiresAt} timestamptz NULL,
                {t.LeaseHolder} varchar({FencingFieldLimits.HolderMaxLength}) NULL,
                {t.LeaseTakeoverCount} integer NOT NULL DEFAULT 0,
                CONSTRAINT {name("PK_TabularImportRuns")} PRIMARY KEY ({t.TenantId}, {t.ImportId}),
                CONSTRAINT {name("CK_TabularImportRuns_Status")} CHECK ({t.Status} BETWEEN {staged} AND {cancelled}),
                CONSTRAINT {name(
                "CK_TabularImportRuns_LeaseState"
            )} CHECK ({t.LeaseState} BETWEEN {idle} AND {revoked}),
                CONSTRAINT {name("CK_TabularImportRuns_Lease")} CHECK (
                    {t.LeaseGeneration} >= 0
                    AND ({t.LeaseState} = {idle}) = ({t.LeaseGeneration} = 0)
                    AND ({t.LeaseState} <> {active} OR {t.LeaseExpiresAt} IS NOT NULL)
                    AND {t.LeaseTakeoverCount} >= 0
                ),
                CONSTRAINT {name("CK_TabularImportRuns_Counts")} CHECK (
                    {t.ByteLength} >= 0
                    AND {t.TotalRows} >= 0
                    AND {t.LastCommittedRow} >= 0
                )
            );

            CREATE INDEX IF NOT EXISTS {name("IX_TabularImportRuns_Tenant_CreatedAt")}
                ON {t.Table} ({t.TenantId}, {t.CreatedAt} DESC, {t.ImportId} DESC);

            CREATE INDEX IF NOT EXISTS {name("IX_TabularImportRuns_Sweep")}
                ON {t.Table} ({t.Status}, {t.ExpiresAt})
                WHERE {t.BlobDeleted} = FALSE;
            """;

        var rowResultsSql = $"""
            CREATE TABLE IF NOT EXISTS {t.RowResultsTable} (
                {t.TenantId} varchar({TabularImportFieldLimits.TenantIdMaxLength}) COLLATE "C" NOT NULL,
                {t.ImportId} varchar({TabularImportFieldLimits.ImportIdMaxLength}) COLLATE "C" NOT NULL,
                {t.RowNumber} integer NOT NULL,
                {t.Outcome} smallint NOT NULL,
                {t.Code} varchar({TabularImportFieldLimits.RowResultCodeMaxLength}) NULL,
                CONSTRAINT {name("PK_TabularImportRowResults")} PRIMARY KEY ({t.TenantId}, {t.ImportId}, {t.RowNumber}),
                CONSTRAINT {name("FK_TabularImportRowResults_Run")} FOREIGN KEY ({t.TenantId}, {t.ImportId})
                    REFERENCES {t.Table} ({t.TenantId}, {t.ImportId}) ON DELETE CASCADE,
                CONSTRAINT {name("CK_TabularImportRowResults_Outcome")} CHECK ({t.Outcome} IN ({skip}, {invalid}))
            );
            """;

        var retentionIndexSql = $"""
            CREATE INDEX IF NOT EXISTS {name("IX_TabularImportRuns_Retention")}
                ON {t.Table} ({t.UpdatedAt}, {t.TenantId}, {t.ImportId})
                INCLUDE ({t.BlobContainer}, {t.BlobPath}, {t.BlobDeleted})
                WHERE {t.Status} IN ({completed}, {failed}, {expired}, {cancelled}) AND {t.LeaseState} <> {active};
            """;

        var blobDeleteAttemptsCheck = dialect.Name("CK_TabularImportRuns_BlobDeleteAttempts");
        var sweepRetryAndOwnerCollationSql = $"""
            ALTER TABLE {t.Table}
                ALTER COLUMN {t.OwnerId} TYPE varchar({TabularImportFieldLimits.OwnerIdMaxLength}) COLLATE "C";

            ALTER TABLE {t.Table}
                ADD COLUMN IF NOT EXISTS {t.BlobDeleteAttempts} integer NOT NULL DEFAULT 0;

            DO $headless$
            BEGIN
                IF NOT EXISTS (
                    SELECT 1
                    FROM pg_constraint
                    WHERE conname = '{blobDeleteAttemptsCheck}'
                      AND conrelid = '{t.Table}'::regclass
                ) THEN
                    ALTER TABLE {t.Table}
                        ADD CONSTRAINT {dialect.Quote(blobDeleteAttemptsCheck)} CHECK ({t.BlobDeleteAttempts} >= 0);
                END IF;
            END
            $headless$;
            """;

        var issueIndexCheck = dialect.Name("CK_TabularImportRowResults_IssueIndex");
        var rowResultsPk = dialect.Name("PK_TabularImportRowResults");
        var workflowCapabilitiesSql = $"""
            ALTER TABLE {t.Table}
                ADD COLUMN IF NOT EXISTS {t.ConfirmedBy} varchar({TabularImportFieldLimits.ConfirmedByMaxLength}) COLLATE "C" NULL;

            ALTER TABLE {t.Table}
                ADD COLUMN IF NOT EXISTS {t.MetadataJson} text NULL;

            CREATE INDEX IF NOT EXISTS {name("IX_TabularImportRuns_Tenant_Type_ContentSha256")}
                ON {t.Table} ({t.TenantId}, {t.ImportType}, {t.ContentSha256}, {t.CreatedAt} DESC, {t.ImportId} DESC);

            ALTER TABLE {t.RowResultsTable}
                ADD COLUMN IF NOT EXISTS {t.IssueIndex} integer NOT NULL DEFAULT 0;

            ALTER TABLE {t.RowResultsTable}
                ADD COLUMN IF NOT EXISTS {t.ColumnName} varchar({TabularImportFieldLimits.RowResultColumnMaxLength}) NULL;

            ALTER TABLE {t.RowResultsTable}
                ADD COLUMN IF NOT EXISTS {t.IsPreview} boolean NOT NULL DEFAULT FALSE;

            DO $headless$
            BEGIN
                IF NOT EXISTS (
                    SELECT 1
                    FROM pg_constraint
                    WHERE conname = '{issueIndexCheck}'
                      AND conrelid = '{t.RowResultsTable}'::regclass
                ) THEN
                    ALTER TABLE {t.RowResultsTable}
                        ADD CONSTRAINT {dialect.Quote(issueIndexCheck)} CHECK ({t.IssueIndex} >= 0);
                END IF;

                IF EXISTS (
                    SELECT 1
                    FROM pg_constraint c
                    WHERE c.conname = '{rowResultsPk}'
                      AND c.conrelid = '{t.RowResultsTable}'::regclass
                      AND array_length(c.conkey, 1) < 4
                ) THEN
                    ALTER TABLE {t.RowResultsTable}
                        DROP CONSTRAINT {dialect.Quote(rowResultsPk)};
                    ALTER TABLE {t.RowResultsTable}
                        ADD CONSTRAINT {dialect.Quote(rowResultsPk)}
                            PRIMARY KEY ({t.TenantId}, {t.ImportId}, {t.RowNumber}, {t.IssueIndex});
                END IF;
            END
            $headless$;
            """;

        return new SchemaContribution(
            feature: "Tabular",
            dialect: PostgreSqlSchemaDialect.Instance,
            createConnection: () => options.CreateConnection(dialect),
            schema: storageOptions.Schema,
            steps:
            [
                new SchemaStep(
                    StepVersion,
                    "Create the tabular import generation sequence, runs table, and inspection/sweep indexes.",
                    sql
                ),
                new SchemaStep(
                    RowResultsStepVersion,
                    "Create the table of skipped and refused import rows.",
                    rowResultsSql
                ),
                new SchemaStep(
                    RetentionIndexStepVersion,
                    "Create the filtered retention index on terminal tabular import runs.",
                    retentionIndexSql
                ),
                new SchemaStep(
                    SweepRetryAndOwnerCollationStepVersion,
                    "Apply binary C collation to owner_id and add blob_delete_attempts for non-starving sweep retries.",
                    sweepRetryAndOwnerCollationSql
                ),
                new SchemaStep(
                    WorkflowCapabilitiesStepVersion,
                    "Add confirmed_by, metadata_json, content_sha256 index, and multi-issue/column/preview row result columns.",
                    workflowCapabilitiesSql
                ),
            ],
            objects:
            [
                SchemaObject.Sequence(t.SequenceName),
                SchemaObject.Table(t.TableName),
                SchemaObject.Table(t.RowResultsTableName),
            ]
        );
    }
}
