// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Headless.Authentication.Internal;
using Headless.Checks;
using Headless.Sql;
using Headless.UnitOfWork;

namespace Headless.Authentication;

/// <summary>
/// Shared relational store for encrypted TOTP authenticators and hashed single-use recovery codes written once against
/// <see cref="ISqlDialect"/>. Performs atomic begin-or-reuse pending setup, enrollment-bound store-clock confirmation,
/// enrollment-bound monotonic step advancement, and single-transaction recovery-code consumption under a consistent
/// parent-first (<c>Authenticators -&gt; RecoveryCodes</c>) lock order.
/// </summary>
#pragma warning disable CA2100 // SQL text comes from ISqlDialect over validated schema/table names; all values are parameters.
internal sealed class RelationalTotpStore : IEnlistableTotpStore
{
    private const string _Operation = "TOTP authenticator";

    private readonly ISqlDialect _dialect;
    private readonly RelationalAuthenticationOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly string _packageName;
    private readonly string _authenticatorsTable;
    private readonly string _recoveryCodesTable;
    private readonly AuthenticatorColumns _a;
    private readonly RecoveryCodeColumns _r;
    private readonly string _getSql;
    private readonly string _nowSql;
    private readonly string _subjectLockSql;
    private readonly string _insertPendingIfAbsentSql;
    private readonly string _lockedReadAllSql;
    private readonly string _replacePendingSql;
    private readonly string _confirmSql;
    private readonly string _advanceStepSql;
    private readonly string _lockConfirmedForConsumeSql;
    private readonly string _deleteSingleRecoveryCodeSql;
    private readonly string _lockConfirmedSql;
    private readonly string _deleteRecoveryCodesSql;
    private readonly string _insertRecoveryCodeSql;
    private readonly string _countRecoveryCodesSql;
    private readonly string _deleteAuthenticatorSql;

