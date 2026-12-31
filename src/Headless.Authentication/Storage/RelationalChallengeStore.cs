// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Headless.Authentication.Internal;
using Headless.Checks;
using Headless.Sql;
using Headless.UnitOfWork;

namespace Headless.Authentication;

/// <summary>
/// Shared relational challenge store written once against <see cref="ISqlDialect"/>. Evaluates expiry on the store
/// clock, distinguishes revoked challenges from consumed ones, supports non-consuming peek and expected-target checks,
/// and performs attempt increment and consumption in one atomic SQL statement.
/// </summary>
#pragma warning disable CA2100 // SQL text comes from ISqlDialect over validated schema/table names; all values are parameters.
internal sealed class RelationalChallengeStore : IEnlistableChallengeStore
{
    private static readonly ReadOnlyMemory<byte> _ReplaySentinelHash = Enumerable.Repeat((byte)0x5A, 32).ToArray();

    private const string _Operation = "authentication challenge";

    private readonly ISqlDialect _dialect;
    private readonly RelationalAuthenticationOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly string _packageName;
    private readonly string _table;
    private readonly ChallengeColumns _c;
    private readonly string _insertSql;
    private readonly string _acquireReplayMarkerSql;
    private readonly string _createLockSql;
    private readonly string _invalidateExactWithTenantSql;
    private readonly string _invalidateExactNullTenantSql;
    private readonly string _invalidateSubjectNullTenantSql;
    private readonly string _revokeByTargetWithTenantSql;
    private readonly string _revokeByTargetAllTenantsSql;
    private readonly string _revokeBySubjectWithTenantSql;
    private readonly string _revokeBySubjectAllTenantsSql;
    private readonly string _getSql;
    private readonly string _peekSql;
    private readonly string _lockedReadSql;
    private readonly string _isExpiredSql;
    private readonly string _findLatestByTargetWithTenantSql;
    private readonly string _findLatestByTargetAllTenantsSql;
    private readonly string _recordCols;
    private readonly string _countFailedAttemptSql;
    private readonly string[] _purgeArmSqls;
    private int _purgeArmOffset;

