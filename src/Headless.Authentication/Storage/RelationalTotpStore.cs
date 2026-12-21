// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Authentication.Internal;
using Headless.Checks;
using Headless.Sql;

namespace Headless.Authentication;

/// <summary>
/// Shared relational store for encrypted TOTP authenticators and hashed single-use recovery codes written once against
/// <see cref="ISqlDialect"/>. Performs pending upsert, store-clock setup confirmation, monotonic step advancement, and
/// atomic recovery-code consumption portably across PostgreSQL and SQL Server.
/// </summary>
#pragma warning disable CA2100 // SQL text comes from ISqlDialect over validated schema/table names; all values are parameters.
internal sealed class RelationalTotpStore : ITotpStore
{
    private readonly ISqlDialect _dialect;
    private readonly RelationalAuthenticationOptions _options;
    private readonly string _authenticatorsTable;
    private readonly string _recoveryCodesTable;
    private readonly AuthenticatorColumns _a;
    private readonly RecoveryCodeColumns _r;
    private readonly string _getSql;
    private readonly string _upsertPendingSql;
    private readonly string _confirmSql;
    private readonly string _advanceStepSql;
    private readonly string _consumeRecoveryCodeSql;
    private readonly string _lockConfirmedSql;
    private readonly string _deleteRecoveryCodesSql;
    private readonly string _insertRecoveryCodeSql;
    private readonly string _countRecoveryCodesSql;
    private readonly string _deleteAuthenticatorSql;

    public RelationalTotpStore(ISqlDialect dialect, RelationalAuthenticationOptions options)
    {
        _dialect = Argument.IsNotNull(dialect);
        _options = Argument.IsNotNull(options);

        _authenticatorsTable = dialect.Qualify(options.Schema, options.AuthenticatorsTableName);
        _recoveryCodesTable = dialect.Qualify(options.Schema, options.RecoveryCodesTableName);
        _a = new AuthenticatorColumns(dialect);
        _r = new RecoveryCodeColumns(dialect);

        var a = _a;
        var r = _r;

        string[] authCols =
        [
            a.SubjectId,
            a.TenantId,
            a.EncryptedSecret,
            a.SetupAt,
            a.ConfirmedAt,
            a.SetupSessionId,
            a.LastUsedStep,
        ];
        var selectAuthCols = string.Join(", ", authCols);

        _getSql = dialect.Render(
            new SqlClockedStatement(
                $"SELECT {selectAuthCols}, {SqlDialectTokens.Now} FROM {_authenticatorsTable} WHERE {a.SubjectId} = @SubjectId;"
            )
        );

        _upsertPendingSql = dialect.Render(
            new SqlUpsert(
                _authenticatorsTable,
                [new(a.SubjectId, "SubjectId")],
                [a.TenantId, a.EncryptedSecret, a.SetupAt, a.ConfirmedAt, a.SetupSessionId, a.LastUsedStep],
                ["@TenantId", "@EncryptedSecret", SqlDialectTokens.Now, "NULL", "@SetupSessionId", "NULL"],
                Set: $"{a.TenantId} = @TenantId, {a.EncryptedSecret} = @EncryptedSecret, {a.SetupAt} = {SqlDialectTokens.Now}, {a.SetupSessionId} = @SetupSessionId, {a.LastUsedStep} = NULL",
                Guard: $"{SqlDialectTokens.Stored}.{a.ConfirmedAt} IS NULL",
                Returning: authCols
            )
        );

        var setupCutoffExpr = dialect.ShiftByDuration(SqlDialectTokens.Now, "SetupLifetime", subtract: true);

        _confirmSql = dialect.Render(
            new SqlFencedTransition(
                _authenticatorsTable,
                [new(a.SubjectId, "SubjectId")],
                Fence: $"{a.ConfirmedAt} IS NULL AND {a.SetupAt} > {setupCutoffExpr}",
                Set: $"{a.ConfirmedAt} = {SqlDialectTokens.Now}, {a.SetupSessionId} = NULL, {a.LastUsedStep} = @MatchedStep",
                Returning: [a.ConfirmedAt]
            )
        );

        _advanceStepSql = dialect.Render(
            new SqlFencedTransition(
                _authenticatorsTable,
                [new(a.SubjectId, "SubjectId")],
                Fence: $"{a.ConfirmedAt} IS NOT NULL AND ({a.LastUsedStep} IS NULL OR {a.LastUsedStep} < @Step)",
                Set: $"{a.LastUsedStep} = @Step",
                Returning: [a.LastUsedStep]
            )
        );

        // Delete one matching recovery code only when the subject's authenticator is confirmed.
        _consumeRecoveryCodeSql =
            $"DELETE FROM {_recoveryCodesTable} WHERE {r.SubjectId} = @SubjectId AND {r.CodeHash} = @CodeHash "
            + $"AND EXISTS (SELECT 1 FROM {_authenticatorsTable} WHERE {a.SubjectId} = @SubjectId AND {a.ConfirmedAt} IS NOT NULL);";

        _lockConfirmedSql = dialect.Render(
            new SqlLockedRead(
                _authenticatorsTable,
                [new(a.SubjectId, "SubjectId")],
                [a.ConfirmedAt],
                KeyPredicate: $"{a.ConfirmedAt} IS NOT NULL"
            )
        );

        _deleteRecoveryCodesSql = $"DELETE FROM {_recoveryCodesTable} WHERE {r.SubjectId} = @SubjectId;";

        _insertRecoveryCodeSql = dialect.Render(
            new SqlClockedStatement(
                $"INSERT INTO {_recoveryCodesTable} ({r.SubjectId}, {r.CodeHash}, {r.CreatedAt}) VALUES (@SubjectId, @CodeHash, {SqlDialectTokens.Now});"
            )
        );

        _countRecoveryCodesSql = $"SELECT COUNT(*) FROM {_recoveryCodesTable} WHERE {r.SubjectId} = @SubjectId;";
        _deleteAuthenticatorSql = $"DELETE FROM {_authenticatorsTable} WHERE {a.SubjectId} = @SubjectId;";
    }