    public RelationalTotpStore(
        ISqlDialect dialect,
        RelationalAuthenticationOptions options,
        TimeProvider timeProvider,
        string packageName
    )
    {
        _dialect = Argument.IsNotNull(dialect);
        _options = Argument.IsNotNull(options);
        _timeProvider = Argument.IsNotNull(timeProvider);
        _packageName = Argument.IsNotNullOrWhiteSpace(packageName);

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
            a.EnrollmentId,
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

        _nowSql = dialect.Render(new SqlClockedStatement($"SELECT {SqlDialectTokens.Now};"));
        _subjectLockSql = dialect.Render(new SqlTransactionLock(["SubjectLockKey"]));

        _insertPendingIfAbsentSql = dialect.Render(
            new SqlInsertIfAbsent(
                _authenticatorsTable,
                [new(a.SubjectId, "SubjectId")],
                [
                    a.TenantId,
                    a.EnrollmentId,
                    a.EncryptedSecret,
                    a.SetupAt,
                    a.ConfirmedAt,
                    a.SetupSessionId,
                    a.LastUsedStep,
                ],
                [
                    "@TenantId",
                    "@EnrollmentId",
                    "@EncryptedSecret",
                    SqlDialectTokens.Now,
                    "NULL",
                    "@SetupSessionId",
                    "NULL",
                ],
                authCols
            )
        );

        // None of the locked reads writes anything for an absent subject, and a unit can stay open long: locking the
        // absent key would make other subjects wait for it.
        _lockedReadAllSql = dialect.Render(
            new SqlLockedRead(_authenticatorsTable, [new(a.SubjectId, "SubjectId")], authCols, LockAbsentKey: false)
        );

        _replacePendingSql = dialect.Render(
            new SqlFencedTransition(
                _authenticatorsTable,
                [new(a.SubjectId, "SubjectId")],
                Fence: $"{a.ConfirmedAt} IS NULL",
                Set: $"{a.TenantId} = @TenantId, {a.EnrollmentId} = @EnrollmentId, {a.EncryptedSecret} = @EncryptedSecret, {a.SetupAt} = {SqlDialectTokens.Now}, {a.SetupSessionId} = @SetupSessionId, {a.LastUsedStep} = NULL",
                Returning: authCols
            )
        );

        var setupCutoffExpr = dialect.ShiftByDuration(SqlDialectTokens.Now, "SetupLifetime", subtract: true);

        _confirmSql = dialect.Render(
            new SqlFencedTransition(
                _authenticatorsTable,
                [new(a.SubjectId, "SubjectId")],
                Fence: $"{a.EnrollmentId} = @EnrollmentId AND {a.ConfirmedAt} IS NULL AND {a.SetupAt} > {setupCutoffExpr}",
                Set: $"{a.ConfirmedAt} = {SqlDialectTokens.Now}, {a.SetupSessionId} = NULL, {a.LastUsedStep} = @MatchedStep",
                Returning: [a.ConfirmedAt]
            )
        );

        _advanceStepSql = dialect.Render(
            new SqlFencedTransition(
                _authenticatorsTable,
                [new(a.SubjectId, "SubjectId")],
                Fence: $"{a.EnrollmentId} = @EnrollmentId AND {a.ConfirmedAt} IS NOT NULL AND ({a.LastUsedStep} IS NULL OR {a.LastUsedStep} < @Step)",
                Set: $"{a.LastUsedStep} = @Step",
                Returning: [a.LastUsedStep]
            )
        );

        _lockConfirmedForConsumeSql = dialect.Render(
            new SqlLockedRead(
                _authenticatorsTable,
                [new(a.SubjectId, "SubjectId")],
                [a.TenantId, a.EnrollmentId],
                KeyPredicate: $"{a.ConfirmedAt} IS NOT NULL",
                LockAbsentKey: false
            )
        );

        _deleteSingleRecoveryCodeSql =
            $"DELETE FROM {_recoveryCodesTable} WHERE {r.SubjectId} = @SubjectId AND {r.CodeHash} = @CodeHash;";

        _lockConfirmedSql = dialect.Render(
            new SqlLockedRead(
                _authenticatorsTable,
                [new(a.SubjectId, "SubjectId")],
                [a.ConfirmedAt],
                KeyPredicate: $"{a.ConfirmedAt} IS NOT NULL",
                LockAbsentKey: false
            )
        );

        _deleteRecoveryCodesSql = $"DELETE FROM {_recoveryCodesTable} WHERE {r.SubjectId} = @SubjectId;";

        _insertRecoveryCodeSql = dialect.Render(
            new SqlClockedStatement(
                $"INSERT INTO {_recoveryCodesTable} ({r.SubjectId}, {r.CodeHash}, {r.CreatedAt}) VALUES (@SubjectId, @CodeHash, {SqlDialectTokens.Now});"
            )
        );

        _countRecoveryCodesSql = $"SELECT COUNT(*) FROM {_recoveryCodesTable} WHERE {r.SubjectId} = @SubjectId;";

        // Deleting the parent row cascades deletion of child recovery codes via the FK constraint, keeping a strict
        // Authenticators -> RecoveryCodes lock order across every write path.
        _deleteAuthenticatorSql = $"DELETE FROM {_authenticatorsTable} WHERE {a.SubjectId} = @SubjectId;";
    }

