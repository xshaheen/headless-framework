// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sql;

namespace Headless.Authentication.Internal;

#pragma warning disable MA0048 // Topic file: paired column name holders for Challenges and Sessions tables.

internal sealed class ChallengeColumns(ISqlDialect dialect)
{
    public string ChallengeId { get; } = dialect.Quote(dialect.Name("ChallengeId"));
    public string TenantId { get; } = dialect.Quote(dialect.Name("TenantId"));
    public string Purpose { get; } = dialect.Quote(dialect.Name("Purpose"));
    public string Target { get; } = dialect.Quote(dialect.Name("Target"));
    public string SubjectId { get; } = dialect.Quote(dialect.Name("SubjectId"));
    public string SubjectStampHash { get; } = dialect.Quote(dialect.Name("SubjectStampHash"));
    public string SecretHash { get; } = dialect.Quote(dialect.Name("SecretHash"));
    public string KeyId { get; } = dialect.Quote(dialect.Name("KeyId"));
    public string Attempts { get; } = dialect.Quote(dialect.Name("Attempts"));
    public string MaxAttempts { get; } = dialect.Quote(dialect.Name("MaxAttempts"));
    public string CreatedAt { get; } = dialect.Quote(dialect.Name("CreatedAt"));
    public string ExpiresAt { get; } = dialect.Quote(dialect.Name("ExpiresAt"));
    public string ConsumedAt { get; } = dialect.Quote(dialect.Name("ConsumedAt"));
    public string RevokedAt { get; } = dialect.Quote(dialect.Name("RevokedAt"));
    public string MetadataJson { get; } = dialect.Quote(dialect.Name("MetadataJson"));
}

internal sealed class SessionColumns(ISqlDialect dialect)
{
    public string SessionId { get; } = dialect.Quote(dialect.Name("SessionId"));
    public string TenantId { get; } = dialect.Quote(dialect.Name("TenantId"));
    public string Realm { get; } = dialect.Quote(dialect.Name("Realm"));
    public string SubjectId { get; } = dialect.Quote(dialect.Name("SubjectId"));
    public string AccountId { get; } = dialect.Quote(dialect.Name("AccountId"));
    public string AccountType { get; } = dialect.Quote(dialect.Name("AccountType"));
    public string LifetimeClass { get; } = dialect.Quote(dialect.Name("LifetimeClass"));
    public string AllowRefresh { get; } = dialect.Quote(dialect.Name("AllowRefresh"));
    public string SessionSalt { get; } = dialect.Quote(dialect.Name("SessionSalt"));
    public string KeyId { get; } = dialect.Quote(dialect.Name("KeyId"));
    public string Generation { get; } = dialect.Quote(dialect.Name("Generation"));
    public string CreatedAt { get; } = dialect.Quote(dialect.Name("CreatedAt"));
    public string RotatedAt { get; } = dialect.Quote(dialect.Name("RotatedAt"));
    public string IdleExpiresAt { get; } = dialect.Quote(dialect.Name("IdleExpiresAt"));
    public string AbsoluteExpiresAt { get; } = dialect.Quote(dialect.Name("AbsoluteExpiresAt"));
    public string RevokedAt { get; } = dialect.Quote(dialect.Name("RevokedAt"));
    public string RevocationReason { get; } = dialect.Quote(dialect.Name("RevocationReason"));
    public string RevocationDetail { get; } = dialect.Quote(dialect.Name("RevocationDetail"));
    public string RevokedBySubjectId { get; } = dialect.Quote(dialect.Name("RevokedBySubjectId"));
    public string FactorProofsJson { get; } = dialect.Quote(dialect.Name("FactorProofsJson"));
    public string ImpersonatorSessionId { get; } = dialect.Quote(dialect.Name("ImpersonatorSessionId"));
    public string ImpersonatorSubjectId { get; } = dialect.Quote(dialect.Name("ImpersonatorSubjectId"));
    public string ImpersonationReason { get; } = dialect.Quote(dialect.Name("ImpersonationReason"));
    public string ActorChainJson { get; } = dialect.Quote(dialect.Name("ActorChainJson"));
    public string DeviceMetadataJson { get; } = dialect.Quote(dialect.Name("DeviceMetadataJson"));
    public string MetadataJson { get; } = dialect.Quote(dialect.Name("MetadataJson"));
}

internal sealed class AuthenticatorColumns(ISqlDialect dialect)
{
    public string SubjectId { get; } = dialect.Quote(dialect.Name("SubjectId"));
    public string TenantId { get; } = dialect.Quote(dialect.Name("TenantId"));
    public string EnrollmentId { get; } = dialect.Quote(dialect.Name("EnrollmentId"));
    public string EncryptedSecret { get; } = dialect.Quote(dialect.Name("EncryptedSecret"));
    public string SetupAt { get; } = dialect.Quote(dialect.Name("SetupAt"));
    public string ConfirmedAt { get; } = dialect.Quote(dialect.Name("ConfirmedAt"));
    public string SetupSessionId { get; } = dialect.Quote(dialect.Name("SetupSessionId"));
    public string LastUsedStep { get; } = dialect.Quote(dialect.Name("LastUsedStep"));
}

internal sealed class RecoveryCodeColumns(ISqlDialect dialect)
{
    public string SubjectId { get; } = dialect.Quote(dialect.Name("SubjectId"));
    public string CodeHash { get; } = dialect.Quote(dialect.Name("CodeHash"));
    public string CreatedAt { get; } = dialect.Quote(dialect.Name("CreatedAt"));
}