    public RelationalChallengeStore(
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

        _table = dialect.Qualify(options.Schema, options.ChallengesTableName);
        _c = new ChallengeColumns(dialect);
        var c = _c;

        var expiresExpr = dialect.ShiftByDuration(SqlDialectTokens.Now, "TimeToLive");

        string[] insertCols =
        [
            c.ChallengeId,
            c.TenantId,
            c.Purpose,
            c.Target,
            c.SubjectId,
            c.SubjectStampHash,
            c.SecretHash,
            c.KeyId,
            c.Attempts,
            c.MaxAttempts,
            c.CreatedAt,
            c.ExpiresAt,
            c.ConsumedAt,
            c.RevokedAt,
            c.MetadataJson,
        ];

        _insertSql = dialect.Render(
            new SqlInsert(
                _table,
                insertCols,
                [
                    "@ChallengeId",
                    "@TenantId",
                    "@Purpose",
                    "@Target",
                    "@SubjectId",
                    "@SubjectStampHash",
                    "@SecretHash",
                    "@KeyId",
                    "0",
                    "@MaxAttempts",
                    SqlDialectTokens.Now,
                    expiresExpr,
                    "NULL",
                    "NULL",
                    "@MetadataJson",
                ],
                [c.CreatedAt, c.ExpiresAt]
            )
        );

        var windowExpiresExpr = dialect.ShiftByDuration(SqlDialectTokens.Now, "Window");
        _acquireReplayMarkerSql = dialect.Render(
            new SqlUpsert(
                _table,
                [new(c.ChallengeId, "ChallengeId")],
                [
                    c.TenantId,
                    c.Purpose,
                    c.Target,
                    c.SubjectId,
                    c.SecretHash,
                    c.KeyId,
                    c.Attempts,
                    c.MaxAttempts,
                    c.CreatedAt,
                    c.ExpiresAt,
                    c.ConsumedAt,
                    c.RevokedAt,
                    c.MetadataJson,
                ],
                [
                    "NULL",
                    "@Purpose",
                    "@Target",
                    "@SubjectId",
                    "@SecretHash",
                    "@KeyId",
                    "0",
                    "1",
                    SqlDialectTokens.Now,
                    windowExpiresExpr,
                    "NULL",
                    "NULL",
                    "NULL",
                ],
                $"{c.CreatedAt} = {SqlDialectTokens.Now}, {c.ExpiresAt} = {windowExpiresExpr}, {c.ConsumedAt} = NULL, {c.RevokedAt} = NULL",
                $"{SqlDialectTokens.Stored}.{c.ExpiresAt} <= {SqlDialectTokens.Now}",
                []
            )
        );

        // On a small table SQL Server prefers a heap scan, which waits on every row an open unit of work has written.
        // Seeking keeps a revoke waiting only on the challenges it is about. SQL Server refuses the hint on the UPDATE
        // target itself, so the table is named again in a FROM clause.
        var revoke = string.Equals(dialect.DisplayName, "PostgreSQL", StringComparison.OrdinalIgnoreCase)
            ? $"UPDATE {_table} SET {c.RevokedAt} = {SqlDialectTokens.Now} "
            : $"UPDATE t SET {c.RevokedAt} = {SqlDialectTokens.Now} FROM {_table} AS t WITH (FORCESEEK) ";
        var activePredicate = $"{c.ConsumedAt} IS NULL AND {c.RevokedAt} IS NULL";

        // Exact tenant match used when CreateAsync invalidates earlier challenges for the same (purpose, target, tenant).
        _createLockSql = dialect.Render(new SqlTransactionLock(["LockKey"]));
        _invalidateExactWithTenantSql = dialect.Render(
            new SqlClockedStatement(
                $"{revoke}WHERE {c.Purpose} = @Purpose AND {c.Target} = @Target AND {c.TenantId} = @TenantId AND {activePredicate};"
            )
        );

        _invalidateExactNullTenantSql = dialect.Render(
            new SqlClockedStatement(
                $"{revoke}WHERE {c.Purpose} = @Purpose AND {c.Target} = @Target AND {c.TenantId} IS NULL AND {activePredicate};"
            )
        );

        // Explicit RevokeByTargetAsync: null tenantId matches across all tenants, matching VerifyByTargetAsync semantics.
        _revokeByTargetWithTenantSql = _invalidateExactWithTenantSql;
        _revokeByTargetAllTenantsSql = dialect.Render(
            new SqlClockedStatement(
                $"{revoke}WHERE {c.Purpose} = @Purpose AND {c.Target} = @Target AND {activePredicate};"
            )
        );

        _revokeBySubjectWithTenantSql = dialect.Render(
            new SqlClockedStatement(
                $"{revoke}WHERE {c.Purpose} = @Purpose AND {c.SubjectId} = @SubjectId AND {c.SubjectId} IS NOT NULL AND {c.TenantId} = @TenantId AND {activePredicate};"
            )
        );

        _revokeBySubjectAllTenantsSql = dialect.Render(
            new SqlClockedStatement(
                $"{revoke}WHERE {c.Purpose} = @Purpose AND {c.SubjectId} = @SubjectId AND {c.SubjectId} IS NOT NULL AND {activePredicate};"
            )
        );

        // Issuing supersedes only its own tenant's challenges, so a null tenant matches rows without one, unlike a revoke.
        _invalidateSubjectNullTenantSql = dialect.Render(
            new SqlClockedStatement(
                $"{revoke}WHERE {c.Purpose} = @Purpose AND {c.SubjectId} = @SubjectId AND {c.SubjectId} IS NOT NULL AND {c.TenantId} IS NULL AND {activePredicate};"
            )
        );

        var recordCols =
            $"{c.ChallengeId}, {c.TenantId}, {c.Purpose}, {c.Target}, {c.SubjectId}, "
            + $"{c.Attempts}, {c.MaxAttempts}, {c.CreatedAt}, {c.ExpiresAt}, {c.ConsumedAt}, {c.RevokedAt}, {c.MetadataJson}";

        _recordCols = recordCols;
        _getSql = $"SELECT {recordCols} FROM {_table} WHERE {c.ChallengeId} = @ChallengeId;";

        // No expiry predicate: counting a guess on a challenge that just expired changes nothing it can still do.
        _countFailedAttemptSql =
            $"UPDATE {_table} SET {c.Attempts} = {c.Attempts} + 1 "
            + $"WHERE {c.ChallengeId} = @ChallengeId AND {activePredicate} AND {c.Attempts} < {c.MaxAttempts};";

        _peekSql = dialect.Render(
            new SqlClockedStatement(
                $"SELECT {recordCols}, {c.SecretHash}, {c.SubjectStampHash}, CASE WHEN {c.ExpiresAt} <= {SqlDialectTokens.Now} THEN 1 ELSE 0 END "
                    + $"FROM {_table} WHERE {c.ChallengeId} = @ChallengeId;"
            )
            {
                ReadsOneRow = true,
            }
        );

        _lockedReadSql = dialect.Render(
            new SqlLockedRead(
                _table,
                [new(c.ChallengeId, "ChallengeId")],
                [c.TenantId, c.Purpose, c.Target, c.Attempts, c.MaxAttempts, c.ConsumedAt, c.RevokedAt]
            )
        );

        _isExpiredSql = dialect.Render(
            new SqlClockedStatement(
                $"SELECT CASE WHEN {c.ExpiresAt} <= {SqlDialectTokens.Now} THEN 1 ELSE 0 END FROM {_table} WHERE {c.ChallengeId} = @ChallengeId;"
            )
            {
                ReadsOneRow = true,
            }
        );

        _findLatestByTargetWithTenantSql =
            $"SELECT {c.ChallengeId}, {c.KeyId} FROM {_table} "
            + $"WHERE {c.Purpose} = @Purpose AND {c.Target} = @Target AND {c.TenantId} = @TenantId "
            + $"ORDER BY CASE WHEN {activePredicate} THEN 0 ELSE 1 END ASC, {c.CreatedAt} DESC "
            + $"{dialect.Limit("Limit")};";

        _findLatestByTargetAllTenantsSql =
            $"SELECT {c.ChallengeId}, {c.KeyId} FROM {_table} "
            + $"WHERE {c.Purpose} = @Purpose AND {c.Target} = @Target "
            + $"ORDER BY CASE WHEN {activePredicate} THEN 0 ELSE 1 END ASC, {c.CreatedAt} DESC "
            + $"{dialect.Limit("Limit")};";

        // Three single-predicate arms so every arm seeks its own timestamp index (expires_at, consumed_at, or
        // revoked_at), and consumed/revoked challenges inside ConsumedRetention are never deleted early by expires_at.
        var cutoff = dialect.ShiftByDuration(SqlDialectTokens.Now, "Retention", subtract: true);
        PurgeExpiredSql = dialect.Render(
            new SqlDeleteBatch(
                _table,
                [c.ChallengeId],
                $"{c.ConsumedAt} IS NULL AND {c.RevokedAt} IS NULL AND {c.ExpiresAt} <= {cutoff}",
                "BatchSize"
            )
            {
                Seek = true,
            }
        );
        PurgeConsumedSql = dialect.Render(
            new SqlDeleteBatch(
                _table,
                [c.ChallengeId],
                $"{c.ConsumedAt} IS NOT NULL AND {c.ConsumedAt} <= {cutoff}",
                "BatchSize"
            )
            {
                Seek = true,
            }
        );
        PurgeRevokedSql = dialect.Render(
            new SqlDeleteBatch(
                _table,
                [c.ChallengeId],
                $"{c.RevokedAt} IS NOT NULL AND {c.RevokedAt} <= {cutoff}",
                "BatchSize"
            )
            {
                Seek = true,
            }
        );
        _purgeArmSqls = [PurgeExpiredSql, PurgeConsumedSql, PurgeRevokedSql];
    }

    internal string PurgeExpiredSql { get; }

    internal string PurgeConsumedSql { get; }

    internal string PurgeRevokedSql { get; }

    public Task<ChallengeRecord> CreateAsync(ChallengeStoreCreateRequest request, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(request);

        return _RunAsync(
            "auth.challenge.create",
            (connection, transaction, ct) => _CreateAsync(connection, transaction, request, ct),
            cancellationToken
        );
    }

