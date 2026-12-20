// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Diagnostics;
using Headless.Authentication.Internal;
using Headless.Checks;
using Headless.Sql;

namespace Headless.Authentication;

/// <summary>
/// Shared relational single-row session store written once against <see cref="ISqlDialect"/>. Performs CAS rotation
/// on generation, database-clock idle/absolute deadline and grace-window checks, reuse-outside-grace chain revocation,
/// and parent-chain liveness checks for impersonation.
/// </summary>
#pragma warning disable CA2100 // SQL text comes from ISqlDialect over validated schema/table names; all values are parameters.
internal sealed class RelationalSessionStore : ISessionStore
{
    private readonly ISqlDialect _dialect;
    private readonly RelationalAuthenticationOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly string _table;
    private readonly SessionColumns _c;
    private readonly string _selectAllColumns;
    private readonly string _insertSql;
    private readonly string _getSql;
    private readonly string _lockedReadSql;
    private readonly string _clockStatusSql;
    private readonly string _rotateCasSql;
    private readonly string _isActiveSql;
    private readonly string _isSingleRowActiveSql;
    private readonly string _revokeChainSql;
    private readonly string _revokeSingleSql;
    private readonly string _updateFactorProofsSql;
    private readonly string _listActiveWithTenantSql;
    private readonly string _listActiveWithoutTenantSql;
    private readonly string _purgeSql;

