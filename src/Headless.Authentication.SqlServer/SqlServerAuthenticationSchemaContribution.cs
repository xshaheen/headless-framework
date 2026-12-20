// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication.Internal;
using Headless.Hosting.Schema;
using Headless.Sql.SqlServer;

namespace Headless.Authentication.SqlServer;

/// <summary>
/// The Authentication feature's schema contribution for SQL Server: the challenges and sessions tables and their
/// indexes, as one idempotent step.
/// </summary>
internal static class SqlServerAuthenticationSchemaContribution
{
    public const string StepVersion = "1";

    private const string _KeyCollation = "Latin1_General_100_BIN2";

    public static SchemaContribution Create(SqlServerAuthenticationOptions options)
    {
        var dialect = SqlServerDialect.Instance;
        var challengesTable = dialect.Qualify(options.Schema, options.ChallengesTableName);
        var challengesObject = $"{options.Schema}.{options.ChallengesTableName}";
        var sessionsTable = dialect.Qualify(options.Schema, options.SessionsTableName);
        var sessionsObject = $"{options.Schema}.{options.SessionsTableName}";
        var c = new ChallengeColumns(dialect);
        var s = new SessionColumns(dialect);

        var challengesPk = dialect.Quote("PK_" + options.ChallengesTableName);
        var challengesTargetIdxName = "IX_" + options.ChallengesTableName + "_PurposeTarget";
        var challengesTargetIdx = dialect.Quote(challengesTargetIdxName);
        var challengesExpiresIdxName = "IX_" + options.ChallengesTableName + "_ExpiresAt";
        var challengesExpiresIdx = dialect.Quote(challengesExpiresIdxName);

        var sessionsPk = dialect.Quote("PK_" + options.SessionsTableName);
        var sessionsSubjectIdxName = "IX_" + options.SessionsTableName + "_SubjectId";
        var sessionsSubjectIdx = dialect.Quote(sessionsSubjectIdxName);
        var sessionsImpersonatorIdxName = "IX_" + options.SessionsTableName + "_Impersonator";
        var sessionsImpersonatorIdx = dialect.Quote(sessionsImpersonatorIdxName);
        var sessionsAbsoluteIdxName = "IX_" + options.SessionsTableName + "_AbsoluteExpiresAt";
        var sessionsAbsoluteIdx = dialect.Quote(sessionsAbsoluteIdxName);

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
                    {c.MetadataJson} nvarchar(max) NULL,
                    CONSTRAINT {challengesPk} PRIMARY KEY NONCLUSTERED ({c.ChallengeId})
                );

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{challengesTargetIdxName}' AND object_id = OBJECT_ID(N'{challengesObject}'))
                CREATE INDEX {challengesTargetIdx}
                    ON {challengesTable} ({c.Purpose} ASC, {c.Target} ASC, {c.CreatedAt} DESC);

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{challengesExpiresIdxName}' AND object_id = OBJECT_ID(N'{challengesObject}'))
                CREATE INDEX {challengesExpiresIdx}
                    ON {challengesTable} ({c.ExpiresAt} ASC);

            IF OBJECT_ID(N'{sessionsObject}', N'U') IS NULL
                CREATE TABLE {sessionsTable} (
                    {s.SessionId} uniqueidentifier NOT NULL,
                    {s.TenantId} nvarchar({SessionFieldLimits.TenantIdMaxLength}) COLLATE {_KeyCollation} NULL,
                    {s.SubjectId} nvarchar({SessionFieldLimits.SubjectIdMaxLength}) COLLATE {_KeyCollation} NOT NULL,
                    {s.AccountType} nvarchar({SessionFieldLimits.AccountTypeMaxLength}) COLLATE {_KeyCollation} NULL,
                    {s.LifetimeClass} smallint NOT NULL,
                    {s.SessionSalt} binary(32) NOT NULL,
                    {s.KeyId} nvarchar({SessionFieldLimits.KeyIdMaxLength}) COLLATE {_KeyCollation} NOT NULL,
                    {s.Generation} bigint NOT NULL,
                    {s.CreatedAt} datetimeoffset(7) NOT NULL,
                    {s.RotatedAt} datetimeoffset(7) NULL,
                    {s.IdleExpiresAt} datetimeoffset(7) NOT NULL,
                    {s.AbsoluteExpiresAt} datetimeoffset(7) NOT NULL,
                    {s.RevokedAt} datetimeoffset(7) NULL,
                    {s.RevocationReason} smallint NULL,
                    {s.FactorProofsJson} nvarchar(max) NOT NULL,
                    {s.ImpersonatorSessionId} uniqueidentifier NULL,
                    {s.ImpersonatorSubjectId} nvarchar({SessionFieldLimits.SubjectIdMaxLength}) COLLATE {_KeyCollation} NULL,
                    {s.ImpersonationReason} nvarchar({SessionFieldLimits.ImpersonationReasonMaxLength}) NULL,
                    {s.ActorChainJson} nvarchar(max) NULL,
                    {s.DeviceMetadataJson} nvarchar(max) NULL,
                    CONSTRAINT {sessionsPk} PRIMARY KEY NONCLUSTERED ({s.SessionId})
                );

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{sessionsSubjectIdxName}' AND object_id = OBJECT_ID(N'{sessionsObject}'))
                CREATE INDEX {sessionsSubjectIdx}
                    ON {sessionsTable} ({s.SubjectId} ASC, {s.CreatedAt} DESC);

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{sessionsImpersonatorIdxName}' AND object_id = OBJECT_ID(N'{sessionsObject}'))
                CREATE INDEX {sessionsImpersonatorIdx}
                    ON {sessionsTable} ({s.ImpersonatorSessionId} ASC)
                    WHERE {s.ImpersonatorSessionId} IS NOT NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'{sessionsAbsoluteIdxName}' AND object_id = OBJECT_ID(N'{sessionsObject}'))
                CREATE INDEX {sessionsAbsoluteIdx}
                    ON {sessionsTable} ({s.AbsoluteExpiresAt} ASC);
            """;

        return new SchemaContribution(
            feature: SchemaContribution.FeatureId(
                "Authentication",
                (options.ChallengesTableName, SqlServerAuthenticationOptions.DefaultChallengesTableName),
                (options.SessionsTableName, SqlServerAuthenticationOptions.DefaultSessionsTableName)
            ),
            dialect: SqlServerSchemaDialect.Instance,
            createConnection: () => dialect.CreateConnection(options.ConnectionString),
            schema: options.Schema,
            steps: [new SchemaStep(StepVersion, "Create authentication challenges and sessions tables.", sql)],
            hostStateTables: [options.ChallengesTableName, options.SessionsTableName],
            objects: [SchemaObject.Table(options.ChallengesTableName), SchemaObject.Table(options.SessionsTableName)]
        );
    }
}