    private async Task<ChallengeRecord> _CreateAsync(
        DbConnection connection,
        DbTransaction transaction,
        ChallengeStoreCreateRequest request,
        CancellationToken cancellationToken
    )
    {
        await _LockSupersededAsync(connection, transaction, request, cancellationToken).ConfigureAwait(false);

        if (request.InvalidateExistingForSubject)
        {
            await _RevokeBySubjectAsync(
                    connection,
                    transaction,
                    request.TenantId is not null ? _revokeBySubjectWithTenantSql : _invalidateSubjectNullTenantSql,
                    request.Purpose,
                    Argument.IsNotNull(request.SubjectId),
                    request.TenantId,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        if (request.InvalidateExistingForTarget)
        {
            var sql = request.TenantId is not null ? _invalidateExactWithTenantSql : _invalidateExactNullTenantSql;
            await using var inv = _Command(connection, transaction, sql);
            _dialect.AddParameter(
                inv,
                "Purpose",
                SqlColumnType.KeyText(ChallengeFieldLimits.PurposeMaxLength),
                request.Purpose
            );
            _dialect.AddParameter(
                inv,
                "Target",
                SqlColumnType.KeyText(ChallengeFieldLimits.TargetMaxLength),
                request.Target
            );

            if (request.TenantId is not null)
            {
                _dialect.AddParameter(
                    inv,
                    "TenantId",
                    SqlColumnType.KeyText(ChallengeFieldLimits.TenantIdMaxLength),
                    request.TenantId
                );
            }

            await inv.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var metadataJson = AuthenticationJsonSerializer.SerializeMetadata(request.Metadata);

        await using var command = _Command(connection, transaction, _insertSql);
        _dialect.AddParameter(command, "ChallengeId", SqlColumnType.Guid, request.ChallengeId);
        _dialect.AddParameter(
            command,
            "TenantId",
            SqlColumnType.KeyText(ChallengeFieldLimits.TenantIdMaxLength),
            request.TenantId
        );
        _dialect.AddParameter(
            command,
            "Purpose",
            SqlColumnType.KeyText(ChallengeFieldLimits.PurposeMaxLength),
            request.Purpose
        );
        _dialect.AddParameter(
            command,
            "Target",
            SqlColumnType.KeyText(ChallengeFieldLimits.TargetMaxLength),
            request.Target
        );
        _dialect.AddParameter(
            command,
            "SubjectId",
            SqlColumnType.KeyText(ChallengeFieldLimits.SubjectIdMaxLength),
            request.SubjectId
        );
        _dialect.AddParameter(command, "SubjectStampHash", SqlColumnType.FixedBinary(32), request.SubjectStampHash);
        _dialect.AddParameter(command, "SecretHash", SqlColumnType.FixedBinary(32), request.SecretHash);
        _dialect.AddParameter(
            command,
            "KeyId",
            SqlColumnType.KeyText(ChallengeFieldLimits.KeyIdMaxLength),
            request.KeyId
        );
        _dialect.AddParameter(command, "MaxAttempts", SqlColumnType.Int32, request.MaxAttempts);
        _dialect.AddDuration(command, "TimeToLive", request.TimeToLive);
        _dialect.AddParameter(command, "MetadataJson", SqlColumnType.Json, metadataJson);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Challenge insert returned no row.");
        }

        var createdAt = await reader.GetFieldValueAsync<DateTimeOffset>(0, cancellationToken).ConfigureAwait(false);
        var expiresAt = await reader.GetFieldValueAsync<DateTimeOffset>(1, cancellationToken).ConfigureAwait(false);

        return new ChallengeRecord
        {
            ChallengeId = request.ChallengeId,
            TenantId = request.TenantId,
            Purpose = request.Purpose,
            Target = request.Target,
            SubjectId = request.SubjectId,
            Attempts = 0,
            MaxAttempts = request.MaxAttempts,
            CreatedAt = createdAt,
            ExpiresAt = expiresAt,
            ConsumedAt = null,
            RevokedAt = null,
            Metadata = request.Metadata,
        };
    }

    // Takes every lock before the first row update, and the subject's first. Two issues for one subject then serialize
    // before either touches a row or a target, also when one unit issues for several targets.
    private async Task _LockSupersededAsync(
        DbConnection connection,
        DbTransaction transaction,
        ChallengeStoreCreateRequest request,
        CancellationToken cancellationToken
    )
    {
        if (request.InvalidateExistingForSubject)
        {
            await _LockCreateAsync(
                    connection,
                    transaction,
                    _BuildLockKey(
                        "auth:ch:sub:",
                        request.Purpose,
                        Argument.IsNotNull(request.SubjectId),
                        request.TenantId
                    ),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        if (request.InvalidateExistingForTarget)
        {
            await _LockCreateAsync(
                    connection,
                    transaction,
                    _BuildLockKey("auth:ch:", request.Purpose, request.Target, request.TenantId),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
    }

    private async Task _LockCreateAsync(
        DbConnection connection,
        DbTransaction transaction,
        string lockKey,
        CancellationToken cancellationToken
    )
    {
        await using var command = _Command(connection, transaction, _createLockSql);
        _dialect.AddParameter(command, "LockKey", SqlColumnType.KeyText(128), lockKey);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<ChallengeVerifyResult> VerifyAndConsumeAsync(
        ChallengeStoreVerifyRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotNullOrEmpty(request.CandidateHashes);

        return _RunAsync(
            "auth.challenge.verify",
            async (connection, transaction, ct) =>
                (await _VerifyByIdAsync(connection, transaction, request, ct).ConfigureAwait(false)).Result,
            cancellationToken
        );
    }

    private Task<ChallengeStoreVerifyOutcome> _VerifyByIdAsync(
        DbConnection connection,
        DbTransaction transaction,
        ChallengeStoreVerifyRequest request,
        CancellationToken cancellationToken
    )
    {
        return _VerifyAndConsumeCoreAsync(
            connection,
            transaction,
            request.ChallengeId,
            request.Purpose,
            request.TenantId,
            request.ExpectedTarget,
            request.CandidateHashes,
            request.SubjectStampHash,
            cancellationToken
        );
    }

    public Task<ChallengeVerifyResult> PeekAsync(
        ChallengeStoreVerifyRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotNullOrEmpty(request.CandidateHashes);

        return _RunReadAsync(
            "auth.challenge.peek",
            async (connection, ct) =>
            {
                await using var command = _Command(connection, transaction: null, _peekSql);
                _dialect.AddParameter(command, "ChallengeId", SqlColumnType.Guid, request.ChallengeId);
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.NotFound);
                }

                var record = await _ReadChallengeAsync(reader, startOrdinal: 0, ct).ConfigureAwait(false);
                var storedHash = await reader.GetFieldValueAsync<byte[]>(12, ct).ConfigureAwait(false);
                var storedStampHash = await reader.IsDBNullAsync(13, ct).ConfigureAwait(false)
                    ? null
                    : await reader.GetFieldValueAsync<byte[]>(13, ct).ConfigureAwait(false);
                var isExpired = Convert.ToInt32(reader.GetValue(14), CultureInfo.InvariantCulture) == 1;

                if (!string.Equals(record.Purpose, request.Purpose, StringComparison.Ordinal))
                {
                    return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.NotFound);
                }

                if (
                    request.TenantId is not null
                    && !string.Equals(record.TenantId, request.TenantId, StringComparison.Ordinal)
                )
                {
                    return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.NotFound);
                }

                if (
                    request.ExpectedTarget is not null
                    && !string.Equals(record.Target, request.ExpectedTarget, StringComparison.Ordinal)
                )
                {
                    return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.TargetMismatch);
                }

                if (record.RevokedAt is not null)
                {
                    return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.Revoked);
                }

                if (record.ConsumedAt is not null)
                {
                    return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.AlreadyConsumed);
                }

                if (isExpired)
                {
                    return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.Expired);
                }

                if (record.Attempts >= record.MaxAttempts)
                {
                    return ChallengeVerifyResult.Failure(
                        ChallengeVerifyFailureReason.MaxAttemptsExceeded,
                        remainingAttempts: 0
                    );
                }

                if (!ChallengeRequests.MatchesAny(storedHash, request.CandidateHashes))
                {
                    return ChallengeVerifyResult.Failure(
                        ChallengeVerifyFailureReason.InvalidSecret,
                        remainingAttempts: Math.Max(0, record.MaxAttempts - record.Attempts)
                    );
                }

                return ChallengeRequests.MatchesStamp(storedStampHash, request.SubjectStampHash)
                    ? ChallengeVerifyResult.Success(record)
                    : ChallengeVerifyResult.Failure(
                        ChallengeVerifyFailureReason.SubjectStampChanged,
                        remainingAttempts: Math.Max(0, record.MaxAttempts - record.Attempts)
                    );
            },
            cancellationToken
        );
    }

    public Task<ChallengeVerifyResult> VerifyAndConsumeByTargetAsync(
        ChallengeStoreVerifyByTargetRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);

        return _RunAsync(
            "auth.challenge.verify_by_target",
            async (connection, transaction, ct) =>
                (await _VerifyByTargetAsync(connection, transaction, request, ct).ConfigureAwait(false)).Result,
            cancellationToken
        );
    }

    private async Task<ChallengeStoreVerifyOutcome> _VerifyByTargetAsync(
        DbConnection connection,
        DbTransaction transaction,
        ChallengeStoreVerifyByTargetRequest request,
        CancellationToken ct
    )
    {
        var purpose = Argument.IsNotNullOrWhiteSpace(request.Purpose);
        var target = Argument.IsNotNullOrWhiteSpace(request.Target);
        var tenantId = request.TenantId;
        var computeCandidateHashes = Argument.IsNotNull(request.ComputeCandidateHashes);
        Guid challengeId;
        string keyId;

        var findSql = tenantId is not null ? _findLatestByTargetWithTenantSql : _findLatestByTargetAllTenantsSql;

        await using (var findCommand = _Command(connection, transaction, findSql))
        {
            _dialect.AddParameter(
                findCommand,
                "Purpose",
                SqlColumnType.KeyText(ChallengeFieldLimits.PurposeMaxLength),
                purpose
            );
            _dialect.AddParameter(
                findCommand,
                "Target",
                SqlColumnType.KeyText(ChallengeFieldLimits.TargetMaxLength),
                target
            );

            if (tenantId is not null)
            {
                _dialect.AddParameter(
                    findCommand,
                    "TenantId",
                    SqlColumnType.KeyText(ChallengeFieldLimits.TenantIdMaxLength),
                    tenantId
                );
            }

            _dialect.AddParameter(findCommand, "Limit", SqlColumnType.Int32, 1);

            await using var reader = await findCommand.ExecuteReaderAsync(ct).ConfigureAwait(false);

            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return new ChallengeStoreVerifyOutcome
                {
                    Result = ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.NotFound),
                };
            }

            challengeId = reader.GetGuid(0);
            keyId = reader.GetString(1);
        }

        var candidateHashes = computeCandidateHashes(challengeId, keyId);

        if (candidateHashes.Count == 0)
        {
            return new ChallengeStoreVerifyOutcome
            {
                Result = ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.InvalidSecret),
            };
        }

        return await _VerifyAndConsumeCoreAsync(
                connection,
                transaction,
                challengeId,
                purpose,
                tenantId,
                expectedTarget: null,
                candidateHashes,
                request.SubjectStampHash,
                ct
            )
            .ConfigureAwait(false);
    }

    public Task<ChallengeRecord?> GetAsync(Guid challengeId, CancellationToken cancellationToken)
    {
        return _RunReadAsync(
            "auth.challenge.get",
            async (connection, ct) =>
            {
                await using var command = _Command(connection, transaction: null, _getSql);
                _dialect.AddParameter(command, "ChallengeId", SqlColumnType.Guid, challengeId);
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

                return await reader.ReadAsync(ct).ConfigureAwait(false)
                    ? await _ReadChallengeAsync(reader, startOrdinal: 0, ct).ConfigureAwait(false)
                    : null;
            },
            cancellationToken
        );
    }

    public Task<int> RevokeByTargetAsync(
        string purpose,
        string target,
        string? tenantId,
        CancellationToken cancellationToken
    )
    {
        return _RunAsync(
            "auth.challenge.revoke_by_target",
            (connection, transaction, ct) =>
                _RevokeByTargetAsync(connection, transaction, purpose, target, tenantId, ct),
            cancellationToken
        );
    }

    private async Task<int> _RevokeByTargetAsync(
        DbConnection connection,
        DbTransaction transaction,
        string purpose,
        string target,
        string? tenantId,
        CancellationToken cancellationToken
    )
    {
        var sql = tenantId is not null ? _revokeByTargetWithTenantSql : _revokeByTargetAllTenantsSql;
        await using var command = _Command(connection, transaction, sql);
        _dialect.AddParameter(
            command,
            "Purpose",
            SqlColumnType.KeyText(ChallengeFieldLimits.PurposeMaxLength),
            purpose
        );
        _dialect.AddParameter(command, "Target", SqlColumnType.KeyText(ChallengeFieldLimits.TargetMaxLength), target);

        if (tenantId is not null)
        {
            _dialect.AddParameter(
                command,
                "TenantId",
                SqlColumnType.KeyText(ChallengeFieldLimits.TenantIdMaxLength),
                tenantId
            );
        }

        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<int> RevokeBySubjectAsync(
        string purpose,
        string subjectId,
        string? tenantId,
        CancellationToken cancellationToken
    )
    {
        return _RunAsync(
            "auth.challenge.revoke_by_subject",
            (connection, transaction, ct) =>
                _RevokeBySubjectAsync(
                    connection,
                    transaction,
                    _RevokeBySubjectSql(tenantId),
                    purpose,
                    subjectId,
                    tenantId,
                    ct
                ),
            cancellationToken
        );
    }

    // An explicit revoke with a null tenant matches across all tenants.
    private string _RevokeBySubjectSql(string? tenantId) =>
        tenantId is not null ? _revokeBySubjectWithTenantSql : _revokeBySubjectAllTenantsSql;

    private async Task<int> _RevokeBySubjectAsync(
        DbConnection connection,
        DbTransaction transaction,
        string sql,
        string purpose,
        string subjectId,
        string? tenantId,
        CancellationToken cancellationToken
    )
    {
        await using var command = _Command(connection, transaction, sql);
        _dialect.AddParameter(
            command,
            "Purpose",
            SqlColumnType.KeyText(ChallengeFieldLimits.PurposeMaxLength),
            purpose
        );
        _dialect.AddParameter(
            command,
            "SubjectId",
            SqlColumnType.KeyText(ChallengeFieldLimits.SubjectIdMaxLength),
            subjectId
        );

        if (tenantId is not null)
        {
            _dialect.AddParameter(
                command,
                "TenantId",
                SqlColumnType.KeyText(ChallengeFieldLimits.TenantIdMaxLength),
                tenantId
            );
        }

        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<ChallengePage> ListForSubjectsAsync(ChallengeListQuery query, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(query);

        var c = _c;
        var filters = new List<string>
        {
            $"{c.Purpose} = @Purpose",
            _dialect.InList(c.SubjectId, "SubjectIds", SqlColumnType.KeyText(ChallengeFieldLimits.SubjectIdMaxLength)),
        };

        if (query.TenantId is not null)
        {
            filters.Add($"{c.TenantId} = @TenantId");
        }

        if (!query.IncludeEnded)
        {
            filters.Add(
                $"{c.ConsumedAt} IS NULL AND {c.RevokedAt} IS NULL AND {c.ExpiresAt} > {SqlDialectTokens.Now} AND {c.Attempts} < {c.MaxAttempts}"
            );
        }

        var where = string.Join(" AND ", filters);
        var countSql = $"SELECT COUNT(*) FROM {_table} WHERE {where};";
        var pageSql =
            $"SELECT {_recordCols} FROM {_table} WHERE {where} "
            + $"ORDER BY {c.CreatedAt} DESC, {c.ChallengeId} DESC {_dialect.Limit("Limit", "Offset")};";

        if (!query.IncludeEnded)
        {
            countSql = _dialect.Render(new SqlClockedStatement(countSql));
            pageSql = _dialect.Render(new SqlClockedStatement(pageSql));
        }

        var subjectIds = query.SubjectIds as IReadOnlyList<string> ?? [.. query.SubjectIds];

        return _RunReadAsync(
            "auth.challenge.list_for_subjects",
            async (connection, ct) =>
            {
                int total;

                await using (var countCommand = _Command(connection, transaction: null, countSql))
                {
                    _BindListFilter(countCommand, query, subjectIds);
                    total = Convert.ToInt32(
                        await countCommand.ExecuteScalarAsync(ct).ConfigureAwait(false),
                        CultureInfo.InvariantCulture
                    );
                }

                var items = new List<ChallengeRecord>();

                if (total > 0 && query.Offset < total)
                {
                    await using var pageCommand = _Command(connection, transaction: null, pageSql);
                    _BindListFilter(pageCommand, query, subjectIds);
                    _dialect.AddParameter(pageCommand, "Limit", SqlColumnType.Int32, query.Limit);
                    _dialect.AddParameter(pageCommand, "Offset", SqlColumnType.Int32, query.Offset);
                    await using var reader = await pageCommand.ExecuteReaderAsync(ct).ConfigureAwait(false);

                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        items.Add(await _ReadChallengeAsync(reader, startOrdinal: 0, ct).ConfigureAwait(false));
                    }
                }

                return new ChallengePage { Items = items, TotalCount = total };
            },
            cancellationToken
        );
    }

    private void _BindListFilter(DbCommand command, ChallengeListQuery query, IReadOnlyList<string> subjectIds)
    {
        _dialect.AddParameter(
            command,
            "Purpose",
            SqlColumnType.KeyText(ChallengeFieldLimits.PurposeMaxLength),
            query.Purpose
        );
        _dialect.AddListParameter(
            command,
            "SubjectIds",
            SqlColumnType.KeyText(ChallengeFieldLimits.SubjectIdMaxLength),
            subjectIds
        );

        if (query.TenantId is not null)
        {
            _dialect.AddParameter(
                command,
                "TenantId",
                SqlColumnType.KeyText(ChallengeFieldLimits.TenantIdMaxLength),
                query.TenantId
            );
        }
    }

    public Task<int> DeleteForSubjectsAsync(ChallengeDeleteRequest request, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(request);

        return _RunAsync(
            "auth.challenge.delete_for_subjects",
            (connection, transaction, ct) => _DeleteForSubjectsAsync(connection, transaction, request, ct),
            cancellationToken
        );
    }

    private async Task<int> _DeleteForSubjectsAsync(
        DbConnection connection,
        DbTransaction transaction,
        ChallengeDeleteRequest request,
        CancellationToken cancellationToken
    )
    {
        var c = _c;
        var isPostgres = string.Equals(_dialect.DisplayName, "PostgreSQL", StringComparison.OrdinalIgnoreCase);
        var prefix = isPostgres ? "" : "t.";
        var isTotpReplayPurpose = string.Equals(request.Purpose, ChallengePurpose.TotpReplay, StringComparison.Ordinal);
        var needsClock = request.Purpose is null || isTotpReplayPurpose;
        // Naming SubjectId IS NOT NULL explicitly lets SQL Server match its filtered subject index.
        List<string> filters =
        [
            $"{prefix}{c.SubjectId} IS NOT NULL",
            _dialect.InList(
                $"{prefix}{c.SubjectId}",
                "SubjectIds",
                SqlColumnType.KeyText(ChallengeFieldLimits.SubjectIdMaxLength)
            ),
        ];

        if (isPostgres)
        {
            if (request.Purpose is not null)
            {
                filters.Add($"{c.Purpose} = @Purpose");
            }

            if (isTotpReplayPurpose)
            {
                filters.Add($"{c.ExpiresAt} <= {SqlDialectTokens.Now}");
            }
            else if (request.Purpose is null)
            {
                filters.Add($"({c.Purpose} <> @TotpReplayPurpose OR {c.ExpiresAt} <= {SqlDialectTokens.Now})");
            }
        }
        else
        {
            // Keep SubjectId the only seekable predicate on SQL Server: a bare Purpose = @Purpose satisfies
            // FORCESEEK via (Purpose, SubjectId) and scans every subject of that purpose on a small table, blocking
            // on unrelated open units, and a bare ExpiresAt predicate could pick the expiry index.
            if (isTotpReplayPurpose)
            {
                filters.Add(
                    $"CASE WHEN {prefix}{c.Purpose} = @Purpose AND {prefix}{c.ExpiresAt} <= {SqlDialectTokens.Now} THEN 1 ELSE 0 END = 1"
                );
            }
            else if (request.Purpose is not null)
            {
                filters.Add($"CASE WHEN {prefix}{c.Purpose} = @Purpose THEN 1 ELSE 0 END = 1");
            }
            else
            {
                filters.Add(
                    $"CASE WHEN {prefix}{c.Purpose} = @TotpReplayPurpose AND {prefix}{c.ExpiresAt} > {SqlDialectTokens.Now} THEN 0 ELSE 1 END = 1"
                );
            }
        }

        if (request.TenantId is not null)
        {
            filters.Add($"{prefix}{c.TenantId} = @TenantId");
        }

        var where = string.Join(" AND ", filters);

        // On a small table SQL Server prefers a heap scan, which waits on unrelated uncommitted rows in open units.
        var sql = isPostgres
            ? $"DELETE FROM {_table} WHERE {where};"
            : $"DELETE t FROM {_table} AS t WITH (FORCESEEK) WHERE {where};";

        if (needsClock)
        {
            sql = _dialect.Render(new SqlClockedStatement(sql));
        }

        var subjectIds = request.SubjectIds as IReadOnlyList<string> ?? [.. request.SubjectIds];

        await using var command = _Command(connection, transaction, sql);

        if (request.Purpose is not null)
        {
            _dialect.AddParameter(
                command,
                "Purpose",
                SqlColumnType.KeyText(ChallengeFieldLimits.PurposeMaxLength),
                request.Purpose
            );
        }
        else
        {
            _dialect.AddParameter(
                command,
                "TotpReplayPurpose",
                SqlColumnType.KeyText(ChallengeFieldLimits.PurposeMaxLength),
                ChallengePurpose.TotpReplay
            );
        }

        _dialect.AddListParameter(
            command,
            "SubjectIds",
            SqlColumnType.KeyText(ChallengeFieldLimits.SubjectIdMaxLength),
            subjectIds
        );

        if (request.TenantId is not null)
        {
            _dialect.AddParameter(
                command,
                "TenantId",
                SqlColumnType.KeyText(ChallengeFieldLimits.TenantIdMaxLength),
                request.TenantId
            );
        }

        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> TryAcquireReplayMarkerAsync(
        Guid markerId,
        string purpose,
        string target,
        string? subjectId,
        TimeSpan window,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotEmpty(markerId);
        Argument.IsNotNullOrWhiteSpace(purpose);
        Argument.IsNotNullOrWhiteSpace(target);
        var truncatedWindow = ChallengeRequests.ValidateReplayMarkerWindow(window);

        return _RunAsync(
            "auth.challenge.acquire_replay_marker",
            async (connection, transaction, ct) =>
            {
                await using var command = _Command(connection, transaction, _acquireReplayMarkerSql);
                _dialect.AddParameter(command, "ChallengeId", SqlColumnType.Guid, markerId);
                _dialect.AddParameter(
                    command,
                    "Purpose",
                    SqlColumnType.KeyText(ChallengeFieldLimits.PurposeMaxLength),
                    purpose
                );
                _dialect.AddParameter(
                    command,
                    "Target",
                    SqlColumnType.KeyText(ChallengeFieldLimits.TargetMaxLength),
                    target
                );
                _dialect.AddParameter(
                    command,
                    "SubjectId",
                    SqlColumnType.KeyText(ChallengeFieldLimits.SubjectIdMaxLength),
                    subjectId
                );
                _dialect.AddParameter(command, "SecretHash", SqlColumnType.FixedBinary(32), _ReplaySentinelHash);
                _dialect.AddParameter(
                    command,
                    "KeyId",
                    SqlColumnType.KeyText(ChallengeFieldLimits.KeyIdMaxLength),
                    "replay"
                );
                _dialect.AddDuration(command, "Window", truncatedWindow);

                var scalar = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
                var outcome = (SqlUpsertOutcome)Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
                return outcome is SqlUpsertOutcome.Inserted or SqlUpsertOutcome.Updated;
            },
            cancellationToken
        );
    }

    public Task<int> PurgeExpiredAsync(TimeSpan consumedRetention, int batchSize, CancellationToken cancellationToken)
    {
        Argument.IsPositive(batchSize);

        return _RunAsync(
            "auth.challenge.purge",
            async (connection, transaction, ct) =>
            {
                var deleted = 0;
                var startArm = (int)(
                    (uint)(Interlocked.Increment(ref _purgeArmOffset) - 1) % (uint)_purgeArmSqls.Length
                );

                for (var i = 0; i < _purgeArmSqls.Length; i++)
                {
                    var remaining = batchSize - deleted;
                    if (remaining <= 0)
                    {
                        break;
                    }

                    var sql = _purgeArmSqls[(startArm + i) % _purgeArmSqls.Length];
                    await using var command = _Command(connection, transaction, sql);
                    _dialect.AddDuration(command, "Retention", consumedRetention);
                    _dialect.AddParameter(command, "BatchSize", SqlColumnType.Int32, remaining);
                    deleted += await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                return deleted;
            },
            cancellationToken
        );
    }

    private async Task<ChallengeStoreVerifyOutcome> _VerifyAndConsumeCoreAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid challengeId,
        string purpose,
        string? tenantId,
        string? expectedTarget,
        IReadOnlyList<ReadOnlyMemory<byte>> candidateHashes,
        ReadOnlyMemory<byte>? subjectStampHash,
        CancellationToken cancellationToken
    )
    {
        var c = _c;
        var hashChecks = new string[candidateHashes.Count];

        for (var i = 0; i < candidateHashes.Count; i++)
        {
            hashChecks[i] = string.Create(CultureInfo.InvariantCulture, $"{c.SecretHash} = @Hash{i}");
        }

        var hashMatch = string.Join(" OR ", hashChecks);
        var tenantPredicate = tenantId is null ? "" : $" AND {c.TenantId} = @TenantId";
        var targetPredicate = expectedTarget is null ? "" : $" AND {c.Target} = @ExpectedTarget";

        // Attempt increment and conditional consume execute in one atomic SQL UPDATE statement under the row lock.
        var transitionSql =
            _lockedReadSql
            + _dialect.Render(
                new SqlFencedTransition(
                    _table,
                    [new(c.ChallengeId, "ChallengeId")],
                    $"{c.Purpose} = @Purpose{tenantPredicate}{targetPredicate} AND {c.ConsumedAt} IS NULL AND {c.RevokedAt} IS NULL AND {c.ExpiresAt} > {SqlDialectTokens.Now} AND {c.Attempts} < {c.MaxAttempts}",
                    $"{c.Attempts} = {c.Attempts} + 1, {c.ConsumedAt} = CASE WHEN ({hashMatch}) AND ({c.SubjectStampHash} IS NULL OR {c.SubjectStampHash} = @SubjectStampHash) THEN {SqlDialectTokens.Now} ELSE {c.ConsumedAt} END",
                    [
                        c.ChallengeId,
                        c.TenantId,
                        c.Purpose,
                        c.Target,
                        c.SubjectId,
                        c.Attempts,
                        c.MaxAttempts,
                        c.CreatedAt,
                        c.ExpiresAt,
                        c.ConsumedAt,
                        c.RevokedAt,
                        c.MetadataJson,
                        c.SecretHash,
                    ]
                )
            );

        await using var command = _Command(connection, transaction, transitionSql);
        _dialect.AddParameter(command, "ChallengeId", SqlColumnType.Guid, challengeId);
        _dialect.AddParameter(
            command,
            "Purpose",
            SqlColumnType.KeyText(ChallengeFieldLimits.PurposeMaxLength),
            purpose
        );

        if (tenantId is not null)
        {
            _dialect.AddParameter(
                command,
                "TenantId",
                SqlColumnType.KeyText(ChallengeFieldLimits.TenantIdMaxLength),
                tenantId
            );
        }

        if (expectedTarget is not null)
        {
            _dialect.AddParameter(
                command,
                "ExpectedTarget",
                SqlColumnType.KeyText(ChallengeFieldLimits.TargetMaxLength),
                expectedTarget
            );
        }

        _dialect.AddParameter(command, "SubjectStampHash", SqlColumnType.FixedBinary(32), subjectStampHash);

        for (var i = 0; i < candidateHashes.Count; i++)
        {
            _dialect.AddParameter(
                command,
                string.Create(CultureInfo.InvariantCulture, $"Hash{i}"),
                SqlColumnType.FixedBinary(32),
                candidateHashes[i]
            );
        }

        var outcome = await SqlFencedCommand
            .ExecuteAsync(
                command,
                lockedRead: true,
                static async (reader, ct) =>
                    new ChallengeBeforeState(
                        TenantId: await reader.IsDBNullAsync(0, ct).ConfigureAwait(false) ? null : reader.GetString(0),
                        Purpose: reader.GetString(1),
                        Target: reader.GetString(2),
                        Attempts: reader.GetInt32(3),
                        MaxAttempts: reader.GetInt32(4),
                        ConsumedAt: await reader.IsDBNullAsync(5, ct).ConfigureAwait(false)
                            ? null
                            : await reader.GetFieldValueAsync<DateTimeOffset>(5, ct).ConfigureAwait(false),
                        RevokedAt: await reader.IsDBNullAsync(6, ct).ConfigureAwait(false)
                            ? null
                            : await reader.GetFieldValueAsync<DateTimeOffset>(6, ct).ConfigureAwait(false)
                    ),
                static async (reader, ct) =>
                    (
                        Record: await _ReadChallengeAsync(reader, startOrdinal: 1, ct).ConfigureAwait(false),
                        SecretHash: await reader.GetFieldValueAsync<byte[]>(13, ct).ConfigureAwait(false)
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (outcome.IsAccepted)
        {
            return outcome.Match(
                (written, _) =>
                    written.Record.ConsumedAt is not null
                        ? new ChallengeStoreVerifyOutcome { Result = ChallengeVerifyResult.Success(written.Record) }
                        : new ChallengeStoreVerifyOutcome
                        {
                            Result = ChallengeVerifyResult.Failure(
                                // The statement did not consume the challenge, so a matching secret means the stamp refused it.
                                ChallengeRequests.MatchesAny(written.SecretHash, candidateHashes)
                                    ? ChallengeVerifyFailureReason.SubjectStampChanged
                                    : ChallengeVerifyFailureReason.InvalidSecret,
                                remainingAttempts: Math.Max(0, written.Record.MaxAttempts - written.Record.Attempts)
                            ),
                            FailedAttemptChallengeId = written.Record.ChallengeId,
                        },
                static _ => throw new UnreachableException()
            );
        }

        return new ChallengeStoreVerifyOutcome
        {
            Result = await _RefusalAsync(
                    connection,
                    transaction,
                    challengeId,
                    purpose,
                    tenantId,
                    expectedTarget,
                    outcome.Before,
                    cancellationToken
                )
                .ConfigureAwait(false),
        };
    }

    /// <summary>Explains why the transition refused the challenge; nothing was counted.</summary>
    private async Task<ChallengeVerifyResult> _RefusalAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid challengeId,
        string purpose,
        string? tenantId,
        string? expectedTarget,
        ChallengeBeforeState? before,
        CancellationToken cancellationToken
    )
    {
        if (before is null || !string.Equals(before.Purpose, purpose, StringComparison.Ordinal))
        {
            return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.NotFound);
        }

        if (tenantId is not null && !string.Equals(before.TenantId, tenantId, StringComparison.Ordinal))
        {
            return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.NotFound);
        }

        if (expectedTarget is not null && !string.Equals(before.Target, expectedTarget, StringComparison.Ordinal))
        {
            return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.TargetMismatch);
        }

        if (before.RevokedAt is not null)
        {
            return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.Revoked);
        }

        if (before.ConsumedAt is not null)
        {
            return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.AlreadyConsumed);
        }

        // Check expiry strictly on the database clock while holding the row lock so precedence matches PeekAsync
        // and InMemoryChallengeStore.
        await using var expiredCommand = _Command(connection, transaction, _isExpiredSql);
        _dialect.AddParameter(expiredCommand, "ChallengeId", SqlColumnType.Guid, challengeId);
        var isExpired = Convert.ToInt32(
            await expiredCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture
        );

        if (isExpired == 1)
        {
            return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.Expired);
        }

        if (before.Attempts >= before.MaxAttempts)
        {
            return ChallengeVerifyResult.Failure(
                ChallengeVerifyFailureReason.MaxAttemptsExceeded,
                remainingAttempts: 0
            );
        }

        return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.Expired);
    }

    private string _BuildLockKey(string prefix, string purpose, string key, string? tenantId)
    {
        var input = string.Create(
            CultureInfo.InvariantCulture,
            $"{_table}|{purpose.Length}:{purpose}|{key.Length}:{key}|{tenantId?.Length ?? -1}:{tenantId}"
        );
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return prefix + Convert.ToHexStringLower(digest);
    }

    private static async ValueTask<ChallengeRecord> _ReadChallengeAsync(
        DbDataReader reader,
        int startOrdinal,
        CancellationToken cancellationToken
    )
    {
        var i = startOrdinal;
        var challengeId = reader.GetGuid(i++);
        var tenantId = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(i);
        i++;
        var purpose = reader.GetString(i++);
        var target = reader.GetString(i++);
        var subjectId = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(i);
        i++;
        var attempts = reader.GetInt32(i++);
        var maxAttempts = reader.GetInt32(i++);
        var createdAt = await reader.GetFieldValueAsync<DateTimeOffset>(i++, cancellationToken).ConfigureAwait(false);
        var expiresAt = await reader.GetFieldValueAsync<DateTimeOffset>(i++, cancellationToken).ConfigureAwait(false);
        var consumedAt = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
            ? (DateTimeOffset?)null
            : await reader.GetFieldValueAsync<DateTimeOffset>(i, cancellationToken).ConfigureAwait(false);
        i++;
        var revokedAt = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
            ? (DateTimeOffset?)null
            : await reader.GetFieldValueAsync<DateTimeOffset>(i, cancellationToken).ConfigureAwait(false);
        i++;
        var metadataJson = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(i);

        return new ChallengeRecord
        {
            ChallengeId = challengeId,
            TenantId = tenantId,
            Purpose = purpose,
            Target = target,
            SubjectId = subjectId,
            Attempts = attempts,
            MaxAttempts = maxAttempts,
            CreatedAt = createdAt,
            ExpiresAt = expiresAt,
            ConsumedAt = consumedAt,
            RevokedAt = revokedAt,
            Metadata = AuthenticationJsonSerializer.DeserializeMetadata(metadataJson),
        };
    }

    public void ValidateEnlistment(IUnitOfWork unitOfWork)
    {
        var (connection, _) = _RequireLive(unitOfWork);

        RelationalEnlistment.RequireSameDatabase(
            unitOfWork,
            this,
            static store => store._options.CreateConnection(store._dialect),
            connection,
            _packageName,
            _Operation
        );
    }

    public async Task<ChallengeRecord> CreateEnlistedAsync(
        IUnitOfWork unitOfWork,
        ChallengeStoreCreateRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);
        var (connection, transaction) = _RequireLive(unitOfWork);

        return await _CreateAsync(connection, transaction, request, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ChallengeStoreVerifyOutcome> VerifyAndConsumeEnlistedAsync(
        IUnitOfWork unitOfWork,
        ChallengeStoreVerifyRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotNullOrEmpty(request.CandidateHashes);
        var (connection, transaction) = _RequireLive(unitOfWork);

        return await _VerifyByIdAsync(connection, transaction, request, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ChallengeStoreVerifyOutcome> VerifyAndConsumeByTargetEnlistedAsync(
        IUnitOfWork unitOfWork,
        ChallengeStoreVerifyByTargetRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);
        var (connection, transaction) = _RequireLive(unitOfWork);

        return await _VerifyByTargetAsync(connection, transaction, request, cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> CountFailedAttemptAsync(Guid challengeId, CancellationToken cancellationToken)
    {
        return _RunAsync(
            "auth.challenge.count_failed_attempt",
            async (connection, transaction, ct) =>
            {
                await using var command = _Command(connection, transaction, _countFailedAttemptSql);
                _dialect.AddParameter(command, "ChallengeId", SqlColumnType.Guid, challengeId);

                return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
            },
            cancellationToken
        );
    }

    public async Task<int> RevokeByTargetEnlistedAsync(
        IUnitOfWork unitOfWork,
        string purpose,
        string target,
        string? tenantId,
        CancellationToken cancellationToken
    )
    {
        var (connection, transaction) = _RequireLive(unitOfWork);

        return await _RevokeByTargetAsync(connection, transaction, purpose, target, tenantId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<int> RevokeBySubjectEnlistedAsync(
        IUnitOfWork unitOfWork,
        string purpose,
        string subjectId,
        string? tenantId,
        CancellationToken cancellationToken
    )
    {
        var (connection, transaction) = _RequireLive(unitOfWork);

        return await _RevokeBySubjectAsync(
                connection,
                transaction,
                _RevokeBySubjectSql(tenantId),
                purpose,
                subjectId,
                tenantId,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<int> DeleteForSubjectsEnlistedAsync(
        IUnitOfWork unitOfWork,
        ChallengeDeleteRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);
        var (connection, transaction) = _RequireLive(unitOfWork);

        return await _DeleteForSubjectsAsync(connection, transaction, request, cancellationToken).ConfigureAwait(false);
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

    private async Task<T> _RunReadAsync<T>(
        string operation,
        Func<DbConnection, CancellationToken, Task<T>> body,
        CancellationToken cancellationToken
    )
    {
        return await SqlAutonomousRead
            .RunAsync(operation, () => _options.CreateConnection(_dialect), body, _timeProvider, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<T> _RunAsync<T>(
        string operation,
        Func<DbConnection, DbTransaction, CancellationToken, Task<T>> body,
        CancellationToken cancellationToken
    )
    {
        return await SqlAutonomousTransaction
            .RunAsync(operation, () => _options.CreateConnection(_dialect), body, _timeProvider, cancellationToken)
            .ConfigureAwait(false);
    }

    private DbCommand _Command(DbConnection connection, DbTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.CommandTimeout = _options.CommandTimeoutSeconds;
        return command;
    }

    private sealed record ChallengeBeforeState(
        string? TenantId,
        string Purpose,
        string Target,
        int Attempts,
        int MaxAttempts,
        DateTimeOffset? ConsumedAt,
        DateTimeOffset? RevokedAt
    );
}
#pragma warning restore CA2100
