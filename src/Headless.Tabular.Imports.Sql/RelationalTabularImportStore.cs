// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.ObjectModel;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Headless.Blobs;
using Headless.Checks;
using Headless.Fencing;
using Headless.Sql;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;

namespace Headless.Tabular.Storage;

/// <summary>
/// Shared relational ledger store written once over <see cref="ISqlDialect" /> and <see cref="FencedRows" /> for
/// PostgreSQL and SQL Server. All expiry, lease, and status transitions compare against the database clock inside
/// atomic locked/fenced statements.
/// </summary>
#pragma warning disable CA2100 // SQL text is rendered from validated dialect identifiers and literals; all user values are bound as parameters.
internal sealed class RelationalTabularImportStore : ITabularImportStore
{
    private const string _EnlistOperation = "tabular import checkpoint";
    private const int _SelectColumnCount = 36;

    // Five parameters per row plus the shared key stay under SQL Server's 2,100-parameter limit (400 * 5 + 2 = 2,002).
    private const int _MaxRowResultsPerCommand = 400;

    // Keeps each child-table delete safely below SQL Server's ~5,000-row lock escalation threshold.
    private const int _MaxRetentionChildRowsPerDelete = 4_000;

    private static readonly IReadOnlyList<SqlColumnType> _RunKeyTypes =
    [
        SqlColumnType.KeyText(TabularImportFieldLimits.TenantIdMaxLength),
        SqlColumnType.KeyText(TabularImportFieldLimits.ImportIdMaxLength),
    ];

    private readonly RelationalTabularStorage _storage;
    private readonly IUnitOfWorkFactory _unitOfWorkFactory;
    private readonly ISqlDialect _dialect;
    private readonly TabularImportRunTable _t;
    private readonly FencedRowTable<TabularImportRunKey> _leases;
    private readonly string _selectColumns;
    private readonly string _insertSql;
    private readonly string _deleteStagedRunSql;
    private readonly string _lockSql;
    private readonly string _getSql;
    private readonly string _recordPreviewSql;
    private readonly string _beginConfirmSql;
    private readonly string _cancelSql;
    private readonly string _markBlobDeletedSql;
    private readonly string _markBlobsDeletedSql;
    private readonly string _recordBlobDeleteFailureSql;
    private readonly string _recordBlobDeleteFailuresSql;
    private readonly string _expireDueSql;
    private readonly string _expireStalledConfirmSql;
    private readonly string _selectUnclaimedBlobsSql;
    private readonly string _selectUnclaimedBlobsWithCompletedSql;
    private readonly string _selectUnclaimedBlobsWithStalledSql;
    private readonly string _selectUnclaimedBlobsWithCompletedAndStalledSql;
    private readonly string _deleteRunRowResultsBatchSql;
    private readonly string _deletePreviewRowResultsUpToSql;
    private readonly string _deleteAllPreviewRowResultsSql;

    internal string FindRetentionCandidatesSql { get; }

    internal string FindRetentionCandidatesAfterCursorSql { get; }

    internal string LockPurgeableRunsSql { get; }

    internal string DeleteRowResultsBatchSql { get; }

    internal string DeleteLockedRunsSql { get; }