    public RelationalSessionStore(
        ISqlDialect dialect,
        RelationalAuthenticationOptions options,
        TimeProvider timeProvider
    )
    {
        _dialect = Argument.IsNotNull(dialect);
        _options = Argument.IsNotNull(options);
        _timeProvider = Argument.IsNotNull(timeProvider);

        _table = dialect.Qualify(options.Schema, options.SessionsTableName);
        _c = new SessionColumns(dialect);
        var c = _c;

        string[] allCols =
        [
            c.SessionId,
            c.TenantId,
            c.SubjectId,
            c.AccountType,
            c.LifetimeClass,
            c.SessionSalt,
            c.KeyId,
            c.Generation,
            c.CreatedAt,
            c.RotatedAt,
            c.IdleExpiresAt,
            c.AbsoluteExpiresAt,
            c.RevokedAt,
            c.RevocationReason,
            c.FactorProofsJson,
            c.ImpersonatorSessionId,
            c.ImpersonatorSubjectId,
            c.ImpersonationReason,
            c.ActorChainJson,
            c.DeviceMetadataJson,
        ];
        _selectAllColumns = string.Join(", ", allCols);

        var idleExpr = dialect.ShiftByDuration(SqlDialectTokens.Now, "IdleLifetime");
        var absoluteExpr = dialect.ShiftByDuration(SqlDialectTokens.Now, "AbsoluteLifetime");

        _insertSql = dialect.Render(
            new SqlInsert(
                _table,
                allCols,
                [
                    "@SessionId",
                    "@TenantId",
                    "@SubjectId",
                    "@AccountType",
                    "@LifetimeClass",
                    "@SessionSalt",
                    "@KeyId",
                    "1",
                    SqlDialectTokens.Now,
                    "NULL",
                    idleExpr,
                    absoluteExpr,
                    "NULL",
                    "NULL",
                    "@FactorProofsJson",
                    "@ImpersonatorSessionId",
                    "@ImpersonatorSubjectId",
                    "@ImpersonationReason",
                    "@ActorChainJson",
                    "@DeviceMetadataJson",
                ],
                [c.CreatedAt, c.IdleExpiresAt, c.AbsoluteExpiresAt]
            )
        );

        _getSql = $"SELECT {_selectAllColumns} FROM {_table} WHERE {c.SessionId} = @SessionId;";

        _lockedReadSql = dialect.Render(new SqlLockedRead(_table, [new(c.SessionId, "SessionId")], allCols));

        // Evaluated on the database clock while holding the session row lock.
        var graceLimitExpr = dialect.ShiftByDuration(c.RotatedAt, "GraceWindow");
        _clockStatusSql = dialect.Render(
            new SqlClockedStatement(
                $"SELECT "
                    + $"CASE WHEN {c.AbsoluteExpiresAt} <= {SqlDialectTokens.Now} THEN 1 ELSE 0 END, "
                    + $"CASE WHEN {c.IdleExpiresAt} <= {SqlDialectTokens.Now} THEN 1 ELSE 0 END, "
                    + $"CASE WHEN {c.RotatedAt} IS NOT NULL AND {graceLimitExpr} >= {SqlDialectTokens.Now} THEN 1 ELSE 0 END "
                    + $"FROM {_table} WHERE {c.SessionId} = @SessionId;"
            )
        );

        // Atomic CAS on generation, sliding idle_expires_at clamped to immutable absolute_expires_at.
        var nextIdleExpr = dialect.ShiftByDuration(SqlDialectTokens.Now, "IdleLifetime");
        _rotateCasSql = dialect.Render(
            new SqlFencedTransition(
                _table,
                [new(c.SessionId, "SessionId")],
                $"{c.Generation} = @PresentedGeneration AND {c.RevokedAt} IS NULL AND {c.IdleExpiresAt} > {SqlDialectTokens.Now} AND {c.AbsoluteExpiresAt} > {SqlDialectTokens.Now}",
                $"{c.Generation} = {c.Generation} + 1, "
                    + $"{c.RotatedAt} = {SqlDialectTokens.Now}, "
                    + $"{c.IdleExpiresAt} = CASE WHEN {nextIdleExpr} < {c.AbsoluteExpiresAt} THEN {nextIdleExpr} ELSE {c.AbsoluteExpiresAt} END, "
                    + $"{c.DeviceMetadataJson} = COALESCE(@DeviceMetadataJson, {c.DeviceMetadataJson})",
                [c.Generation, c.RotatedAt, c.IdleExpiresAt, c.DeviceMetadataJson]
            )
        );

        // Checks liveness of a session AND (when it is an impersonation session) its bound parent chain, regardless of
        // how many times the parent chain has rotated.
        _isActiveSql = dialect.Render(
            new SqlClockedStatement(
                $"SELECT CASE WHEN EXISTS ("
                    + $"SELECT 1 FROM {_table} s "
                    + $"LEFT JOIN {_table} p ON s.{c.ImpersonatorSessionId} = p.{c.SessionId} "
                    + $"WHERE s.{c.SessionId} = @SessionId "
                    + $"AND s.{c.RevokedAt} IS NULL "
                    + $"AND s.{c.IdleExpiresAt} > {SqlDialectTokens.Now} "
                    + $"AND s.{c.AbsoluteExpiresAt} > {SqlDialectTokens.Now} "
                    + $"AND (s.{c.ImpersonatorSessionId} IS NULL OR ("
                    + $"p.{c.SessionId} IS NOT NULL "
                    + $"AND p.{c.RevokedAt} IS NULL "
                    + $"AND p.{c.IdleExpiresAt} > {SqlDialectTokens.Now} "
                    + $"AND p.{c.AbsoluteExpiresAt} > {SqlDialectTokens.Now}"
                    + $"))"
                    + $") THEN 1 ELSE 0 END;"
            )
        );

        _isSingleRowActiveSql = dialect.Render(
            new SqlClockedStatement(
                $"SELECT CASE WHEN EXISTS ("
                    + $"SELECT 1 FROM {_table} "
                    + $"WHERE {c.SessionId} = @SessionId "
                    + $"AND {c.RevokedAt} IS NULL "
                    + $"AND {c.IdleExpiresAt} > {SqlDialectTokens.Now} "
                    + $"AND {c.AbsoluteExpiresAt} > {SqlDialectTokens.Now}"
                    + $") THEN 1 ELSE 0 END;"
            )
            {
                ReadsOneRow = true,
            }
        );

        _revokeChainSql = dialect.Render(
            new SqlClockedStatement(
                $"UPDATE {_table} "
                    + $"SET {c.RevokedAt} = {SqlDialectTokens.Now}, "
                    + $"{c.RevocationReason} = CASE WHEN {c.SessionId} = @SessionId THEN @Reason ELSE @CascadeReason END "
                    + $"WHERE ({c.SessionId} = @SessionId OR {c.ImpersonatorSessionId} = @SessionId) AND {c.RevokedAt} IS NULL;"
            )
        );

        _revokeSingleSql = dialect.Render(
            new SqlClockedStatement(
                $"UPDATE {_table} SET {c.RevokedAt} = {SqlDialectTokens.Now}, {c.RevocationReason} = @Reason "
                    + $"WHERE {c.SessionId} = @SessionId AND {c.RevokedAt} IS NULL;"
            )
        );

        _updateFactorProofsSql = dialect.Render(
            new SqlClockedStatement(
                $"UPDATE {_table} SET {c.FactorProofsJson} = @FactorProofsJson "
                    + $"WHERE {c.SessionId} = @SessionId AND {c.RevokedAt} IS NULL "
                    + $"AND {c.IdleExpiresAt} > {SqlDialectTokens.Now} AND {c.AbsoluteExpiresAt} > {SqlDialectTokens.Now};"
            )
        );

        _listActiveWithTenantSql = dialect.Render(
            new SqlClockedStatement(
                $"SELECT {_selectAllColumns} FROM {_table} "
                    + $"WHERE {c.SubjectId} = @SubjectId AND {c.TenantId} = @TenantId "
                    + $"AND {c.RevokedAt} IS NULL AND {c.IdleExpiresAt} > {SqlDialectTokens.Now} AND {c.AbsoluteExpiresAt} > {SqlDialectTokens.Now} "
                    + $"ORDER BY {c.CreatedAt} DESC;"
            )
        );

        _listActiveWithoutTenantSql = dialect.Render(
            new SqlClockedStatement(
                $"SELECT {_selectAllColumns} FROM {_table} "
                    + $"WHERE {c.SubjectId} = @SubjectId "
                    + $"AND {c.RevokedAt} IS NULL AND {c.IdleExpiresAt} > {SqlDialectTokens.Now} AND {c.AbsoluteExpiresAt} > {SqlDialectTokens.Now} "
                    + $"ORDER BY {c.CreatedAt} DESC;"
            )
        );

        var revokedCutoff = dialect.ShiftByDuration(SqlDialectTokens.Now, "RevokedRetention", subtract: true);
        _purgeSql = dialect.Render(
            new SqlDeleteBatch(
                _table,
                [c.SessionId],
                $"{c.AbsoluteExpiresAt} <= {SqlDialectTokens.Now} OR {c.IdleExpiresAt} <= {SqlDialectTokens.Now} "
                    + $"OR ({c.RevokedAt} IS NOT NULL AND {c.RevokedAt} <= {revokedCutoff})",
                "BatchSize"
            )
        );
    }

