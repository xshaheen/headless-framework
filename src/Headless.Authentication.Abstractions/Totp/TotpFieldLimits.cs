// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>
/// Shared length limits for persisted TOTP authenticator and recovery-code columns, ensuring portable behavior across
/// PostgreSQL and SQL Server providers.
/// </summary>
[PublicAPI]
public static class TotpFieldLimits
{
    public const int SubjectIdMaxLength = 256;
    public const int TenantIdMaxLength = 128;
    public const int RecoveryCodeHashBytes = 32;
}