    public Task<TotpAuthenticatorStoreRecord?> GetAsync(string subjectId, CancellationToken cancellationToken)
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);

        return _RunReadAsync(
            "auth.totp.get",
            (connection, ct) => _GetAsync(connection, subjectId, ct),
            cancellationToken
        );
    }

    public Task<TotpPendingUpsertResult> BeginOrReusePendingAsync(
        TotpStorePendingRequest request,
        TimeSpan setupLifetime,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);
        Argument.IsPositive(setupLifetime);

        var truncatedLifetime = SqlPortable.Truncate(setupLifetime);

        return _RunAsync(
            "auth.totp.begin_or_reuse_pending",
            async (connection, transaction, ct) =>
            {
                await using (var subjectLockCmd = _Command(connection, transaction, _subjectLockSql))
                {
                    _dialect.AddParameter(
                        subjectLockCmd,
                        "SubjectLockKey",
                        SqlColumnType.KeyText(128),
                        _BuildSubjectLockKey(request.SubjectId)
                    );
                    await subjectLockCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                // Retry when a concurrent DisableAsync deletes the row between SqlInsertIfAbsent and SqlLockedRead.
                for (var pass = 0; pass < 8; pass++)
                {
                    await using (var insertCmd = _Command(connection, transaction, _insertPendingIfAbsentSql))
                    {
                        _BindPendingParameters(insertCmd, request);

                        await using var reader = await insertCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);

                        if (
                            await reader.ReadAsync(ct).ConfigureAwait(false)
                            && Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture) != 0
                        )
                        {
                            var inserted = _ReadAuthenticator(reader, offset: 1, storeNow: null);
                            return new TotpPendingUpsertResult
                            {
                                Status = TotpPendingUpsertStatus.Created,
                                Record = inserted,
                            };
                        }
                    }

                    TotpAuthenticatorStoreRecord? existing = null;

                    await using (var lockCmd = _Command(connection, transaction, _lockedReadAllSql))
                    {
                        _dialect.AddParameter(
                            lockCmd,
                            "SubjectId",
                            SqlColumnType.KeyText(TotpFieldLimits.SubjectIdMaxLength),
                            request.SubjectId
                        );

                        await using var reader = await lockCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);

                        if (await reader.ReadAsync(ct).ConfigureAwait(false))
                        {
                            existing = _ReadAuthenticator(reader, offset: 0, storeNow: null);
                        }
                    }

                    if (existing is null)
                    {
                        continue;
                    }

                    if (existing.IsConfirmed)
                    {
                        return new TotpPendingUpsertResult { Status = TotpPendingUpsertStatus.AlreadyConfirmed };
                    }

                    DateTimeOffset storeNow;

                    await using (var nowCmd = _Command(connection, transaction, _nowSql))
                    {
                        var scalar = await nowCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
                        storeNow = _ConvertToDateTimeOffset(scalar!);
                    }

                    if (
                        request.SetupSessionId is { } sessionId
                        && existing.SetupSessionId == sessionId
                        && string.Equals(existing.TenantId, request.TenantId, StringComparison.Ordinal)
                        && existing.SetupAt + truncatedLifetime > storeNow
                    )
                    {
                        return new TotpPendingUpsertResult
                        {
                            Status = TotpPendingUpsertStatus.Reused,
                            Record = existing with { StoreNow = storeNow },
                        };
                    }

                    await using (var replaceCmd = _Command(connection, transaction, _replacePendingSql))
                    {
                        _BindPendingParameters(replaceCmd, request);

                        await using var reader = await replaceCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);

                        if (
                            await reader.ReadAsync(ct).ConfigureAwait(false)
                            && Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture) != 0
                        )
                        {
                            var replaced = _ReadAuthenticator(reader, offset: 1, storeNow: null);
                            return new TotpPendingUpsertResult
                            {
                                Status = TotpPendingUpsertStatus.Created,
                                Record = replaced,
                            };
                        }
                    }

                    return new TotpPendingUpsertResult { Status = TotpPendingUpsertStatus.AlreadyConfirmed };
                }

                throw new InvalidOperationException(
                    "Concurrent TOTP enrollment modification prevented pending setup creation."
                );
            },
            cancellationToken
        );
    }

    public Task<DateTimeOffset?> TryConfirmAsync(
        string subjectId,
        Guid enrollmentId,
        long matchedStep,
        IReadOnlyList<ReadOnlyMemory<byte>> recoveryCodeHashes,
        TimeSpan setupLifetime,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        Argument.IsNotEmpty(enrollmentId);
        Argument.IsNotNull(recoveryCodeHashes);
        Argument.IsPositive(setupLifetime);

        return _RunAsync(
            "auth.totp.confirm",
            (connection, transaction, ct) =>
                _ConfirmAsync(
                    connection,
                    transaction,
                    subjectId,
                    enrollmentId,
                    matchedStep,
                    recoveryCodeHashes,
                    setupLifetime,
                    ct
                ),
            cancellationToken
        );
    }

    public Task<bool> TryAdvanceStepAsync(
        string subjectId,
        Guid enrollmentId,
        long step,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        Argument.IsNotEmpty(enrollmentId);

        return _RunAsync(
            "auth.totp.advance_step",
            (connection, transaction, ct) =>
                _AdvanceStepAsync(connection, transaction, subjectId, enrollmentId, step, ct),
            cancellationToken
        );
    }

    public Task<TotpRecoveryCodeConsumeResult?> TryConsumeRecoveryCodeAsync(
        string subjectId,
        ReadOnlyMemory<byte> codeHash,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);

        return _RunAsync(
            "auth.totp.consume_recovery_code",
            (connection, transaction, ct) =>
                _ConsumeRecoveryCodeAsync(connection, transaction, subjectId, codeHash, ct),
            cancellationToken
        );
    }

    public Task<bool> ReplaceRecoveryCodesAsync(
        string subjectId,
        IReadOnlyList<ReadOnlyMemory<byte>> codeHashes,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        Argument.IsNotNull(codeHashes);

        return _RunAsync(
            "auth.totp.replace_recovery_codes",
            (connection, transaction, ct) =>
                _ReplaceRecoveryCodesAsync(connection, transaction, subjectId, codeHashes, ct),
            cancellationToken
        );
    }

    public Task<int> CountRecoveryCodesAsync(string subjectId, CancellationToken cancellationToken)
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);

        return _RunReadAsync(
            "auth.totp.count_recovery_codes",
            async (connection, ct) =>
            {
                await using var command = _Command(connection, transaction: null, _countRecoveryCodesSql);
                _dialect.AddParameter(
                    command,
                    "SubjectId",
                    SqlColumnType.KeyText(TotpFieldLimits.SubjectIdMaxLength),
                    subjectId
                );

                var scalar = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
                return Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
            },
            cancellationToken
        );
    }

    public Task<bool> DisableAsync(string subjectId, CancellationToken cancellationToken)
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);

        return _RunAsync(
            "auth.totp.disable",
            (connection, transaction, ct) => _DisableAsync(connection, transaction, subjectId, ct),
            cancellationToken
        );
    }

    public void ValidateEnlistment(IUnitOfWork unitOfWork)
    {
        var (connection, _) = _RequireLive(unitOfWork);

        RelationalEnlistment.RequireSameDatabase(
            unitOfWork,
            this,
            static store => store._dialect.CreateConnection(store._options.ConnectionString),
            connection,
            _packageName,
            _Operation
        );
    }

    public async Task<TotpAuthenticatorStoreRecord?> GetEnlistedAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        var (connection, transaction) = _RequireLive(unitOfWork);
        TotpAuthenticatorStoreRecord? record;

        // Locked, because the caller writes the row next: under SQL Server's RepeatableRead or Serializable, two units
        // that each keep a shared lock from a plain read deadlock on that write.
        await using (var lockCommand = _Command(connection, transaction, _lockedReadAllSql))
        {
            _dialect.AddParameter(
                lockCommand,
                "SubjectId",
                SqlColumnType.KeyText(TotpFieldLimits.SubjectIdMaxLength),
                subjectId
            );

            await using var reader = await lockCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            record = await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? _ReadAuthenticator(reader, offset: 0, storeNow: null)
                : null;
        }

        if (record is null)
        {
            return null;
        }

        // Read after the lock, so a wait for another unit counts toward the setup's lifetime.
        await using var nowCommand = _Command(connection, transaction, _nowSql);
        var storeNow = await nowCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);

        return record with
        {
            StoreNow = _ConvertToDateTimeOffset(storeNow!),
        };
    }

    public async Task<DateTimeOffset?> TryConfirmEnlistedAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        Guid enrollmentId,
        long matchedStep,
        IReadOnlyList<ReadOnlyMemory<byte>> recoveryCodeHashes,
        TimeSpan setupLifetime,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        Argument.IsNotEmpty(enrollmentId);
        Argument.IsNotNull(recoveryCodeHashes);
        Argument.IsPositive(setupLifetime);
        var (connection, transaction) = _RequireLive(unitOfWork);

        return await _ConfirmAsync(
                connection,
                transaction,
                subjectId,
                enrollmentId,
                matchedStep,
                recoveryCodeHashes,
                setupLifetime,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<bool> TryAdvanceStepEnlistedAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        Guid enrollmentId,
        long step,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        Argument.IsNotEmpty(enrollmentId);
        var (connection, transaction) = _RequireLive(unitOfWork);

        return await _AdvanceStepAsync(connection, transaction, subjectId, enrollmentId, step, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<TotpRecoveryCodeConsumeResult?> TryConsumeRecoveryCodeEnlistedAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        ReadOnlyMemory<byte> codeHash,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        var (connection, transaction) = _RequireLive(unitOfWork);

        return await _ConsumeRecoveryCodeAsync(connection, transaction, subjectId, codeHash, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<bool> ReplaceRecoveryCodesEnlistedAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        IReadOnlyList<ReadOnlyMemory<byte>> codeHashes,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        Argument.IsNotNull(codeHashes);
        var (connection, transaction) = _RequireLive(unitOfWork);

        return await _ReplaceRecoveryCodesAsync(connection, transaction, subjectId, codeHashes, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<bool> DisableEnlistedAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        var (connection, transaction) = _RequireLive(unitOfWork);

        return await _DisableAsync(connection, transaction, subjectId, cancellationToken).ConfigureAwait(false);
    }

    private (DbConnection Connection, DbTransaction Transaction) _RequireLive(IUnitOfWork unitOfWork)
    {
        return RelationalEnlistment.RequireLive(
            unitOfWork,
            _dialect.ConnectionType,
            _dialect.TransactionType,
            _packageName,
            _Operation
        );
    }

    private async Task<DateTimeOffset?> _ConfirmAsync(
        DbConnection connection,
        DbTransaction transaction,
        string subjectId,
        Guid enrollmentId,
        long matchedStep,
        IReadOnlyList<ReadOnlyMemory<byte>> recoveryCodeHashes,
        TimeSpan setupLifetime,
        CancellationToken ct
    )
    {
        DateTimeOffset? confirmedAt = null;

        await using (var confirmCmd = _Command(connection, transaction, _confirmSql))
        {
            _dialect.AddParameter(
                confirmCmd,
                "SubjectId",
                SqlColumnType.KeyText(TotpFieldLimits.SubjectIdMaxLength),
                subjectId
            );
            _dialect.AddParameter(confirmCmd, "EnrollmentId", SqlColumnType.Guid, enrollmentId);
            _dialect.AddParameter(confirmCmd, "MatchedStep", SqlColumnType.Int64, matchedStep);
            _dialect.AddDuration(confirmCmd, "SetupLifetime", SqlPortable.Truncate(setupLifetime));

            await using var reader = await confirmCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);

            if (
                await reader.ReadAsync(ct).ConfigureAwait(false)
                && Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture) != 0
            )
            {
                confirmedAt = _ReadDateTimeOffset(reader, 1);
            }
        }

        if (confirmedAt is null)
        {
            return null;
        }

        await _ReplaceRecoveryCodesCoreAsync(connection, transaction, subjectId, recoveryCodeHashes, ct)
            .ConfigureAwait(false);

        return confirmedAt;
    }

    private async Task<bool> _AdvanceStepAsync(
        DbConnection connection,
        DbTransaction transaction,
        string subjectId,
        Guid enrollmentId,
        long step,
        CancellationToken ct
    )
    {
        await using var command = _Command(connection, transaction, _advanceStepSql);
        _dialect.AddParameter(
            command,
            "SubjectId",
            SqlColumnType.KeyText(TotpFieldLimits.SubjectIdMaxLength),
            subjectId
        );
        _dialect.AddParameter(command, "EnrollmentId", SqlColumnType.Guid, enrollmentId);
        _dialect.AddParameter(command, "Step", SqlColumnType.Int64, step);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            && Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture) != 0;
    }

    private async Task<TotpRecoveryCodeConsumeResult?> _ConsumeRecoveryCodeAsync(
        DbConnection connection,
        DbTransaction transaction,
        string subjectId,
        ReadOnlyMemory<byte> codeHash,
        CancellationToken ct
    )
    {
        string? tenantId = null;
        Guid? enrollmentId = null;

        await using (var lockCmd = _Command(connection, transaction, _lockConfirmedForConsumeSql))
        {
            _dialect.AddParameter(
                lockCmd,
                "SubjectId",
                SqlColumnType.KeyText(TotpFieldLimits.SubjectIdMaxLength),
                subjectId
            );

            await using var reader = await lockCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);

            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                tenantId = await reader.IsDBNullAsync(0, ct).ConfigureAwait(false) ? null : reader.GetString(0);
                enrollmentId = reader.GetGuid(1);
            }
        }

        if (enrollmentId is null)
        {
            return null;
        }

        await using var deleteCmd = _Command(connection, transaction, _deleteSingleRecoveryCodeSql);
        _dialect.AddParameter(
            deleteCmd,
            "SubjectId",
            SqlColumnType.KeyText(TotpFieldLimits.SubjectIdMaxLength),
            subjectId
        );
        _dialect.AddParameter(
            deleteCmd,
            "CodeHash",
            SqlColumnType.FixedBinary(TotpFieldLimits.RecoveryCodeHashBytes),
            codeHash
        );

        var affected = await deleteCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        return affected == 1
            ? new TotpRecoveryCodeConsumeResult
            {
                SubjectId = subjectId,
                TenantId = tenantId,
                EnrollmentId = enrollmentId.Value,
            }
            : null;
    }

    private async Task<bool> _ReplaceRecoveryCodesAsync(
        DbConnection connection,
        DbTransaction transaction,
        string subjectId,
        IReadOnlyList<ReadOnlyMemory<byte>> codeHashes,
        CancellationToken ct
    )
    {
        var confirmed = false;

        await using (var lockCmd = _Command(connection, transaction, _lockConfirmedSql))
        {
            _dialect.AddParameter(
                lockCmd,
                "SubjectId",
                SqlColumnType.KeyText(TotpFieldLimits.SubjectIdMaxLength),
                subjectId
            );

            await using var reader = await lockCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            confirmed =
                await reader.ReadAsync(ct).ConfigureAwait(false)
                && !await reader.IsDBNullAsync(0, ct).ConfigureAwait(false);
        }

        if (!confirmed)
        {
            return false;
        }

        await _ReplaceRecoveryCodesCoreAsync(connection, transaction, subjectId, codeHashes, ct).ConfigureAwait(false);

        return true;
    }

    private async Task<bool> _DisableAsync(
        DbConnection connection,
        DbTransaction transaction,
        string subjectId,
        CancellationToken ct
    )
    {
        await using var deleteAuth = _Command(connection, transaction, _deleteAuthenticatorSql);
        _dialect.AddParameter(
            deleteAuth,
            "SubjectId",
            SqlColumnType.KeyText(TotpFieldLimits.SubjectIdMaxLength),
            subjectId
        );

        var deleted = await deleteAuth.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return deleted > 0;
    }

    private async Task<TotpAuthenticatorStoreRecord?> _GetAsync(
        DbConnection connection,
        string subjectId,
        CancellationToken ct
    )
    {
        await using var command = _Command(connection, transaction: null, _getSql);
        _dialect.AddParameter(
            command,
            "SubjectId",
            SqlColumnType.KeyText(TotpFieldLimits.SubjectIdMaxLength),
            subjectId
        );

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? _ReadAuthenticator(reader, offset: 0, storeNow: _ReadDateTimeOffset(reader, 8))
            : null;
    }

    private string _BuildSubjectLockKey(string subjectId)
    {
        var input = string.Create(
            CultureInfo.InvariantCulture,
            $"{_authenticatorsTable}|{subjectId.Length}:{subjectId}"
        );
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return "auth:totp:" + Convert.ToHexStringLower(digest);
    }

    private void _BindPendingParameters(DbCommand command, TotpStorePendingRequest request)
    {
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
        _dialect.AddParameter(command, "EnrollmentId", SqlColumnType.Guid, request.EnrollmentId);
        _dialect.AddParameter(command, "EncryptedSecret", SqlColumnType.Binary, request.EncryptedSecret);
        _dialect.AddParameter(command, "SetupSessionId", SqlColumnType.Guid, request.SetupSessionId);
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

    private async Task<T> _RunReadAsync<T>(
        string operation,
        Func<DbConnection, CancellationToken, Task<T>> body,
        CancellationToken cancellationToken
    )
    {
        return await SqlAutonomousRead
            .RunAsync(
                operation,
                () => _dialect.CreateConnection(_options.ConnectionString),
                body,
                _timeProvider,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<T> _RunAsync<T>(
        string operation,
        Func<DbConnection, DbTransaction, CancellationToken, Task<T>> body,
        CancellationToken cancellationToken
    )
    {
        return await SqlAutonomousTransaction
            .RunAsync(
                operation,
                () => _dialect.CreateConnection(_options.ConnectionString),
                body,
                _timeProvider,
                cancellationToken
            )
            .ConfigureAwait(false);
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
        DateTimeOffset? storeNow
    )
    {
        var setupAt = _ReadDateTimeOffset(reader, offset + 4);

        return new TotpAuthenticatorStoreRecord
        {
            SubjectId = reader.GetString(offset + 0),
            TenantId = reader.IsDBNull(offset + 1) ? null : reader.GetString(offset + 1),
            EnrollmentId = reader.GetGuid(offset + 2),
            EncryptedSecret = (byte[])reader.GetValue(offset + 3),
            SetupAt = setupAt,
            ConfirmedAt = reader.IsDBNull(offset + 5) ? null : _ReadDateTimeOffset(reader, offset + 5),
            SetupSessionId = reader.IsDBNull(offset + 6) ? null : reader.GetGuid(offset + 6),
            LastUsedStep = reader.IsDBNull(offset + 7) ? null : reader.GetInt64(offset + 7),
            StoreNow = storeNow ?? setupAt,
        };
    }

    private static DateTimeOffset _ReadDateTimeOffset(DbDataReader reader, int ordinal) =>
        _ConvertToDateTimeOffset(reader.GetValue(ordinal));

    private static DateTimeOffset _ConvertToDateTimeOffset(object value)
    {
        return value switch
        {
            DateTimeOffset dto => dto.ToUniversalTime(),
            DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
            _ => throw new InvalidOperationException($"Unexpected timestamp column type '{value.GetType().Name}'."),
        };
    }
}
#pragma warning restore CA2100