    public Task<SessionStoreRecord> CreateAsync(SessionStoreCreateRequest request, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(request);

        return _RunAsync(
            "auth.session.create",
            async (connection, transaction, ct) =>
            {
                var factorProofsJson = AuthenticationJsonSerializer.SerializeFactorProofs(request.FactorProofs);
                var deviceMetadataJson = AuthenticationJsonSerializer.SerializeDeviceMetadata(request.DeviceMetadata);
                var actorChainJson = request.Impersonation is not null
                    ? AuthenticationJsonSerializer.SerializeActorClaim(request.Impersonation.ActorChain)
                    : null;

                await using var command = _Command(connection, transaction, _insertSql);
                _dialect.AddParameter(command, "SessionId", SqlColumnType.Guid, request.SessionId);
                _dialect.AddParameter(
                    command,
                    "TenantId",
                    SqlColumnType.KeyText(SessionFieldLimits.TenantIdMaxLength),
                    request.TenantId
                );
                _dialect.AddParameter(
                    command,
                    "SubjectId",
                    SqlColumnType.KeyText(SessionFieldLimits.SubjectIdMaxLength),
                    request.SubjectId
                );
                _dialect.AddParameter(
                    command,
                    "AccountType",
                    SqlColumnType.KeyText(SessionFieldLimits.AccountTypeMaxLength),
                    request.AccountType
                );
                _dialect.AddParameter(command, "LifetimeClass", SqlColumnType.Int16, (short)request.LifetimeClass);
                _dialect.AddParameter(command, "SessionSalt", SqlColumnType.FixedBinary(32), request.SessionSalt);
                _dialect.AddParameter(
                    command,
                    "KeyId",
                    SqlColumnType.KeyText(SessionFieldLimits.KeyIdMaxLength),
                    request.KeyId
                );
                _dialect.AddDuration(command, "IdleLifetime", request.IdleLifetime);
                _dialect.AddDuration(command, "AbsoluteLifetime", request.AbsoluteLifetime);
                _dialect.AddParameter(command, "FactorProofsJson", SqlColumnType.Json, factorProofsJson);
                _dialect.AddParameter(
                    command,
                    "ImpersonatorSessionId",
                    SqlColumnType.Guid,
                    request.Impersonation?.ImpersonatorSessionId
                );
                _dialect.AddParameter(
                    command,
                    "ImpersonatorSubjectId",
                    SqlColumnType.KeyText(SessionFieldLimits.SubjectIdMaxLength),
                    request.Impersonation?.ImpersonatorSubjectId
                );
                _dialect.AddParameter(
                    command,
                    "ImpersonationReason",
                    SqlColumnType.Text(SessionFieldLimits.ImpersonationReasonMaxLength),
                    request.Impersonation?.Reason
                );
                _dialect.AddParameter(command, "ActorChainJson", SqlColumnType.Json, actorChainJson);
                _dialect.AddParameter(command, "DeviceMetadataJson", SqlColumnType.Json, deviceMetadataJson);

                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("Session insert returned no row.");
                }

                var createdAt = await reader.GetFieldValueAsync<DateTimeOffset>(0, ct).ConfigureAwait(false);
                var idleExpiresAt = await reader.GetFieldValueAsync<DateTimeOffset>(1, ct).ConfigureAwait(false);
                var absoluteExpiresAt = await reader.GetFieldValueAsync<DateTimeOffset>(2, ct).ConfigureAwait(false);

                var session = new SessionRecord
                {
                    SessionId = request.SessionId,
                    TenantId = request.TenantId,
                    SubjectId = request.SubjectId,
                    AccountType = request.AccountType,
                    LifetimeClass = request.LifetimeClass,
                    Generation = 1,
                    CreatedAt = createdAt,
                    RotatedAt = null,
                    IdleExpiresAt = idleExpiresAt,
                    AbsoluteExpiresAt = absoluteExpiresAt,
                    RevokedAt = null,
                    RevocationReason = null,
                    FactorProofs = request.FactorProofs,
                    Impersonation = request.Impersonation,
                    DeviceMetadata = request.DeviceMetadata,
                };

                return new SessionStoreRecord
                {
                    Session = session,
                    SessionSalt = request.SessionSalt.ToArray(),
                    KeyId = request.KeyId,
                };
            },
            cancellationToken
        );
    }

    public Task<SessionStoreRecord?> GetAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        return _RunReadAsync(
            "auth.session.get",
            async (connection, ct) =>
            {
                await using var command = _Command(connection, transaction: null, _getSql);
                _dialect.AddParameter(command, "SessionId", SqlColumnType.Guid, sessionId);
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

                return await reader.ReadAsync(ct).ConfigureAwait(false)
                    ? await _ReadStoreRecordAsync(reader, ct).ConfigureAwait(false)
                    : null;
            },
            cancellationToken
        );
    }

    public Task<SessionStoreRotateResult> RotateAsync(
        SessionStoreRotateRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);

        return _RunAsync(
            "auth.session.rotate",
            async (connection, transaction, ct) =>
            {
                // 1. Acquire update-intent row lock on the session before evaluating the store clock.
                SessionStoreRecord? locked;

                await using (var lockCommand = _Command(connection, transaction, _lockedReadSql))
                {
                    _dialect.AddParameter(lockCommand, "SessionId", SqlColumnType.Guid, request.SessionId);
                    await using var reader = await lockCommand.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    locked = await reader.ReadAsync(ct).ConfigureAwait(false)
                        ? await _ReadStoreRecordAsync(reader, ct).ConfigureAwait(false)
                        : null;
                }

                if (locked is null)
                {
                    return new SessionStoreRotateResult
                    {
                        Succeeded = false,
                        FailureReason = SessionRefreshFailureReason.NotFound,
                    };
                }

                var session = locked.Session;

                if (session.IsRevoked)
                {
                    return new SessionStoreRotateResult
                    {
                        Succeeded = false,
                        FailureReason = SessionRefreshFailureReason.Revoked,
                    };
                }

                // 2. If this is an impersonation session, ensure the bound administrator chain is still active.
                if (session.Impersonation is { } impersonation)
                {
                    await using var parentCommand = _Command(connection, transaction, _isSingleRowActiveSql);
                    _dialect.AddParameter(
                        parentCommand,
                        "SessionId",
                        SqlColumnType.Guid,
                        impersonation.ImpersonatorSessionId
                    );
                    var parentActive = Convert.ToInt32(
                        await parentCommand.ExecuteScalarAsync(ct).ConfigureAwait(false),
                        CultureInfo.InvariantCulture
                    );

                    if (parentActive != 1)
                    {
                        await using var revokeChild = _Command(connection, transaction, _revokeSingleSql);
                        _dialect.AddParameter(revokeChild, "SessionId", SqlColumnType.Guid, session.SessionId);
                        _dialect.AddParameter(
                            revokeChild,
                            "Reason",
                            SqlColumnType.Int16,
                            (short)SessionRevocationReason.ParentSessionRevoked
                        );
                        await revokeChild.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                        return new SessionStoreRotateResult
                        {
                            Succeeded = false,
                            FailureReason = SessionRefreshFailureReason.ParentSessionInactive,
                        };
                    }
                }

                // 3. Evaluate deadlines and grace window on the database clock under the held lock.
                bool absoluteExpired;
                bool idleExpired;
                bool withinGrace;

                await using (var statusCommand = _Command(connection, transaction, _clockStatusSql))
                {
                    _dialect.AddParameter(statusCommand, "SessionId", SqlColumnType.Guid, session.SessionId);
                    _dialect.AddDuration(statusCommand, "GraceWindow", request.GraceWindow);
                    await using var reader = await statusCommand.ExecuteReaderAsync(ct).ConfigureAwait(false);

                    if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        return new SessionStoreRotateResult
                        {
                            Succeeded = false,
                            FailureReason = SessionRefreshFailureReason.NotFound,
                        };
                    }

                    absoluteExpired = Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture) == 1;
                    idleExpired = Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture) == 1;
                    withinGrace = Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture) == 1;
                }

                if (absoluteExpired)
                {
                    return new SessionStoreRotateResult
                    {
                        Succeeded = false,
                        FailureReason = SessionRefreshFailureReason.AbsoluteExpired,
                    };
                }

                if (idleExpired)
                {
                    return new SessionStoreRotateResult
                    {
                        Succeeded = false,
                        FailureReason = SessionRefreshFailureReason.IdleExpired,
                    };
                }

                // 4. Current generation presented -> atomic CAS increment.
                if (request.PresentedGeneration == session.Generation)
                {
                    var deviceMetadataJson = AuthenticationJsonSerializer.SerializeDeviceMetadata(
                        request.DeviceMetadata
                    );

                    await using var casCommand = _Command(connection, transaction, _rotateCasSql);
                    _dialect.AddParameter(casCommand, "SessionId", SqlColumnType.Guid, session.SessionId);
                    _dialect.AddParameter(
                        casCommand,
                        "PresentedGeneration",
                        SqlColumnType.Int64,
                        request.PresentedGeneration
                    );
                    _dialect.AddDuration(casCommand, "IdleLifetime", request.IdleLifetime);
                    _dialect.AddParameter(casCommand, "DeviceMetadataJson", SqlColumnType.Json, deviceMetadataJson);

                    var casOutcome = await SqlFencedCommand
                        .ExecuteAsync<
                            SessionStoreRecord,
                            (
                                long Generation,
                                DateTimeOffset RotatedAt,
                                DateTimeOffset IdleExpiresAt,
                                SessionDeviceMetadata? Device
                            )
                        >(
                            casCommand,
                            lockedRead: false,
                            static (_, _) => throw new UnreachableException(),
                            static async (reader, token) =>
                            {
                                var gen = reader.GetInt64(1);
                                var rotatedAt = await reader
                                    .GetFieldValueAsync<DateTimeOffset>(2, token)
                                    .ConfigureAwait(false);
                                var idleExpires = await reader
                                    .GetFieldValueAsync<DateTimeOffset>(3, token)
                                    .ConfigureAwait(false);
                                var devJson = await reader.IsDBNullAsync(4, token).ConfigureAwait(false)
                                    ? null
                                    : reader.GetString(4);

                                return (
                                    gen,
                                    rotatedAt,
                                    idleExpires,
                                    AuthenticationJsonSerializer.DeserializeDeviceMetadata(devJson)
                                );
                            },
                            ct
                        )
                        .ConfigureAwait(false);

                    return casOutcome.Match(
                        (updated, _) =>
                            new SessionStoreRotateResult
                            {
                                Succeeded = true,
                                ReusedWithinGrace = false,
                                Record = locked with
                                {
                                    Session = session with
                                    {
                                        Generation = updated.Generation,
                                        RotatedAt = updated.RotatedAt,
                                        IdleExpiresAt = updated.IdleExpiresAt,
                                        DeviceMetadata = updated.Device,
                                    },
                                },
                            },
                        static _ => new SessionStoreRotateResult
                        {
                            Succeeded = false,
                            FailureReason = SessionRefreshFailureReason.IdleExpired,
                        }
                    );
                }

                // 5. Immediately preceding generation within grace window -> apply app grace policy.
                if (
                    request.PresentedGeneration == session.Generation - 1
                    && request.GraceWindow > TimeSpan.Zero
                    && withinGrace
                )
                {
                    if (request.GracePolicy == SessionGracePolicy.Conflict)
                    {
                        return new SessionStoreRotateResult
                        {
                            Succeeded = false,
                            FailureReason = SessionRefreshFailureReason.ConcurrentRefreshConflict,
                        };
                    }

                    // Reissue: keep current generation and rotated_at untouched (cannot extend grace infinitely).
                    return new SessionStoreRotateResult
                    {
                        Succeeded = true,
                        ReusedWithinGrace = true,
                        Record = locked,
                    };
                }

                // 6. Reuse outside grace window (or older generation) -> revoke entire chain + bound impersonations.
                await using var revokeCommand = _Command(connection, transaction, _revokeChainSql);
                _dialect.AddParameter(revokeCommand, "SessionId", SqlColumnType.Guid, session.SessionId);
                _dialect.AddParameter(
                    revokeCommand,
                    "Reason",
                    SqlColumnType.Int16,
                    (short)SessionRevocationReason.TokenReuse
                );
                _dialect.AddParameter(
                    revokeCommand,
                    "CascadeReason",
                    SqlColumnType.Int16,
                    (short)SessionRevocationReason.ParentSessionRevoked
                );
                await revokeCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                return new SessionStoreRotateResult
                {
                    Succeeded = false,
                    FailureReason = SessionRefreshFailureReason.TokenReuseDetected,
                };
            },
            cancellationToken
        );
    }

    public Task<bool> IsActiveAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        return _RunReadAsync(
            "auth.session.is_active",
            async (connection, ct) =>
            {
                await using var command = _Command(connection, transaction: null, _isActiveSql);
                _dialect.AddParameter(command, "SessionId", SqlColumnType.Guid, sessionId);
                var scalar = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);

                return Convert.ToInt32(scalar, CultureInfo.InvariantCulture) == 1;
            },
            cancellationToken
        );
    }

    public Task<SessionRecord?> RecordFactorProofsAsync(
        Guid sessionId,
        IReadOnlyList<AuthenticationMethodProof> proofs,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrEmpty(proofs);

        return _RunAsync(
            "auth.session.record_factor_proofs",
            async (connection, transaction, ct) =>
            {
                SessionStoreRecord? locked;

                await using (var lockCommand = _Command(connection, transaction, _lockedReadSql))
                {
                    _dialect.AddParameter(lockCommand, "SessionId", SqlColumnType.Guid, sessionId);
                    await using var reader = await lockCommand.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    locked = await reader.ReadAsync(ct).ConfigureAwait(false)
                        ? await _ReadStoreRecordAsync(reader, ct).ConfigureAwait(false)
                        : null;
                }

                if (locked is null || locked.Session.IsRevoked)
                {
                    return null;
                }

                var merged = AuthenticationJsonSerializer.MergeFactorProofs(locked.Session.FactorProofs, proofs);
                var json = AuthenticationJsonSerializer.SerializeFactorProofs(merged);

                await using var updateCommand = _Command(connection, transaction, _updateFactorProofsSql);
                _dialect.AddParameter(updateCommand, "SessionId", SqlColumnType.Guid, sessionId);
                _dialect.AddParameter(updateCommand, "FactorProofsJson", SqlColumnType.Json, json);
                var affected = await updateCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                return affected == 1 ? locked.Session with { FactorProofs = merged } : null;
            },
            cancellationToken
        );
    }

    public Task<bool> RevokeAsync(Guid sessionId, SessionRevocationReason reason, CancellationToken cancellationToken)
    {
        return _RunAsync(
            "auth.session.revoke",
            async (connection, transaction, ct) =>
            {
                await using var command = _Command(connection, transaction, _revokeChainSql);
                _dialect.AddParameter(command, "SessionId", SqlColumnType.Guid, sessionId);
                _dialect.AddParameter(command, "Reason", SqlColumnType.Int16, (short)reason);
                _dialect.AddParameter(
                    command,
                    "CascadeReason",
                    SqlColumnType.Int16,
                    (short)SessionRevocationReason.ParentSessionRevoked
                );

                var affected = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                return affected > 0;
            },
            cancellationToken
        );
    }

    public Task<int> RevokeAllForSubjectAsync(
        string subjectId,
        string? tenantId,
        SessionRevocationReason reason,
        Guid? exceptSessionId,
        CancellationToken cancellationToken
    )
    {
        var c = _c;
        var tenantFilter = tenantId is null ? "" : $" AND {c.TenantId} = @TenantId";
        var exceptFilter = exceptSessionId is null ? "" : $" AND {c.SessionId} <> @ExceptSessionId";

        // Revoke matching subject sessions and cascade to any impersonation sessions whose parent is among them.
        var sql = _dialect.Render(
            new SqlClockedStatement(
                $"UPDATE {_table} "
                    + $"SET {c.RevokedAt} = {SqlDialectTokens.Now}, {c.RevocationReason} = @Reason "
                    + $"WHERE {c.RevokedAt} IS NULL AND ("
                    + $"({c.SubjectId} = @SubjectId{tenantFilter}{exceptFilter}) "
                    + $"OR {c.ImpersonatorSessionId} IN ("
                    + $"SELECT {c.SessionId} FROM {_table} WHERE {c.SubjectId} = @SubjectId{tenantFilter}{exceptFilter}"
                    + $"));"
            )
        );

        return _RunAsync(
            "auth.session.revoke_all",
            async (connection, transaction, ct) =>
            {
                await using var command = _Command(connection, transaction, sql);
                _dialect.AddParameter(
                    command,
                    "SubjectId",
                    SqlColumnType.KeyText(SessionFieldLimits.SubjectIdMaxLength),
                    subjectId
                );
                _dialect.AddParameter(command, "Reason", SqlColumnType.Int16, (short)reason);

                if (tenantId is not null)
                {
                    _dialect.AddParameter(
                        command,
                        "TenantId",
                        SqlColumnType.KeyText(SessionFieldLimits.TenantIdMaxLength),
                        tenantId
                    );
                }

                if (exceptSessionId is not null)
                {
                    _dialect.AddParameter(command, "ExceptSessionId", SqlColumnType.Guid, exceptSessionId.Value);
                }

                return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    public Task<IReadOnlyList<SessionRecord>> ListActiveForSubjectAsync(
        string subjectId,
        string? tenantId,
        CancellationToken cancellationToken
    )
    {
        return _RunReadAsync(
            "auth.session.list_active",
            async (connection, ct) =>
            {
                var sql = tenantId is not null ? _listActiveWithTenantSql : _listActiveWithoutTenantSql;
                await using var command = _Command(connection, transaction: null, sql);
                _dialect.AddParameter(
                    command,
                    "SubjectId",
                    SqlColumnType.KeyText(SessionFieldLimits.SubjectIdMaxLength),
                    subjectId
                );

                if (tenantId is not null)
                {
                    _dialect.AddParameter(
                        command,
                        "TenantId",
                        SqlColumnType.KeyText(SessionFieldLimits.TenantIdMaxLength),
                        tenantId
                    );
                }

                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                var results = new List<SessionRecord>();

                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var record = await _ReadStoreRecordAsync(reader, ct).ConfigureAwait(false);
                    results.Add(record.Session);
                }

                return (IReadOnlyList<SessionRecord>)results;
            },
            cancellationToken
        );
    }

    public Task<int> PurgeExpiredAsync(TimeSpan revokedRetention, int batchSize, CancellationToken cancellationToken)
    {
        return _RunAsync(
            "auth.session.purge",
            async (connection, transaction, ct) =>
            {
                await using var command = _Command(connection, transaction, _purgeSql);
                _dialect.AddDuration(command, "RevokedRetention", revokedRetention);
                _dialect.AddParameter(command, "BatchSize", SqlColumnType.Int32, batchSize);
                return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    private static async Task<SessionStoreRecord> _ReadStoreRecordAsync(
        DbDataReader reader,
        CancellationToken cancellationToken
    )
    {
        var sessionId = reader.GetGuid(0);
        var tenantId = await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(1);
        var subjectId = reader.GetString(2);
        var accountType = await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(3);
        var lifetimeClass = (SessionLifetimeClass)reader.GetInt16(4);
        var sessionSalt = await reader.GetFieldValueAsync<byte[]>(5, cancellationToken).ConfigureAwait(false);
        var keyId = reader.GetString(6);
        var generation = reader.GetInt64(7);
        var createdAt = await reader.GetFieldValueAsync<DateTimeOffset>(8, cancellationToken).ConfigureAwait(false);
        var rotatedAt = await reader.IsDBNullAsync(9, cancellationToken).ConfigureAwait(false)
            ? (DateTimeOffset?)null
            : await reader.GetFieldValueAsync<DateTimeOffset>(9, cancellationToken).ConfigureAwait(false);
        var idleExpiresAt = await reader
            .GetFieldValueAsync<DateTimeOffset>(10, cancellationToken)
            .ConfigureAwait(false);
        var absoluteExpiresAt = await reader
            .GetFieldValueAsync<DateTimeOffset>(11, cancellationToken)
            .ConfigureAwait(false);
        var revokedAt = await reader.IsDBNullAsync(12, cancellationToken).ConfigureAwait(false)
            ? (DateTimeOffset?)null
            : await reader.GetFieldValueAsync<DateTimeOffset>(12, cancellationToken).ConfigureAwait(false);
        var revocationReason = await reader.IsDBNullAsync(13, cancellationToken).ConfigureAwait(false)
            ? (SessionRevocationReason?)null
            : (SessionRevocationReason)reader.GetInt16(13);
        var factorProofsJson = await reader.IsDBNullAsync(14, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(14);
        var impersonatorSessionId = await reader.IsDBNullAsync(15, cancellationToken).ConfigureAwait(false)
            ? (Guid?)null
            : reader.GetGuid(15);
        var impersonatorSubjectId = await reader.IsDBNullAsync(16, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(16);
        var impersonationReason = await reader.IsDBNullAsync(17, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(17);
        var actorChainJson = await reader.IsDBNullAsync(18, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(18);
        var deviceMetadataJson = await reader.IsDBNullAsync(19, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(19);

        SessionImpersonation? impersonation = null;

        if (impersonatorSessionId is { } parentId && impersonatorSubjectId is not null)
        {
            var actorChain = AuthenticationJsonSerializer.DeserializeActorClaim(actorChainJson)
                ?? new ActorClaim { SubjectId = impersonatorSubjectId, SessionId = parentId };

            impersonation = new SessionImpersonation
            {
                ImpersonatorSessionId = parentId,
                ImpersonatorSubjectId = impersonatorSubjectId,
                Reason = impersonationReason ?? string.Empty,
                ActorChain = actorChain,
            };
        }

        var session = new SessionRecord
        {
            SessionId = sessionId,
            TenantId = tenantId,
            SubjectId = subjectId,
            AccountType = accountType,
            LifetimeClass = lifetimeClass,
            Generation = generation,
            CreatedAt = createdAt,
            RotatedAt = rotatedAt,
            IdleExpiresAt = idleExpiresAt,
            AbsoluteExpiresAt = absoluteExpiresAt,
            RevokedAt = revokedAt,
            RevocationReason = revocationReason,
            FactorProofs = AuthenticationJsonSerializer.DeserializeFactorProofs(factorProofsJson),
            Impersonation = impersonation,
            DeviceMetadata = AuthenticationJsonSerializer.DeserializeDeviceMetadata(deviceMetadataJson),
        };

        return new SessionStoreRecord
        {
            Session = session,
            SessionSalt = sessionSalt,
            KeyId = keyId,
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
}
#pragma warning restore CA2100
