// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Diagnostics;
using Headless.Authentication.Internal;
using Headless.Checks;
using Headless.Sql;

namespace Headless.Authentication;

/// <summary>
/// Shared relational challenge store written once against <see cref="ISqlDialect"/>. Evaluates expiry on the store
/// clock and performs attempt increment and consumption in one atomic SQL statement.
/// </summary>
#pragma warning disable CA2100 // SQL text comes from ISqlDialect over validated schema/table names; all values are parameters.
internal sealed class RelationalChallengeStore : IChallengeStore
{
    private readonly ISqlDialect _dialect;
    private readonly RelationalAuthenticationOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly string _table;
    private readonly ChallengeColumns _c;
    private readonly string _insertSql;
    private readonly string _invalidateTargetWithTenantSql;
    private readonly string _invalidateTargetWithoutTenantSql;
    private readonly string _getSql;
    private readonly string _lockedReadSql;
    private readonly string _isExpiredSql;
    private readonly string _lockLatestByTargetWithTenantSql;
    private readonly string _lockLatestByTargetWithoutTenantSql;
    private readonly string _purgeSql;

    public RelationalChallengeStore(
        ISqlDialect dialect,
        RelationalAuthenticationOptions options,
        TimeProvider timeProvider
    )
    {
        _dialect = Argument.IsNotNull(dialect);
        _options = Argument.IsNotNull(options);
        _timeProvider = Argument.IsNotNull(timeProvider);

        _table = dialect.Qualify(options.Schema, options.ChallengesTableName);
        _c = new ChallengeColumns(dialect);
        var c = _c;

        var expiresExpr = dialect.ShiftByDuration(SqlDialectTokens.Now, "TimeToLive");

        _insertSql = dialect.Render(
            new SqlInsert(
                _table,
                [
                    c.ChallengeId,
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
                    c.MetadataJson,
                ],
                [
                    "@ChallengeId",
                    "@TenantId",
                    "@Purpose",
                    "@Target",
                    "@SubjectId",
                    "@SecretHash",
                    "@KeyId",
                    "0",
                    "@MaxAttempts",
                    SqlDialectTokens.Now,
                    expiresExpr,
                    "NULL",
                    "@MetadataJson",
                ],
                [c.CreatedAt, c.ExpiresAt]
            )
        );

        _invalidateTargetWithTenantSql = dialect.Render(
            new SqlClockedStatement(
                $"UPDATE {_table} SET {c.ConsumedAt} = {SqlDialectTokens.Now} "
                    + $"WHERE {c.Purpose} = @Purpose AND {c.Target} = @Target AND {c.TenantId} = @TenantId AND {c.ConsumedAt} IS NULL;"
            )
        );

        _invalidateTargetWithoutTenantSql = dialect.Render(
            new SqlClockedStatement(
                $"UPDATE {_table} SET {c.ConsumedAt} = {SqlDialectTokens.Now} "
                    + $"WHERE {c.Purpose} = @Purpose AND {c.Target} = @Target AND {c.TenantId} IS NULL AND {c.ConsumedAt} IS NULL;"
            )
        );

        _getSql =
            $"SELECT {c.ChallengeId}, {c.TenantId}, {c.Purpose}, {c.Target}, {c.SubjectId}, "
            + $"{c.Attempts}, {c.MaxAttempts}, {c.CreatedAt}, {c.ExpiresAt}, {c.ConsumedAt}, {c.MetadataJson} "
            + $"FROM {_table} WHERE {c.ChallengeId} = @ChallengeId;";

        _lockedReadSql = dialect.Render(
            new SqlLockedRead(
                _table,
                [new(c.ChallengeId, "ChallengeId")],
                [c.TenantId, c.Purpose, c.Attempts, c.MaxAttempts, c.ConsumedAt]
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

        // Locate latest unconsumed (or most recently created) challenge for (purpose, target, optional tenant) without
        // skipping locked rows; _VerifyAndConsumeCoreAsync then takes the blocking row lock and runs the atomic UPDATE.
        _lockLatestByTargetWithTenantSql =
            $"SELECT {c.ChallengeId}, {c.KeyId} FROM {_table} "
            + $"WHERE {c.Purpose} = @Purpose AND {c.Target} = @Target AND {c.TenantId} = @TenantId "
            + $"ORDER BY CASE WHEN {c.ConsumedAt} IS NULL THEN 0 ELSE 1 END ASC, {c.CreatedAt} DESC "
            + $"{dialect.Limit("Limit")};";

        _lockLatestByTargetWithoutTenantSql =
            $"SELECT {c.ChallengeId}, {c.KeyId} FROM {_table} "
            + $"WHERE {c.Purpose} = @Purpose AND {c.Target} = @Target "
            + $"ORDER BY CASE WHEN {c.ConsumedAt} IS NULL THEN 0 ELSE 1 END ASC, {c.CreatedAt} DESC "
            + $"{dialect.Limit("Limit")};";

        _purgeSql = dialect.Render(
            new SqlDeleteBatch(
                _table,
                [c.ChallengeId],
                $"{c.ExpiresAt} <= {SqlDialectTokens.Now} OR {c.ConsumedAt} IS NOT NULL",
                "BatchSize"
            )
        );
    }

    public Task<ChallengeRecord> CreateAsync(ChallengeStoreCreateRequest request, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(request);

        return _RunAsync(
            "auth.challenge.create",
            async (connection, transaction, ct) =>
            {
                if (request.InvalidateExistingForTarget)
                {
                    await _RevokeByTargetCoreAsync(
                            connection,
                            transaction,
                            request.Purpose,
                            request.Target,
                            request.TenantId,
                            ct
                        )
                        .ConfigureAwait(false);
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

                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("Challenge insert returned no row.");
                }

                var createdAt = await reader.GetFieldValueAsync<DateTimeOffset>(0, ct).ConfigureAwait(false);
                var expiresAt = await reader.GetFieldValueAsync<DateTimeOffset>(1, ct).ConfigureAwait(false);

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
                    Metadata = request.Metadata,
                };
            },
            cancellationToken
        );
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
            (connection, transaction, ct) =>
                _VerifyAndConsumeCoreAsync(
                    connection,
                    transaction,
                    request.ChallengeId,
                    request.Purpose,
                    request.TenantId,
                    request.CandidateHashes,
                    ct
                ),
            cancellationToken
        );
    }

