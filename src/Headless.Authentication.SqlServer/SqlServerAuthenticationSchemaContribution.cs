// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication.Internal;
using Headless.Hosting.Schema;
using Headless.Sql.SqlServer;

namespace Headless.Authentication.SqlServer;

/// <summary>
/// The Authentication feature's schema contribution for SQL Server: the challenges, sessions, TOTP authenticators, and
/// recovery codes tables and their indexes, as one idempotent step.
/// </summary>
internal static class SqlServerAuthenticationSchemaContribution
{
    public const string StepVersion = "1";
    public const string ChallengeRetentionIndexesStepVersion = "2";
    public const string ChallengeSubjectStampStepVersion = "3";
    public const string ChallengeSubjectIdIndexStepVersion = "4";

    private const string _KeyCollation = "Latin1_General_100_BIN2";

    public static SchemaContribution Create(SqlServerAuthenticationOptions options)
    {
        var dialect = SqlServerDialect.Instance;
        var challengesTable = dialect.Qualify(options.Schema, options.ChallengesTableName);
        var challengesObject = $"{options.Schema}.{options.ChallengesTableName}";
        var sessionsTable = dialect.Qualify(options.Schema, options.SessionsTableName);
        var sessionsObject = $"{options.Schema}.{options.SessionsTableName}";
        var authenticatorsTable = dialect.Qualify(options.Schema, options.AuthenticatorsTableName);
        var authenticatorsObject = $"{options.Schema}.{options.AuthenticatorsTableName}";
        var recoveryCodesTable = dialect.Qualify(options.Schema, options.RecoveryCodesTableName);
        var recoveryCodesObject = $"{options.Schema}.{options.RecoveryCodesTableName}";
        var c = new ChallengeColumns(dialect);
        var s = new SessionColumns(dialect);
        var a = new AuthenticatorColumns(dialect);
        var r = new RecoveryCodeColumns(dialect);

        var challengesPk = dialect.Quote("PK_" + options.ChallengesTableName);
        var challengesTargetIdxName = "IX_" + options.ChallengesTableName + "_PurposeTarget";
        var challengesTargetIdx = dialect.Quote(challengesTargetIdxName);
        var challengesSubjectIdxName = "IX_" + options.ChallengesTableName + "_PurposeSubject";
        var challengesSubjectIdx = dialect.Quote(challengesSubjectIdxName);
        var challengesSubjectIdIdxName = "IX_" + options.ChallengesTableName + "_SubjectId";
        var challengesSubjectIdIdx = dialect.Quote(challengesSubjectIdIdxName);
        var challengesExpiresIdxName = "IX_" + options.ChallengesTableName + "_ExpiresAt";
        var challengesExpiresIdx = dialect.Quote(challengesExpiresIdxName);
        var challengesConsumedIdxName = "IX_" + options.ChallengesTableName + "_ConsumedAt";
        var challengesConsumedIdx = dialect.Quote(challengesConsumedIdxName);
        var challengesRevokedIdxName = "IX_" + options.ChallengesTableName + "_RevokedAt";
        var challengesRevokedIdx = dialect.Quote(challengesRevokedIdxName);
        var challengesExpiredRetentionIdxName = "IX_" + options.ChallengesTableName + "_ExpiredRetention";
        var challengesExpiredRetentionIdx = dialect.Quote(challengesExpiredRetentionIdxName);

        var sessionsPk = dialect.Quote("PK_" + options.SessionsTableName);
        var sessionsSubjectIdxName = "IX_" + options.SessionsTableName + "_SubjectId";
        var sessionsSubjectIdx = dialect.Quote(sessionsSubjectIdxName);
        var sessionsAccountIdxName = "IX_" + options.SessionsTableName + "_SubjectAccount";
        var sessionsAccountIdx = dialect.Quote(sessionsAccountIdxName);
        var sessionsImpersonatorIdxName = "IX_" + options.SessionsTableName + "_Impersonator";
        var sessionsImpersonatorIdx = dialect.Quote(sessionsImpersonatorIdxName);
        var sessionsAbsoluteIdxName = "IX_" + options.SessionsTableName + "_AbsoluteExpiresAt";
        var sessionsAbsoluteIdx = dialect.Quote(sessionsAbsoluteIdxName);
        var sessionsIdleIdxName = "IX_" + options.SessionsTableName + "_IdleExpiresAt";
        var sessionsIdleIdx = dialect.Quote(sessionsIdleIdxName);
        var sessionsRevokedIdxName = "IX_" + options.SessionsTableName + "_RevokedAt";
        var sessionsRevokedIdx = dialect.Quote(sessionsRevokedIdxName);
        var sessionsIdleRetentionIdxName = "IX_" + options.SessionsTableName + "_IdleRetention";
        var sessionsIdleRetentionIdx = dialect.Quote(sessionsIdleRetentionIdxName);
        var sessionsAbsoluteRetentionIdxName = "IX_" + options.SessionsTableName + "_AbsoluteRetention";
        var sessionsAbsoluteRetentionIdx = dialect.Quote(sessionsAbsoluteRetentionIdxName);

        var authenticatorsPk = dialect.Quote("PK_" + options.AuthenticatorsTableName);
        var recoveryCodesPk = dialect.Quote("PK_" + options.RecoveryCodesTableName);
        var recoveryCodesFk = dialect.Quote("FK_" + options.RecoveryCodesTableName + "_Authenticator");

        var sql = $"""
            IF OBJECT_ID(N'{challengesObject}', N'U') IS NULL
                CREATE TABLE {challengesTable} (
                    {c.ChallengeId} uniqueidentifier NOT NULL,
                    {c.TenantId} nvarchar({ChallengeFieldLimits.TenantIdMaxLength}) COLLATE {_KeyCollation} NULL,
                    {c.Purpose} nvarchar({ChallengeFieldLimits.PurposeMaxLength}) COLLATE {_KeyCollation} NOT NULL,
                    {c.Target} nvarchar({ChallengeFieldLimits.TargetMaxLength}) COLLATE {_KeyCollation} NOT NULL,
                    {c.SubjectId} nvarchar({ChallengeFieldLimits.SubjectIdMaxLength}) COLLATE {_KeyCollation} NULL,
                    {c.SecretHash} binary(32) NOT NULL,
                    {c.KeyId} nvarchar({ChallengeFieldLimits.KeyIdMaxLength}) COLLATE {_KeyCollation} NOT NULL,
                    {c.Attempts} int NOT NULL,
                    {c.MaxAttempts} int NOT NULL,
                    {c.CreatedAt} datetimeoffset(7) NOT NULL,
                    {c.ExpiresAt} datetimeoffset(7) NOT NULL,
                    {c.ConsumedAt} datetimeoffset(7) NULL,
                    {c.RevokedAt} datetimeoffset(7) NULL,
                    {c.MetadataJson} nvarchar(max) NULL,
                    CONSTRAINT {challengesPk} PRIMARY KEY NONCLUSTERED ({c.ChallengeId})
                );

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{challengesTargetIdxName}' AND object_id = OBJECT_ID(N'{challengesObject}'))
                CREATE INDEX {challengesTargetIdx}
                    ON {challengesTable} ({c.Purpose} ASC, {c.Target} ASC, {c.CreatedAt} DESC);

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{challengesSubjectIdxName}' AND object_id = OBJECT_ID(N'{challengesObject}'))
                CREATE INDEX {challengesSubjectIdx}
                    ON {challengesTable} ({c.Purpose} ASC, {c.SubjectId} ASC)
                    WHERE {c.SubjectId} IS NOT NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{challengesExpiresIdxName}' AND object_id = OBJECT_ID(N'{challengesObject}'))
                CREATE INDEX {challengesExpiresIdx}
                    ON {challengesTable} ({c.ExpiresAt} ASC);

            IF OBJECT_ID(N'{sessionsObject}', N'U') IS NULL
                CREATE TABLE {sessionsTable} (
                    {s.SessionId} uniqueidentifier NOT NULL,
                    {s.TenantId} nvarchar({SessionFieldLimits.TenantIdMaxLength}) COLLATE {_KeyCollation} NULL,
                    {s.Realm} nvarchar({SessionFieldLimits.RealmMaxLength}) COLLATE {_KeyCollation} NULL,
                    {s.SubjectId} nvarchar({SessionFieldLimits.SubjectIdMaxLength}) COLLATE {_KeyCollation} NOT NULL,
                    {s.AccountId} nvarchar({SessionFieldLimits.AccountIdMaxLength}) COLLATE {_KeyCollation} NULL,
                    {s.AccountType} nvarchar({SessionFieldLimits.AccountTypeMaxLength}) COLLATE {_KeyCollation} NULL,
                    {s.LifetimeClass} smallint NOT NULL,
                    {s.AllowRefresh} bit NOT NULL DEFAULT 1,
                    {s.SessionSalt} binary(32) NOT NULL,
                    {s.KeyId} nvarchar({SessionFieldLimits.KeyIdMaxLength}) COLLATE {_KeyCollation} NOT NULL,
                    {s.Generation} bigint NOT NULL,
                    {s.CreatedAt} datetimeoffset(7) NOT NULL,
                    {s.RotatedAt} datetimeoffset(7) NULL,
                    {s.IdleExpiresAt} datetimeoffset(7) NOT NULL,
                    {s.AbsoluteExpiresAt} datetimeoffset(7) NOT NULL,
                    {s.RevokedAt} datetimeoffset(7) NULL,
                    {s.RevocationReason} smallint NULL,
                    {s.RevocationDetail} nvarchar({SessionFieldLimits.RevocationDetailMaxLength}) NULL,
                    {s.RevokedBySubjectId} nvarchar({SessionFieldLimits.SubjectIdMaxLength}) COLLATE {_KeyCollation} NULL,
                    {s.FactorProofsJson} nvarchar(max) NOT NULL,
                    {s.ImpersonatorSessionId} uniqueidentifier NULL,
                    {s.ImpersonatorSubjectId} nvarchar({SessionFieldLimits.SubjectIdMaxLength}) COLLATE {_KeyCollation} NULL,
                    {s.ImpersonationReason} nvarchar({SessionFieldLimits.ImpersonationReasonMaxLength}) NULL,
                    {s.ActorChainJson} nvarchar(max) NULL,
                    {s.DeviceMetadataJson} nvarchar(max) NULL,
                    {s.MetadataJson} nvarchar(max) NULL,
                    CONSTRAINT {sessionsPk} PRIMARY KEY NONCLUSTERED ({s.SessionId})
                );

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{sessionsSubjectIdxName}' AND object_id = OBJECT_ID(N'{sessionsObject}'))
                CREATE INDEX {sessionsSubjectIdx}
                    ON {sessionsTable} ({s.SubjectId} ASC, {s.CreatedAt} DESC);

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{sessionsAccountIdxName}' AND object_id = OBJECT_ID(N'{sessionsObject}'))
                CREATE INDEX {sessionsAccountIdx}
                    ON {sessionsTable} ({s.SubjectId} ASC, {s.AccountId} ASC, {s.CreatedAt} DESC)
                    WHERE {s.AccountId} IS NOT NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{sessionsImpersonatorIdxName}' AND object_id = OBJECT_ID(N'{sessionsObject}'))
                CREATE INDEX {sessionsImpersonatorIdx}
                    ON {sessionsTable} ({s.ImpersonatorSessionId} ASC)
                    WHERE {s.ImpersonatorSessionId} IS NOT NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{sessionsAbsoluteIdxName}' AND object_id = OBJECT_ID(N'{sessionsObject}'))
                CREATE INDEX {sessionsAbsoluteIdx}
                    ON {sessionsTable} ({s.AbsoluteExpiresAt} ASC);

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{sessionsIdleIdxName}' AND object_id = OBJECT_ID(N'{sessionsObject}'))
                CREATE INDEX {sessionsIdleIdx}
                    ON {sessionsTable} ({s.IdleExpiresAt} ASC);

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{sessionsRevokedIdxName}' AND object_id = OBJECT_ID(N'{sessionsObject}'))
                CREATE INDEX {sessionsRevokedIdx}
                    ON {sessionsTable} ({s.RevokedAt} ASC)
                    WHERE {s.RevokedAt} IS NOT NULL;

            IF OBJECT_ID(N'{authenticatorsObject}', N'U') IS NULL
                CREATE TABLE {authenticatorsTable} (
                    {a.SubjectId} nvarchar({TotpFieldLimits.SubjectIdMaxLength}) COLLATE {_KeyCollation} NOT NULL,
                    {a.TenantId} nvarchar({TotpFieldLimits.TenantIdMaxLength}) COLLATE {_KeyCollation} NULL,
                    {a.EnrollmentId} uniqueidentifier NOT NULL,
                    {a.EncryptedSecret} varbinary(max) NOT NULL,
                    {a.SetupAt} datetimeoffset(7) NOT NULL,
                    {a.ConfirmedAt} datetimeoffset(7) NULL,
                    {a.SetupSessionId} uniqueidentifier NULL,
                    {a.LastUsedStep} bigint NULL,
                    CONSTRAINT {authenticatorsPk} PRIMARY KEY CLUSTERED ({a.SubjectId})
                );

            IF OBJECT_ID(N'{recoveryCodesObject}', N'U') IS NULL
                CREATE TABLE {recoveryCodesTable} (
                    {r.SubjectId} nvarchar({TotpFieldLimits.SubjectIdMaxLength}) COLLATE {_KeyCollation} NOT NULL,
                    {r.CodeHash} binary({TotpFieldLimits.RecoveryCodeHashBytes}) NOT NULL,
                    {r.CreatedAt} datetimeoffset(7) NOT NULL,
                    CONSTRAINT {recoveryCodesPk} PRIMARY KEY CLUSTERED ({r.SubjectId}, {r.CodeHash}),
                    CONSTRAINT {recoveryCodesFk} FOREIGN KEY ({r.SubjectId})
                        REFERENCES {authenticatorsTable} ({a.SubjectId}) ON DELETE CASCADE
                );
            """;

        var challengeRetentionIndexesSql = $"""
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{challengesConsumedIdxName}' AND object_id = OBJECT_ID(N'{challengesObject}'))
                CREATE INDEX {challengesConsumedIdx}
                    ON {challengesTable} ({c.ConsumedAt} ASC)
                    WHERE {c.ConsumedAt} IS NOT NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{challengesRevokedIdxName}' AND object_id = OBJECT_ID(N'{challengesObject}'))
                CREATE INDEX {challengesRevokedIdx}
                    ON {challengesTable} ({c.RevokedAt} ASC)
                    WHERE {c.RevokedAt} IS NOT NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{challengesExpiredRetentionIdxName}' AND object_id = OBJECT_ID(N'{challengesObject}'))
                CREATE INDEX {challengesExpiredRetentionIdx}
                    ON {challengesTable} ({c.ExpiresAt} ASC)
                    WHERE {c.ConsumedAt} IS NULL AND {c.RevokedAt} IS NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{sessionsIdleRetentionIdxName}' AND object_id = OBJECT_ID(N'{sessionsObject}'))
                CREATE INDEX {sessionsIdleRetentionIdx}
                    ON {sessionsTable} ({s.IdleExpiresAt} ASC)
                    WHERE {s.RevokedAt} IS NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{sessionsAbsoluteRetentionIdxName}' AND object_id = OBJECT_ID(N'{sessionsObject}'))
                CREATE INDEX {sessionsAbsoluteRetentionIdx}
                    ON {sessionsTable} ({s.AbsoluteExpiresAt} ASC)
                    WHERE {s.RevokedAt} IS NULL;
            """;

        // Added after the tables step shipped, so it alters in place rather than editing that step.
        var challengeSubjectStampSql = $"""
            IF COL_LENGTH(N'{challengesObject}', N'{dialect.Name("SubjectStampHash")}') IS NULL
                ALTER TABLE {challengesTable} ADD {c.SubjectStampHash} binary(32) NULL;
            """;

        var challengeSubjectIdIndexSql = $"""
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{challengesSubjectIdIdxName}' AND object_id = OBJECT_ID(N'{challengesObject}'))
                CREATE INDEX {challengesSubjectIdIdx}
                    ON {challengesTable} ({c.SubjectId} ASC)
                    WHERE {c.SubjectId} IS NOT NULL;
            """;

        return new SchemaContribution(
            feature: options.SchemaHistoryFeatureId(),
            dialect: SqlServerSchemaDialect.Instance,
            createConnection: () => dialect.CreateConnection(options.ConnectionString),
            schema: options.Schema,
            steps:
            [
                new SchemaStep(
                    StepVersion,
                    "Create authentication challenges, sessions, authenticators, and recovery codes tables.",
                    sql
                ),
                new SchemaStep(
                    ChallengeRetentionIndexesStepVersion,
                    "Create filtered retention indexes on consumed and revoked challenges.",
                    challengeRetentionIndexesSql
                ),
                new SchemaStep(
                    ChallengeSubjectStampStepVersion,
                    "Add the subject stamp hash to challenges.",
                    challengeSubjectStampSql
                ),
                new SchemaStep(
                    ChallengeSubjectIdIndexStepVersion,
                    "Create a filtered index on SubjectId for cross-purpose subject challenge deletes.",
                    challengeSubjectIdIndexSql
                ),
            ],
            hostStateTables:
            [
                options.ChallengesTableName,
                options.SessionsTableName,
                options.AuthenticatorsTableName,
                options.RecoveryCodesTableName,
            ],
            objects:
            [
                SchemaObject.Table(options.ChallengesTableName),
                SchemaObject.Table(options.SessionsTableName),
                SchemaObject.Table(options.AuthenticatorsTableName),
                SchemaObject.Table(options.RecoveryCodesTableName),
            ]
        );
    }
}