    public async Task<TotpAuthenticatorStoreRecord?> GetAsync(string subjectId, CancellationToken cancellationToken)
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);

        await using var connection = _dialect.CreateConnection(_options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = _Command(connection, transaction: null, _getSql);
        _dialect.AddParameter(
            command,
            "SubjectId",
            SqlColumnType.KeyText(TotpFieldLimits.SubjectIdMaxLength),
            subjectId
        );

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? _ReadAuthenticator(reader, offset: 0, storeNowOrdinal: 7)
            : null;
    }

    public async Task<TotpAuthenticatorStoreRecord?> UpsertPendingAsync(
        TotpStorePendingRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);

        await using var connection = _dialect.CreateConnection(_options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = _Command(connection, transaction: null, _upsertPendingSql);
        _dialect.AddParameter(
            command,
            "SubjectId",
            SqlColumnType.KeyText(TotpFieldLimits.SubjectIdMaxLength),
            request.SubjectId
        );
        _dialect.AddParameter(
            command,
            "TenantId",
            SqlColumnType.KeyText(TotpFieldLimits.TenantIdMaxLength),
            request.TenantId
        );
        _dialect.AddParameter(command, "EncryptedSecret", SqlColumnType.Binary, request.EncryptedSecret);
        _dialect.AddParameter(command, "SetupSessionId", SqlColumnType.Guid, request.SetupSessionId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var outcome = (SqlUpsertOutcome)Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
        return outcome is SqlUpsertOutcome.Inserted or SqlUpsertOutcome.Updated
            ? _ReadAuthenticator(reader, offset: 1, storeNowOrdinal: null)
            : null;
    }

    public async Task<DateTimeOffset?> TryConfirmAsync(
        string subjectId,
        long matchedStep,
        IReadOnlyList<ReadOnlyMemory<byte>> recoveryCodeHashes,
        TimeSpan setupLifetime,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        Argument.IsNotNull(recoveryCodeHashes);
        Argument.IsPositive(setupLifetime);

        await using var connection = _dialect.CreateConnection(_options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        DateTimeOffset confirmedAt;

        await using (var confirmCmd = _Command(connection, transaction, _confirmSql))
        {
            _dialect.AddParameter(
                confirmCmd,
                "SubjectId",
                SqlColumnType.KeyText(TotpFieldLimits.SubjectIdMaxLength),
                subjectId
            );
            _dialect.AddParameter(confirmCmd, "MatchedStep", SqlColumnType.Int64, matchedStep);
            _dialect.AddDuration(confirmCmd, "SetupLifetime", SqlPortable.Truncate(setupLifetime));

            await using var reader = await confirmCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            if (
                !await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                || Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture) == 0
            )
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return null;
            }

            confirmedAt = _ReadDateTimeOffset(reader, 1);
        }

        await _ReplaceRecoveryCodesCoreAsync(connection, transaction, subjectId, recoveryCodeHashes, cancellationToken)
            .ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return confirmedAt;
    }

    public async Task<bool> TryAdvanceStepAsync(string subjectId, long step, CancellationToken cancellationToken)
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);

        await using var connection = _dialect.CreateConnection(_options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = _Command(connection, transaction: null, _advanceStepSql);
        _dialect.AddParameter(
            command,
            "SubjectId",
            SqlColumnType.KeyText(TotpFieldLimits.SubjectIdMaxLength),
            subjectId
        );
        _dialect.AddParameter(command, "Step", SqlColumnType.Int64, step);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            && Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture) != 0;
    }

    public async Task<bool> TryConsumeRecoveryCodeAsync(
        string subjectId,
        ReadOnlyMemory<byte> codeHash,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);

        await using var connection = _dialect.CreateConnection(_options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = _Command(connection, transaction: null, _consumeRecoveryCodeSql);
        _dialect.AddParameter(
            command,
            "SubjectId",
            SqlColumnType.KeyText(TotpFieldLimits.SubjectIdMaxLength),
            subjectId
        );
        _dialect.AddParameter(
            command,
            "CodeHash",
            SqlColumnType.FixedBinary(TotpFieldLimits.RecoveryCodeHashBytes),
            codeHash
        );

        var affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return affected == 1;
    }

    public async Task<bool> ReplaceRecoveryCodesAsync(
        string subjectId,
        IReadOnlyList<ReadOnlyMemory<byte>> codeHashes,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        Argument.IsNotNull(codeHashes);

        await using var connection = _dialect.CreateConnection(_options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var lockCmd = _Command(connection, transaction, _lockConfirmedSql))
        {
            _dialect.AddParameter(
                lockCmd,
                "SubjectId",
                SqlColumnType.KeyText(TotpFieldLimits.SubjectIdMaxLength),
                subjectId
            );

            await using var reader = await lockCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            if (
                !await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                || await reader.IsDBNullAsync(0, cancellationToken).ConfigureAwait(false)
            )
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }
        }

        await _ReplaceRecoveryCodesCoreAsync(connection, transaction, subjectId, codeHashes, cancellationToken)
            .ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<int> CountRecoveryCodesAsync(string subjectId, CancellationToken cancellationToken)
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);

        await using var connection = _dialect.CreateConnection(_options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = _Command(connection, transaction: null, _countRecoveryCodesSql);
        _dialect.AddParameter(
            command,
            "SubjectId",
            SqlColumnType.KeyText(TotpFieldLimits.SubjectIdMaxLength),
            subjectId
        );

        var scalar = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
    }

    public async Task<bool> DisableAsync(string subjectId, CancellationToken cancellationToken)
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);

        await using var connection = _dialect.CreateConnection(_options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var deleteCodes = _Command(connection, transaction, _deleteRecoveryCodesSql))
        {
            _dialect.AddParameter(
                deleteCodes,
                "SubjectId",
                SqlColumnType.KeyText(TotpFieldLimits.SubjectIdMaxLength),
                subjectId
            );
            await deleteCodes.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        int deleted;

        await using (var deleteAuth = _Command(connection, transaction, _deleteAuthenticatorSql))
        {
            _dialect.AddParameter(
                deleteAuth,
                "SubjectId",
                SqlColumnType.KeyText(TotpFieldLimits.SubjectIdMaxLength),
                subjectId
            );
            deleted = await deleteAuth.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return deleted > 0;
    }

    private async Task _ReplaceRecoveryCodesCoreAsync(
        DbConnection connection,
        DbTransaction transaction,
        string subjectId,
        IReadOnlyList<ReadOnlyMemory<byte>> codeHashes,
        CancellationToken cancellationToken
    )
    {
        await using (var deleteCmd = _Command(connection, transaction, _deleteRecoveryCodesSql))
        {
            _dialect.AddParameter(
                deleteCmd,
                "SubjectId",
                SqlColumnType.KeyText(TotpFieldLimits.SubjectIdMaxLength),
                subjectId
            );
            await deleteCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var hash in codeHashes)
        {
            await using var insertCmd = _Command(connection, transaction, _insertRecoveryCodeSql);
            _dialect.AddParameter(
                insertCmd,
                "SubjectId",
                SqlColumnType.KeyText(TotpFieldLimits.SubjectIdMaxLength),
                subjectId
            );
            _dialect.AddParameter(
                insertCmd,
                "CodeHash",
                SqlColumnType.FixedBinary(TotpFieldLimits.RecoveryCodeHashBytes),
                hash
            );
            await insertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private DbCommand _Command(DbConnection connection, DbTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        command.CommandTimeout = _options.CommandTimeoutSeconds;
        return command;
    }

    private static TotpAuthenticatorStoreRecord _ReadAuthenticator(
        DbDataReader reader,
        int offset,
        int? storeNowOrdinal
    )
    {
        var setupAt = _ReadDateTimeOffset(reader, offset + 3);
        var storeNow = storeNowOrdinal.HasValue ? _ReadDateTimeOffset(reader, storeNowOrdinal.Value) : setupAt;

        return new TotpAuthenticatorStoreRecord
        {
            SubjectId = reader.GetString(offset + 0),
            TenantId = reader.IsDBNull(offset + 1) ? null : reader.GetString(offset + 1),
            EncryptedSecret = (byte[])reader.GetValue(offset + 2),
            SetupAt = setupAt,
            ConfirmedAt = reader.IsDBNull(offset + 4) ? null : _ReadDateTimeOffset(reader, offset + 4),
            SetupSessionId = reader.IsDBNull(offset + 5) ? null : reader.GetGuid(offset + 5),
            LastUsedStep = reader.IsDBNull(offset + 6) ? null : reader.GetInt64(offset + 6),
            StoreNow = storeNow,
        };
    }

    private static DateTimeOffset _ReadDateTimeOffset(DbDataReader reader, int ordinal)
    {
        var value = reader.GetValue(ordinal);

        return value switch
        {
            DateTimeOffset dto => dto.ToUniversalTime(),
            DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
            _ => throw new InvalidOperationException($"Unexpected timestamp column type '{value.GetType().Name}'."),
        };
    }
}