    public RelationalTabularImportStore(RelationalTabularStorage storage, IUnitOfWorkFactory unitOfWorkFactory)
    {
        _storage = storage;
        _unitOfWorkFactory = unitOfWorkFactory;
        _dialect = storage.Dialect;
        _t = storage.Table;
        _leases = storage.Table.CreateLeaseTable(storage.Dialect, storage.CommandTimeoutSeconds);

        var t = _t;
        const string now = SqlDialectTokens.Now;
        var staged = TabularImportRunTable.StatusLiteral(TabularImportStatus.Staged);
        var previewed = TabularImportRunTable.StatusLiteral(TabularImportStatus.Previewed);
        var confirming = TabularImportRunTable.StatusLiteral(TabularImportStatus.Confirming);
        var completed = TabularImportRunTable.StatusLiteral(TabularImportStatus.Completed);
        var failed = TabularImportRunTable.StatusLiteral(TabularImportStatus.Failed);
        var expired = TabularImportRunTable.StatusLiteral(TabularImportStatus.Expired);
        var cancelled = TabularImportRunTable.StatusLiteral(TabularImportStatus.Cancelled);
        var activeLease = TabularImportRunTable.LeaseStateLiteral(RowLeaseState.Active);
        var abandonedLease = TabularImportRunTable.LeaseStateLiteral(RowLeaseState.Abandoned);
        var boolTrue = _dialect.BooleanLiteral(value: true);
        var boolFalse = _dialect.BooleanLiteral(value: false);

        string[] allCols =
        [
            t.TenantId,
            t.ImportId,
            t.ImportType,
            t.Format,
            t.BlobContainer,
            t.BlobPath,
            t.FileName,
            t.ContentSha256,
            t.ByteLength,
            t.OwnerId,
            t.CultureName,
            t.OptionsJson,
            t.Status,
            t.ConfirmMode,
            t.TotalRows,
            t.LastCommittedRow,
            t.PreviewNewCount,
            t.PreviewUpdateCount,
            t.PreviewSkipCount,
            t.PreviewInvalidCount,
            t.PreviewErrorCount,
            t.CommittedNewCount,
            t.CommittedUpdateCount,
            t.CommittedSkipCount,
            t.CommittedInvalidCount,
            t.FailureCode,
            t.FailureMessage,
            t.CreatedAt,
            t.UpdatedAt,
            t.PreviewedAt,
            t.ConfirmedAt,
            t.CompletedAt,
            t.ExpiresAt,
            t.BlobDeleted,
            t.ConfirmedBy,
            t.MetadataJson,
        ];

        _selectColumns = string.Join(", ", allCols);

        _insertSql = _dialect.Render(
            new SqlInsert(
                t.Table,
                [
                    t.TenantId,
                    t.ImportId,
                    t.ImportType,
                    t.Format,
                    t.BlobContainer,
                    t.BlobPath,
                    t.FileName,
                    t.ContentSha256,
                    t.ByteLength,
                    t.OwnerId,
                    t.CultureName,
                    t.OptionsJson,
                    t.Status,
                    t.CreatedAt,
                    t.UpdatedAt,
                    t.ExpiresAt,
                    t.BlobDeleted,
                ],
                [
                    "@TenantId",
                    "@ImportId",
                    "@ImportType",
                    "@Format",
                    "@BlobContainer",
                    "@BlobPath",
                    "@FileName",
                    "@ContentSha256",
                    "@ByteLength",
                    "@OwnerId",
                    "@CultureName",
                    "@OptionsJson",
                    staged,
                    now,
                    now,
                    _dialect.ShiftByDuration(now, "PreviewTtl"),
                    boolFalse,
                ],
                allCols
            )
        );

        _deleteStagedRunSql =
            $"DELETE FROM {t.Table} WHERE {t.TenantId} = @TenantId AND {t.ImportId} = @ImportId AND {t.BlobContainer} = @BlobContainer AND {t.BlobPath} = @BlobPath AND {t.Status} IN ({staged}, {cancelled}, {expired});";

        _lockSql =
            _dialect.Render(new SqlLockedRead(t.Table, t.KeyColumns, allCols))
            + _dialect.Render(new SqlClockedStatement($"SELECT {now};"));

        _getSql = _dialect.Render(
            new SqlClockedStatement(
                $"SELECT {_selectColumns}, {now} FROM {t.Table} WHERE {t.TenantId} = @TenantId AND {t.ImportId} = @ImportId;"
            )
            {
                ReadsOneRow = true,
            }
        );

        _recordPreviewSql = _dialect.Render(
            new SqlClockedStatement(
                $"""
                UPDATE {t.Table}
                SET {t.Status} = {previewed},
                    {t.TotalRows} = @TotalRows,
                    {t.PreviewNewCount} = @PreviewNewCount,
                    {t.PreviewUpdateCount} = @PreviewUpdateCount,
                    {t.PreviewSkipCount} = @PreviewSkipCount,
                    {t.PreviewInvalidCount} = @PreviewInvalidCount,
                    {t.PreviewErrorCount} = @PreviewErrorCount,
                    {t.PreviewedAt} = {now},
                    {t.UpdatedAt} = {now}
                WHERE {t.TenantId} = @TenantId
                  AND {t.ImportId} = @ImportId
                  AND {t.Status} IN ({staged}, {previewed})
                  AND {t.ExpiresAt} > {now};
                """
            )
        );

        _beginConfirmSql = _dialect.Render(
            new SqlClockedStatement(
                $"""
                UPDATE {t.Table}
                SET {t.Status} = {confirming},
                    {t.ConfirmMode} = @ConfirmMode,
                    {t.ConfirmedBy} = @ConfirmedBy,
                    {t.MetadataJson} = @MetadataJson,
                    {t.ConfirmedAt} = {now},
                    {t.UpdatedAt} = {now}
                WHERE {t.TenantId} = @TenantId
                  AND {t.ImportId} = @ImportId
                  AND {t.Status} = {previewed}
                  AND {t.ExpiresAt} > {now};
                """
            )
        );

        _cancelSql = _dialect.Render(
            new SqlClockedStatement(
                $"""
                UPDATE {t.Table}
                SET {t.Status} = {cancelled},
                    {t.UpdatedAt} = {now}
                WHERE {t.TenantId} = @TenantId
                  AND {t.ImportId} = @ImportId
                  AND {t.Status} IN ({staged}, {previewed})
                  AND {t.ExpiresAt} > {now};
                """
            )
        );

        _markBlobDeletedSql = _dialect.Render(
            new SqlClockedStatement(
                $"""
                UPDATE {t.Table}
                SET {t.BlobDeleted} = {boolTrue},
                    {t.UpdatedAt} = CASE
                        WHEN {t.Status} IN ({completed}, {failed}, {expired}, {cancelled}) THEN {t.UpdatedAt}
                        ELSE {now}
                    END
                WHERE {t.TenantId} = @TenantId
                  AND {t.ImportId} = @ImportId;
                """
            )
        );

        _expireDueSql = _dialect.Render(
            new SqlClockedStatement(
                $"""
                UPDATE {t.Table}
                SET {t.Status} = {expired},
                    {t.UpdatedAt} = {now}
                WHERE {t.TenantId} = @TenantId
                  AND {t.ImportId} = @ImportId
                  AND {t.Status} IN ({staged}, {previewed})
                  AND {t.ExpiresAt} <= {now};
                """
            )
        );

        var stalledCutoff = _dialect.ShiftByDuration(now, "StalledTimeout", subtract: true);
        var stalledConfirmPredicate =
            $"({t.Status} = {confirming} AND (({t.LeaseState} = {activeLease} AND {t.LeaseExpiresAt} <= {stalledCutoff}) OR ({t.LeaseState} <> {activeLease} AND {t.UpdatedAt} <= {stalledCutoff})))";

        _expireStalledConfirmSql = _dialect.Render(
            new SqlClockedStatement(
                $"""
                UPDATE {t.Table}
                SET {t.Status} = {expired},
                    {t.LeaseState} = CASE WHEN {t.LeaseState} = {activeLease} THEN {abandonedLease} ELSE {t.LeaseState} END,
                    {t.LeaseTakeoverCount} = CASE WHEN {t.LeaseState} = {activeLease} THEN {t.LeaseTakeoverCount} + 1 ELSE {t.LeaseTakeoverCount} END,
                    {t.UpdatedAt} = {now}
                WHERE {t.TenantId} = @TenantId
                  AND {t.ImportId} = @ImportId
                  AND {stalledConfirmPredicate};
                """
            )
        );

        string[] sweepColumns = [t.TenantId, t.ImportId, t.BlobContainer, t.BlobPath, t.Status, t.BlobDeleted];
        string[] sweepOrderBy =
        [
            $"{t.BlobDeleteAttempts} ASC",
            $"{t.ExpiresAt} ASC",
            $"{t.TenantId} ASC",
            $"{t.ImportId} ASC",
        ];

        var baseSweepPredicate =
            $"({t.Status} IN ({staged}, {previewed}) AND {t.ExpiresAt} <= {now}) OR ({t.Status} IN ({expired}, {cancelled}, {failed}) AND {t.BlobDeleted} = {boolFalse})";
        var completedSweepPredicate =
            $"({t.Status} IN ({staged}, {previewed}) AND {t.ExpiresAt} <= {now}) OR ({t.Status} IN ({expired}, {cancelled}, {failed}, {completed}) AND {t.BlobDeleted} = {boolFalse})";

        _selectUnclaimedBlobsSql = _dialect.Render(
            new SqlLockBatch(t.Table, sweepColumns, baseSweepPredicate, sweepOrderBy, "BatchSize")
        );

        _selectUnclaimedBlobsWithCompletedSql = _dialect.Render(
            new SqlLockBatch(t.Table, sweepColumns, completedSweepPredicate, sweepOrderBy, "BatchSize")
        );

        _selectUnclaimedBlobsWithStalledSql = _dialect.Render(
            new SqlLockBatch(
                t.Table,
                sweepColumns,
                $"{baseSweepPredicate} OR {stalledConfirmPredicate}",
                sweepOrderBy,
                "BatchSize"
            )
        );

        _selectUnclaimedBlobsWithCompletedAndStalledSql = _dialect.Render(
            new SqlLockBatch(
                t.Table,
                sweepColumns,
                $"{completedSweepPredicate} OR {stalledConfirmPredicate}",
                sweepOrderBy,
                "BatchSize"
            )
        );

        var isSqlServer = string.Equals(_dialect.DisplayName, "SQL Server", StringComparison.OrdinalIgnoreCase);
        // Under SQL Server RCSI = OFF, READPAST + ROWLOCK + READCOMMITTED + FORCESEEK seeks the filtered retention
        // index without page-lock waits and allows snapshot reads under RCSI = ON without forcing shared locks.
        var retentionSeekTable = isSqlServer
            ? $"{t.Table} WITH (READPAST, ROWLOCK, READCOMMITTED, FORCESEEK)"
            : t.Table;
        var retentionCutoff = _dialect.ShiftByDuration(now, "Retention", subtract: true);
        var retentionFilter =
            $"{t.Status} IN ({completed}, {failed}, {expired}, {cancelled}) "
            + $"AND {t.LeaseState} <> {activeLease} "
            + $"AND {t.UpdatedAt} <= {retentionCutoff}";

        FindRetentionCandidatesSql = _dialect.Render(
            new SqlClockedStatement(
                $"""
                SELECT {t.TenantId}, {t.ImportId}, {t.BlobContainer}, {t.BlobPath}, {t.BlobDeleted}, {t.UpdatedAt}
                FROM {retentionSeekTable}
                WHERE {retentionFilter}
                ORDER BY {t.UpdatedAt} ASC, {t.TenantId} ASC, {t.ImportId} ASC
                {_dialect.Limit("BatchSize")};
                """
            )
        );

        FindRetentionCandidatesAfterCursorSql = _dialect.Render(
            new SqlClockedStatement(
                $"""
                SELECT {t.TenantId}, {t.ImportId}, {t.BlobContainer}, {t.BlobPath}, {t.BlobDeleted}, {t.UpdatedAt}
                FROM {retentionSeekTable}
                WHERE {retentionFilter}
                  AND {t.UpdatedAt} >= @AfterUpdatedAt
                  AND (
                      {t.UpdatedAt} > @AfterUpdatedAt
                      OR ({t.UpdatedAt} = @AfterUpdatedAt AND {t.TenantId} > @AfterTenantId)
                      OR ({t.UpdatedAt} = @AfterUpdatedAt AND {t.TenantId} = @AfterTenantId AND {t.ImportId} > @AfterImportId)
                  )
                ORDER BY {t.UpdatedAt} ASC, {t.TenantId} ASC, {t.ImportId} ASC
                {_dialect.Limit("BatchSize")};
                """
            )
        );

        var keysInTuples = _dialect.InTuples([t.TenantId, t.ImportId], "Keys", _RunKeyTypes);

        _markBlobsDeletedSql = _dialect.Render(
            new SqlClockedStatement(
                isSqlServer
                    ? $"UPDATE run SET {t.BlobDeleted} = {boolTrue}, {t.UpdatedAt} = CASE WHEN {t.Status} IN ({completed}, {failed}, {expired}, {cancelled}) THEN {t.UpdatedAt} ELSE {now} END FROM {t.Table} AS run WITH (FORCESEEK) WHERE {keysInTuples};"
                    : $"UPDATE {t.Table} SET {t.BlobDeleted} = {boolTrue}, {t.UpdatedAt} = CASE WHEN {t.Status} IN ({completed}, {failed}, {expired}, {cancelled}) THEN {t.UpdatedAt} ELSE {now} END WHERE {keysInTuples};"
            )
        );

        var nextDeleteAttempts =
            $"CASE WHEN {t.BlobDeleteAttempts} < 2147483647 THEN {t.BlobDeleteAttempts} + 1 ELSE {t.BlobDeleteAttempts} END";

        _recordBlobDeleteFailureSql =
            $"UPDATE {t.Table} SET {t.BlobDeleteAttempts} = {nextDeleteAttempts} WHERE {t.TenantId} = @TenantId AND {t.ImportId} = @ImportId AND {t.BlobDeleted} = {boolFalse};";

        _recordBlobDeleteFailuresSql = isSqlServer
            ? $"UPDATE run SET {t.BlobDeleteAttempts} = {nextDeleteAttempts} FROM {t.Table} AS run WITH (FORCESEEK) WHERE {keysInTuples} AND {t.BlobDeleted} = {boolFalse};"
            : $"UPDATE {t.Table} SET {t.BlobDeleteAttempts} = {nextDeleteAttempts} WHERE {keysInTuples} AND {t.BlobDeleted} = {boolFalse};";

        LockPurgeableRunsSql = _dialect.Render(
            new SqlLockBatch(
                t.Table,
                [t.TenantId, t.ImportId],
                $"{retentionFilter} AND {t.BlobDeleted} = {boolTrue} AND {keysInTuples}",
                [t.TenantId, t.ImportId],
                "BatchSize"
            )
            {
                Seek = true,
            }
        );

        string[] rowResultPkCols = [t.TenantId, t.ImportId, t.RowNumber, t.IssueIndex];

        DeleteRowResultsBatchSql = _dialect.Render(
            new SqlDeleteBatch(t.RowResultsTable, rowResultPkCols, keysInTuples, "ChildBatchSize") { Seek = true }
        );

        _deleteRunRowResultsBatchSql = _dialect.Render(
            new SqlDeleteBatch(
                t.RowResultsTable,
                rowResultPkCols,
                $"{t.TenantId} = @TenantId AND {t.ImportId} = @ImportId",
                "ChildBatchSize"
            )
            {
                Seek = true,
            }
        );

        _deletePreviewRowResultsUpToSql = _dialect.Render(
            new SqlDeleteBatch(
                t.RowResultsTable,
                rowResultPkCols,
                $"{t.TenantId} = @TenantId AND {t.ImportId} = @ImportId AND {t.IsPreview} = {boolTrue} AND {t.RowNumber} <= @LastRow",
                "ChildBatchSize"
            )
            {
                Seek = true,
            }
        );

        _deleteAllPreviewRowResultsSql = _dialect.Render(
            new SqlDeleteBatch(
                t.RowResultsTable,
                rowResultPkCols,
                $"{t.TenantId} = @TenantId AND {t.ImportId} = @ImportId AND {t.IsPreview} = {boolTrue}",
                "ChildBatchSize"
            )
            {
                Seek = true,
            }
        );

        // Guard parent deletion so a concurrent pass that exited Step 2 early (SKIP LOCKED / READPAST) never triggers
        // ON DELETE CASCADE over rows locked by another runner's Step 2 transaction.
        var noRemainingChildren = isSqlServer
            ? $"NOT EXISTS (SELECT 1 FROM {t.RowResultsTable} AS r WITH (FORCESEEK) WHERE r.{t.TenantId} = run.{t.TenantId} AND r.{t.ImportId} = run.{t.ImportId})"
            : $"NOT EXISTS (SELECT 1 FROM {t.RowResultsTable} AS r WHERE r.{t.TenantId} = run.{t.TenantId} AND r.{t.ImportId} = run.{t.ImportId})";

        DeleteLockedRunsSql = isSqlServer
            ? $"DELETE run FROM {t.Table} AS run WITH (FORCESEEK) WHERE {keysInTuples} AND {noRemainingChildren};"
            : $"DELETE FROM {t.Table} AS run WHERE {keysInTuples} AND {noRemainingChildren};";
    }

