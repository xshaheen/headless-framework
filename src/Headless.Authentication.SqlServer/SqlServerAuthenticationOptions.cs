// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;

namespace Headless.Authentication.SqlServer;

#pragma warning disable MA0048 // Validator lives alongside its options class by repository convention.

/// <summary>Configures SQL Server storage for Headless authentication challenges, sessions, and TOTP authenticators.</summary>
[PublicAPI]
public sealed class SqlServerAuthenticationOptions()
    : RelationalAuthenticationOptions(
        DefaultChallengesTableName,
        DefaultSessionsTableName,
        DefaultAuthenticatorsTableName,
        DefaultRecoveryCodesTableName
    )
{
    public const string DefaultChallengesTableName = "AuthenticationChallenges";
    public const string DefaultSessionsTableName = "AuthenticationSessions";
    public const string DefaultAuthenticatorsTableName = "AuthenticationAuthenticators";
    public const string DefaultRecoveryCodesTableName = "AuthenticationRecoveryCodes";
}

internal sealed class SqlServerAuthenticationOptionsValidator()
    : RelationalAuthenticationOptionsValidator<SqlServerAuthenticationOptions>(StorageProvider.SqlServer, "SQL Server");
