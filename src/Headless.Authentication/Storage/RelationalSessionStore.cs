// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;
using System.Data.Common;
using System.Diagnostics;
using Headless.Authentication.Internal;
using Headless.Checks;
using Headless.Sql;
using Headless.UnitOfWork;

namespace Headless.Authentication;

/// <summary>
/// Shared relational single-row session store written once against <see cref="ISqlDialect"/>. Performs CAS rotation
/// on generation, database-clock idle/absolute deadline and grace-window checks, reuse-outside-grace chain revocation,
/// and bounded multi-hop recursive CTE ancestor liveness and descendant cascade revocation for impersonation.
/// </summary>
#pragma warning disable CA2100 // SQL text comes from ISqlDialect over validated schema/table names; all values are parameters.
internal sealed class RelationalSessionStore : IEnlistableSessionStore
{
    private const string _Operation = "authentication session";
    internal const int ActiveIdsBatchSize = 500;

    private readonly ISqlDialect _dialect;
    private readonly bool _isPostgreSql;
    private readonly RelationalAuthenticationOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly string _packageName;
    private readonly string _table;
    private readonly SessionColumns _c;
    private readonly string _selectAllColumns;
    private readonly string _selectAllPrefixed;
    private readonly string _selectAllRevokedColumns;
    private readonly string _insertSql;
    private readonly string _insertCappedSql;
    private readonly string _getSql;
    private readonly string _getActiveSql;
    private readonly string _getActiveIdsSql;
    private readonly string _lockedReadSql;
    private readonly string _clockStatusSql;
    private readonly string _rotateCasSql;
    private readonly string _isActiveSql;
    private readonly string _revokeChainSql;
    private readonly string _lockRevokeActiveSql;
    private readonly string _revokeActiveChainSql;
    private readonly string _updateFactorProofsSql;
    private readonly string _updateScopeSql;
    private readonly string[] _purgeArmSqls;
    private int _purgeArmOffset;

    public RelationalSessionStore(
        ISqlDialect dialect,
        RelationalAuthenticationOptions options,
        TimeProvider timeProvider,
        string packageName
    )
    {
        _dialect = Argument.IsNotNull(dialect);
        _isPostgreSql = string.Equals(dialect.DisplayName, "PostgreSQL", StringComparison.OrdinalIgnoreCase);
        _options = Argument.IsNotNull(options);
        _timeProvider = Argument.IsNotNull(timeProvider);
        _packageName = Argument.IsNotNullOrWhiteSpace(packageName);

        _table = dialect.Qualify(options.Schema, options.SessionsTableName);
        _c = new SessionColumns(dialect);
        var c = _c;

        string[] allCols =
        [
            c.SessionId,
            c.TenantId,
            c.Realm,
            c.SubjectId,
            c.AccountId,
            c.AccountType,
            c.LifetimeClass,
            c.AllowRefresh,
            c.SessionSalt,
            c.KeyId,
            c.Generation,
            c.CreatedAt,
            c.RotatedAt,
            c.IdleExpiresAt,
            c.AbsoluteExpiresAt,
            c.RevokedAt,
            c.RevocationReason,
            c.RevocationDetail,
            c.RevokedBySubjectId,
            c.FactorProofsJson,
            c.ImpersonatorSessionId,
            c.ImpersonatorSubjectId,
            c.ImpersonationReason,
            c.ActorChainJson,
            c.DeviceMetadataJson,
            c.MetadataJson,
        ];
        _selectAllColumns = string.Join(", ", allCols);
        _selectAllPrefixed = string.Join(", ", allCols.Select(static col => "s." + col));
        var revokedPrefix = _isPostgreSql ? "t." : "INSERTED.";
        _selectAllRevokedColumns = string.Join(", ", allCols.Select(col => revokedPrefix + col));

        var idleExpr = dialect.ShiftByDuration(SqlDialectTokens.Now, "IdleLifetime");
        var absoluteExpr = dialect.ShiftByDuration(SqlDialectTokens.Now, "AbsoluteLifetime");
        var clampedIdleExpr = $"CASE WHEN {idleExpr} < {absoluteExpr} THEN {idleExpr} ELSE {absoluteExpr} END";

        _insertSql = dialect.Render(
            new SqlInsert(
                _table,
                allCols,
                [
                    "@SessionId",
                    "@TenantId",
                    "@Realm",
                    "@SubjectId",
                    "@AccountId",
                    "@AccountType",
                    "@LifetimeClass",
                    "@AllowRefresh",
                    "@SessionSalt",
                    "@KeyId",
                    "1",
                    SqlDialectTokens.Now,
                    "NULL",
                    clampedIdleExpr,
                    absoluteExpr,
                    "NULL",
                    "NULL",
                    "NULL",
                    "NULL",
                    "@FactorProofsJson",
                    "@ImpersonatorSessionId",
                    "@ImpersonatorSubjectId",
                    "@ImpersonationReason",
                    "@ActorChainJson",
                    "@DeviceMetadataJson",
                    "@MetadataJson",
                ],
                [c.CreatedAt, c.IdleExpiresAt, c.AbsoluteExpiresAt]
            )
        );

        if (_isPostgreSql)
        {
            var pgIdle = dialect.ShiftByDuration("clock.now", "IdleLifetime");
            var pgAbs = dialect.ShiftByDuration("clock.now", "AbsoluteLifetime");
            var pgClampedAbs = $"CASE WHEN @AbsoluteExpiresAtCap < {pgAbs} THEN @AbsoluteExpiresAtCap ELSE {pgAbs} END";
            var pgClampedIdle = $"CASE WHEN {pgIdle} < ({pgClampedAbs}) THEN {pgIdle} ELSE ({pgClampedAbs}) END";

            _insertCappedSql = $"""
                WITH clock AS (SELECT clock_timestamp() AS now)
                INSERT INTO {_table} ({_selectAllColumns})
                SELECT @SessionId, @TenantId, @Realm, @SubjectId, @AccountId, @AccountType, @LifetimeClass, @AllowRefresh, @SessionSalt, @KeyId, 1, clock.now, NULL, {pgClampedIdle}, {pgClampedAbs}, NULL, NULL, NULL, NULL, @FactorProofsJson, @ImpersonatorSessionId, @ImpersonatorSubjectId, @ImpersonationReason, @ActorChainJson, @DeviceMetadataJson, @MetadataJson
                FROM clock
                WHERE @AbsoluteExpiresAtCap > clock.now
                RETURNING {c.CreatedAt}, {c.IdleExpiresAt}, {c.AbsoluteExpiresAt};
                """;
        }
        else
        {
            var sqlIdle = dialect.ShiftByDuration("@now", "IdleLifetime");
            var sqlAbs = dialect.ShiftByDuration("@now", "AbsoluteLifetime");
            var sqlClampedAbs =
                $"CASE WHEN @AbsoluteExpiresAtCap < {sqlAbs} THEN @AbsoluteExpiresAtCap ELSE {sqlAbs} END";
            var sqlClampedIdle = $"CASE WHEN {sqlIdle} < ({sqlClampedAbs}) THEN {sqlIdle} ELSE ({sqlClampedAbs}) END";

            _insertCappedSql = $"""
                DECLARE @now datetimeoffset(7) = SYSUTCDATETIME();
                IF @AbsoluteExpiresAtCap > @now
                BEGIN
                    INSERT INTO {_table} ({_selectAllColumns})
                    OUTPUT INSERTED.{c.CreatedAt}, INSERTED.{c.IdleExpiresAt}, INSERTED.{c.AbsoluteExpiresAt}
                    VALUES (@SessionId, @TenantId, @Realm, @SubjectId, @AccountId, @AccountType, @LifetimeClass, @AllowRefresh, @SessionSalt, @KeyId, 1, @now, NULL, {sqlClampedIdle}, {sqlClampedAbs}, NULL, NULL, NULL, NULL, @FactorProofsJson, @ImpersonatorSessionId, @ImpersonatorSubjectId, @ImpersonationReason, @ActorChainJson, @DeviceMetadataJson, @MetadataJson);
                END
                """;
        }

        // A unit reads the session with these before its guard locks the application's rows. A lock kept from here would
        // reverse that order, and two units that each keep a shared one deadlock when they rotate.
        var unheldTable = dialect.ReadWithoutHoldingLock(_table);
        _getSql = dialect.Render(
            new SqlClockedStatement(
                $"SELECT {_selectAllColumns}, {SqlDialectTokens.Now} FROM {unheldTable} WHERE {c.SessionId} = @SessionId;"
            )
            {
                ReadsOneRow = true,
            }
        );

        _lockedReadSql = dialect.Render(new SqlLockedRead(_table, [new(c.SessionId, "SessionId")], allCols));

        var graceLimitExpr = dialect.ShiftByDuration(c.RotatedAt, "GraceWindow");
        _clockStatusSql = dialect.Render(
            new SqlClockedStatement(
                $"SELECT "
                    + $"CASE WHEN {c.AbsoluteExpiresAt} <= {SqlDialectTokens.Now} THEN 1 ELSE 0 END, "
                    + $"CASE WHEN {c.IdleExpiresAt} <= {SqlDialectTokens.Now} THEN 1 ELSE 0 END, "
                    + $"CASE WHEN {c.RotatedAt} IS NOT NULL AND {graceLimitExpr} >= {SqlDialectTokens.Now} THEN 1 ELSE 0 END, "
                    + $"{SqlDialectTokens.Now} "
                    + $"FROM {unheldTable} WHERE {c.SessionId} = @SessionId;"
            )
        );

        var nextIdleExpr = dialect.ShiftByDuration(SqlDialectTokens.Now, "IdleLifetime");
        _rotateCasSql = dialect.Render(
            new SqlFencedTransition(
                _table,
                [new(c.SessionId, "SessionId")],
                $"{c.Generation} = @PresentedGeneration AND {c.RevokedAt} IS NULL AND {c.IdleExpiresAt} > {SqlDialectTokens.Now} AND {c.AbsoluteExpiresAt} > {SqlDialectTokens.Now}",
                $"{c.Generation} = {c.Generation} + 1, "
                    + $"{c.KeyId} = COALESCE(@ActiveKeyId, {c.KeyId}), "
                    + $"{c.RotatedAt} = {SqlDialectTokens.Now}, "
                    + $"{c.IdleExpiresAt} = CASE WHEN {nextIdleExpr} < {c.AbsoluteExpiresAt} THEN {nextIdleExpr} ELSE {c.AbsoluteExpiresAt} END, "
                    + $"{c.DeviceMetadataJson} = @DeviceMetadataJson, "
                    + $"{c.MetadataJson} = @MetadataJson",
                [c.Generation, c.KeyId, c.RotatedAt, c.IdleExpiresAt, c.DeviceMetadataJson, c.MetadataJson]
            )
        );

        // Bounded multi-hop recursive CTE for ancestor chain liveness (handles depth 0..MaxActorChainDepth).
        _isActiveSql = _BuildAncestorChainQuery(returnRow: false);
        _getActiveSql = _BuildAncestorChainQuery(returnRow: true);
        _getActiveIdsSql = _BuildGetActiveIdsSql();

        // Bounded multi-hop recursive CTE for cascading revocation to all descendant impersonations.
        _revokeChainSql = _BuildRevokeChainSql();
        var singleRootWhere = $"s.{c.SessionId} = @SessionId";
        _lockRevokeActiveSql = _BuildLockRevokeCandidatesSql(singleRootWhere);
        _revokeActiveChainSql = _BuildRevokeActiveCascadeSql(singleRootWhere);

        _updateFactorProofsSql = _isPostgreSql
            ? dialect.Render(
                new SqlClockedStatement(
                    $"UPDATE {_table} SET {c.FactorProofsJson} = @FactorProofsJson "
                        + $"WHERE {c.SessionId} = @SessionId AND {c.RevokedAt} IS NULL "
                        + $"AND {c.IdleExpiresAt} > {SqlDialectTokens.Now} AND {c.AbsoluteExpiresAt} > {SqlDialectTokens.Now} "
                        + $"RETURNING {SqlDialectTokens.Now};"
                )
            )
            : dialect.Render(
                new SqlClockedStatement(
                    $"UPDATE {_table} SET {c.FactorProofsJson} = @FactorProofsJson "
                        + $"OUTPUT {SqlDialectTokens.Now} "
                        + $"WHERE {c.SessionId} = @SessionId AND {c.RevokedAt} IS NULL "
                        + $"AND {c.IdleExpiresAt} > {SqlDialectTokens.Now} AND {c.AbsoluteExpiresAt} > {SqlDialectTokens.Now};"
                )
            );

        _updateScopeSql = _isPostgreSql
            ? dialect.Render(
                new SqlClockedStatement(
                    $"UPDATE {_table} SET {c.TenantId} = @TenantId, {c.AccountId} = @AccountId, {c.AccountType} = @AccountType, {c.MetadataJson} = @MetadataJson "
                        + $"WHERE {c.SessionId} = @SessionId AND {c.RevokedAt} IS NULL "
                        + $"AND {c.IdleExpiresAt} > {SqlDialectTokens.Now} AND {c.AbsoluteExpiresAt} > {SqlDialectTokens.Now} "
                        + $"RETURNING {SqlDialectTokens.Now};"
                )
            )
            : dialect.Render(
                new SqlClockedStatement(
                    $"UPDATE {_table} SET {c.TenantId} = @TenantId, {c.AccountId} = @AccountId, {c.AccountType} = @AccountType, {c.MetadataJson} = @MetadataJson "
                        + $"OUTPUT {SqlDialectTokens.Now} "
                        + $"WHERE {c.SessionId} = @SessionId AND {c.RevokedAt} IS NULL "
                        + $"AND {c.IdleExpiresAt} > {SqlDialectTokens.Now} AND {c.AbsoluteExpiresAt} > {SqlDialectTokens.Now};"
                )
            );

        // Three single-predicate arms so every arm seeks its own timestamp index (idle, absolute, or revoked) without
        // scanning the table, and revoked sessions inside RevokedRetention are never deleted early by expiry arms.
        var retentionCutoff = dialect.ShiftByDuration(SqlDialectTokens.Now, "Retention", subtract: true);
        PurgeIdleExpiredSql = dialect.Render(
            new SqlDeleteBatch(
                _table,
                [c.SessionId],
                $"{c.RevokedAt} IS NULL AND {c.IdleExpiresAt} <= {retentionCutoff}",
                "BatchSize"
            )
            {
                Seek = true,
            }
        );
        PurgeAbsoluteExpiredSql = dialect.Render(
            new SqlDeleteBatch(
                _table,
                [c.SessionId],
                $"{c.RevokedAt} IS NULL AND {c.AbsoluteExpiresAt} <= {retentionCutoff}",
                "BatchSize"
            )
            {
                Seek = true,
            }
        );
        PurgeRevokedSql = dialect.Render(
            new SqlDeleteBatch(
                _table,
                [c.SessionId],
                $"{c.RevokedAt} IS NOT NULL AND {c.RevokedAt} <= {retentionCutoff}",
                "BatchSize"
            )
            {
                Seek = true,
            }
        );
        _purgeArmSqls = [PurgeIdleExpiredSql, PurgeAbsoluteExpiredSql, PurgeRevokedSql];
    }

