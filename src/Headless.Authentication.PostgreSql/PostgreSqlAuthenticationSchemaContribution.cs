// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication.Internal;
using Headless.Hosting.Schema;
using Headless.Sql.PostgreSql;

namespace Headless.Authentication.PostgreSql;

/// <summary>
/// The Authentication feature's schema contribution for PostgreSQL: the challenges, sessions, TOTP authenticators, and
/// recovery codes tables and their indexes, as one idempotent step.
/// </summary>
internal static class PostgreSqlAuthenticationSchemaContribution
{
    public const string StepVersion = "1";
    public const string ChallengeRetentionIndexesStepVersion = "2";
    public const string ChallengeSubjectStampStepVersion = "3";
    public const string ChallengeSubjectIdIndexStepVersion = "4";

    public static SchemaContribution Create(PostgreSqlAuthenticationOptions options)
    {
        var dialect = PostgreSqlDialect.Instance;
        var challengesTable = dialect.Qualify(options.Schema, options.ChallengesTableName);
        var sessionsTable = dialect.Qualify(options.Schema, options.SessionsTableName);
        var authenticatorsTable = dialect.Qualify(options.Schema, options.AuthenticatorsTableName);
        var recoveryCodesTable = dialect.Qualify(options.Schema, options.RecoveryCodesTableName);
        var c = new ChallengeColumns(dialect);
        var s = new SessionColumns(dialect);
        var a = new AuthenticatorColumns(dialect);
        var r = new RecoveryCodeColumns(dialect);

        var challengesPk = dialect.Quote("pk_" + options.ChallengesTableName);
        var challengesTargetIdx = dialect.Quote("ix_" + options.ChallengesTableName + "_purpose_target");
        var challengesSubjectIdx = dialect.Quote("ix_" + options.ChallengesTableName + "_purpose_subject");
        var challengesSubjectIdIdx = dialect.Quote("ix_" + options.ChallengesTableName + "_subject_id");
        var challengesExpiresIdx = dialect.Quote("ix_" + options.ChallengesTableName + "_expires_at");
        var challengesConsumedIdx = dialect.Quote("ix_" + options.ChallengesTableName + "_consumed_at");
        var challengesRevokedIdx = dialect.Quote("ix_" + options.ChallengesTableName + "_revoked_at");
        var challengesExpiredRetentionIdx = dialect.Quote("ix_" + options.ChallengesTableName + "_exp_ret");

        var sessionsPk = dialect.Quote("pk_" + options.SessionsTableName);
        var sessionsSubjectIdx = dialect.Quote("ix_" + options.SessionsTableName + "_subject_id");
        var sessionsAccountIdx = dialect.Quote("ix_" + options.SessionsTableName + "_subject_account");
        var sessionsImpersonatorIdx = dialect.Quote("ix_" + options.SessionsTableName + "_impersonator");
        var sessionsAbsoluteIdx = dialect.Quote("ix_" + options.SessionsTableName + "_absolute_expires_at");
        var sessionsIdleIdx = dialect.Quote("ix_" + options.SessionsTableName + "_idle_expires_at");
        var sessionsRevokedIdx = dialect.Quote("ix_" + options.SessionsTableName + "_revoked_at");
        var sessionsIdleRetentionIdx = dialect.Quote("ix_" + options.SessionsTableName + "_idle_ret");
        var sessionsAbsoluteRetentionIdx = dialect.Quote("ix_" + options.SessionsTableName + "_abs_ret");

        var authenticatorsPk = dialect.Quote("pk_" + options.AuthenticatorsTableName);
        var recoveryCodesPk = dialect.Quote("pk_" + options.RecoveryCodesTableName);
        var recoveryCodesFk = dialect.Quote("fk_" + options.RecoveryCodesTableName + "_authenticator");

        var sql = $"""
            CREATE TABLE IF NOT EXISTS {challengesTable} (
                {c.ChallengeId} uuid NOT NULL,
                {c.TenantId} varchar({ChallengeFieldLimits.TenantIdMaxLength}) COLLATE "C" NULL,
                {c.Purpose} varchar({ChallengeFieldLimits.PurposeMaxLength}) COLLATE "C" NOT NULL,
                {c.Target} varchar({ChallengeFieldLimits.TargetMaxLength}) COLLATE "C" NOT NULL,
                {c.SubjectId} varchar({ChallengeFieldLimits.SubjectIdMaxLength}) COLLATE "C" NULL,
                {c.SecretHash} bytea NOT NULL,
                {c.KeyId} varchar({ChallengeFieldLimits.KeyIdMaxLength}) COLLATE "C" NOT NULL,
                {c.Attempts} integer NOT NULL,
                {c.MaxAttempts} integer NOT NULL,
                {c.CreatedAt} timestamptz NOT NULL,
                {c.ExpiresAt} timestamptz NOT NULL,
                {c.ConsumedAt} timestamptz NULL,
                {c.RevokedAt} timestamptz NULL,
                {c.MetadataJson} jsonb NULL,
                CONSTRAINT {challengesPk} PRIMARY KEY ({c.ChallengeId})
            );

            CREATE INDEX IF NOT EXISTS {challengesTargetIdx}
                ON {challengesTable} ({c.Purpose}, {c.Target}, {c.CreatedAt} DESC);

            CREATE INDEX IF NOT EXISTS {challengesSubjectIdx}
                ON {challengesTable} ({c.Purpose}, {c.SubjectId})
                WHERE {c.SubjectId} IS NOT NULL;

            CREATE INDEX IF NOT EXISTS {challengesExpiresIdx}
                ON {challengesTable} ({c.ExpiresAt});

            CREATE TABLE IF NOT EXISTS {sessionsTable} (
                {s.SessionId} uuid NOT NULL,
                {s.TenantId} varchar({SessionFieldLimits.TenantIdMaxLength}) COLLATE "C" NULL,
                {s.Realm} varchar({SessionFieldLimits.RealmMaxLength}) COLLATE "C" NULL,
                {s.SubjectId} varchar({SessionFieldLimits.SubjectIdMaxLength}) COLLATE "C" NOT NULL,
                {s.AccountId} varchar({SessionFieldLimits.AccountIdMaxLength}) COLLATE "C" NULL,
                {s.AccountType} varchar({SessionFieldLimits.AccountTypeMaxLength}) COLLATE "C" NULL,
                {s.LifetimeClass} smallint NOT NULL,
                {s.AllowRefresh} boolean NOT NULL DEFAULT TRUE,
                {s.SessionSalt} bytea NOT NULL,
                {s.KeyId} varchar({SessionFieldLimits.KeyIdMaxLength}) COLLATE "C" NOT NULL,
                {s.Generation} bigint NOT NULL,
                {s.CreatedAt} timestamptz NOT NULL,
                {s.RotatedAt} timestamptz NULL,
                {s.IdleExpiresAt} timestamptz NOT NULL,
                {s.AbsoluteExpiresAt} timestamptz NOT NULL,
                {s.RevokedAt} timestamptz NULL,
                {s.RevocationReason} smallint NULL,
                {s.RevocationDetail} varchar({SessionFieldLimits.RevocationDetailMaxLength}) NULL,
                {s.RevokedBySubjectId} varchar({SessionFieldLimits.SubjectIdMaxLength}) COLLATE "C" NULL,
                {s.FactorProofsJson} jsonb NOT NULL,
                {s.ImpersonatorSessionId} uuid NULL,
                {s.ImpersonatorSubjectId} varchar({SessionFieldLimits.SubjectIdMaxLength}) COLLATE "C" NULL,
                {s.ImpersonationReason} varchar({SessionFieldLimits.ImpersonationReasonMaxLength}) NULL,
                {s.ActorChainJson} jsonb NULL,
                {s.DeviceMetadataJson} jsonb NULL,
                {s.MetadataJson} jsonb NULL,
                CONSTRAINT {sessionsPk} PRIMARY KEY ({s.SessionId})
            );

            CREATE INDEX IF NOT EXISTS {sessionsSubjectIdx}
                ON {sessionsTable} ({s.SubjectId}, {s.CreatedAt} DESC);

            CREATE INDEX IF NOT EXISTS {sessionsAccountIdx}
                ON {sessionsTable} ({s.SubjectId}, {s.AccountId}, {s.CreatedAt} DESC)
                WHERE {s.AccountId} IS NOT NULL;

            CREATE INDEX IF NOT EXISTS {sessionsImpersonatorIdx}
                ON {sessionsTable} ({s.ImpersonatorSessionId})
                WHERE {s.ImpersonatorSessionId} IS NOT NULL;

            CREATE INDEX IF NOT EXISTS {sessionsAbsoluteIdx}
                ON {sessionsTable} ({s.AbsoluteExpiresAt});

            CREATE INDEX IF NOT EXISTS {sessionsIdleIdx}
                ON {sessionsTable} ({s.IdleExpiresAt});

            CREATE INDEX IF NOT EXISTS {sessionsRevokedIdx}
                ON {sessionsTable} ({s.RevokedAt})
                WHERE {s.RevokedAt} IS NOT NULL;

            CREATE TABLE IF NOT EXISTS {authenticatorsTable} (
                {a.SubjectId} varchar({TotpFieldLimits.SubjectIdMaxLength}) COLLATE "C" NOT NULL,
                {a.TenantId} varchar({TotpFieldLimits.TenantIdMaxLength}) COLLATE "C" NULL,
                {a.EnrollmentId} uuid NOT NULL,
                {a.EncryptedSecret} bytea NOT NULL,
                {a.SetupAt} timestamptz NOT NULL,
                {a.ConfirmedAt} timestamptz NULL,
                {a.SetupSessionId} uuid NULL,
                {a.LastUsedStep} bigint NULL,
                CONSTRAINT {authenticatorsPk} PRIMARY KEY ({a.SubjectId})
            );

            CREATE TABLE IF NOT EXISTS {recoveryCodesTable} (
                {r.SubjectId} varchar({TotpFieldLimits.SubjectIdMaxLength}) COLLATE "C" NOT NULL,
                {r.CodeHash} bytea NOT NULL,
                {r.CreatedAt} timestamptz NOT NULL,
                CONSTRAINT {recoveryCodesPk} PRIMARY KEY ({r.SubjectId}, {r.CodeHash}),
                CONSTRAINT {recoveryCodesFk} FOREIGN KEY ({r.SubjectId})
                    REFERENCES {authenticatorsTable} ({a.SubjectId}) ON DELETE CASCADE
            );
            """;

        var challengeRetentionIndexesSql = $"""
            CREATE INDEX IF NOT EXISTS {challengesConsumedIdx}
                ON {challengesTable} ({c.ConsumedAt})
                WHERE {c.ConsumedAt} IS NOT NULL;

            CREATE INDEX IF NOT EXISTS {challengesRevokedIdx}
                ON {challengesTable} ({c.RevokedAt})
                WHERE {c.RevokedAt} IS NOT NULL;

            CREATE INDEX IF NOT EXISTS {challengesExpiredRetentionIdx}
                ON {challengesTable} ({c.ExpiresAt})
                WHERE {c.ConsumedAt} IS NULL AND {c.RevokedAt} IS NULL;

            CREATE INDEX IF NOT EXISTS {sessionsIdleRetentionIdx}
                ON {sessionsTable} ({s.IdleExpiresAt})
                WHERE {s.RevokedAt} IS NULL;

            CREATE INDEX IF NOT EXISTS {sessionsAbsoluteRetentionIdx}
                ON {sessionsTable} ({s.AbsoluteExpiresAt})
                WHERE {s.RevokedAt} IS NULL;
            """;

        // Added after the tables step shipped, so it alters in place rather than editing that step.
        var challengeSubjectStampSql = $"""
            ALTER TABLE {challengesTable} ADD COLUMN IF NOT EXISTS {c.SubjectStampHash} bytea NULL;
            """;

        var challengeSubjectIdIndexSql = $"""
            CREATE INDEX IF NOT EXISTS {challengesSubjectIdIdx}
                ON {challengesTable} ({c.SubjectId})
                WHERE {c.SubjectId} IS NOT NULL;
            """;

        return new SchemaContribution(
            feature: options.SchemaHistoryFeatureId(),
            dialect: PostgreSqlSchemaDialect.Instance,
            createConnection: () => options.CreateConnection(dialect),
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
                    "Create a filtered index on subject_id for cross-purpose subject challenge deletes.",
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
