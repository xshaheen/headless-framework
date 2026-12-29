// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Hosting;
using Headless.Sql;
using Npgsql;

namespace Headless.Authentication.PostgreSql;

#pragma warning disable MA0048 // Validator lives alongside its options class by repository convention.

/// <summary>Configures PostgreSQL storage for Headless authentication challenges, sessions, and TOTP authenticators.</summary>
public sealed class PostgreSqlAuthenticationOptions()
    : RelationalAuthenticationOptions(
        DefaultChallengesTableName,
        DefaultSessionsTableName,
        DefaultAuthenticatorsTableName,
        DefaultRecoveryCodesTableName
    )
{
    public const string DefaultChallengesTableName = "authentication_challenges";
    public const string DefaultSessionsTableName = "authentication_sessions";
    public const string DefaultAuthenticatorsTableName = "authentication_authenticators";
    public const string DefaultRecoveryCodesTableName = "authentication_recovery_codes";

    /// <summary>
    /// Gets or sets a pre-configured <see cref="NpgsqlDataSource"/>. Takes precedence over
    /// <see cref="RelationalAuthenticationOptions.ConnectionString"/> when set. Use this to share a data source with
    /// connection pooling already configured. The provider does not own or dispose this instance.
    /// </summary>
    public NpgsqlDataSource? DataSource { get; set; }

    internal override bool HasExternalConnection => DataSource is not null;

    internal override DbConnection CreateConnection(ISqlDialect dialect) =>
        DataSource is not null ? DataSource.CreateConnection() : base.CreateConnection(dialect);
}

internal sealed class PostgreSqlAuthenticationOptionsValidator()
    : RelationalAuthenticationOptionsValidator<PostgreSqlAuthenticationOptions>(
        StorageProvider.PostgreSql,
        "PostgreSQL"
    );
