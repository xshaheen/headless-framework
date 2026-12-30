// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Fencing;
using Headless.Sql;

namespace Headless.Tabular.Storage;

/// <summary>
/// Dialect-named table, sequence, and column identifiers for <c>tabular_import_runs</c> / <c>TabularImportRuns</c>,
/// and its <c>tabular_import_row_results</c> / <c>TabularImportRowResults</c> child table, carrying the five <see cref="FencedRowTable{TKey}" /> lease columns alongside checkpoint and progress columns.
/// </summary>
internal sealed class TabularImportRunTable
{
    public TabularImportRunTable(ISqlDialect dialect, string schema)
    {
        Schema = schema;
        TableName = dialect.Name("TabularImportRuns");
        SequenceName = dialect.Name("TabularImportRunGenerations");
        Table = dialect.Qualify(schema, TableName);
        Sequence = dialect.Qualify(schema, SequenceName);
        RowResultsTableName = dialect.Name("TabularImportRowResults");
        RowResultsTable = dialect.Qualify(schema, RowResultsTableName);

        string col(string pascal) => dialect.Quote(dialect.Name(pascal));

        LeaseColumns = new FencedRowColumns
        {
            Generation = dialect.Name("LeaseGeneration"),
            State = dialect.Name("LeaseState"),
            ExpiresAt = dialect.Name("LeaseExpiresAt"),
            Holder = dialect.Name("LeaseHolder"),
            TakeoverCount = dialect.Name("LeaseTakeoverCount"),
        };

        TenantId = col("TenantId");
        ImportId = col("ImportId");
        ImportType = col("ImportType");
        Format = col("Format");
        BlobContainer = col("BlobContainer");
        BlobPath = col("BlobPath");
        FileName = col("FileName");
        ContentSha256 = col("ContentSha256");
        ByteLength = col("ByteLength");
        OwnerId = col("OwnerId");
        ConfirmedBy = col("ConfirmedBy");
        MetadataJson = col("MetadataJson");
        CultureName = col("CultureName");
        OptionsJson = col("OptionsJson");
        Status = col("Status");
        ConfirmMode = col("ConfirmMode");
        TotalRows = col("TotalRows");
        LastCommittedRow = col("LastCommittedRow");
        PreviewNewCount = col("PreviewNewCount");
        PreviewUpdateCount = col("PreviewUpdateCount");
        PreviewSkipCount = col("PreviewSkipCount");
        PreviewInvalidCount = col("PreviewInvalidCount");
        PreviewErrorCount = col("PreviewErrorCount");
        CommittedNewCount = col("CommittedNewCount");
        CommittedUpdateCount = col("CommittedUpdateCount");
        CommittedSkipCount = col("CommittedSkipCount");
        CommittedInvalidCount = col("CommittedInvalidCount");
        FailureCode = col("FailureCode");
        FailureMessage = col("FailureMessage");
        CreatedAt = col("CreatedAt");
        UpdatedAt = col("UpdatedAt");
        PreviewedAt = col("PreviewedAt");
        ConfirmedAt = col("ConfirmedAt");
        CompletedAt = col("CompletedAt");
        ExpiresAt = col("ExpiresAt");
        BlobDeleted = col("BlobDeleted");
        BlobDeleteAttempts = col("BlobDeleteAttempts");
        RowNumber = col("RowNumber");
        IssueIndex = col("IssueIndex");
        Outcome = col("Outcome");
        ColumnName = col("ColumnName");
        Code = col("Code");
        IsPreview = col("IsPreview");

        LeaseGeneration = dialect.Quote(LeaseColumns.Generation);
        LeaseState = dialect.Quote(LeaseColumns.State);
        LeaseExpiresAt = dialect.Quote(LeaseColumns.ExpiresAt);
        LeaseHolder = dialect.Quote(LeaseColumns.Holder);
        LeaseTakeoverCount = dialect.Quote(LeaseColumns.TakeoverCount);

        KeyColumns = [new(TenantId, "TenantId"), new(ImportId, "ImportId")];
        LeaseKey = FencedRowKey<TabularImportRunKey>.Composite(
            [
                new(
                    dialect.Name("TenantId"),
                    SqlColumnType.KeyText(TabularImportFieldLimits.TenantIdMaxLength),
                    static key => key.TenantId
                ),
                new(
                    dialect.Name("ImportId"),
                    SqlColumnType.KeyText(TabularImportFieldLimits.ImportIdMaxLength),
                    static key => key.ImportId
                ),
            ],
            static (reader, ordinal) => new(reader.GetString(ordinal), reader.GetString(ordinal + 1))
        );
    }

    public string Schema { get; }
    public string TableName { get; }
    public string SequenceName { get; }
    public string Table { get; }
    public string Sequence { get; }
    public string RowResultsTableName { get; }
    public string RowResultsTable { get; }

    public string TenantId { get; }
    public string ImportId { get; }
    public string ImportType { get; }
    public string Format { get; }
    public string BlobContainer { get; }
    public string BlobPath { get; }
    public string FileName { get; }
    public string ContentSha256 { get; }
    public string ByteLength { get; }
    public string OwnerId { get; }
    public string ConfirmedBy { get; }
    public string MetadataJson { get; }
    public string CultureName { get; }
    public string OptionsJson { get; }
    public string Status { get; }
    public string ConfirmMode { get; }
    public string TotalRows { get; }
    public string LastCommittedRow { get; }
    public string PreviewNewCount { get; }
    public string PreviewUpdateCount { get; }
    public string PreviewSkipCount { get; }
    public string PreviewInvalidCount { get; }
    public string PreviewErrorCount { get; }
    public string CommittedNewCount { get; }
    public string CommittedUpdateCount { get; }
    public string CommittedSkipCount { get; }
    public string CommittedInvalidCount { get; }
    public string FailureCode { get; }
    public string FailureMessage { get; }
    public string CreatedAt { get; }
    public string UpdatedAt { get; }
    public string PreviewedAt { get; }
    public string ConfirmedAt { get; }
    public string CompletedAt { get; }
    public string ExpiresAt { get; }
    public string BlobDeleted { get; }
    public string BlobDeleteAttempts { get; }

    public string RowNumber { get; }
    public string IssueIndex { get; }
    public string Outcome { get; }
    public string ColumnName { get; }
    public string Code { get; }
    public string IsPreview { get; }

    public string LeaseGeneration { get; }
    public string LeaseState { get; }
    public string LeaseExpiresAt { get; }
    public string LeaseHolder { get; }
    public string LeaseTakeoverCount { get; }

    public FencedRowColumns LeaseColumns { get; }
    public FencedRowKey<TabularImportRunKey> LeaseKey { get; }
    public IReadOnlyList<SqlKeyColumn> KeyColumns { get; }

    public FencedRowTable<TabularImportRunKey> CreateLeaseTable(ISqlDialect dialect, int commandTimeoutSeconds) =>
        FencedRowTable<TabularImportRunKey>.Create(
            dialect,
            Schema,
            TableName,
            LeaseKey,
            LeaseColumns,
            SequenceName,
            commandTimeoutSeconds: commandTimeoutSeconds
        );

    public static string LeaseStateLiteral(RowLeaseState state) =>
        ((short)state).ToString(CultureInfo.InvariantCulture);

    public static string OutcomeLiteral(TabularRowOutcome outcome) =>
        ((short)outcome).ToString(CultureInfo.InvariantCulture);

    public static string StatusLiteral(TabularImportStatus status) =>
        ((short)status).ToString(CultureInfo.InvariantCulture);
}