    public void ValidateEnlistment(IUnitOfWork unitOfWork)
    {
        var (connection, _) = _RequireLive(unitOfWork);

        RelationalEnlistment.RequireSameDatabase(
            unitOfWork,
            _storage,
            static storage => storage.CreateConnection(),
            connection,
            _storage.PackageName,
            _EnlistOperation
        );
    }

    public ValueTask<TabularImportRun> InsertStagedAsync(
        TabularImportStageInsert insert,
        CancellationToken cancellationToken = default
    )
    {
        var optionsJson = JsonSerializer.Serialize(insert.ReadOptions);

        return _RunAutonomousAsync(
            "tabular.stage",
            async (connection, transaction, ct) =>
            {
                await using var command = _Command(_insertSql, connection, transaction, insert.Key);
                _dialect.AddParameter(
                    command,
                    "ImportType",
                    SqlColumnType.KeyText(TabularImportFieldLimits.ImportTypeMaxLength),
                    insert.ImportType
                );
                _dialect.AddParameter(command, "Format", SqlColumnType.Int16, (short)insert.Format);
                _dialect.AddParameter(
                    command,
                    "BlobContainer",
                    SqlColumnType.Text(TabularImportFieldLimits.BlobContainerMaxLength),
                    insert.StagedBlob.Container
                );
                _dialect.AddParameter(
                    command,
                    "BlobPath",
                    SqlColumnType.Text(TabularImportFieldLimits.BlobPathMaxLength),
                    insert.StagedBlob.Path
                );
                _dialect.AddParameter(
                    command,
                    "FileName",
                    SqlColumnType.Text(TabularImportFieldLimits.FileNameMaxLength),
                    insert.FileName
                );
                _dialect.AddParameter(
                    command,
                    "ContentSha256",
                    SqlColumnType.KeyText(TabularImportFieldLimits.ContentSha256Length),
                    insert.ContentSha256
                );
                _dialect.AddParameter(command, "ByteLength", SqlColumnType.Int64, insert.ByteLength);
                _dialect.AddParameter(
                    command,
                    "OwnerId",
                    SqlColumnType.KeyText(TabularImportFieldLimits.OwnerIdMaxLength),
                    insert.OwnerId
                );
                _dialect.AddParameter(
                    command,
                    "CultureName",
                    SqlColumnType.Text(TabularImportFieldLimits.CultureNameMaxLength),
                    insert.CultureName
                );
                _dialect.AddParameter(command, "OptionsJson", SqlColumnType.Text(-1), optionsJson);
                _dialect.AddDuration(command, "PreviewTtl", insert.PreviewTtl);

                try
                {
                    await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        throw new InvalidOperationException("Failed to insert staged tabular import run.");
                    }

                    return _ReadStoredRun(reader).Run;
                }
                catch (DbException ex) when (RelationalFaults.IsUniqueViolation(ex))
                {
                    throw new TabularException(
                        TabularImportsErrors.TabularImportInvalidState(insert.Key.ImportId, "Duplicate"),
                        ex
                    );
                }
            },
            cancellationToken
        );
    }

    public ValueTask<bool> DeleteStagedRunAsync(
        TabularImportRunKey key,
        BlobLocation expectedBlob,
        CancellationToken cancellationToken = default
    )
    {
        return _RunAutonomousAsync(
            "tabular.delete-staged",
            async (connection, transaction, ct) =>
            {
                await using var command = _Command(_deleteStagedRunSql, connection, transaction, key);
                _dialect.AddParameter(
                    command,
                    "BlobContainer",
                    SqlColumnType.Text(TabularImportFieldLimits.BlobContainerMaxLength),
                    expectedBlob.Container
                );
                _dialect.AddParameter(
                    command,
                    "BlobPath",
                    SqlColumnType.Text(TabularImportFieldLimits.BlobPathMaxLength),
                    expectedBlob.Path
                );

                return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
            },
            cancellationToken
        );
    }

    public ValueTask<TabularImportStoredRun?> GetWithOptionsAsync(
        TabularImportRunKey key,
        CancellationToken cancellationToken = default
    )
    {
        return _RunReadOnlyAsync(
            "tabular.get",
            async (connection, ct) =>
            {
                await using var command = _Command(_getSql, connection, transaction: null, key);
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    return null;
                }

                var stored = _ReadStoredRun(reader);
                var dbNow = _ReadDateTimeOffset(reader, _SelectColumnCount);
                return stored with { StoreNow = dbNow };
            },
            cancellationToken
        );
    }

    public async ValueTask<TabularImportRun?> GetAsync(
        TabularImportRunKey key,
        CancellationToken cancellationToken = default
    )
    {
        var stored = await GetWithOptionsAsync(key, cancellationToken).ConfigureAwait(false);
        return stored?.Run;
    }

    public ValueTask<TabularImportPage> ListAsync(
        string tenantId,
        TabularImportQuery query,
        CancellationToken cancellationToken = default
    )
    {
        var pageSize = Math.Clamp(query.PageSize, 1, 200);
        var offset = Math.Max(0, query.Offset);

        return _RunReadOnlyAsync(
            "tabular.list",
            async (connection, ct) =>
            {
                var predicates = new List<string> { $"{_t.TenantId} = @TenantId" };
                if (!string.IsNullOrWhiteSpace(query.ImportType))
                {
                    predicates.Add($"{_t.ImportType} = @ImportType");
                }

                if (query.Status is not null)
                {
                    predicates.Add($"{_t.Status} = @Status");
                }

                if (!string.IsNullOrWhiteSpace(query.OwnerId))
                {
                    predicates.Add($"{_t.OwnerId} = @OwnerId");
                }

                if (!string.IsNullOrWhiteSpace(query.ContentSha256))
                {
                    predicates.Add($"{_t.ContentSha256} = @ContentSha256");
                }

                var sql = $"""
                    SELECT {_selectColumns}
                    FROM {_dialect.ReadWithoutWaiting(_t.Table)}
                    WHERE {string.Join(" AND ", predicates)}
                    ORDER BY {_t.CreatedAt} DESC, {_t.ImportId} DESC
                    {_dialect.Limit("LimitPlusOne", "OffsetRows")};
                    """;

                await using var command = _Command(sql, connection, transaction: null);
                _dialect.AddParameter(
                    command,
                    "TenantId",
                    SqlColumnType.KeyText(TabularImportFieldLimits.TenantIdMaxLength),
                    tenantId
                );
                if (!string.IsNullOrWhiteSpace(query.ImportType))
                {
                    _dialect.AddParameter(
                        command,
                        "ImportType",
                        SqlColumnType.KeyText(TabularImportFieldLimits.ImportTypeMaxLength),
                        query.ImportType
                    );
                }

                if (query.Status is { } status)
                {
                    _dialect.AddParameter(command, "Status", SqlColumnType.Int16, (short)status);
                }

                if (!string.IsNullOrWhiteSpace(query.OwnerId))
                {
                    _dialect.AddParameter(
                        command,
                        "OwnerId",
                        SqlColumnType.KeyText(TabularImportFieldLimits.OwnerIdMaxLength),
                        query.OwnerId
                    );
                }

                if (!string.IsNullOrWhiteSpace(query.ContentSha256))
                {
                    _dialect.AddParameter(
                        command,
                        "ContentSha256",
                        SqlColumnType.KeyText(TabularImportFieldLimits.ContentSha256Length),
                        query.ContentSha256
                    );
                }

                _dialect.AddParameter(command, "LimitPlusOne", SqlColumnType.Int32, pageSize + 1);
                _dialect.AddParameter(command, "OffsetRows", SqlColumnType.Int32, offset);

                var items = new List<TabularImportRun>(pageSize);
                var hasMore = false;

                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    if (items.Count == pageSize)
                    {
                        hasMore = true;
                        break;
                    }

                    items.Add(_ReadStoredRun(reader).Run);
                }

                return new TabularImportPage { Items = items, HasMore = hasMore };
            },
            cancellationToken
        );
    }

    public ValueTask<TabularImportRowResultPage> ListRowResultsAsync(
        TabularImportRunKey key,
        TabularImportRowResultQuery query,
        CancellationToken cancellationToken = default
    )
    {
        var pageSize = Math.Clamp(query.PageSize, 1, 1_000);
        var outcomeFilter = query.Outcome is null ? string.Empty : $" AND {_t.Outcome} = @Outcome";
        var cursorFilter = query.AfterIssueIndex is null
            ? $"{_t.RowNumber} > @AfterRow"
            : $"{_t.RowNumber} >= @AfterRow AND ({_t.RowNumber} > @AfterRow OR ({_t.RowNumber} = @AfterRow AND {_t.IssueIndex} > @AfterIssueIndex))";
        var sql = $"""
            SELECT {_t.RowNumber}, {_t.IssueIndex}, {_t.Outcome}, {_t.ColumnName}, {_t.Code}
            FROM {_dialect.ReadWithoutWaiting(_t.RowResultsTable)}
            WHERE {_t.TenantId} = @TenantId AND {_t.ImportId} = @ImportId AND {cursorFilter}{outcomeFilter}
            ORDER BY {_t.RowNumber}, {_t.IssueIndex}
            {_dialect.Limit("LimitPlusOne")};
            """;

        return _RunReadOnlyAsync(
            "tabular.row-results",
            async (connection, ct) =>
            {
                await using var command = _Command(sql, connection, transaction: null, key);
                _dialect.AddParameter(command, "AfterRow", SqlColumnType.Int32, query.AfterRowNumber);
                if (query.AfterIssueIndex is { } afterIssue)
                {
                    _dialect.AddParameter(command, "AfterIssueIndex", SqlColumnType.Int32, afterIssue);
                }

                _dialect.AddParameter(command, "LimitPlusOne", SqlColumnType.Int32, pageSize + 1);
                if (query.Outcome is { } outcome)
                {
                    _dialect.AddParameter(command, "Outcome", SqlColumnType.Int16, (short)outcome);
                }

                var items = new List<TabularImportRowResult>();
                var hasMore = false;

                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    if (items.Count == pageSize)
                    {
                        hasMore = true;
                        break;
                    }

                    items.Add(
                        new TabularImportRowResult
                        {
                            RowNumber = reader.GetInt32(0),
                            IssueIndex = reader.GetInt32(1),
                            Outcome = (TabularRowOutcome)reader.GetInt16(2),
                            Column = await reader.IsDBNullAsync(3, ct).ConfigureAwait(false)
                                ? null
                                : reader.GetString(3),
                            Code = await reader.IsDBNullAsync(4, ct).ConfigureAwait(false) ? null : reader.GetString(4),
                        }
                    );
                }

                return new TabularImportRowResultPage { Items = items, HasMore = hasMore };
            },
            cancellationToken
        );
    }

    public ValueTask<TabularImportStatusCounts> GetCountsAsync(
        string tenantId,
        string? importType,
        CancellationToken cancellationToken = default
    )
    {
        return _RunReadOnlyAsync(
            "tabular.counts",
            async (connection, ct) =>
            {
                var where = string.IsNullOrWhiteSpace(importType)
                    ? $"{_t.TenantId} = @TenantId"
                    : $"{_t.TenantId} = @TenantId AND {_t.ImportType} = @ImportType";

                var sql = $"""
                    SELECT {_t.Status}, COUNT(*)
                    FROM {_dialect.ReadWithoutWaiting(_t.Table)}
                    WHERE {where}
                    GROUP BY {_t.Status};
                    """;

                await using var command = _Command(sql, connection, transaction: null);
                _dialect.AddParameter(
                    command,
                    "TenantId",
                    SqlColumnType.KeyText(TabularImportFieldLimits.TenantIdMaxLength),
                    tenantId
                );
                if (!string.IsNullOrWhiteSpace(importType))
                {
                    _dialect.AddParameter(
                        command,
                        "ImportType",
                        SqlColumnType.KeyText(TabularImportFieldLimits.ImportTypeMaxLength),
                        importType
                    );
                }

                int staged = 0,
                    previewed = 0,
                    confirming = 0,
                    completed = 0,
                    failed = 0,
                    expired = 0,
                    cancelled = 0;

                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var status = (TabularImportStatus)reader.GetInt16(0);
                    var count = Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture);

                    switch (status)
                    {
                        case TabularImportStatus.Staged:
                            staged = count;
                            break;
                        case TabularImportStatus.Previewed:
                            previewed = count;
                            break;
                        case TabularImportStatus.Confirming:
                            confirming = count;
                            break;
                        case TabularImportStatus.Completed:
                            completed = count;
                            break;
                        case TabularImportStatus.Failed:
                            failed = count;
                            break;
                        case TabularImportStatus.Expired:
                            expired = count;
                            break;
                        case TabularImportStatus.Cancelled:
                            cancelled = count;
                            break;
                    }
                }

                return new TabularImportStatusCounts
                {
                    Staged = staged,
                    Previewed = previewed,
                    Confirming = confirming,
                    Completed = completed,
                    Failed = failed,
                    Expired = expired,
                    Cancelled = cancelled,
                };
            },
            cancellationToken
        );
    }

    public ValueTask<TabularImportRun> RecordPreviewAsync(
        TabularImportRunKey key,
        TabularImportPreviewUpdate update,
        CancellationToken cancellationToken = default
    )
    {
        return _RunAutonomousAsync(
            "tabular.preview",
            async (connection, transaction, ct) =>
            {
                var locked = await _LockAsync(connection, transaction, key, ct).ConfigureAwait(false)
                    ?? throw new TabularException(TabularImportsErrors.TabularImportNotFound());

                var (stored, dbNow) = locked;
                var run = stored.Run;

                if (run.Status == TabularImportStatus.Expired || run.ExpiresAt <= dbNow)
                {
                    throw new TabularException(TabularImportsErrors.TabularImportExpired(key.ImportId));
                }

                if (run.Status is not (TabularImportStatus.Staged or TabularImportStatus.Previewed))
                {
                    throw new TabularException(
                        TabularImportsErrors.TabularImportInvalidState(key.ImportId, run.Status.ToString())
                    );
                }

                await using (var cmd = _Command(_recordPreviewSql, connection, transaction, key))
                {
                    _dialect.AddParameter(command: cmd, "TotalRows", SqlColumnType.Int32, update.TotalRows);
                    _dialect.AddParameter(cmd, "PreviewNewCount", SqlColumnType.Int32, update.PreviewNewCount);
                    _dialect.AddParameter(cmd, "PreviewUpdateCount", SqlColumnType.Int32, update.PreviewUpdateCount);
                    _dialect.AddParameter(cmd, "PreviewSkipCount", SqlColumnType.Int32, update.PreviewSkipCount);
                    _dialect.AddParameter(cmd, "PreviewInvalidCount", SqlColumnType.Int32, update.PreviewInvalidCount);
                    _dialect.AddParameter(cmd, "PreviewErrorCount", SqlColumnType.Int32, update.PreviewErrorCount);
                    var affected = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    if (affected != 1)
                    {
                        throw new TabularException(TabularImportsErrors.TabularImportExpired(key.ImportId));
                    }
                }

                await _DeleteRowResultsInBatchesAsync(
                        connection,
                        transaction,
                        _deleteRunRowResultsBatchSql,
                        key,
                        lastRow: null,
                        ct
                    )
                    .ConfigureAwait(false);

                for (var offset = 0; offset < update.RowResults.Count; offset += _MaxRowResultsPerCommand)
                {
                    await using var insert = _RowResultsInsert(
                        connection,
                        transaction,
                        key,
                        update.RowResults,
                        offset,
                        isPreview: true
                    );
                    await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                var refreshed = await _LockAsync(connection, transaction, key, ct).ConfigureAwait(false);
                return refreshed!.Value.Stored.Run;
            },
            cancellationToken
        );
    }

    public ValueTask<TabularConfirmTransitionResult> TryBeginConfirmAsync(
        IUnitOfWork? unitOfWork,
        TabularImportRunKey key,
        string expectedContentSha256,
        TabularConfirmMode mode,
        bool allowInvalidRows,
        string? confirmedBy = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default
    )
    {
        if (unitOfWork is not null)
        {
            ValidateEnlistment(unitOfWork);
            var (connection, transaction) = _RequireLive(unitOfWork);
            return new ValueTask<TabularConfirmTransitionResult>(
                SqlCancellation.ObserveAsync(
                    _TryBeginConfirmCoreAsync(
                        connection,
                        transaction,
                        key,
                        expectedContentSha256,
                        mode,
                        allowInvalidRows,
                        confirmedBy,
                        metadata,
                        cancellationToken
                    ),
                    cancellationToken
                )
            );
        }

        return _RunAutonomousAsync(
            "tabular.confirm",
            (connection, transaction, ct) =>
                _TryBeginConfirmCoreAsync(
                    connection,
                    transaction,
                    key,
                    expectedContentSha256,
                    mode,
                    allowInvalidRows,
                    confirmedBy,
                    metadata,
                    ct
                ),
            cancellationToken
        );
    }

    private async Task<TabularConfirmTransitionResult> _TryBeginConfirmCoreAsync(
        DbConnection connection,
        DbTransaction transaction,
        TabularImportRunKey key,
        string expectedContentSha256,
        TabularConfirmMode mode,
        bool allowInvalidRows,
        string? confirmedBy,
        IReadOnlyDictionary<string, string>? metadata,
        CancellationToken cancellationToken
    )
    {
        var locked = await _LockAsync(connection, transaction, key, cancellationToken).ConfigureAwait(false)
            ?? throw new TabularException(TabularImportsErrors.TabularImportNotFound());

        var (stored, dbNow) = locked;
        var run = stored.Run;

        if (!string.Equals(run.ContentSha256, expectedContentSha256, StringComparison.Ordinal))
        {
            throw new TabularException(TabularImportsErrors.TabularImportHashMismatch());
        }

        if (run.Status is TabularImportStatus.Confirming or TabularImportStatus.Completed)
        {
            return new TabularConfirmTransitionResult(run, NewlyConfirmed: false);
        }

        if (
            run.Status == TabularImportStatus.Expired
            || (run.Status == TabularImportStatus.Previewed && run.ExpiresAt <= dbNow)
        )
        {
            throw new TabularException(TabularImportsErrors.TabularImportExpired(key.ImportId));
        }

        if (run.Status != TabularImportStatus.Previewed)
        {
            throw new TabularException(
                TabularImportsErrors.TabularImportInvalidState(key.ImportId, run.Status.ToString())
            );
        }

        if (!allowInvalidRows && run.Progress.PreviewInvalidCount > 0)
        {
            throw new TabularException(
                TabularImportsErrors.TabularImportHasInvalidRows(run.Progress.PreviewInvalidCount)
            );
        }

        var metadataJson = metadata is null ? null : JsonSerializer.Serialize(metadata);

        await using (var cmd = _Command(_beginConfirmSql, connection, transaction, key))
        {
            _dialect.AddParameter(cmd, "ConfirmMode", SqlColumnType.Int16, (short)mode);
            _dialect.AddParameter(
                cmd,
                "ConfirmedBy",
                SqlColumnType.KeyText(TabularImportFieldLimits.ConfirmedByMaxLength),
                confirmedBy
            );
            _dialect.AddParameter(cmd, "MetadataJson", SqlColumnType.Text(-1), metadataJson);
            var affected = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (affected != 1)
            {
                throw new TabularException(TabularImportsErrors.TabularImportExpired(key.ImportId));
            }
        }

        var refreshed = await _LockAsync(connection, transaction, key, cancellationToken).ConfigureAwait(false);
        return new TabularConfirmTransitionResult(refreshed!.Value.Stored.Run, NewlyConfirmed: true);
    }

    public ValueTask<TabularConfirmLeaseAcquisition> AcquireConfirmLeaseAsync(
        TabularImportRunKey key,
        string holder,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default
    )
    {
        return _RunAutonomousAsync(
            "tabular.acquire-lease",
            async (connection, transaction, ct) =>
            {
                var (stored, _) = await _LockAsync(connection, transaction, key, ct).ConfigureAwait(false)
                    ?? throw new TabularException(TabularImportsErrors.TabularImportNotFound());

                var run = stored.Run;

                if (
                    run.Status
                    is TabularImportStatus.Completed
                        or TabularImportStatus.Failed
                        or TabularImportStatus.Cancelled
                        or TabularImportStatus.Expired
                )
                {
                    return new TabularConfirmLeaseAcquisition(
                        TabularConfirmLeaseStatus.AlreadyTerminal,
                        stored,
                        LeaseGeneration: null,
                        LeaseExpiresAt: null
                    );
                }

                if (run.Status != TabularImportStatus.Confirming)
                {
                    throw new TabularException(
                        TabularImportsErrors.TabularImportInvalidState(key.ImportId, run.Status.ToString())
                    );
                }

                var grant = await FencedRows
                    .GrantAsync(
                        _leases,
                        connection,
                        transaction,
                        key,
                        leaseDuration,
                        new LeaseGrantOptions { Holder = holder, Takeover = LeaseTakeover.Allowed },
                        ct
                    )
                    .ConfigureAwait(false)
                    ?? throw new TabularException(TabularImportsErrors.TabularImportNotFound());

                if (grant.Status is LeaseGrantStatus.Granted or LeaseGrantStatus.Takeover)
                {
                    return new TabularConfirmLeaseAcquisition(
                        TabularConfirmLeaseStatus.Acquired,
                        stored,
                        grant.Row!.Generation,
                        grant.ExpiresAt
                    );
                }

                return new TabularConfirmLeaseAcquisition(
                    TabularConfirmLeaseStatus.Held,
                    stored,
                    LeaseGeneration: null,
                    LeaseExpiresAt: grant.ExpiresAt
                );
            },
            cancellationToken
        );
    }

    public async ValueTask ReleaseConfirmLeaseAsync(
        TabularImportRunKey key,
        long leaseGeneration,
        CancellationToken cancellationToken = default
    )
    {
        await _RunAutonomousAsync(
                "tabular.release-lease",
                async (connection, transaction, ct) =>
                {
                    var fencedRow = new FencedRow<TabularImportRunKey>(_leases.Name, key, leaseGeneration);
                    var write = new FencedRowWrite(Set: $"{_t.UpdatedAt} = {SqlDialectTokens.Now}");
                    _ = await FencedRows
                        .ReleaseAsync(_leases, connection, transaction, fencedRow, write, ct)
                        .ConfigureAwait(false);
                    return true;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async ValueTask RecordChunkCheckpointAsync(
        IUnitOfWork? unitOfWork,
        TabularImportCheckpoint checkpoint,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default
    )
    {
        var minRowNumber = TabularRequestResolver.ValidateCheckpointRowResults(checkpoint);

        if (unitOfWork is not null)
        {
            ValidateEnlistment(unitOfWork);
            var (connection, transaction) = _RequireLive(unitOfWork);
            await SqlCancellation
                .ObserveAsync(
                    _RecordChunkCheckpointCoreAsync(
                        connection,
                        transaction,
                        checkpoint,
                        minRowNumber,
                        leaseDuration,
                        cancellationToken
                    ),
                    cancellationToken
                )
                .ConfigureAwait(false);
            return;
        }

        await _RunAutonomousAsync(
                "tabular.checkpoint",
                async (connection, transaction, ct) =>
                {
                    await _RecordChunkCheckpointCoreAsync(
                            connection,
                            transaction,
                            checkpoint,
                            minRowNumber,
                            leaseDuration,
                            ct
                        )
                        .ConfigureAwait(false);
                    return true;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task _RecordChunkCheckpointCoreAsync(
        DbConnection connection,
        DbTransaction transaction,
        TabularImportCheckpoint checkpoint,
        int? minRowNumber,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken
    )
    {
        var key = new TabularImportRunKey(checkpoint.TenantId, checkpoint.ImportId);
        var fencedRow = new FencedRow<TabularImportRunKey>(_leases.Name, key, checkpoint.LeaseGeneration);
        var confirming = TabularImportRunTable.StatusLiteral(TabularImportStatus.Confirming);
        var minRequiredAdvance = minRowNumber ?? checkpoint.LastCommittedRow;

        var write = new FencedRowWrite(
            Set: $"""
            {_t.LastCommittedRow} = @LastRow,
            {_t.CommittedNewCount} = {_t.CommittedNewCount} + @DeltaNew,
            {_t.CommittedUpdateCount} = {_t.CommittedUpdateCount} + @DeltaUpdate,
            {_t.CommittedSkipCount} = {_t.CommittedSkipCount} + @DeltaSkip,
            {_t.CommittedInvalidCount} = {_t.CommittedInvalidCount} + @DeltaInvalid,
            {_t.UpdatedAt} = {SqlDialectTokens.Now}
            """,
            Bind: cmd =>
            {
                _dialect.AddParameter(cmd, "LastRow", SqlColumnType.Int32, checkpoint.LastCommittedRow);
                _dialect.AddParameter(cmd, "MinRow", SqlColumnType.Int32, minRequiredAdvance);
                _dialect.AddParameter(cmd, "DeltaNew", SqlColumnType.Int32, checkpoint.DeltaNewCount);
                _dialect.AddParameter(cmd, "DeltaUpdate", SqlColumnType.Int32, checkpoint.DeltaUpdateCount);
                _dialect.AddParameter(cmd, "DeltaSkip", SqlColumnType.Int32, checkpoint.DeltaSkipCount);
                _dialect.AddParameter(cmd, "DeltaInvalid", SqlColumnType.Int32, checkpoint.DeltaInvalidCount);
            },
            Condition: $"{_t.Status} = {confirming} AND {_t.LastCommittedRow} < @MinRow"
        );

        var result = await FencedRows
            .WriteAndRenewAsync(
                _leases,
                connection,
                transaction,
                fencedRow,
                write,
                leaseDuration,
                static (reader, _) => ValueTask.FromResult(reader.GetInt64(1)),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!result.IsAccepted)
        {
            throw new TabularException(TabularImportsErrors.TabularImportLeaseConflict(checkpoint.ImportId));
        }

        // The accepted checkpoint write holds the run row's lock, so replace preview row results in this chunk's range
        // and insert the authoritative committed results atomically.
        await _DeleteRowResultsInBatchesAsync(
                connection,
                transaction,
                _deletePreviewRowResultsUpToSql,
                key,
                checkpoint.LastCommittedRow,
                cancellationToken
            )
            .ConfigureAwait(false);

        for (var offset = 0; offset < checkpoint.RowResults.Count; offset += _MaxRowResultsPerCommand)
        {
            await using var insert = _RowResultsInsert(
                connection,
                transaction,
                key,
                checkpoint.RowResults,
                offset,
                isPreview: false
            );
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task _DeleteRowResultsInBatchesAsync(
        DbConnection connection,
        DbTransaction transaction,
        string deleteSql,
        TabularImportRunKey key,
        int? lastRow,
        CancellationToken cancellationToken
    )
    {
        while (true)
        {
            await using var deleteCmd = _Command(deleteSql, connection, transaction, key);
            _dialect.AddParameter(deleteCmd, "ChildBatchSize", SqlColumnType.Int32, _MaxRetentionChildRowsPerDelete);
            if (lastRow is { } maxRow)
            {
                _dialect.AddParameter(deleteCmd, "LastRow", SqlColumnType.Int32, maxRow);
            }

            var deleted = await deleteCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (deleted < _MaxRetentionChildRowsPerDelete)
            {
                break;
            }
        }
    }

    private DbCommand _RowResultsInsert(
        DbConnection connection,
        DbTransaction transaction,
        TabularImportRunKey key,
        IReadOnlyList<TabularImportRowResult> results,
        int offset,
        bool isPreview
    )
    {
        var count = Math.Min(_MaxRowResultsPerCommand, results.Count - offset);
        var isPreviewLiteral = _dialect.BooleanLiteral(isPreview);
        var sql = new StringBuilder(
            $"INSERT INTO {_t.RowResultsTable} ({_t.TenantId}, {_t.ImportId}, {_t.RowNumber}, {_t.IssueIndex}, {_t.Outcome}, {_t.ColumnName}, {_t.Code}, {_t.IsPreview}) VALUES "
        );

        for (var i = 0; i < count; i++)
        {
            sql.Append(
                CultureInfo.InvariantCulture,
                $"{(i == 0 ? "" : ", ")}(@TenantId, @ImportId, @Row{i}, @Issue{i}, @Outcome{i}, @Column{i}, @Code{i}, {isPreviewLiteral})"
            );
        }

        var command = _Command(sql.Append(';').ToString(), connection, transaction, key);

        for (var i = 0; i < count; i++)
        {
            var result = results[offset + i];
            var suffix = i.ToString(CultureInfo.InvariantCulture);
            _dialect.AddParameter(command, "Row" + suffix, SqlColumnType.Int32, result.RowNumber);
            _dialect.AddParameter(command, "Issue" + suffix, SqlColumnType.Int32, result.IssueIndex);
            _dialect.AddParameter(command, "Outcome" + suffix, SqlColumnType.Int16, (short)result.Outcome);
            _dialect.AddParameter(
                command,
                "Column" + suffix,
                SqlColumnType.Text(TabularImportFieldLimits.RowResultColumnMaxLength),
                result.Column
            );
            _dialect.AddParameter(
                command,
                "Code" + suffix,
                SqlColumnType.Text(TabularImportFieldLimits.RowResultCodeMaxLength),
                result.Code
            );
        }

        return command;
    }

    public ValueTask<TabularImportRun> CompleteConfirmAsync(
        TabularImportRunKey key,
        long leaseGeneration,
        Func<IUnitOfWork, TabularImportRun, CancellationToken, ValueTask>? onCompleting = null,
        CancellationToken cancellationToken = default
    )
    {
        if (onCompleting is null)
        {
            return _RunAutonomousAsync(
                "tabular.complete",
                (connection, transaction, ct) =>
                    _CompleteConfirmCoreAsync(connection, transaction, key, leaseGeneration, ct),
                cancellationToken
            );
        }

        // Enlist the completion hook inside the same transaction as the Completed settlement through an observed
        // unit of work so hook writes (audit rows, unit.Outbox, unit.Jobs) commit or roll back atomically.
        return _RunAutonomousWithUnitAsync(
            "tabular.complete",
            async (connection, transaction, unitOfWork, ct) =>
            {
                var run = await _CompleteConfirmCoreAsync(connection, transaction, key, leaseGeneration, ct)
                    .ConfigureAwait(false);
                await onCompleting(unitOfWork, run, ct).ConfigureAwait(false);
                return run;
            },
            cancellationToken
        );
    }

    private async Task<TabularImportRun> _CompleteConfirmCoreAsync(
        DbConnection connection,
        DbTransaction transaction,
        TabularImportRunKey key,
        long leaseGeneration,
        CancellationToken cancellationToken
    )
    {
        var fencedRow = new FencedRow<TabularImportRunKey>(_leases.Name, key, leaseGeneration);
        var completed = TabularImportRunTable.StatusLiteral(TabularImportStatus.Completed);

        var write = new FencedRowWrite(
            Set: $"{_t.Status} = {completed}, {_t.CompletedAt} = {SqlDialectTokens.Now}, {_t.UpdatedAt} = {SqlDialectTokens.Now}"
        );

        var status = await FencedRows
            .SettleAsync(_leases, connection, transaction, fencedRow, write, cancellationToken)
            .ConfigureAwait(false);

        if (status != LeaseSettlementStatus.Settled)
        {
            throw new TabularException(TabularImportsErrors.TabularImportLeaseConflict(key.ImportId));
        }

        await _DeleteRowResultsInBatchesAsync(
                connection,
                transaction,
                _deleteAllPreviewRowResultsSql,
                key,
                lastRow: null,
                cancellationToken
            )
            .ConfigureAwait(false);

        var refreshed = await _LockAsync(connection, transaction, key, cancellationToken).ConfigureAwait(false);
        var run = refreshed!.Value.Stored.Run;
        if (run.Status != TabularImportStatus.Completed)
        {
            throw new TabularException(TabularImportsErrors.TabularImportLeaseConflict(key.ImportId));
        }

        return run;
    }

    public ValueTask<TabularImportRun> FailConfirmAsync(
        TabularImportRunKey key,
        long leaseGeneration,
        string failureCode,
        string failureMessage,
        CancellationToken cancellationToken = default
    )
    {
        var truncatedCode = TabularRequestResolver.SanitizeAndTruncateText(
            failureCode,
            TabularImportFieldLimits.FailureCodeMaxLength
        );
        var truncatedMessage = TabularRequestResolver.SanitizeAndTruncateText(
            failureMessage,
            TabularImportFieldLimits.FailureMessageMaxLength
        );

        return _RunAutonomousAsync(
            "tabular.fail",
            async (connection, transaction, ct) =>
            {
                var fencedRow = new FencedRow<TabularImportRunKey>(_leases.Name, key, leaseGeneration);
                var failed = TabularImportRunTable.StatusLiteral(TabularImportStatus.Failed);

                var write = new FencedRowWrite(
                    Set: $"{_t.Status} = {failed}, {_t.FailureCode} = @FailureCode, {_t.FailureMessage} = @FailureMessage, {_t.UpdatedAt} = {SqlDialectTokens.Now}",
                    Bind: cmd =>
                    {
                        _dialect.AddParameter(
                            cmd,
                            "FailureCode",
                            SqlColumnType.Text(TabularImportFieldLimits.FailureCodeMaxLength),
                            truncatedCode
                        );
                        _dialect.AddParameter(
                            cmd,
                            "FailureMessage",
                            SqlColumnType.Text(TabularImportFieldLimits.FailureMessageMaxLength),
                            truncatedMessage
                        );
                    }
                );

                var status = await FencedRows
                    .SettleAsync(_leases, connection, transaction, fencedRow, write, ct)
                    .ConfigureAwait(false);

                if (status != LeaseSettlementStatus.Settled)
                {
                    throw new TabularException(TabularImportsErrors.TabularImportLeaseConflict(key.ImportId));
                }

                await _DeleteRowResultsInBatchesAsync(
                        connection,
                        transaction,
                        _deleteAllPreviewRowResultsSql,
                        key,
                        lastRow: null,
                        ct
                    )
                    .ConfigureAwait(false);

                var refreshed = await _LockAsync(connection, transaction, key, ct).ConfigureAwait(false);
                var run = refreshed!.Value.Stored.Run;
                if (run.Status != TabularImportStatus.Failed)
                {
                    throw new TabularException(TabularImportsErrors.TabularImportLeaseConflict(key.ImportId));
                }

                return run;
            },
            cancellationToken
        );
    }

    public ValueTask<bool> CancelAsync(TabularImportRunKey key, CancellationToken cancellationToken = default)
    {
        return _RunAutonomousAsync(
            "tabular.cancel",
            async (connection, transaction, ct) =>
            {
                await using var cmd = _Command(_cancelSql, connection, transaction, key);
                return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
            },
            cancellationToken
        );
    }

    public ValueTask<TabularSweepClaimResult> ClaimExpiredForSweepAsync(
        int batchSize,
        bool includeCompleted,
        TimeSpan? stalledConfirmTimeout = null,
        CancellationToken cancellationToken = default
    )
    {
        var selectSql = (includeCompleted, stalledConfirmTimeout.HasValue) switch
        {
            (false, false) => _selectUnclaimedBlobsSql,
            (true, false) => _selectUnclaimedBlobsWithCompletedSql,
            (false, true) => _selectUnclaimedBlobsWithStalledSql,
            (true, true) => _selectUnclaimedBlobsWithCompletedAndStalledSql,
        };

        return _RunAutonomousAsync(
            "tabular.sweep",
            async (connection, transaction, ct) =>
            {
                var raw =
                    new List<(
                        TabularImportRunKey Key,
                        BlobLocation Blob,
                        TabularImportStatus Status,
                        bool BlobDeleted
                    )>();

                await using (var select = _Command(selectSql, connection, transaction))
                {
                    _dialect.AddParameter(select, "BatchSize", SqlColumnType.Int32, batchSize);
                    if (stalledConfirmTimeout is { } timeout)
                    {
                        _dialect.AddDuration(select, "StalledTimeout", timeout);
                    }

                    await using var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        var key = new TabularImportRunKey(reader.GetString(0), reader.GetString(1));
                        var blob = new BlobLocation(reader.GetString(2), reader.GetString(3));
                        var status = (TabularImportStatus)reader.GetInt16(4);
                        var blobDeleted = reader.GetBoolean(5);
                        raw.Add((key, blob, status, blobDeleted));
                    }
                }

                var expiredRuns = 0;
                var results = new List<TabularExpiredRunCandidate>(raw.Count);
                foreach (var (itemKey, itemBlob, itemStatus, itemBlobDeleted) in raw)
                {
                    if (itemStatus is TabularImportStatus.Staged or TabularImportStatus.Previewed)
                    {
                        await using var expireCmd = _Command(_expireDueSql, connection, transaction, itemKey);
                        var expired = await expireCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
                        if (expired)
                        {
                            expiredRuns++;
                            if (!itemBlobDeleted)
                            {
                                results.Add(new TabularExpiredRunCandidate(itemKey, itemBlob, NewlyExpired: true));
                            }
                        }
                    }
                    else if (itemStatus == TabularImportStatus.Confirming && stalledConfirmTimeout is { } timeout)
                    {
                        await using var expireStalledCmd = _Command(
                            _expireStalledConfirmSql,
                            connection,
                            transaction,
                            itemKey
                        );
                        _dialect.AddDuration(expireStalledCmd, "StalledTimeout", timeout);
                        var expired = await expireStalledCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
                        if (expired)
                        {
                            expiredRuns++;
                            if (!itemBlobDeleted)
                            {
                                results.Add(new TabularExpiredRunCandidate(itemKey, itemBlob, NewlyExpired: true));
                            }
                        }
                    }
                    else if (!itemBlobDeleted)
                    {
                        results.Add(new TabularExpiredRunCandidate(itemKey, itemBlob, NewlyExpired: false));
                    }
                }

                return new TabularSweepClaimResult(expiredRuns, results);
            },
            cancellationToken
        );
    }

    public async ValueTask MarkBlobDeletedAsync(TabularImportRunKey key, CancellationToken cancellationToken = default)
    {
        await _RunAutonomousAsync(
                "tabular.mark-blob-deleted",
                async (connection, transaction, ct) =>
                {
                    await using var cmd = _Command(_markBlobDeletedSql, connection, transaction, key);
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    return true;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async ValueTask MarkBlobsDeletedAsync(
        IReadOnlyCollection<TabularImportRunKey> keys,
        CancellationToken cancellationToken = default
    )
    {
        if (keys.Count == 0)
        {
            return;
        }

        if (keys.Count == 1)
        {
            await MarkBlobDeletedAsync(keys.First(), cancellationToken).ConfigureAwait(false);
            return;
        }

        var rows = _ToTupleRows(keys);

        await _RunAutonomousAsync(
                "tabular.mark-blobs-deleted",
                async (connection, transaction, ct) =>
                {
                    await using var cmd = _Command(_markBlobsDeletedSql, connection, transaction);
                    _AddTupleParameters(cmd, "Keys", rows);
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    return true;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async ValueTask RecordBlobDeleteFailuresAsync(
        IReadOnlyCollection<TabularImportRunKey> keys,
        CancellationToken cancellationToken = default
    )
    {
        if (keys.Count == 0)
        {
            return;
        }

        if (keys.Count == 1)
        {
            var key = keys.First();
            await _RunAutonomousAsync(
                    "tabular.record-blob-delete-failure",
                    async (connection, transaction, ct) =>
                    {
                        await using var cmd = _Command(_recordBlobDeleteFailureSql, connection, transaction, key);
                        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                        return true;
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
            return;
        }

        var rows = _ToTupleRows(keys);

        await _RunAutonomousAsync(
                "tabular.record-blob-delete-failures",
                async (connection, transaction, ct) =>
                {
                    await using var cmd = _Command(_recordBlobDeleteFailuresSql, connection, transaction);
                    _AddTupleParameters(cmd, "Keys", rows);
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    return true;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public ValueTask<IReadOnlyList<TabularRetentionCandidate>> FindRetentionCandidatesAsync(
        TimeSpan retentionWindow,
        TabularRetentionCursor? afterCursor,
        int batchSize,
        CancellationToken cancellationToken = default
    )
    {
        return _RunReadOnlyAsync(
            "tabular.retention-candidates",
            async (connection, ct) =>
            {
                var sql = afterCursor is null ? FindRetentionCandidatesSql : FindRetentionCandidatesAfterCursorSql;
                await using var cmd = _Command(sql, connection, transaction: null);
                _dialect.AddDuration(cmd, "Retention", retentionWindow);
                _dialect.AddParameter(cmd, "BatchSize", SqlColumnType.Int32, batchSize);

                if (afterCursor is { } cursor)
                {
                    _dialect.AddParameter(cmd, "AfterUpdatedAt", SqlColumnType.Timestamp, cursor.UpdatedAt);
                    _dialect.AddParameter(
                        cmd,
                        "AfterTenantId",
                        SqlColumnType.KeyText(TabularImportFieldLimits.TenantIdMaxLength),
                        cursor.TenantId
                    );
                    _dialect.AddParameter(
                        cmd,
                        "AfterImportId",
                        SqlColumnType.KeyText(TabularImportFieldLimits.ImportIdMaxLength),
                        cursor.ImportId
                    );
                }

                var candidates = new List<TabularRetentionCandidate>();
                await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var key = new TabularImportRunKey(reader.GetString(0), reader.GetString(1));
                    var blob = new BlobLocation(reader.GetString(2), reader.GetString(3));
                    var blobDeleted = reader.GetBoolean(4);
                    var updatedAt = _ReadDateTimeOffset(reader, 5);
                    candidates.Add(new TabularRetentionCandidate(key, blob, blobDeleted, updatedAt));
                }

                return (IReadOnlyList<TabularRetentionCandidate>)candidates;
            },
            cancellationToken
        );
    }

    public async ValueTask<TabularRetentionDeleteResult> DeletePurgeableRunsAsync(
        IReadOnlyCollection<TabularImportRunKey> keys,
        TimeSpan retentionWindow,
        CancellationToken cancellationToken = default
    )
    {
        if (keys.Count == 0)
        {
            return new TabularRetentionDeleteResult(0, 0);
        }

        var inputRows = _ToTupleRows(keys);

        // Step 1: verify which candidate keys are terminal, unleased, blob-deleted, and past the DB-clock window.
        // Terminal status is irreversible, so verified runs can never receive new row results while children drain.
        var verifiedKeys = await _RunAutonomousAsync(
                "tabular.retention-verify",
                async (connection, transaction, ct) =>
                {
                    var locked = new List<TabularImportRunKey>(keys.Count);
                    await using var lockCmd = _Command(LockPurgeableRunsSql, connection, transaction);
                    _dialect.AddDuration(lockCmd, "Retention", retentionWindow);
                    _dialect.AddParameter(lockCmd, "BatchSize", SqlColumnType.Int32, keys.Count);
                    _AddTupleParameters(lockCmd, "Keys", inputRows);

                    await using var reader = await lockCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        locked.Add(new TabularImportRunKey(reader.GetString(0), reader.GetString(1)));
                    }

                    return locked;
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (verifiedKeys.Count == 0)
        {
            return new TabularRetentionDeleteResult(0, 0);
        }

        var verifiedRows = _ToTupleRows(verifiedKeys);
        var totalDeletedRowResults = 0;

        // Step 2: commit each child delete chunk in its own short autonomous transaction (<= 4,000 rows) so SQL Server
        // never accumulates locks past its ~5,000-row per-transaction table lock escalation threshold.
        while (true)
        {
            var deletedChunk = await _RunAutonomousAsync(
                    "tabular.retention-delete-children",
                    async (connection, transaction, ct) =>
                    {
                        await using var deleteChildrenCmd = _Command(DeleteRowResultsBatchSql, connection, transaction);
                        _dialect.AddParameter(
                            deleteChildrenCmd,
                            "ChildBatchSize",
                            SqlColumnType.Int32,
                            _MaxRetentionChildRowsPerDelete
                        );
                        _AddTupleParameters(deleteChildrenCmd, "Keys", verifiedRows);

                        return await deleteChildrenCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);

            totalDeletedRowResults += deletedChunk;

            if (deletedChunk < _MaxRetentionChildRowsPerDelete)
            {
                break;
            }
        }

        // Step 3: re-lock verified parent runs, remove any straggler children, and delete parent runs atomically.
        var parentResult = await _RunAutonomousAsync(
                "tabular.retention-delete",
                async (connection, transaction, ct) =>
                {
                    var lockedKeys = new List<TabularImportRunKey>(verifiedKeys.Count);

                    await using (var lockCmd = _Command(LockPurgeableRunsSql, connection, transaction))
                    {
                        _dialect.AddDuration(lockCmd, "Retention", retentionWindow);
                        _dialect.AddParameter(lockCmd, "BatchSize", SqlColumnType.Int32, verifiedKeys.Count);
                        _AddTupleParameters(lockCmd, "Keys", verifiedRows);

                        await using var reader = await lockCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                        while (await reader.ReadAsync(ct).ConfigureAwait(false))
                        {
                            lockedKeys.Add(new TabularImportRunKey(reader.GetString(0), reader.GetString(1)));
                        }
                    }

                    if (lockedKeys.Count == 0)
                    {
                        return new TabularRetentionDeleteResult(0, 0);
                    }

                    var lockedRows = _ToTupleRows(lockedKeys);
                    int remainingChildren;

                    await using (var stragglerCmd = _Command(DeleteRowResultsBatchSql, connection, transaction))
                    {
                        _dialect.AddParameter(
                            stragglerCmd,
                            "ChildBatchSize",
                            SqlColumnType.Int32,
                            _MaxRetentionChildRowsPerDelete
                        );
                        _AddTupleParameters(stragglerCmd, "Keys", lockedRows);
                        remainingChildren = await stragglerCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }

                    int deletedRuns;
                    await using (var deleteParentsCmd = _Command(DeleteLockedRunsSql, connection, transaction))
                    {
                        _AddTupleParameters(deleteParentsCmd, "Keys", lockedRows);
                        deletedRuns = await deleteParentsCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }

                    return new TabularRetentionDeleteResult(deletedRuns, remainingChildren);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return new TabularRetentionDeleteResult(
            parentResult.DeletedRuns,
            totalDeletedRowResults + parentResult.DeletedRowResults
        );
    }

    private static IReadOnlyList<object>[] _ToTupleRows(IReadOnlyCollection<TabularImportRunKey> keys)
    {
        var rows = new IReadOnlyList<object>[keys.Count];
        var index = 0;
        foreach (var key in keys)
        {
            rows[index++] = [key.TenantId, key.ImportId];
        }

        return rows;
    }

    private void _AddTupleParameters(
        DbCommand command,
        string parameterName,
        IReadOnlyCollection<IReadOnlyList<object>> rows
    )
    {
        foreach (var param in _dialect.CreateTupleListParameters(parameterName, _RunKeyTypes, rows))
        {
            command.Parameters.Add(param);
        }
    }

    private async Task<(TabularImportStoredRun Stored, DateTimeOffset DbNow)?> _LockAsync(
        DbConnection connection,
        DbTransaction transaction,
        TabularImportRunKey key,
        CancellationToken cancellationToken
    )
    {
        await using var command = _Command(_lockSql, connection, transaction, key);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var stored = _ReadStoredRun(reader);

        if (
            !await reader.NextResultAsync(cancellationToken).ConfigureAwait(false)
            || !await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
        )
        {
            throw new InvalidOperationException("Database clock result missing after locked read.");
        }

        var dbNow = _ReadDateTimeOffset(reader, 0);
        return (stored, dbNow);
    }

    private static TabularImportStoredRun _ReadStoredRun(DbDataReader reader)
    {
        var tenantId = reader.GetString(0);
        var importId = reader.GetString(1);
        var importType = reader.GetString(2);
        var format = (TabularFormat)reader.GetInt16(3);
        var blobContainer = reader.GetString(4);
        var blobPath = reader.GetString(5);
        var fileName = reader.GetString(6);
        var contentSha256 = reader.GetString(7);
        var byteLength = reader.GetInt64(8);
        var ownerId = reader.IsDBNull(9) ? null : reader.GetString(9);
        var cultureName = reader.GetString(10);
        var optionsJson = reader.IsDBNull(11) ? null : reader.GetString(11);
        var status = (TabularImportStatus)reader.GetInt16(12);
        TabularConfirmMode? confirmMode = reader.IsDBNull(13) ? null : (TabularConfirmMode)reader.GetInt16(13);
        var totalRows = reader.GetInt32(14);
        var lastCommittedRow = reader.GetInt32(15);
        var previewNew = reader.GetInt32(16);
        var previewUpdate = reader.GetInt32(17);
        var previewSkip = reader.GetInt32(18);
        var previewInvalid = reader.GetInt32(19);
        var previewError = reader.GetInt32(20);
        var committedNew = reader.GetInt32(21);
        var committedUpdate = reader.GetInt32(22);
        var committedSkip = reader.GetInt32(23);
        var committedInvalid = reader.GetInt32(24);
        var failureCode = reader.IsDBNull(25) ? null : reader.GetString(25);
        var failureMessage = reader.IsDBNull(26) ? null : reader.GetString(26);
        var createdAt = _ReadDateTimeOffset(reader, 27);
        var updatedAt = _ReadDateTimeOffset(reader, 28);
        DateTimeOffset? previewedAt = reader.IsDBNull(29) ? null : _ReadDateTimeOffset(reader, 29);
        DateTimeOffset? confirmedAt = reader.IsDBNull(30) ? null : _ReadDateTimeOffset(reader, 30);
        DateTimeOffset? completedAt = reader.IsDBNull(31) ? null : _ReadDateTimeOffset(reader, 31);
        var expiresAt = _ReadDateTimeOffset(reader, 32);
        var blobDeleted = reader.GetBoolean(33);
        var confirmedBy = reader.IsDBNull(34) ? null : reader.GetString(34);
        var metadataJson = reader.IsDBNull(35) ? null : reader.GetString(35);

        IReadOnlyDictionary<string, string>? metadata = null;
        if (!string.IsNullOrEmpty(metadataJson))
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(metadataJson);
            if (parsed is not null)
            {
                metadata = new ReadOnlyDictionary<string, string>(
                    new Dictionary<string, string>(parsed, StringComparer.Ordinal)
                );
            }
        }

        var run = new TabularImportRun
        {
            ImportId = importId,
            TenantId = tenantId,
            ImportType = importType,
            Format = format,
            StagedBlob = new BlobLocation(blobContainer, blobPath),
            FileName = fileName,
            ContentSha256 = contentSha256,
            ByteLength = byteLength,
            OwnerId = ownerId,
            ConfirmedBy = confirmedBy,
            Metadata = metadata,
            CultureName = cultureName,
            Status = status,
            ConfirmMode = confirmMode,
            Progress = new TabularImportProgress
            {
                TotalRows = totalRows,
                LastCommittedRow = lastCommittedRow,
                PreviewNewCount = previewNew,
                PreviewUpdateCount = previewUpdate,
                PreviewSkipCount = previewSkip,
                PreviewInvalidCount = previewInvalid,
                PreviewErrorCount = previewError,
                CommittedNewCount = committedNew,
                CommittedUpdateCount = committedUpdate,
                CommittedSkipCount = committedSkip,
                CommittedInvalidCount = committedInvalid,
            },
            FailureCode = failureCode,
            FailureMessage = failureMessage,
            CreatedAt = createdAt,
            UpdatedAt = updatedAt,
            PreviewedAt = previewedAt,
            ConfirmedAt = confirmedAt,
            CompletedAt = completedAt,
            ExpiresAt = expiresAt,
            BlobDeleted = blobDeleted,
        };

        var storedOptions = string.IsNullOrEmpty(optionsJson)
            ? new TabularImportStoredOptions()
            : JsonSerializer.Deserialize<TabularImportStoredOptions>(optionsJson) ?? new TabularImportStoredOptions();

        return new TabularImportStoredRun(run, storedOptions);
    }

    private static DateTimeOffset _ReadDateTimeOffset(DbDataReader reader, int ordinal)
    {
        var value = reader.GetValue(ordinal);
        return value switch
        {
            DateTimeOffset dto => dto,
            DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
            _ => (DateTimeOffset)value,
        };
    }

    private ValueTask<T> _RunAutonomousAsync<T>(
        string operation,
        Func<DbConnection, DbTransaction, CancellationToken, Task<T>> body,
        CancellationToken cancellationToken
    ) =>
        SqlAutonomousTransaction.RunAsync(
            operation,
            _storage.CreateConnection,
            body,
            TimeProvider.System,
            cancellationToken
        );

    private ValueTask<T> _RunAutonomousWithUnitAsync<T>(
        string operation,
        Func<DbConnection, DbTransaction, IUnitOfWork, CancellationToken, Task<T>> body,
        CancellationToken cancellationToken
    ) =>
        SqlAutonomousTransaction.RetryAsync(
            operation,
            async (attempt, ct) =>
            {
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                await using var connection = _storage.CreateConnection();
                await connection.OpenAsync(ct).ConfigureAwait(false);
                attempt.MarkConnectionOpened();
                await using var transaction = await connection
                    .BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct)
                    .ConfigureAwait(false);

                await using var unitOfWork = _storage.EnlistUnitOfWork(_unitOfWorkFactory, connection, transaction);

                T result;
                try
                {
                    result = await body(connection, transaction, unitOfWork, ct).ConfigureAwait(false);

                    if (unitOfWork.RollbackOnlyError is { } rollbackError)
                    {
                        await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                        await unitOfWork.RollbackAsync().ConfigureAwait(false);
                        throw new UnitOfWorkRollbackOnlyException(rollbackError);
                    }

                    if (unitOfWork.State != UnitOfWorkState.Active)
                    {
                        await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                        await unitOfWork.RollbackAsync().ConfigureAwait(false);
                        throw new InvalidOperationException(
                            $"The completion hook ended the unit of work ({unitOfWork.State}); completion did not commit."
                        );
                    }

                    // PostgreSQL answers COMMIT on an aborted transaction with ROLLBACK without throwing; probe first.
                    await PostgreSqlCommitHealthCheck.VerifyAsync(transaction, ct).ConfigureAwait(false);
                }
                catch (UnitOfWorkRollbackOnlyException)
                {
                    throw;
                }
                catch
                {
                    try
                    {
                        await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    }
#pragma warning disable ERP022 // Surface the primary fault even if rollback throws on a broken connection.
                    catch { }
#pragma warning restore ERP022

                    await unitOfWork.RollbackAsync().ConfigureAwait(false);
                    throw;
                }

                attempt.MarkCommitStarted();
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);

                try
                {
                    await unitOfWork.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
                }
#pragma warning disable ERP022 // Transaction is already durably committed; post-commit fast-path drain errors never undo it.
                catch { }
#pragma warning restore ERP022

                return result;
            },
            TimeProvider.System,
            onRetry: null,
            cancellationToken
        );

    private ValueTask<T> _RunReadOnlyAsync<T>(
        string operation,
        Func<DbConnection, CancellationToken, Task<T>> body,
        CancellationToken cancellationToken
    ) => SqlAutonomousRead.RunAsync(operation, _storage.CreateConnection, body, TimeProvider.System, cancellationToken);

    private (DbConnection Connection, DbTransaction Transaction) _RequireLive(IUnitOfWork unitOfWork)
    {
        return RelationalEnlistment.RequireLive(
            unitOfWork,
            _dialect.ConnectionType,
            _dialect.TransactionType,
            _storage.PackageName,
            _EnlistOperation
        );
    }

    private DbCommand _Command(
        string sql,
        DbConnection connection,
        DbTransaction? transaction,
        TabularImportRunKey? key = null
    )
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        command.CommandTimeout = _storage.CommandTimeoutSeconds;

        if (key is { } value)
        {
            _dialect.AddParameter(
                command,
                "TenantId",
                SqlColumnType.KeyText(TabularImportFieldLimits.TenantIdMaxLength),
                value.TenantId
            );
            _dialect.AddParameter(
                command,
                "ImportId",
                SqlColumnType.KeyText(TabularImportFieldLimits.ImportIdMaxLength),
                value.ImportId
            );
        }

        return command;
    }
}