    internal string PurgeIdleExpiredSql { get; }

    internal string PurgeAbsoluteExpiredSql { get; }

    internal string PurgeRevokedSql { get; }

    public Task<SessionStoreRecord> CreateAsync(SessionStoreCreateRequest request, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(request);

        return _RunAsync(
            "auth.session.create",
            (connection, transaction, ct) => _CreateAsync(connection, transaction, request, ct),
            cancellationToken
        );
    }

    private async Task<SessionStoreRecord> _CreateAsync(
        DbConnection connection,
        DbTransaction transaction,
        SessionStoreCreateRequest request,
        CancellationToken cancellationToken
    )
    {
        var factorProofsJson = AuthenticationJsonSerializer.SerializeFactorProofs(request.FactorProofs);
        var deviceMetadataJson = AuthenticationJsonSerializer.SerializeDeviceMetadata(request.DeviceMetadata);
        var metadataJson = AuthenticationJsonSerializer.SerializeMetadata(request.Metadata);
        var actorChainJson = request.Impersonation is not null
            ? AuthenticationJsonSerializer.SerializeActorClaim(request.Impersonation.ActorChain)
            : null;

        var sql = request.AbsoluteExpiresAtCap.HasValue ? _insertCappedSql : _insertSql;

        await using var command = _Command(connection, transaction, sql);
        _dialect.AddParameter(command, "SessionId", SqlColumnType.Guid, request.SessionId);
        _dialect.AddParameter(
            command,
            "TenantId",
            SqlColumnType.KeyText(SessionFieldLimits.TenantIdMaxLength),
            request.TenantId
        );
        _dialect.AddParameter(
            command,
            "Realm",
            SqlColumnType.KeyText(SessionFieldLimits.RealmMaxLength),
            request.Realm
        );
        _dialect.AddParameter(
            command,
            "SubjectId",
            SqlColumnType.KeyText(SessionFieldLimits.SubjectIdMaxLength),
            request.SubjectId
        );
        _dialect.AddParameter(
            command,
            "AccountId",
            SqlColumnType.KeyText(SessionFieldLimits.AccountIdMaxLength),
            request.AccountId
        );
        _dialect.AddParameter(
            command,
            "AccountType",
            SqlColumnType.KeyText(SessionFieldLimits.AccountTypeMaxLength),
            request.AccountType
        );
        _dialect.AddParameter(command, "LifetimeClass", SqlColumnType.Int16, (short)request.LifetimeClass);
        _dialect.AddParameter(command, "AllowRefresh", SqlColumnType.Boolean, request.AllowRefresh);
        _dialect.AddParameter(command, "SessionSalt", SqlColumnType.FixedBinary(32), request.SessionSalt);
        _dialect.AddParameter(
            command,
            "KeyId",
            SqlColumnType.KeyText(SessionFieldLimits.KeyIdMaxLength),
            request.KeyId
        );
        _dialect.AddDuration(command, "IdleLifetime", request.IdleLifetime);
        _dialect.AddDuration(command, "AbsoluteLifetime", request.AbsoluteLifetime);

        if (request.AbsoluteExpiresAtCap is { } cap)
        {
            _dialect.AddParameter(command, "AbsoluteExpiresAtCap", SqlColumnType.Timestamp, cap);
        }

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
        _dialect.AddParameter(command, "MetadataJson", SqlColumnType.Json, metadataJson);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (request.AbsoluteExpiresAtCap.HasValue)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(request),
                    "AbsoluteExpiresAtCap must be in the future on the store clock."
                );
            }

            throw new InvalidOperationException("Session insert returned no row.");
        }

        var createdAt = await reader.GetFieldValueAsync<DateTimeOffset>(0, cancellationToken).ConfigureAwait(false);
        var idleExpiresAt = await reader.GetFieldValueAsync<DateTimeOffset>(1, cancellationToken).ConfigureAwait(false);
        var absoluteExpiresAt = await reader
            .GetFieldValueAsync<DateTimeOffset>(2, cancellationToken)
            .ConfigureAwait(false);

        var session = new SessionRecord
        {
            SessionId = request.SessionId,
            TenantId = request.TenantId,
            Realm = request.Realm,
            SubjectId = request.SubjectId,
            AccountId = request.AccountId,
            AccountType = request.AccountType,
            LifetimeClass = request.LifetimeClass,
            AllowRefresh = request.AllowRefresh,
            Generation = 1,
            CreatedAt = createdAt,
            RotatedAt = null,
            IdleExpiresAt = idleExpiresAt,
            AbsoluteExpiresAt = absoluteExpiresAt,
            StoreClockOffset = _timeProvider.GetUtcNow() - createdAt,
            RevokedAt = null,
            RevocationReason = null,
            RevocationDetail = null,
            RevokedBySubjectId = null,
            FactorProofs = request.FactorProofs,
            Impersonation = request.Impersonation,
            DeviceMetadata = request.DeviceMetadata,
            Metadata = request.Metadata,
        };

        return new SessionStoreRecord
        {
            Session = session,
            SessionSalt = request.SessionSalt.ToArray(),
            KeyId = request.KeyId,
        };
    }

    public Task<SessionStoreRecord?> GetAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        return _RunReadAsync(
            "auth.session.get",
            (connection, ct) => _GetAsync(connection, transaction: null, sessionId, ct),
            cancellationToken
        );
    }

    private async Task<SessionStoreRecord?> _GetAsync(
        DbConnection connection,
        DbTransaction? transaction,
        Guid sessionId,
        CancellationToken cancellationToken
    )
    {
        await using var command = _Command(connection, transaction, _getSql);
        _dialect.AddParameter(command, "SessionId", SqlColumnType.Guid, sessionId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? await _ReadStoreRecordAsync(reader, cancellationToken).ConfigureAwait(false)
            : null;
    }

    public Task<SessionRecord?> GetActiveAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        return _RunReadAsync(
            "auth.session.get_active",
            async (connection, ct) =>
            {
                await using var command = _Command(connection, transaction: null, _getActiveSql);
                _dialect.AddParameter(command, "SessionId", SqlColumnType.Guid, sessionId);
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

                return await reader.ReadAsync(ct).ConfigureAwait(false)
                    ? (await _ReadStoreRecordAsync(reader, ct).ConfigureAwait(false)).Session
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
        PortableField.Optional(request.ActiveKeyId, SessionFieldLimits.KeyIdMaxLength, nameof(request.ActiveKeyId));

        return _RunAsync(
            "auth.session.rotate",
            (connection, transaction, ct) => _RotateAsync(connection, transaction, request, ct),
            cancellationToken
        );
    }

    private async Task<SessionStoreRotateResult> _RotateAsync(
        DbConnection connection,
        DbTransaction transaction,
        SessionStoreRotateRequest request,
        CancellationToken cancellationToken
    )
    {
        // 1. Acquire update-intent row lock on the session before evaluating the store clock.
        SessionStoreRecord? locked;

        await using (var lockCommand = _Command(connection, transaction, _lockedReadSql))
        {
            _dialect.AddParameter(lockCommand, "SessionId", SqlColumnType.Guid, request.SessionId);
            await using var reader = await lockCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            locked = await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? await _ReadStoreRecordAsync(reader, cancellationToken).ConfigureAwait(false)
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
                Record = locked,
            };
        }

        if (!session.AllowRefresh)
        {
            return new SessionStoreRotateResult
            {
                Succeeded = false,
                FailureReason = SessionRefreshFailureReason.RefreshNotAllowed,
                Record = locked,
            };
        }

        // 2. If this is an impersonation session, verify the ENTIRE ancestor chain is active.
        if (session.Impersonation is { } impersonation)
        {
            await using var parentCommand = _Command(connection, transaction, _isActiveSql);
            _dialect.AddParameter(parentCommand, "SessionId", SqlColumnType.Guid, impersonation.ImpersonatorSessionId);
            var parentActive = Convert.ToInt32(
                await parentCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                CultureInfo.InvariantCulture
            );

            if (parentActive != 1)
            {
                await _RevokeAsync(
                        connection,
                        transaction,
                        session.SessionId,
                        SessionRevocationReason.ParentSessionRevoked,
                        revocationDetail: null,
                        revokedBySubjectId: null,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                var revokedRecord = await _GetAsync(connection, transaction, session.SessionId, cancellationToken)
                    .ConfigureAwait(false)
                    ?? locked;

                return new SessionStoreRotateResult
                {
                    Succeeded = false,
                    FailureReason = SessionRefreshFailureReason.ParentSessionInactive,
                    Record = revokedRecord,
                };
            }
        }

        // 3. Evaluate deadlines and grace window on the database clock under the held lock.
        bool absoluteExpired;
        bool idleExpired;
        bool withinGrace;
        DateTimeOffset storeNow;

        await using (var statusCommand = _Command(connection, transaction, _clockStatusSql))
        {
            _dialect.AddParameter(statusCommand, "SessionId", SqlColumnType.Guid, session.SessionId);
            _dialect.AddDuration(statusCommand, "GraceWindow", request.GraceWindow);
            await using var reader = await statusCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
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
            storeNow = await reader.GetFieldValueAsync<DateTimeOffset>(3, cancellationToken).ConfigureAwait(false);
        }

        if (absoluteExpired)
        {
            return new SessionStoreRotateResult
            {
                Succeeded = false,
                FailureReason = SessionRefreshFailureReason.AbsoluteExpired,
                Record = locked,
            };
        }

        if (idleExpired)
        {
            return new SessionStoreRotateResult
            {
                Succeeded = false,
                FailureReason = SessionRefreshFailureReason.IdleExpired,
                Record = locked,
            };
        }

        var scopeChanged = request.ExpectedScope?.Matches(session) == false;

        // 4. Current generation presented -> atomic CAS increment with merged device & session metadata.
        if (request.PresentedGeneration == session.Generation)
        {
            if (scopeChanged)
            {
                return new SessionStoreRotateResult
                {
                    Succeeded = false,
                    FailureReason = SessionRefreshFailureReason.ConcurrentRefreshConflict,
                    Record = locked,
                };
            }

            var mergedDevice = AuthenticationJsonSerializer.MergeDeviceMetadata(
                session.DeviceMetadata,
                request.DeviceMetadata
            );
            var mergedMetadata = AuthenticationJsonSerializer.MergeMetadata(session.Metadata, request.MetadataUpdates);

            var deviceMetadataJson = AuthenticationJsonSerializer.SerializeDeviceMetadata(mergedDevice);
            var metadataJson = AuthenticationJsonSerializer.SerializeMetadata(mergedMetadata);

            await using var casCommand = _Command(connection, transaction, _rotateCasSql);
            _dialect.AddParameter(casCommand, "SessionId", SqlColumnType.Guid, session.SessionId);
            _dialect.AddParameter(casCommand, "PresentedGeneration", SqlColumnType.Int64, request.PresentedGeneration);
            _dialect.AddParameter(
                casCommand,
                "ActiveKeyId",
                SqlColumnType.KeyText(SessionFieldLimits.KeyIdMaxLength),
                request.ActiveKeyId
            );
            _dialect.AddDuration(casCommand, "IdleLifetime", request.IdleLifetime);
            _dialect.AddParameter(casCommand, "DeviceMetadataJson", SqlColumnType.Json, deviceMetadataJson);
            _dialect.AddParameter(command: casCommand, "MetadataJson", SqlColumnType.Json, metadataJson);

            var casOutcome = await SqlFencedCommand
                .ExecuteAsync<
                    SessionStoreRecord,
                    (
                        long Generation,
                        string KeyId,
                        DateTimeOffset RotatedAt,
                        DateTimeOffset IdleExpiresAt,
                        SessionDeviceMetadata? Device,
                        IReadOnlyDictionary<string, string>? Metadata
                    )
                >(
                    casCommand,
                    lockedRead: false,
                    static (_, _) => throw new UnreachableException(),
                    static async (reader, token) =>
                    {
                        var gen = reader.GetInt64(1);
                        var keyId = reader.GetString(2);
                        var rotatedAt = await reader.GetFieldValueAsync<DateTimeOffset>(3, token).ConfigureAwait(false);
                        var idleExpires = await reader
                            .GetFieldValueAsync<DateTimeOffset>(4, token)
                            .ConfigureAwait(false);
                        var devJson = await reader.IsDBNullAsync(5, token).ConfigureAwait(false)
                            ? null
                            : reader.GetString(5);
                        var metaJson = await reader.IsDBNullAsync(6, token).ConfigureAwait(false)
                            ? null
                            : reader.GetString(6);

                        return (
                            gen,
                            keyId,
                            rotatedAt,
                            idleExpires,
                            AuthenticationJsonSerializer.DeserializeDeviceMetadata(devJson),
                            AuthenticationJsonSerializer.DeserializeMetadata(metaJson)
                        );
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (casOutcome.IsAccepted)
            {
                var appNow = _timeProvider.GetUtcNow();

                return casOutcome.Match(
                    (updated, _) =>
                        new SessionStoreRotateResult
                        {
                            Succeeded = true,
                            ReusedWithinGrace = false,
                            Record = locked with
                            {
                                KeyId = updated.KeyId,
                                Session = session with
                                {
                                    Generation = updated.Generation,
                                    RotatedAt = updated.RotatedAt,
                                    IdleExpiresAt = updated.IdleExpiresAt,
                                    StoreClockOffset = appNow - updated.RotatedAt,
                                    DeviceMetadata = updated.Device,
                                    Metadata = updated.Metadata,
                                },
                            },
                        },
                    static _ => throw new UnreachableException()
                );
            }

            // Re-evaluate deadlines on the held lock so an AbsoluteExpiresAt that elapsed between _clockStatusSql and
            // _rotateCasSql is not misreported as IdleExpired.
            var postMissAbsoluteExpired = session.AbsoluteExpiresAt <= session.IdleExpiresAt;

            await using (var recheckCommand = _Command(connection, transaction, _clockStatusSql))
            {
                _dialect.AddParameter(recheckCommand, "SessionId", SqlColumnType.Guid, session.SessionId);
                _dialect.AddDuration(recheckCommand, "GraceWindow", request.GraceWindow);
                await using var reader = await recheckCommand
                    .ExecuteReaderAsync(cancellationToken)
                    .ConfigureAwait(false);

                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    postMissAbsoluteExpired =
                        Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture) == 1
                        || postMissAbsoluteExpired;
                }
            }

            return new SessionStoreRotateResult
            {
                Succeeded = false,
                FailureReason = postMissAbsoluteExpired
                    ? SessionRefreshFailureReason.AbsoluteExpired
                    : SessionRefreshFailureReason.IdleExpired,
                Record = locked,
            };
        }

        // 5. Immediately preceding generation within grace window -> apply app grace policy.
        if (request.PresentedGeneration == session.Generation - 1 && request.GraceWindow > TimeSpan.Zero && withinGrace)
        {
            if (scopeChanged || request.GracePolicy == SessionGracePolicy.Conflict)
            {
                return new SessionStoreRotateResult
                {
                    Succeeded = false,
                    FailureReason = SessionRefreshFailureReason.ConcurrentRefreshConflict,
                    Record = locked,
                };
            }

            return new SessionStoreRotateResult
            {
                Succeeded = true,
                ReusedWithinGrace = true,
                Record = locked with
                {
                    Session = session with { StoreClockOffset = _timeProvider.GetUtcNow() - storeNow },
                },
            };
        }

        // 6. Reuse outside grace window (or older generation) -> revoke entire chain + all descendants.
        await _RevokeAsync(
                connection,
                transaction,
                session.SessionId,
                SessionRevocationReason.TokenReuse,
                revocationDetail: null,
                revokedBySubjectId: null,
                cancellationToken
            )
            .ConfigureAwait(false);

        var postRevokeRecord = await _GetAsync(connection, transaction, session.SessionId, cancellationToken)
            .ConfigureAwait(false)
            ?? locked;

        return new SessionStoreRotateResult
        {
            Succeeded = false,
            FailureReason = SessionRefreshFailureReason.TokenReuseDetected,
            Record = postRevokeRecord,
        };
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

    public async Task<IReadOnlySet<Guid>> GetActiveIdsAsync(
        IReadOnlyCollection<Guid> sessionIds,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(sessionIds);
        cancellationToken.ThrowIfCancellationRequested();

        if (sessionIds.Count == 0)
        {
            return FrozenSet<Guid>.Empty;
        }

        var distinct = new HashSet<Guid>(sessionIds.Count);

        foreach (var id in sessionIds)
        {
            if (id != Guid.Empty)
            {
                distinct.Add(id);
            }
        }

        if (distinct.Count == 0)
        {
            return FrozenSet<Guid>.Empty;
        }

        var active = new HashSet<Guid>();

        foreach (var chunk in distinct.Chunk(ActiveIdsBatchSize))
        {
            // One SqlAutonomousRead per chunk so each read holds its single-statement contract and retries cleanly.
            var chunkActive = await _RunReadAsync(
                    "auth.session.get_active_ids",
                    async (connection, ct) =>
                    {
                        var found = new List<Guid>();
                        await using var command = _Command(connection, transaction: null, _getActiveIdsSql);
                        _dialect.AddListParameter(command, "SessionIds", SqlColumnType.Guid, chunk);
                        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

                        while (await reader.ReadAsync(ct).ConfigureAwait(false))
                        {
                            found.Add(reader.GetGuid(0));
                        }

                        return found;
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);

            active.UnionWith(chunkActive);
        }

        return active;
    }

    public Task<SessionRecord?> RecordFactorProofsAsync(
        Guid sessionId,
        IReadOnlyList<AuthenticationMethodProof> proofs,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrEmpty(proofs);

        return _UpdateFactorProofsCoreAsync(sessionId, proofs, replace: false, cancellationToken);
    }

    public Task<SessionRecord?> ReplaceFactorProofsAsync(
        Guid sessionId,
        IReadOnlyList<AuthenticationMethodProof> proofs,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(proofs);

        return _UpdateFactorProofsCoreAsync(sessionId, proofs, replace: true, cancellationToken);
    }

    public Task<SessionRecord?> UpdateScopeAsync(SessionStoreScopeUpdate update, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(update);

        return _RunAsync(
            "auth.session.update_scope",
            (connection, transaction, ct) =>
                _UpdateScopeAsync(connection, transaction, update, isInRealm: static _ => true, ct),
            cancellationToken
        );
    }

    private async Task<SessionRecord?> _UpdateScopeAsync(
        DbConnection connection,
        DbTransaction transaction,
        SessionStoreScopeUpdate update,
        Func<SessionRecord, bool> isInRealm,
        CancellationToken cancellationToken
    )
    {
        SessionStoreRecord? locked;

        await using (var lockCommand = _Command(connection, transaction, _lockedReadSql))
        {
            _dialect.AddParameter(lockCommand, "SessionId", SqlColumnType.Guid, update.SessionId);
            await using var reader = await lockCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            locked = await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? await _ReadStoreRecordAsync(reader, cancellationToken).ConfigureAwait(false)
                : null;
        }

        if (locked is null || locked.Session.IsRevoked || !isInRealm(locked.Session))
        {
            return null;
        }

        if (
            locked.Session.Impersonation is { } impersonation
            && !await _IsAncestorChainActiveAsync(
                    connection,
                    transaction,
                    impersonation.ImpersonatorSessionId,
                    cancellationToken
                )
                .ConfigureAwait(false)
        )
        {
            return null;
        }

        var nextTenantId = update.UpdateTenantId ? update.TenantId : locked.Session.TenantId;
        var nextAccountId = update.UpdateAccountId ? update.AccountId : locked.Session.AccountId;
        var nextAccountType = update.UpdateAccountType ? update.AccountType : locked.Session.AccountType;
        var nextMetadata = AuthenticationJsonSerializer.MergeMetadata(
            locked.Session.Metadata,
            update.MetadataUpdates,
            update.MetadataKeysToRemove
        );
        var metadataJson = AuthenticationJsonSerializer.SerializeMetadata(nextMetadata);

        await using var updateCommand = _Command(connection, transaction, _updateScopeSql);
        _dialect.AddParameter(updateCommand, "SessionId", SqlColumnType.Guid, update.SessionId);
        _dialect.AddParameter(
            updateCommand,
            "TenantId",
            SqlColumnType.KeyText(SessionFieldLimits.TenantIdMaxLength),
            nextTenantId
        );
        _dialect.AddParameter(
            updateCommand,
            "AccountId",
            SqlColumnType.KeyText(SessionFieldLimits.AccountIdMaxLength),
            nextAccountId
        );
        _dialect.AddParameter(
            updateCommand,
            "AccountType",
            SqlColumnType.KeyText(SessionFieldLimits.AccountTypeMaxLength),
            nextAccountType
        );
        _dialect.AddParameter(updateCommand, "MetadataJson", SqlColumnType.Json, metadataJson);

        await using var updateReader = await updateCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        if (!await updateReader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var storeNow = await updateReader
            .GetFieldValueAsync<DateTimeOffset>(0, cancellationToken)
            .ConfigureAwait(false);

        return locked.Session with
        {
            TenantId = nextTenantId,
            AccountId = nextAccountId,
            AccountType = nextAccountType,
            Metadata = nextMetadata,
            StoreClockOffset = _timeProvider.GetUtcNow() - storeNow,
        };
    }

    public Task<bool> RevokeAsync(
        Guid sessionId,
        SessionRevocationReason reason,
        string? revocationDetail,
        string? revokedBySubjectId,
        CancellationToken cancellationToken
    )
    {
        return _RunAsync(
            "auth.session.revoke",
            (connection, transaction, ct) =>
                _RevokeAsync(connection, transaction, sessionId, reason, revocationDetail, revokedBySubjectId, ct),
            cancellationToken
        );
    }

    private async Task<bool> _RevokeAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid sessionId,
        SessionRevocationReason reason,
        string? revocationDetail,
        string? revokedBySubjectId,
        CancellationToken cancellationToken
    )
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
        _dialect.AddParameter(
            command,
            "RevocationDetail",
            SqlColumnType.Text(SessionFieldLimits.RevocationDetailMaxLength),
            revocationDetail
        );
        _dialect.AddParameter(
            command,
            "RevokedBySubjectId",
            SqlColumnType.KeyText(SessionFieldLimits.SubjectIdMaxLength),
            revokedBySubjectId
        );

        var affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return affected > 0;
    }

    public async Task<SessionRecord?> RevokeActiveAsync(
        Guid sessionId,
        SessionRevocationReason reason,
        string? revocationDetail,
        string? revokedBySubjectId,
        CancellationToken cancellationToken
    )
    {
        var (revoked, _) = await _RunAsync(
                "auth.session.revoke_active",
                (connection, transaction, ct) =>
                    _RevokeActiveAsync(
                        connection,
                        transaction,
                        sessionId,
                        reason,
                        revocationDetail,
                        revokedBySubjectId,
                        ct
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);

        return revoked;
    }

    private async Task<(SessionRecord? Revoked, bool AnyWritten)> _RevokeActiveAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid sessionId,
        SessionRevocationReason reason,
        string? revocationDetail,
        string? revokedBySubjectId,
        CancellationToken cancellationToken
    )
    {
        var hasCandidates = false;

        await using (var lockCommand = _Command(connection, transaction, _lockRevokeActiveSql))
        {
            _dialect.AddParameter(lockCommand, "SessionId", SqlColumnType.Guid, sessionId);
            await using var lockReader = await lockCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await lockReader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                hasCandidates = true;
            }
        }

        if (!hasCandidates)
        {
            return (null, false);
        }

        await using var command = _Command(connection, transaction, _revokeActiveChainSql);
        _dialect.AddParameter(command, "SessionId", SqlColumnType.Guid, sessionId);
        _dialect.AddParameter(command, "Reason", SqlColumnType.Int16, (short)reason);
        _dialect.AddParameter(
            command,
            "CascadeReason",
            SqlColumnType.Int16,
            (short)SessionRevocationReason.ParentSessionRevoked
        );
        _dialect.AddParameter(
            command,
            "RevocationDetail",
            SqlColumnType.Text(SessionFieldLimits.RevocationDetailMaxLength),
            revocationDetail
        );
        _dialect.AddParameter(
            command,
            "RevokedBySubjectId",
            SqlColumnType.KeyText(SessionFieldLimits.SubjectIdMaxLength),
            revokedBySubjectId
        );

        SessionRecord? target = null;
        var anyWritten = false;

        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                anyWritten = true;
                var record = await _ReadStoreRecordAsync(reader, cancellationToken).ConfigureAwait(false);

                if (record.Session.SessionId == sessionId)
                {
                    target = record.Session;
                }
            }
        }

        return (target, anyWritten);
    }

    public async Task<IReadOnlyList<SessionRecord>> RevokeAllForSubjectAsync(
        string subjectId,
        string? tenantId,
        string? accountId,
        SessionRevocationReason reason,
        string? revocationDetail,
        string? revokedBySubjectId,
        Guid? exceptSessionId,
        CancellationToken cancellationToken
    )
    {
        var (liveRevoked, _) = await _RunAsync(
                "auth.session.revoke_all",
                (connection, transaction, ct) =>
                    _RevokeAllForSubjectAsync(
                        connection,
                        transaction,
                        subjectId,
                        tenantId,
                        accountId,
                        reason,
                        revocationDetail,
                        revokedBySubjectId,
                        exceptSessionId,
                        ct
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);

        return liveRevoked;
    }

    private async Task<(IReadOnlyList<SessionRecord> LiveRevoked, bool AnyWritten)> _RevokeAllForSubjectAsync(
        DbConnection connection,
        DbTransaction transaction,
        string subjectId,
        string? tenantId,
        string? accountId,
        SessionRevocationReason reason,
        string? revocationDetail,
        string? revokedBySubjectId,
        Guid? exceptSessionId,
        CancellationToken cancellationToken
    )
    {
        var c = _c;
        var filters = new List<string> { $"s.{c.SubjectId} = @SubjectId" };

        if (tenantId is not null)
        {
            filters.Add($"s.{c.TenantId} = @TenantId");
        }

        if (accountId is not null)
        {
            filters.Add($"s.{c.AccountId} = @AccountId");
        }

        if (exceptSessionId is not null)
        {
            filters.Add($"s.{c.SessionId} <> @ExceptSessionId");
        }

        var rootWhere = string.Join(" AND ", filters);

        // 1. Lock unrevoked non-absolute-expired candidates first so concurrent rotations crossing an idle boundary
        // commit or roll back before the active check runs, without mutating already-expired rows.
        var lockSql = _BuildLockRevokeCandidatesSql(rootWhere);
        var hasCandidates = false;

        await using (var lockCommand = _Command(connection, transaction, lockSql))
        {
            _BindRevokeAllFilterParameters(lockCommand, subjectId, tenantId, accountId, exceptSessionId);
            await using var lockReader = await lockCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await lockReader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                hasCandidates = true;
            }
        }

        if (!hasCandidates)
        {
            return ([], false);
        }

        // 2. Revoke only rows whose own timestamps and ancestor chain are active on the fresh store clock.
        var sql = _BuildRevokeActiveCascadeSql(rootWhere);

        await using var command = _Command(connection, transaction, sql);
        _BindRevokeAllFilterParameters(command, subjectId, tenantId, accountId, exceptSessionId);
        _dialect.AddParameter(command, "Reason", SqlColumnType.Int16, (short)reason);
        _dialect.AddParameter(
            command,
            "CascadeReason",
            SqlColumnType.Int16,
            (short)SessionRevocationReason.ParentSessionRevoked
        );
        _dialect.AddParameter(
            command,
            "RevocationDetail",
            SqlColumnType.Text(SessionFieldLimits.RevocationDetailMaxLength),
            revocationDetail
        );
        _dialect.AddParameter(
            command,
            "RevokedBySubjectId",
            SqlColumnType.KeyText(SessionFieldLimits.SubjectIdMaxLength),
            revokedBySubjectId
        );

        var updated = new List<SessionRecord>();

        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var record = await _ReadStoreRecordAsync(reader, cancellationToken).ConfigureAwait(false);
                updated.Add(record.Session);
            }
        }

        return (updated, updated.Count > 0);
    }

    private void _BindRevokeAllFilterParameters(
        DbCommand command,
        string subjectId,
        string? tenantId,
        string? accountId,
        Guid? exceptSessionId
    )
    {
        _BindSubjectFilterParameters(command, subjectId, tenantId, accountId);

        if (exceptSessionId is not null)
        {
            _dialect.AddParameter(command, "ExceptSessionId", SqlColumnType.Guid, exceptSessionId.Value);
        }
    }

    public Task<IReadOnlyList<SessionRecord>> ListActiveForSubjectAsync(
        string subjectId,
        string? tenantId,
        string? accountId,
        CancellationToken cancellationToken
    )
    {
        var sql = _BuildActiveSubjectListSql(
            tenantId is not null,
            accountId is not null,
            paginated: false,
            countOnly: false
        );

        return _RunReadAsync(
            "auth.session.list_active",
            async (connection, ct) =>
            {
                await using var command = _Command(connection, transaction: null, sql);
                _BindSubjectFilterParameters(command, subjectId, tenantId, accountId);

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

    public Task<SessionPage> ListForSubjectAsync(SessionListQuery query, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(query);

        var c = _c;
        var hasTenant = query.TenantId is not null;
        var hasAccount = query.AccountId is not null;
        string countSql;
        string pageSql;

        if (query.IncludeEnded)
        {
            var where = _BuildSubjectFilter(hasTenant, hasAccount, includeEnded: true);
            countSql = $"SELECT COUNT(*) FROM {_table} WHERE {where};";
            pageSql = _dialect.Render(
                new SqlClockedStatement(
                    $"SELECT {_selectAllColumns}, {SqlDialectTokens.Now} FROM {_table} WHERE {where} ORDER BY {c.CreatedAt} DESC {_dialect.Limit("Limit", "Offset")};"
                )
            );
        }
        else
        {
            countSql = _BuildActiveSubjectListSql(hasTenant, hasAccount, paginated: false, countOnly: true);
            pageSql = _BuildActiveSubjectListSql(hasTenant, hasAccount, paginated: true, countOnly: false);
        }

        return _RunReadAsync(
            "auth.session.list_page",
            async (connection, ct) =>
            {
                int total;

                await using (var countCommand = _Command(connection, transaction: null, countSql))
                {
                    _BindSubjectFilterParameters(countCommand, query.SubjectId, query.TenantId, query.AccountId);
                    total = Convert.ToInt32(
                        await countCommand.ExecuteScalarAsync(ct).ConfigureAwait(false),
                        CultureInfo.InvariantCulture
                    );
                }

                var items = new List<SessionRecord>();

                if (total > 0 && query.Offset < total)
                {
                    await using var pageCommand = _Command(connection, transaction: null, pageSql);
                    _BindSubjectFilterParameters(pageCommand, query.SubjectId, query.TenantId, query.AccountId);
                    _dialect.AddParameter(pageCommand, "Limit", SqlColumnType.Int32, query.Limit);
                    _dialect.AddParameter(pageCommand, "Offset", SqlColumnType.Int32, query.Offset);

                    await using var reader = await pageCommand.ExecuteReaderAsync(ct).ConfigureAwait(false);

                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        var record = await _ReadStoreRecordAsync(reader, ct).ConfigureAwait(false);
                        items.Add(record.Session);
                    }
                }

                return new SessionPage { Items = items, TotalCount = total };
            },
            cancellationToken
        );
    }

    public Task<int> PurgeExpiredAsync(TimeSpan retention, int batchSize, CancellationToken cancellationToken)
    {
        Argument.IsPositive(batchSize);

        return _RunAsync(
            "auth.session.purge",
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
                    _dialect.AddDuration(command, "Retention", retention);
                    _dialect.AddParameter(command, "BatchSize", SqlColumnType.Int32, remaining);
                    deleted += await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                return deleted;
            },
            cancellationToken
        );
    }

    private Task<SessionRecord?> _UpdateFactorProofsCoreAsync(
        Guid sessionId,
        IReadOnlyList<AuthenticationMethodProof> proofs,
        bool replace,
        CancellationToken cancellationToken
    )
    {
        return _RunAsync(
            "auth.session.record_factor_proofs",
            (connection, transaction, ct) =>
                _UpdateFactorProofsAsync(
                    connection,
                    transaction,
                    sessionId,
                    proofs,
                    replace,
                    isInRealm: static _ => true,
                    ct
                ),
            cancellationToken
        );
    }

    private async Task<SessionRecord?> _UpdateFactorProofsAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid sessionId,
        IReadOnlyList<AuthenticationMethodProof> proofs,
        bool replace,
        Func<SessionRecord, bool> isInRealm,
        CancellationToken cancellationToken
    )
    {
        SessionStoreRecord? locked;

        await using (var lockCommand = _Command(connection, transaction, _lockedReadSql))
        {
            _dialect.AddParameter(lockCommand, "SessionId", SqlColumnType.Guid, sessionId);
            await using var reader = await lockCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            locked = await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? await _ReadStoreRecordAsync(reader, cancellationToken).ConfigureAwait(false)
                : null;
        }

        if (locked is null || locked.Session.IsRevoked || !isInRealm(locked.Session))
        {
            return null;
        }

        if (
            locked.Session.Impersonation is { } impersonation
            && !await _IsAncestorChainActiveAsync(
                    connection,
                    transaction,
                    impersonation.ImpersonatorSessionId,
                    cancellationToken
                )
                .ConfigureAwait(false)
        )
        {
            return null;
        }

        var updatedProofs = replace
            ? [.. proofs]
            : AuthenticationJsonSerializer.MergeFactorProofs(locked.Session.FactorProofs, proofs);
        var json = AuthenticationJsonSerializer.SerializeFactorProofs(updatedProofs);

        await using var updateCommand = _Command(connection, transaction, _updateFactorProofsSql);
        _dialect.AddParameter(updateCommand, "SessionId", SqlColumnType.Guid, sessionId);
        _dialect.AddParameter(updateCommand, "FactorProofsJson", SqlColumnType.Json, json);
        await using var updateReader = await updateCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        if (!await updateReader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var storeNow = await updateReader
            .GetFieldValueAsync<DateTimeOffset>(0, cancellationToken)
            .ConfigureAwait(false);

        return locked.Session with
        {
            FactorProofs = updatedProofs,
            StoreClockOffset = _timeProvider.GetUtcNow() - storeNow,
        };
    }

    private string _BuildAncestorChainQuery(bool returnRow)
    {
        var c = _c;
        var maxDepth = SessionFieldLimits.MaxActorChainDepth.ToString(CultureInfo.InvariantCulture);

        // On a small SQL Server table the optimizer prefers a heap scan, which waits on every row an open unit of work has
        // written. Seeking keeps this statement waiting only on the sessions it is about.
        var seek = _isPostgreSql ? "" : "WITH (FORCESEEK) ";
        var clockSelect = _isPostgreSql ? ", clock.now" : ", @now";
        var clockFrom = _isPostgreSql ? "CROSS JOIN clock " : "";
        var body = returnRow
            ? $"SELECT {_selectAllPrefixed}{clockSelect} FROM {_table} s {seek}{clockFrom}"
                + $"WHERE s.{c.SessionId} = @SessionId "
                + "AND EXISTS (SELECT 1 FROM chain) "
                + "AND NOT EXISTS (SELECT 1 FROM chain WHERE is_active = 0) "
                + "AND EXISTS (SELECT 1 FROM chain WHERE impersonator_session_id IS NULL);"
            : "SELECT CASE WHEN EXISTS (SELECT 1 FROM chain) "
                + "AND NOT EXISTS (SELECT 1 FROM chain WHERE is_active = 0) "
                + "AND EXISTS (SELECT 1 FROM chain WHERE impersonator_session_id IS NULL) THEN 1 ELSE 0 END;";

        if (_isPostgreSql)
        {
            return $"""
                WITH RECURSIVE clock AS (SELECT clock_timestamp() AS now),
                chain (session_id, impersonator_session_id, is_active, depth) AS (
                    SELECT s.{c.SessionId}, s.{c.ImpersonatorSessionId},
                           CASE WHEN s.{c.RevokedAt} IS NULL AND s.{c.IdleExpiresAt} > clock.now AND s.{c.AbsoluteExpiresAt} > clock.now THEN 1 ELSE 0 END,
                           0
                    FROM {_table} s, clock
                    WHERE s.{c.SessionId} = @SessionId
                    UNION ALL
                    SELECT p.{c.SessionId}, p.{c.ImpersonatorSessionId},
                           CASE WHEN p.{c.RevokedAt} IS NULL AND p.{c.IdleExpiresAt} > clock.now AND p.{c.AbsoluteExpiresAt} > clock.now THEN 1 ELSE 0 END,
                           ch.depth + 1
                    FROM chain ch
                    INNER JOIN {_table} p ON ch.impersonator_session_id = p.{c.SessionId}
                    CROSS JOIN clock
                    WHERE ch.depth < {maxDepth} AND ch.is_active = 1
                )
                {body}
                """;
        }

        return $"""
            DECLARE @now datetimeoffset(7) = SYSUTCDATETIME();
            WITH chain (session_id, impersonator_session_id, is_active, depth) AS (
                SELECT s.{c.SessionId}, s.{c.ImpersonatorSessionId},
                       CASE WHEN s.{c.RevokedAt} IS NULL AND s.{c.IdleExpiresAt} > @now AND s.{c.AbsoluteExpiresAt} > @now THEN 1 ELSE 0 END,
                       0
                FROM {_table} s WITH (FORCESEEK)
                WHERE s.{c.SessionId} = @SessionId
                UNION ALL
                SELECT p.{c.SessionId}, p.{c.ImpersonatorSessionId},
                       CASE WHEN p.{c.RevokedAt} IS NULL AND p.{c.IdleExpiresAt} > @now AND p.{c.AbsoluteExpiresAt} > @now THEN 1 ELSE 0 END,
                       ch.depth + 1
                FROM chain ch
                INNER JOIN {_table} p WITH (FORCESEEK) ON ch.impersonator_session_id = p.{c.SessionId}
                WHERE ch.depth < {maxDepth} AND ch.is_active = 1
            )
            {body}
            """;
    }

    private string _BuildGetActiveIdsSql()
    {
        var c = _c;
        var maxDepth = SessionFieldLimits.MaxActorChainDepth.ToString(CultureInfo.InvariantCulture);

        if (_isPostgreSql)
        {
            var inList = _dialect.InList($"s.{c.SessionId}", "SessionIds", SqlColumnType.Guid);

            return $"""
                WITH RECURSIVE clock AS (SELECT clock_timestamp() AS now),
                chain (root_id, impersonator_session_id, is_active, depth) AS (
                    SELECT s.{c.SessionId}, s.{c.ImpersonatorSessionId}, 1, 0
                    FROM {_table} s, clock
                    WHERE {inList}
                      AND s.{c.RevokedAt} IS NULL
                      AND s.{c.IdleExpiresAt} > clock.now
                      AND s.{c.AbsoluteExpiresAt} > clock.now
                    UNION ALL
                    SELECT ch.root_id, p.{c.ImpersonatorSessionId},
                           CASE WHEN p.{c.RevokedAt} IS NULL AND p.{c.IdleExpiresAt} > clock.now AND p.{c.AbsoluteExpiresAt} > clock.now THEN 1 ELSE 0 END,
                           ch.depth + 1
                    FROM chain ch
                    INNER JOIN {_table} p ON ch.impersonator_session_id = p.{c.SessionId}
                    CROSS JOIN clock
                    WHERE ch.impersonator_session_id IS NOT NULL AND ch.depth < {maxDepth} AND ch.is_active = 1
                )
                SELECT root_id
                FROM chain
                GROUP BY root_id
                HAVING MIN(is_active) = 1
                   AND MAX(CASE WHEN impersonator_session_id IS NULL THEN 1 ELSE 0 END) = 1;
                """;
        }

        // Drive from OPENJSON with LOOP JOIN + FORCESEEK and keep the active check non-SARGable so SQL Server
        // point-seeks PK(SessionId) instead of range-scanning the retention index across unrelated locked rows.
        return $"""
            DECLARE @now datetimeoffset(7) = SYSUTCDATETIME();
            WITH chain (root_id, impersonator_session_id, is_active, depth) AS (
                SELECT s.{c.SessionId}, s.{c.ImpersonatorSessionId}, 1, 0
                FROM OPENJSON(@SessionIds) WITH ([value] uniqueidentifier '$') ids
                INNER LOOP JOIN {_table} s WITH (FORCESEEK) ON s.{c.SessionId} = ids.[value]
                WHERE CASE WHEN s.{c.RevokedAt} IS NULL AND s.{c.IdleExpiresAt} > @now AND s.{c.AbsoluteExpiresAt} > @now THEN 1 ELSE 0 END = 1
                UNION ALL
                SELECT ch.root_id, p.{c.ImpersonatorSessionId},
                       CASE WHEN p.{c.RevokedAt} IS NULL AND p.{c.IdleExpiresAt} > @now AND p.{c.AbsoluteExpiresAt} > @now THEN 1 ELSE 0 END,
                       ch.depth + 1
                FROM chain ch
                INNER JOIN {_table} p WITH (FORCESEEK) ON ch.impersonator_session_id = p.{c.SessionId}
                WHERE ch.impersonator_session_id IS NOT NULL AND ch.depth < {maxDepth} AND ch.is_active = 1
            )
            SELECT root_id
            FROM chain
            GROUP BY root_id
            HAVING MIN(is_active) = 1
               AND MAX(CASE WHEN impersonator_session_id IS NULL THEN 1 ELSE 0 END) = 1;
            """;
    }

    private string _BuildRevokeChainSql()
    {
        var c = _c;
        var rootWhere = $"s.{c.SessionId} = @SessionId";
        var maxDepth = SessionFieldLimits.MaxActorChainDepth.ToString(CultureInfo.InvariantCulture);

        if (_isPostgreSql)
        {
            return $"""
                WITH RECURSIVE clock AS MATERIALIZED (SELECT clock_timestamp() AS now),
                descendants (session_id, is_root, depth) AS (
                    SELECT s.{c.SessionId}, 1, 0
                    FROM {_table} s
                    WHERE {rootWhere}
                    UNION ALL
                    SELECT child.{c.SessionId}, 0, d.depth + 1
                    FROM descendants d
                    INNER JOIN {_table} child ON child.{c.ImpersonatorSessionId} = d.session_id
                    WHERE d.depth < {maxDepth}
                ),
                targets AS (
                    SELECT session_id, MAX(is_root) AS is_root
                    FROM descendants
                    GROUP BY session_id
                )
                UPDATE {_table} AS t
                SET {c.RevokedAt} = clock.now,
                    {c.RevocationReason} = CASE WHEN tg.is_root = 1 THEN @Reason ELSE @CascadeReason END,
                    {c.RevocationDetail} = CASE WHEN tg.is_root = 1 THEN @RevocationDetail ELSE t.{c.RevocationDetail} END,
                    {c.RevokedBySubjectId} = COALESCE(@RevokedBySubjectId, t.{c.RevokedBySubjectId})
                FROM targets tg, clock
                WHERE t.{c.SessionId} = tg.session_id AND t.{c.RevokedAt} IS NULL;
                """;
        }

        // Seeks for the reason the ancestor query does; the IS NOT NULL matches the impersonator index's filter.
        return $"""
            DECLARE @now datetimeoffset(7) = SYSUTCDATETIME();
            WITH descendants (session_id, is_root, depth) AS (
                SELECT s.{c.SessionId}, 1, 0
                FROM {_table} s WITH (FORCESEEK)
                WHERE {rootWhere}
                UNION ALL
                SELECT child.{c.SessionId}, 0, d.depth + 1
                FROM descendants d
                INNER JOIN {_table} child WITH (FORCESEEK) ON child.{c.ImpersonatorSessionId} = d.session_id
                WHERE child.{c.ImpersonatorSessionId} IS NOT NULL AND d.depth < {maxDepth}
            ),
            targets AS (
                SELECT session_id, MAX(is_root) AS is_root
                FROM descendants
                GROUP BY session_id
            )
            UPDATE t
            SET {c.RevokedAt} = @now,
                {c.RevocationReason} = CASE WHEN tg.is_root = 1 THEN @Reason ELSE @CascadeReason END,
                {c.RevocationDetail} = CASE WHEN tg.is_root = 1 THEN @RevocationDetail ELSE t.{c.RevocationDetail} END,
                {c.RevokedBySubjectId} = COALESCE(@RevokedBySubjectId, t.{c.RevokedBySubjectId})
            FROM targets tg
            INNER LOOP JOIN {_table} AS t WITH (FORCESEEK) ON t.{c.SessionId} = tg.session_id
            WHERE t.{c.RevokedAt} IS NULL;
            """;
    }

    private string _BuildLockRevokeCandidatesSql(string rootWhere)
    {
        var c = _c;
        var maxDepth = SessionFieldLimits.MaxActorChainDepth.ToString(CultureInfo.InvariantCulture);

        if (_isPostgreSql)
        {
            return $"""
                WITH RECURSIVE clock AS MATERIALIZED (SELECT clock_timestamp() AS now),
                roots (session_id, impersonator_session_id) AS (
                    SELECT s.{c.SessionId}, s.{c.ImpersonatorSessionId}
                    FROM {_table} s
                    CROSS JOIN clock
                    WHERE {rootWhere}
                      AND s.{c.RevokedAt} IS NULL
                      AND s.{c.AbsoluteExpiresAt} > clock.now
                ),
                ancestors (session_id, impersonator_session_id, depth) AS (
                    SELECT r.session_id, r.impersonator_session_id, 0
                    FROM roots r
                    WHERE r.impersonator_session_id IS NOT NULL
                    UNION ALL
                    SELECT p.{c.SessionId}, p.{c.ImpersonatorSessionId}, a.depth + 1
                    FROM ancestors a
                    INNER JOIN {_table} p ON p.{c.SessionId} = a.impersonator_session_id
                    WHERE a.impersonator_session_id IS NOT NULL AND a.depth < {maxDepth} AND p.{c.RevokedAt} IS NULL
                ),
                descendants (session_id, depth) AS (
                    SELECT r.session_id, 0
                    FROM roots r
                    UNION ALL
                    SELECT child.{c.SessionId}, d.depth + 1
                    FROM descendants d
                    INNER JOIN {_table} child ON child.{c.ImpersonatorSessionId} = d.session_id
                    WHERE d.depth < {maxDepth} AND child.{c.RevokedAt} IS NULL
                ),
                candidates AS (
                    SELECT session_id FROM descendants
                    UNION
                    SELECT session_id FROM ancestors
                )
                SELECT t.{c.SessionId}
                FROM {_table} t
                INNER JOIN candidates tg ON tg.session_id = t.{c.SessionId}
                CROSS JOIN clock
                WHERE t.{c.RevokedAt} IS NULL AND t.{c.AbsoluteExpiresAt} > clock.now
                ORDER BY t.{c.SessionId}
                FOR NO KEY UPDATE OF t;
                """;
        }

        // Keep non-key predicates non-SARGable on SQL Server so FORCESEEK uses the subject/PK/impersonator indexes
        // instead of range-scanning retention indexes across unrelated subjects' locked rows.
        return $"""
            DECLARE @lock_now datetimeoffset(7) = SYSUTCDATETIME();
            WITH roots (session_id, impersonator_session_id) AS (
                SELECT s.{c.SessionId}, s.{c.ImpersonatorSessionId}
                FROM {_table} s WITH (FORCESEEK)
                WHERE {rootWhere}
                  AND CASE WHEN s.{c.RevokedAt} IS NULL AND s.{c.AbsoluteExpiresAt} > @lock_now THEN 1 ELSE 0 END = 1
            ),
            ancestors (session_id, impersonator_session_id, depth) AS (
                SELECT r.session_id, r.impersonator_session_id, 0
                FROM roots r
                WHERE r.impersonator_session_id IS NOT NULL
                UNION ALL
                SELECT p.{c.SessionId}, p.{c.ImpersonatorSessionId}, a.depth + 1
                FROM ancestors a
                INNER JOIN {_table} p WITH (FORCESEEK) ON p.{c.SessionId} = a.impersonator_session_id
                WHERE a.impersonator_session_id IS NOT NULL
                  AND a.depth < {maxDepth}
                  AND CASE WHEN p.{c.RevokedAt} IS NULL THEN 1 ELSE 0 END = 1
            ),
            descendants (session_id, depth) AS (
                SELECT r.session_id, 0
                FROM roots r
                UNION ALL
                SELECT child.{c.SessionId}, d.depth + 1
                FROM descendants d
                INNER JOIN {_table} child WITH (FORCESEEK) ON child.{c.ImpersonatorSessionId} = d.session_id
                WHERE child.{c.ImpersonatorSessionId} IS NOT NULL
                  AND CASE WHEN child.{c.RevokedAt} IS NULL THEN 1 ELSE 0 END = 1
                  AND d.depth < {maxDepth}
            ),
            candidates AS (
                SELECT session_id FROM descendants
                UNION
                SELECT session_id FROM ancestors
            )
            SELECT t.{c.SessionId}
            FROM candidates tg
            INNER LOOP JOIN {_table} AS t WITH (FORCESEEK, UPDLOCK, ROWLOCK) ON t.{c.SessionId} = tg.session_id
            WHERE CASE WHEN t.{c.RevokedAt} IS NULL AND t.{c.AbsoluteExpiresAt} > @lock_now THEN 1 ELSE 0 END = 1
            ORDER BY t.{c.SessionId};
            """;
    }

    private string _BuildRevokeActiveCascadeSql(string rootWhere)
    {
        var c = _c;
        var maxDepth = SessionFieldLimits.MaxActorChainDepth.ToString(CultureInfo.InvariantCulture);

        if (_isPostgreSql)
        {
            return $"""
                WITH RECURSIVE clock AS MATERIALIZED (SELECT clock_timestamp() AS now),
                active_roots (session_id) AS (
                    SELECT s.{c.SessionId}
                    FROM {_table} s
                    CROSS JOIN clock
                    WHERE {rootWhere}
                      AND s.{c.RevokedAt} IS NULL
                      AND s.{c.IdleExpiresAt} > clock.now
                      AND s.{c.AbsoluteExpiresAt} > clock.now
                ),
                ancestors (root_id, impersonator_session_id, is_active, depth) AS (
                    SELECT r.session_id, s.{c.ImpersonatorSessionId}, 1, 0
                    FROM active_roots r
                    INNER JOIN {_table} s ON s.{c.SessionId} = r.session_id
                    UNION ALL
                    SELECT a.root_id, p.{c.ImpersonatorSessionId},
                           CASE WHEN p.{c.RevokedAt} IS NULL AND p.{c.IdleExpiresAt} > clock.now AND p.{c.AbsoluteExpiresAt} > clock.now THEN 1 ELSE 0 END,
                           a.depth + 1
                    FROM ancestors a
                    INNER JOIN {_table} p ON a.impersonator_session_id = p.{c.SessionId}
                    CROSS JOIN clock
                    WHERE a.impersonator_session_id IS NOT NULL AND a.depth < {maxDepth} AND a.is_active = 1
                ),
                live_roots (session_id) AS (
                    SELECT root_id
                    FROM ancestors
                    GROUP BY root_id
                    HAVING MIN(is_active) = 1
                       AND MAX(CASE WHEN impersonator_session_id IS NULL THEN 1 ELSE 0 END) = 1
                ),
                descendants (session_id, is_root, depth) AS (
                    SELECT r.session_id, 1, 0
                    FROM live_roots r
                    UNION ALL
                    SELECT child.{c.SessionId}, 0, d.depth + 1
                    FROM descendants d
                    INNER JOIN {_table} child ON child.{c.ImpersonatorSessionId} = d.session_id
                    CROSS JOIN clock
                    WHERE d.depth < {maxDepth}
                      AND child.{c.RevokedAt} IS NULL
                      AND child.{c.IdleExpiresAt} > clock.now
                      AND child.{c.AbsoluteExpiresAt} > clock.now
                ),
                targets AS (
                    SELECT session_id, MAX(is_root) AS is_root
                    FROM descendants
                    GROUP BY session_id
                )
                UPDATE {_table} AS t
                SET {c.RevokedAt} = clock.now,
                    {c.RevocationReason} = CASE WHEN tg.is_root = 1 THEN @Reason ELSE @CascadeReason END,
                    {c.RevocationDetail} = CASE WHEN tg.is_root = 1 THEN @RevocationDetail ELSE t.{c.RevocationDetail} END,
                    {c.RevokedBySubjectId} = COALESCE(@RevokedBySubjectId, t.{c.RevokedBySubjectId})
                FROM targets tg, clock
                WHERE t.{c.SessionId} = tg.session_id
                  AND t.{c.RevokedAt} IS NULL
                  AND t.{c.IdleExpiresAt} > clock.now
                  AND t.{c.AbsoluteExpiresAt} > clock.now
                RETURNING {_selectAllRevokedColumns}, clock.now;
                """;
        }

        // Keep non-key predicates non-SARGable on SQL Server so FORCESEEK uses the subject/PK/impersonator indexes
        // instead of range-scanning retention indexes across unrelated subjects' locked rows.
        return $"""
            DECLARE @now datetimeoffset(7) = SYSUTCDATETIME();
            WITH active_roots (session_id) AS (
                SELECT s.{c.SessionId}
                FROM {_table} s WITH (FORCESEEK)
                WHERE {rootWhere}
                  AND CASE WHEN s.{c.RevokedAt} IS NULL AND s.{c.IdleExpiresAt} > @now AND s.{c.AbsoluteExpiresAt} > @now THEN 1 ELSE 0 END = 1
            ),
            ancestors (root_id, impersonator_session_id, is_active, depth) AS (
                SELECT r.session_id, s.{c.ImpersonatorSessionId}, 1, 0
                FROM active_roots r
                INNER LOOP JOIN {_table} s WITH (FORCESEEK) ON s.{c.SessionId} = r.session_id
                UNION ALL
                SELECT a.root_id, p.{c.ImpersonatorSessionId},
                       CASE WHEN p.{c.RevokedAt} IS NULL AND p.{c.IdleExpiresAt} > @now AND p.{c.AbsoluteExpiresAt} > @now THEN 1 ELSE 0 END,
                       a.depth + 1
                FROM ancestors a
                INNER JOIN {_table} p WITH (FORCESEEK) ON a.impersonator_session_id = p.{c.SessionId}
                WHERE a.impersonator_session_id IS NOT NULL AND a.depth < {maxDepth} AND a.is_active = 1
            ),
            live_roots (session_id) AS (
                SELECT root_id
                FROM ancestors
                GROUP BY root_id
                HAVING MIN(is_active) = 1
                   AND MAX(CASE WHEN impersonator_session_id IS NULL THEN 1 ELSE 0 END) = 1
            ),
            descendants (session_id, is_root, depth) AS (
                SELECT r.session_id, 1, 0
                FROM live_roots r
                UNION ALL
                SELECT child.{c.SessionId}, 0, d.depth + 1
                FROM descendants d
                INNER JOIN {_table} child WITH (FORCESEEK) ON child.{c.ImpersonatorSessionId} = d.session_id
                WHERE child.{c.ImpersonatorSessionId} IS NOT NULL
                  AND CASE WHEN child.{c.RevokedAt} IS NULL AND child.{c.IdleExpiresAt} > @now AND child.{c.AbsoluteExpiresAt} > @now THEN 1 ELSE 0 END = 1
                  AND d.depth < {maxDepth}
            ),
            targets AS (
                SELECT session_id, MAX(is_root) AS is_root
                FROM descendants
                GROUP BY session_id
            )
            UPDATE t
            SET {c.RevokedAt} = @now,
                {c.RevocationReason} = CASE WHEN tg.is_root = 1 THEN @Reason ELSE @CascadeReason END,
                {c.RevocationDetail} = CASE WHEN tg.is_root = 1 THEN @RevocationDetail ELSE t.{c.RevocationDetail} END,
                {c.RevokedBySubjectId} = COALESCE(@RevokedBySubjectId, t.{c.RevokedBySubjectId})
            OUTPUT {_selectAllRevokedColumns}, @now
            FROM targets tg
            INNER LOOP JOIN {_table} AS t WITH (FORCESEEK) ON t.{c.SessionId} = tg.session_id
            WHERE CASE WHEN t.{c.RevokedAt} IS NULL AND t.{c.IdleExpiresAt} > @now AND t.{c.AbsoluteExpiresAt} > @now THEN 1 ELSE 0 END = 1;
            """;
    }

    private string _BuildSubjectFilter(bool hasTenant, bool hasAccount, bool includeEnded)
    {
        var c = _c;
        var parts = new List<string> { $"{c.SubjectId} = @SubjectId" };

        if (hasTenant)
        {
            parts.Add($"{c.TenantId} = @TenantId");
        }

        if (hasAccount)
        {
            parts.Add($"{c.AccountId} = @AccountId");
        }

        if (!includeEnded)
        {
            parts.Add($"{c.RevokedAt} IS NULL");
            parts.Add($"{c.IdleExpiresAt} > {SqlDialectTokens.Now}");
            parts.Add($"{c.AbsoluteExpiresAt} > {SqlDialectTokens.Now}");
        }

        return string.Join(" AND ", parts);
    }

    private async Task<bool> _IsAncestorChainActiveAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid impersonatorSessionId,
        CancellationToken cancellationToken
    )
    {
        await using var parentCommand = _Command(connection, transaction, _isActiveSql);
        _dialect.AddParameter(parentCommand, "SessionId", SqlColumnType.Guid, impersonatorSessionId);
        var parentActive = Convert.ToInt32(
            await parentCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture
        );
        return parentActive == 1;
    }

    private string _BuildActiveSubjectListSql(bool hasTenant, bool hasAccount, bool paginated, bool countOnly)
    {
        var c = _c;
        var maxDepth = SessionFieldLimits.MaxActorChainDepth.ToString(CultureInfo.InvariantCulture);
        var nowExpr = _isPostgreSql ? "clock.now" : "@now";
        var filters = new List<string>
        {
            $"s.{c.SubjectId} = @SubjectId",
            $"s.{c.RevokedAt} IS NULL",
            $"s.{c.IdleExpiresAt} > {nowExpr}",
            $"s.{c.AbsoluteExpiresAt} > {nowExpr}",
        };

        if (hasTenant)
        {
            filters.Add($"s.{c.TenantId} = @TenantId");
        }

        if (hasAccount)
        {
            filters.Add($"s.{c.AccountId} = @AccountId");
        }

        var anchorWhere = string.Join(" AND ", filters);
        var limitClause = paginated ? $" {_dialect.Limit("Limit", "Offset")}" : string.Empty;
        var seek = _isPostgreSql ? string.Empty : " WITH (FORCESEEK)";
        var clockSelect = _isPostgreSql ? ", clock.now" : ", @now";
        var clockFrom = _isPostgreSql ? " CROSS JOIN clock" : string.Empty;
        var body = countOnly
            ? "SELECT COUNT(*) FROM active_roots;"
            : $"SELECT {_selectAllPrefixed}{clockSelect} FROM {_table} s{seek} INNER JOIN active_roots ar ON s.{c.SessionId} = ar.root_id{clockFrom} ORDER BY s.{c.CreatedAt} DESC{limitClause};";

        if (_isPostgreSql)
        {
            return $"""
                WITH RECURSIVE clock AS (SELECT clock_timestamp() AS now),
                chain (root_id, impersonator_session_id, is_active, depth) AS (
                    SELECT s.{c.SessionId}, s.{c.ImpersonatorSessionId}, 1, 0
                    FROM {_table} s, clock
                    WHERE {anchorWhere}
                    UNION ALL
                    SELECT ch.root_id, p.{c.ImpersonatorSessionId},
                           CASE WHEN p.{c.RevokedAt} IS NULL AND p.{c.IdleExpiresAt} > clock.now AND p.{c.AbsoluteExpiresAt} > clock.now THEN 1 ELSE 0 END,
                           ch.depth + 1
                    FROM chain ch
                    INNER JOIN {_table} p ON ch.impersonator_session_id = p.{c.SessionId}
                    CROSS JOIN clock
                    WHERE ch.impersonator_session_id IS NOT NULL AND ch.depth < {maxDepth} AND ch.is_active = 1
                ),
                active_roots AS (
                    SELECT root_id
                    FROM chain
                    GROUP BY root_id
                    HAVING MIN(is_active) = 1
                       AND MAX(CASE WHEN impersonator_session_id IS NULL THEN 1 ELSE 0 END) = 1
                )
                {body}
                """;
        }

        return $"""
            DECLARE @now datetimeoffset(7) = SYSUTCDATETIME();
            WITH chain (root_id, impersonator_session_id, is_active, depth) AS (
                SELECT s.{c.SessionId}, s.{c.ImpersonatorSessionId}, 1, 0
                FROM {_table} s WITH (FORCESEEK)
                WHERE {anchorWhere}
                UNION ALL
                SELECT ch.root_id, p.{c.ImpersonatorSessionId},
                       CASE WHEN p.{c.RevokedAt} IS NULL AND p.{c.IdleExpiresAt} > @now AND p.{c.AbsoluteExpiresAt} > @now THEN 1 ELSE 0 END,
                       ch.depth + 1
                FROM chain ch
                INNER JOIN {_table} p WITH (FORCESEEK) ON ch.impersonator_session_id = p.{c.SessionId}
                WHERE ch.impersonator_session_id IS NOT NULL AND ch.depth < {maxDepth} AND ch.is_active = 1
            ),
            active_roots AS (
                SELECT root_id
                FROM chain
                GROUP BY root_id
                HAVING MIN(is_active) = 1
                   AND MAX(CASE WHEN impersonator_session_id IS NULL THEN 1 ELSE 0 END) = 1
            )
            {body}
            """;
    }

    private void _BindSubjectFilterParameters(DbCommand command, string subjectId, string? tenantId, string? accountId)
    {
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

        if (accountId is not null)
        {
            _dialect.AddParameter(
                command,
                "AccountId",
                SqlColumnType.KeyText(SessionFieldLimits.AccountIdMaxLength),
                accountId
            );
        }
    }

    private async Task<SessionStoreRecord> _ReadStoreRecordAsync(
        DbDataReader reader,
        CancellationToken cancellationToken
    )
    {
        var i = 0;
        var sessionId = reader.GetGuid(i++);
        var tenantId = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(i);
        i++;
        var realm = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(i);
        i++;
        var subjectId = reader.GetString(i++);
        var accountId = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(i);
        i++;
        var accountType = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(i);
        i++;
        var lifetimeClass = (SessionLifetimeClass)reader.GetInt16(i++);
        var allowRefresh = reader.GetBoolean(i++);
        var sessionSalt = await reader.GetFieldValueAsync<byte[]>(i++, cancellationToken).ConfigureAwait(false);
        var keyId = reader.GetString(i++);
        var generation = reader.GetInt64(i++);
        var createdAt = await reader.GetFieldValueAsync<DateTimeOffset>(i++, cancellationToken).ConfigureAwait(false);
        var rotatedAt = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
            ? (DateTimeOffset?)null
            : await reader.GetFieldValueAsync<DateTimeOffset>(i, cancellationToken).ConfigureAwait(false);
        i++;
        var idleExpiresAt = await reader
            .GetFieldValueAsync<DateTimeOffset>(i++, cancellationToken)
            .ConfigureAwait(false);
        var absoluteExpiresAt = await reader
            .GetFieldValueAsync<DateTimeOffset>(i++, cancellationToken)
            .ConfigureAwait(false);
        var revokedAt = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
            ? (DateTimeOffset?)null
            : await reader.GetFieldValueAsync<DateTimeOffset>(i, cancellationToken).ConfigureAwait(false);
        i++;
        var revocationReason = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
            ? (SessionRevocationReason?)null
            : (SessionRevocationReason)reader.GetInt16(i);
        i++;
        var revocationDetail = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(i);
        i++;
        var revokedBySubjectId = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(i);
        i++;
        var factorProofsJson = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(i);
        i++;
        var impersonatorSessionId = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
            ? (Guid?)null
            : reader.GetGuid(i);
        i++;
        var impersonatorSubjectId = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(i);
        i++;
        var impersonationReason = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(i);
        i++;
        var actorChainJson = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(i);
        i++;
        var deviceMetadataJson = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(i);
        i++;
        var metadataJson = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
            ? null
            : reader.GetString(i);
        i++;
        TimeSpan? storeClockOffset = null;

        if (reader.FieldCount > i)
        {
            var storeNow = await reader.GetFieldValueAsync<DateTimeOffset>(i, cancellationToken).ConfigureAwait(false);
            storeClockOffset = _timeProvider.GetUtcNow() - storeNow;
        }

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
            Realm = realm,
            SubjectId = subjectId,
            AccountId = accountId,
            AccountType = accountType,
            LifetimeClass = lifetimeClass,
            AllowRefresh = allowRefresh,
            Generation = generation,
            CreatedAt = createdAt,
            RotatedAt = rotatedAt,
            IdleExpiresAt = idleExpiresAt,
            AbsoluteExpiresAt = absoluteExpiresAt,
            StoreClockOffset = storeClockOffset,
            RevokedAt = revokedAt,
            RevocationReason = revocationReason,
            RevocationDetail = revocationDetail,
            RevokedBySubjectId = revokedBySubjectId,
            FactorProofs = AuthenticationJsonSerializer.DeserializeFactorProofs(factorProofsJson),
            Impersonation = impersonation,
            DeviceMetadata = AuthenticationJsonSerializer.DeserializeDeviceMetadata(deviceMetadataJson),
            Metadata = AuthenticationJsonSerializer.DeserializeMetadata(metadataJson),
        };

        return new SessionStoreRecord
        {
            Session = session,
            SessionSalt = sessionSalt,
            KeyId = keyId,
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

    public async Task<SessionStoreRecord> CreateEnlistedAsync(
        IUnitOfWork unitOfWork,
        SessionStoreCreateRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);
        var (connection, transaction) = _RequireLive(unitOfWork);

        return await _CreateAsync(connection, transaction, request, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SessionStoreRecord?> GetEnlistedAsync(
        IUnitOfWork unitOfWork,
        Guid sessionId,
        CancellationToken cancellationToken
    )
    {
        var (connection, transaction) = _RequireLive(unitOfWork);

        return await _GetAsync(connection, transaction, sessionId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> IsWithinGraceWindowEnlistedAsync(
        IUnitOfWork unitOfWork,
        Guid sessionId,
        TimeSpan graceWindow,
        CancellationToken cancellationToken
    )
    {
        var (connection, transaction) = _RequireLive(unitOfWork);

        if (graceWindow <= TimeSpan.Zero)
        {
            return false;
        }

        await using var command = _Command(connection, transaction, _clockStatusSql);
        _dialect.AddParameter(command, "SessionId", SqlColumnType.Guid, sessionId);
        _dialect.AddDuration(command, "GraceWindow", graceWindow);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            && Convert.ToInt32(reader.GetValue(2), CultureInfo.InvariantCulture) == 1;
    }

    public async Task<SessionStoreRotateResult> RotateEnlistedAsync(
        IUnitOfWork unitOfWork,
        SessionStoreRotateRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);
        PortableField.Optional(request.ActiveKeyId, SessionFieldLimits.KeyIdMaxLength, nameof(request.ActiveKeyId));
        var (connection, transaction) = _RequireLive(unitOfWork);

        return await _RotateAsync(connection, transaction, request, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SessionRecord?> RecordFactorProofsEnlistedAsync(
        IUnitOfWork unitOfWork,
        Guid sessionId,
        IReadOnlyList<AuthenticationMethodProof> proofs,
        string? requiredRealm,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrEmpty(proofs);
        var (connection, transaction) = _RequireLive(unitOfWork);

        return await _UpdateFactorProofsAsync(
                connection,
                transaction,
                sessionId,
                proofs,
                replace: false,
                isInRealm: session => string.Equals(session.Realm, requiredRealm, StringComparison.Ordinal),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<SessionRecord?> ReplaceFactorProofsEnlistedAsync(
        IUnitOfWork unitOfWork,
        Guid sessionId,
        IReadOnlyList<AuthenticationMethodProof> proofs,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(proofs);
        var (connection, transaction) = _RequireLive(unitOfWork);

        return await _UpdateFactorProofsAsync(
                connection,
                transaction,
                sessionId,
                proofs,
                replace: true,
                isInRealm: static _ => true,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<SessionRecord?> UpdateScopeEnlistedAsync(
        IUnitOfWork unitOfWork,
        SessionStoreScopeUpdate update,
        string? requiredRealm,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(update);
        var (connection, transaction) = _RequireLive(unitOfWork);

        return await _UpdateScopeAsync(
                connection,
                transaction,
                update,
                isInRealm: session => string.Equals(session.Realm, requiredRealm, StringComparison.Ordinal),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<bool> RevokeEnlistedAsync(
        IUnitOfWork unitOfWork,
        Guid sessionId,
        SessionRevocationReason reason,
        string? revocationDetail,
        string? revokedBySubjectId,
        CancellationToken cancellationToken
    )
    {
        var (connection, transaction) = _RequireLive(unitOfWork);

        return await _RevokeAsync(
                connection,
                transaction,
                sessionId,
                reason,
                revocationDetail,
                revokedBySubjectId,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<SessionRecord?> RevokeActiveEnlistedAsync(
        IUnitOfWork unitOfWork,
        Guid sessionId,
        SessionRevocationReason reason,
        string? revocationDetail,
        string? revokedBySubjectId,
        CancellationToken cancellationToken
    )
    {
        var (connection, transaction) = _RequireLive(unitOfWork);

        var (revoked, anyWritten) = await _RevokeActiveAsync(
                connection,
                transaction,
                sessionId,
                reason,
                revocationDetail,
                revokedBySubjectId,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (anyWritten)
        {
            UnitOfWorkEnlistment.PreventUnsafeReplay(unitOfWork);
        }

        return revoked;
    }

    public async Task<IReadOnlyList<SessionRecord>> RevokeAllForSubjectEnlistedAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        string? tenantId,
        string? accountId,
        SessionRevocationReason reason,
        string? revocationDetail,
        string? revokedBySubjectId,
        Guid? exceptSessionId,
        CancellationToken cancellationToken
    )
    {
        var (connection, transaction) = _RequireLive(unitOfWork);

        var (liveRevoked, anyWritten) = await _RevokeAllForSubjectAsync(
                connection,
                transaction,
                subjectId,
                tenantId,
                accountId,
                reason,
                revocationDetail,
                revokedBySubjectId,
                exceptSessionId,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (anyWritten)
        {
            UnitOfWorkEnlistment.PreventUnsafeReplay(unitOfWork);
        }

        return liveRevoked;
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
}
#pragma warning restore CA2100
