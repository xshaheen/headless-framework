// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Hosting.Schema;
using Headless.Sql.SqlServer;
using Headless.Tabular.Storage;

namespace Headless.Tabular.Imports.SqlServer;

/// <summary>
/// SQL Server schema contribution for <c>Headless.Tabular</c>: generation sequence, <c>TabularImportRuns</c> table with
/// five <see cref="FencedRows" /> lease columns, binary key collations, and sweep / inspection indexes.
/// </summary>
internal static class SqlServerTabularSchemaContribution
{
    public const string StepVersion = "1";
    public const string RowResultsStepVersion = "2";
    public const string RetentionIndexStepVersion = "3";
    public const string SweepRetryAndOwnerCollationStepVersion = "4";
    public const string WorkflowCapabilitiesStepVersion = "5";
    private const string _KeyCollation = "Latin1_General_100_BIN2";

    public static SchemaContribution Create(RelationalTabularOptions options, TabularStorageOptions storageOptions)
    {
        var dialect = SqlServerDialect.Instance;
        var schema = storageOptions.Schema;
        var t = new TabularImportRunTable(dialect, schema);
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
        var tableName = $"{schema}.{t.TableName}";
        var rowResultsTableName = $"{schema}.{t.RowResultsTableName}";
        var sequenceName = $"{schema}.{t.SequenceName}";
        var ixCreated = $"IX_{t.TableName}_Tenant_CreatedAt";
        var ixSweep = $"IX_{t.TableName}_Sweep";
        var ixRetention = $"IX_{t.TableName}_Retention";
        var ixContentSha256 = $"IX_{t.TableName}_Tenant_Type_ContentSha256";
        var rowResultsPk = dialect.Name("PK_TabularImportRowResults");
        const string collation = _KeyCollation;

        string name(string pascal) => dialect.Quote(dialect.Name(pascal));

        var sql = $"""
            IF OBJECT_ID(N'{sequenceName}', N'SO') IS NULL
                CREATE SEQUENCE {t.Sequence} AS bigint START WITH 1 INCREMENT BY 1 NO CYCLE;

            IF OBJECT_ID(N'{tableName}', N'U') IS NULL
                CREATE TABLE {t.Table} (
                    {t.TenantId} nvarchar({TabularImportFieldLimits.TenantIdMaxLength}) COLLATE {collation} NOT NULL,
                    {t.ImportId} nvarchar({TabularImportFieldLimits.ImportIdMaxLength}) COLLATE {collation} NOT NULL,
                    {t.ImportType} nvarchar({TabularImportFieldLimits.ImportTypeMaxLength}) COLLATE {collation} NOT NULL,
                    {t.Format} smallint NOT NULL,
                    {t.BlobContainer} nvarchar({TabularImportFieldLimits.BlobContainerMaxLength}) NOT NULL,
                    {t.BlobPath} nvarchar({TabularImportFieldLimits.BlobPathMaxLength}) NOT NULL,
                    {t.FileName} nvarchar({TabularImportFieldLimits.FileNameMaxLength}) NOT NULL,
                    {t.ContentSha256} nvarchar({TabularImportFieldLimits.ContentSha256Length}) COLLATE {collation} NOT NULL,
                    {t.ByteLength} bigint NOT NULL,
                    {t.OwnerId} nvarchar({TabularImportFieldLimits.OwnerIdMaxLength}) NULL,
                    {t.CultureName} nvarchar({TabularImportFieldLimits.CultureNameMaxLength}) NOT NULL,
                    {t.OptionsJson} nvarchar(max) NULL,
                    {t.Status} smallint NOT NULL DEFAULT {staged},
                    {t.ConfirmMode} smallint NULL,
                    {t.TotalRows} int NOT NULL DEFAULT 0,
                    {t.LastCommittedRow} int NOT NULL DEFAULT 0,
                    {t.PreviewNewCount} int NOT NULL DEFAULT 0,
                    {t.PreviewUpdateCount} int NOT NULL DEFAULT 0,
                    {t.PreviewSkipCount} int NOT NULL DEFAULT 0,
                    {t.PreviewInvalidCount} int NOT NULL DEFAULT 0,
                    {t.PreviewErrorCount} int NOT NULL DEFAULT 0,
                    {t.CommittedNewCount} int NOT NULL DEFAULT 0,
                    {t.CommittedUpdateCount} int NOT NULL DEFAULT 0,
                    {t.CommittedSkipCount} int NOT NULL DEFAULT 0,
                    {t.CommittedInvalidCount} int NOT NULL DEFAULT 0,
                    {t.FailureCode} nvarchar({TabularImportFieldLimits.FailureCodeMaxLength}) NULL,
                    {t.FailureMessage} nvarchar({TabularImportFieldLimits.FailureMessageMaxLength}) NULL,
                    {t.CreatedAt} datetimeoffset(7) NOT NULL,
                    {t.UpdatedAt} datetimeoffset(7) NOT NULL,
                    {t.PreviewedAt} datetimeoffset(7) NULL,
                    {t.ConfirmedAt} datetimeoffset(7) NULL,
                    {t.CompletedAt} datetimeoffset(7) NULL,
                    {t.ExpiresAt} datetimeoffset(7) NOT NULL,
                    {t.BlobDeleted} bit NOT NULL DEFAULT 0,
                    {t.LeaseGeneration} bigint NOT NULL DEFAULT 0,
                    {t.LeaseState} smallint NOT NULL DEFAULT {idle},
                    {t.LeaseExpiresAt} datetimeoffset(7) NULL,
                    {t.LeaseHolder} nvarchar({FencingFieldLimits.HolderMaxLength}) NULL,
                    {t.LeaseTakeoverCount} int NOT NULL DEFAULT 0,
                    CONSTRAINT {name(
                "PK_TabularImportRuns"
            )} PRIMARY KEY CLUSTERED ({t.TenantId} ASC, {t.ImportId} ASC),
                    CONSTRAINT {name(
                "CK_TabularImportRuns_Status"
            )} CHECK ({t.Status} BETWEEN {staged} AND {cancelled}),
                    CONSTRAINT {name(
                "CK_TabularImportRuns_LeaseState"
            )} CHECK ({t.LeaseState} BETWEEN {idle} AND {revoked}),
                    CONSTRAINT {name("CK_TabularImportRuns_Lease")} CHECK (
                        {t.LeaseTakeoverCount} >= 0
                        AND (
                            ({t.LeaseState} = {idle} AND {t.LeaseGeneration} = 0)
                            OR ({t.LeaseState} = {active} AND {t.LeaseGeneration} > 0 AND {t.LeaseExpiresAt} IS NOT NULL)
                            OR ({t.LeaseState} > {active} AND {t.LeaseGeneration} > 0)
                        )
                    ),
                    CONSTRAINT {name("CK_TabularImportRuns_Counts")} CHECK (
                        {t.ByteLength} >= 0
                        AND {t.TotalRows} >= 0
                        AND {t.LastCommittedRow} >= 0
                    )
                );

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{tableName}') AND name = N'{ixCreated}')
                CREATE INDEX {dialect.Quote(
                ixCreated
            )} ON {t.Table} ({t.TenantId} ASC, {t.CreatedAt} DESC, {t.ImportId} DESC);

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{tableName}') AND name = N'{ixSweep}')
                CREATE INDEX {dialect.Quote(ixSweep)} ON {t.Table} ({t.Status} ASC, {t.ExpiresAt} ASC)
                WHERE {t.BlobDeleted} = 0;
            """;

        var rowResultsSql = $"""
            IF OBJECT_ID(N'{schema}.{t.RowResultsTableName}', N'U') IS NULL
                CREATE TABLE {t.RowResultsTable} (
                    {t.TenantId} nvarchar({TabularImportFieldLimits.TenantIdMaxLength}) COLLATE {collation} NOT NULL,
                    {t.ImportId} nvarchar({TabularImportFieldLimits.ImportIdMaxLength}) COLLATE {collation} NOT NULL,
                    {t.RowNumber} int NOT NULL,
                    {t.Outcome} smallint NOT NULL,
                    {t.Code} nvarchar({TabularImportFieldLimits.RowResultCodeMaxLength}) NULL,
                    CONSTRAINT {name(
                "PK_TabularImportRowResults"
            )} PRIMARY KEY ({t.TenantId}, {t.ImportId}, {t.RowNumber}),
                    CONSTRAINT {name("FK_TabularImportRowResults_Run")} FOREIGN KEY ({t.TenantId}, {t.ImportId})
                        REFERENCES {t.Table} ({t.TenantId}, {t.ImportId}) ON DELETE CASCADE,
                    CONSTRAINT {name("CK_TabularImportRowResults_Outcome")} CHECK ({t.Outcome} IN ({skip}, {invalid}))
                );
            """;

        var retentionIndexSql = $"""
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{tableName}') AND name = N'{ixRetention}')
                CREATE INDEX {dialect.Quote(
                ixRetention
            )} ON {t.Table} ({t.UpdatedAt} ASC, {t.TenantId} ASC, {t.ImportId} ASC)
                INCLUDE ({t.BlobContainer}, {t.BlobPath}, {t.BlobDeleted})
                WHERE {t.Status} IN ({completed}, {failed}, {expired}, {cancelled}) AND {t.LeaseState} <> {active};
            """;

        var sweepRetryAndOwnerCollationSql = $"""
            IF EXISTS (
                SELECT 1
                FROM sys.columns
                WHERE object_id = OBJECT_ID(N'{tableName}')
                  AND name = N'{dialect.Name("OwnerId")}'
                  AND ISNULL(collation_name, N'') <> N'{collation}'
            )
                ALTER TABLE {t.Table} ALTER COLUMN {t.OwnerId} nvarchar({TabularImportFieldLimits.OwnerIdMaxLength}) COLLATE {collation} NULL;

            IF COL_LENGTH(N'{tableName}', N'{dialect.Name("BlobDeleteAttempts")}') IS NULL
                ALTER TABLE {t.Table} ADD {t.BlobDeleteAttempts} int NOT NULL
                    CONSTRAINT {name("DF_TabularImportRuns_BlobDeleteAttempts")} DEFAULT 0
                    CONSTRAINT {name("CK_TabularImportRuns_BlobDeleteAttempts")} CHECK ({t.BlobDeleteAttempts} >= 0);
            """;

        var workflowCapabilitiesSql = $"""
            IF COL_LENGTH(N'{tableName}', N'{dialect.Name("ConfirmedBy")}') IS NULL
                ALTER TABLE {t.Table} ADD {t.ConfirmedBy} nvarchar({TabularImportFieldLimits.ConfirmedByMaxLength}) COLLATE {collation} NULL;

            IF COL_LENGTH(N'{tableName}', N'{dialect.Name("MetadataJson")}') IS NULL
                ALTER TABLE {t.Table} ADD {t.MetadataJson} nvarchar(max) NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{tableName}') AND name = N'{ixContentSha256}')
                CREATE INDEX {dialect.Quote(ixContentSha256)}
                    ON {t.Table} ({t.TenantId} ASC, {t.ImportType} ASC, {t.ContentSha256} ASC, {t.CreatedAt} DESC, {t.ImportId} DESC);

            IF COL_LENGTH(N'{rowResultsTableName}', N'{dialect.Name("IssueIndex")}') IS NULL
                ALTER TABLE {t.RowResultsTable} ADD {t.IssueIndex} int NOT NULL
                    CONSTRAINT {name("DF_TabularImportRowResults_IssueIndex")} DEFAULT 0
                    CONSTRAINT {name("CK_TabularImportRowResults_IssueIndex")} CHECK ({t.IssueIndex} >= 0);

            IF COL_LENGTH(N'{rowResultsTableName}', N'{dialect.Name("ColumnName")}') IS NULL
                ALTER TABLE {t.RowResultsTable} ADD {t.ColumnName} nvarchar({TabularImportFieldLimits.RowResultColumnMaxLength}) NULL;

            IF COL_LENGTH(N'{rowResultsTableName}', N'{dialect.Name("IsPreview")}') IS NULL
                ALTER TABLE {t.RowResultsTable} ADD {t.IsPreview} bit NOT NULL
                    CONSTRAINT {name("DF_TabularImportRowResults_IsPreview")} DEFAULT 0;

            IF EXISTS (
                SELECT 1
                FROM sys.key_constraints kc
                WHERE kc.parent_object_id = OBJECT_ID(N'{rowResultsTableName}')
                  AND kc.name = N'{rowResultsPk}'
                  AND (
                      SELECT COUNT(*)
                      FROM sys.index_columns ic
                      WHERE ic.object_id = kc.parent_object_id
                        AND ic.index_id = kc.unique_index_id
                  ) < 4
            )
            BEGIN
                ALTER TABLE {t.RowResultsTable} DROP CONSTRAINT {dialect.Quote(rowResultsPk)};
                ALTER TABLE {t.RowResultsTable} ADD CONSTRAINT {dialect.Quote(rowResultsPk)}
                    PRIMARY KEY ({t.TenantId}, {t.ImportId}, {t.RowNumber}, {t.IssueIndex});
            END;
            """;

        return new SchemaContribution(
            feature: "Tabular",
            dialect: SqlServerSchemaDialect.Instance,
            createConnection: () => dialect.CreateConnection(options.ConnectionString),
            schema: schema,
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
                    "Apply binary collation to OwnerId and add BlobDeleteAttempts for non-starving sweep retries.",
                    sweepRetryAndOwnerCollationSql
                ),
                new SchemaStep(
                    WorkflowCapabilitiesStepVersion,
                    "Add ConfirmedBy, MetadataJson, ContentSha256 index, and multi-issue/column/preview row result columns.",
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
