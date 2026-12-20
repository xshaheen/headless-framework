// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;

namespace Headless.Authentication.SqlServer;

#pragma warning disable MA0048 // Validator lives alongside its options class by repository convention.

/// <summary>Configures SQL Server storage for Headless authentication challenges and sessions.</summary>
[PublicAPI]
public sealed class SqlServerAuthenticationOptions()
    : RelationalAuthenticationOptions(DefaultChallengesTableName, DefaultSessionsTableName)
{
    public const string DefaultChallengesTableName = "AuthenticationChallenges";
    public const string DefaultSessionsTableName = "AuthenticationSessions";
}

internal sealed class SqlServerAuthenticationOptionsValidator()
    : RelationalAuthenticationOptionsValidator<SqlServerAuthenticationOptions>(StorageProvider.SqlServer, "SQL Server");
