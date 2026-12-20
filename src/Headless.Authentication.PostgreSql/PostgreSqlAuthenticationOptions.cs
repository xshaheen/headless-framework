// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;

namespace Headless.Authentication.PostgreSql;

#pragma warning disable MA0048 // Validator lives alongside its options class by repository convention.

/// <summary>Configures PostgreSQL storage for Headless authentication challenges and sessions.</summary>
[PublicAPI]
public sealed class PostgreSqlAuthenticationOptions()
    : RelationalAuthenticationOptions(DefaultChallengesTableName, DefaultSessionsTableName)
{
    public const string DefaultChallengesTableName = "authentication_challenges";
    public const string DefaultSessionsTableName = "authentication_sessions";
}

internal sealed class PostgreSqlAuthenticationOptionsValidator()
    : RelationalAuthenticationOptionsValidator<PostgreSqlAuthenticationOptions>(
        StorageProvider.PostgreSql,
        "PostgreSQL"
    );