    public Task<ChallengeVerifyResult> VerifyAndConsumeByTargetAsync(
        string purpose,
        string target,
        string? tenantId,
        Func<Guid, string, IReadOnlyList<ReadOnlyMemory<byte>>> computeCandidateHashes,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(purpose);
        Argument.IsNotNullOrWhiteSpace(target);
        Argument.IsNotNull(computeCandidateHashes);

        return _RunAsync(
            "auth.challenge.verify_by_target",
            async (connection, transaction, ct) =>
            {
                Guid challengeId;
                string keyId;

                var lockSql = tenantId is not null
                    ? _lockLatestByTargetWithTenantSql
                    : _lockLatestByTargetWithoutTenantSql;

                await using (var lockCommand = _Command(connection, transaction, lockSql))
                {
                    _dialect.AddParameter(
                        lockCommand,
                        "Purpose",
                        SqlColumnType.KeyText(ChallengeFieldLimits.PurposeMaxLength),
                        purpose
                    );
                    _dialect.AddParameter(
                        lockCommand,
                        "Target",
                        SqlColumnType.KeyText(ChallengeFieldLimits.TargetMaxLength),
                        target
                    );

                    if (tenantId is not null)
                    {
                        _dialect.AddParameter(
                            lockCommand,
                            "TenantId",
                            SqlColumnType.KeyText(ChallengeFieldLimits.TenantIdMaxLength),
                            tenantId
                        );
                    }

                    _dialect.AddParameter(lockCommand, "Limit", SqlColumnType.Int32, 1);

                    await using var reader = await lockCommand.ExecuteReaderAsync(ct).ConfigureAwait(false);

                    if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.NotFound);
                    }

                    challengeId = reader.GetGuid(0);
                    keyId = reader.GetString(1);
                }

                var candidateHashes = computeCandidateHashes(challengeId, keyId);

                if (candidateHashes.Count == 0)
                {
                    return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.InvalidSecret);
                }

                return await _VerifyAndConsumeCoreAsync(
                        connection,
                        transaction,
                        challengeId,
                        purpose,
                        tenantId,
                        candidateHashes,
                        ct
                    )
                    .ConfigureAwait(false);
            },
            cancellationToken
        );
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
                _RevokeByTargetCoreAsync(connection, transaction, purpose, target, tenantId, ct),
            cancellationToken
        );
    }

    public Task<int> PurgeExpiredAsync(int batchSize, CancellationToken cancellationToken)
    {
        return _RunAsync(
            "auth.challenge.purge",
            async (connection, transaction, ct) =>
            {
                await using var command = _Command(connection, transaction, _purgeSql);
                _dialect.AddParameter(command, "BatchSize", SqlColumnType.Int32, batchSize);
                return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    private async Task<ChallengeVerifyResult> _VerifyAndConsumeCoreAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid challengeId,
        string purpose,
        string? tenantId,
        IReadOnlyList<ReadOnlyMemory<byte>> candidateHashes,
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

        // Attempt increment and conditional consume execute in one atomic SQL UPDATE statement under the row lock.
        var transitionSql =
            _lockedReadSql
            + _dialect.Render(
                new SqlFencedTransition(
                    _table,
                    [new(c.ChallengeId, "ChallengeId")],
                    $"{c.Purpose} = @Purpose{tenantPredicate} AND {c.ConsumedAt} IS NULL AND {c.ExpiresAt} > {SqlDialectTokens.Now} AND {c.Attempts} < {c.MaxAttempts}",
                    $"{c.Attempts} = {c.Attempts} + 1, {c.ConsumedAt} = CASE WHEN ({hashMatch}) THEN {SqlDialectTokens.Now} ELSE {c.ConsumedAt} END",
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
                        c.MetadataJson,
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
                        Attempts: reader.GetInt32(2),
                        MaxAttempts: reader.GetInt32(3),
                        ConsumedAt: await reader.IsDBNullAsync(4, ct).ConfigureAwait(false)
                            ? null
                            : await reader.GetFieldValueAsync<DateTimeOffset>(4, ct).ConfigureAwait(false)
                    ),
                static (reader, ct) => _ReadChallengeAsync(reader, startOrdinal: 1, ct),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (outcome.IsAccepted)
        {
            return outcome.Match(
                static (record, _) =>
                    record.ConsumedAt is not null
                        ? ChallengeVerifyResult.Success(record)
                        : ChallengeVerifyResult.Failure(
                            ChallengeVerifyFailureReason.InvalidSecret,
                            remainingAttempts: Math.Max(0, record.MaxAttempts - record.Attempts)
                        ),
                static _ => throw new UnreachableException()
            );
        }

        var before = outcome.Before;

        if (before is null || !string.Equals(before.Purpose, purpose, StringComparison.Ordinal))
        {
            return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.NotFound);
        }

        if (tenantId is not null && !string.Equals(before.TenantId, tenantId, StringComparison.Ordinal))
        {
            return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.NotFound);
        }

        if (before.ConsumedAt is not null)
        {
            return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.AlreadyConsumed);
        }

        if (before.Attempts >= before.MaxAttempts)
        {
            return ChallengeVerifyResult.Failure(
                ChallengeVerifyFailureReason.MaxAttemptsExceeded,
                remainingAttempts: 0
            );
        }

        // Check expiry strictly on the database clock while holding the row lock.
        await using var expiredCommand = _Command(connection, transaction, _isExpiredSql);
        _dialect.AddParameter(expiredCommand, "ChallengeId", SqlColumnType.Guid, challengeId);
        var isExpired = Convert.ToInt32(
            await expiredCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture
        );

        return isExpired == 1
            ? ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.Expired)
            : ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.MaxAttemptsExceeded, remainingAttempts: 0);
    }

    private async Task<int> _RevokeByTargetCoreAsync(
        DbConnection connection,
        DbTransaction transaction,
        string purpose,
        string target,
        string? tenantId,
        CancellationToken cancellationToken
    )
    {
        var sql = tenantId is not null ? _invalidateTargetWithTenantSql : _invalidateTargetWithoutTenantSql;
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
            Metadata = AuthenticationJsonSerializer.DeserializeMetadata(metadataJson),
        };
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
        command.Transaction = transaction;
        command.CommandText = sql;
        command.CommandTimeout = _options.CommandTimeoutSeconds;
        return command;
    }

    private sealed record ChallengeBeforeState(
        string? TenantId,
        string Purpose,
        int Attempts,
        int MaxAttempts,
        DateTimeOffset? ConsumedAt
    );
}
#pragma warning restore CA2100
