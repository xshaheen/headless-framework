// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Text;
using FluentValidation;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.Sql;

namespace Headless.Authentication;

#pragma warning disable MA0048 // Validator lives alongside its options class by repository convention.

/// <summary>Configures common relational database settings for authentication challenge, session, and TOTP stores.</summary>
public abstract class RelationalAuthenticationOptions(
    string defaultChallengesTableName,
    string defaultSessionsTableName,
    string defaultAuthenticatorsTableName,
    string defaultRecoveryCodesTableName
)
{
    private readonly string _defaultChallengesTableName = defaultChallengesTableName;
    private readonly string _defaultSessionsTableName = defaultSessionsTableName;
    private readonly string _defaultAuthenticatorsTableName = defaultAuthenticatorsTableName;
    private readonly string _defaultRecoveryCodesTableName = defaultRecoveryCodesTableName;

    /// <summary>Connection string of the database that holds the authentication tables. Required.</summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>Database command timeout. Defaults to 30 seconds.</summary>
    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Database schema for authentication tables. Defaults to <see cref="HeadlessStorageDefaults.Schema"/> (<c>headless</c>).</summary>
    public string Schema { get; set; } = HeadlessStorageDefaults.Schema;

    /// <summary>Challenges table name (<c>authentication_challenges</c> on PostgreSQL, <c>AuthenticationChallenges</c> on SQL Server).</summary>
    public string ChallengesTableName { get; set; } = defaultChallengesTableName;

    /// <summary>Sessions table name (<c>authentication_sessions</c> on PostgreSQL, <c>AuthenticationSessions</c> on SQL Server).</summary>
    public string SessionsTableName { get; set; } = defaultSessionsTableName;

    /// <summary>TOTP authenticators table name (<c>authentication_authenticators</c> on PostgreSQL, <c>AuthenticationAuthenticators</c> on SQL Server).</summary>
    public string AuthenticatorsTableName { get; set; } = defaultAuthenticatorsTableName;

    /// <summary>MFA recovery codes table name (<c>authentication_recovery_codes</c> on PostgreSQL, <c>AuthenticationRecoveryCodes</c> on SQL Server).</summary>
    public string RecoveryCodesTableName { get; set; } = defaultRecoveryCodesTableName;

    internal int CommandTimeoutSeconds => (int)Math.Ceiling(CommandTimeout.TotalSeconds);

    internal string SchemaHistoryFeatureId() =>
        SchemaContribution.FeatureId(
            "Authentication",
            (ChallengesTableName, _defaultChallengesTableName),
            (SessionsTableName, _defaultSessionsTableName),
            (AuthenticatorsTableName, _defaultAuthenticatorsTableName),
            (RecoveryCodesTableName, _defaultRecoveryCodesTableName)
        );

    internal virtual bool HasExternalConnection => false;

    internal virtual DbConnection CreateConnection(ISqlDialect dialect) => dialect.CreateConnection(ConnectionString);
}

internal abstract class RelationalAuthenticationOptionsValidator<TOptions> : AbstractValidator<TOptions>
    where TOptions : RelationalAuthenticationOptions
{
    private const int _SchemaHistoryFeatureMaxLength = 200;

    protected RelationalAuthenticationOptionsValidator(StorageProvider provider, string displayName)
    {
        RuleFor(x => x.ConnectionString)
            .NotEmpty()
            .Must(static value => !string.IsNullOrWhiteSpace(value))
            .WithMessage($"A {displayName} connection string is required.")
            .When(static x => !x.HasExternalConnection);
        RuleFor(x => x.CommandTimeout).GreaterThan(TimeSpan.Zero).LessThanOrEqualTo(TimeSpan.FromHours(1));
        // Every provider measures derived constraint and index names against PostgreSQL's 63-byte limit, which is
        // stricter than SQL Server's 128-character limit, so a table name valid on one database stays valid on the other.
        RuleFor(x => x.Schema).IsValidIdentifierFor(provider);
        RuleFor(x => x.ChallengesTableName)
            .IsValidIdentifierFor(provider)
            .FitsDerivedPostgreSqlNames(
                ["PurposeTarget"],
                ["PurposeSubject"],
                ["ExpiresAt"],
                ["ConsumedAt"],
                ["RevokedAt"],
                ["ExpRet"]
            );
        RuleFor(x => x.SessionsTableName)
            .IsValidIdentifierFor(provider)
            .FitsDerivedPostgreSqlNames(
                ["SubjectId"],
                ["SubjectAccount"],
                ["Impersonator"],
                ["AbsoluteExpiresAt"],
                ["IdleExpiresAt"],
                ["RevokedAt"],
                ["IdleRet"],
                ["AbsRet"]
            );
        RuleFor(x => x.AuthenticatorsTableName).IsValidIdentifierFor(provider).FitsDerivedPostgreSqlNames();
        RuleFor(x => x.RecoveryCodesTableName)
            .IsValidIdentifierFor(provider)
            .Must(static tableName =>
                string.IsNullOrWhiteSpace(tableName)
                || Encoding.UTF8.GetByteCount($"fk_{tableName}_authenticator")
                    <= StorageIdentifier.PostgreSql.IdentifierMaxLength
            )
            .WithMessage(
                static (_, tableName) =>
                    $"Table name '{tableName}' is too long: PostgreSQL truncates identifiers longer than "
                    + $"{StorageIdentifier.PostgreSql.IdentifierMaxLength} bytes, and the name "
                    + $"'fk_{tableName}_authenticator' derived from it would exceed that."
            );
        RuleFor(x => x)
            .Must(static options =>
            {
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    options.ChallengesTableName,
                    options.SessionsTableName,
                    options.AuthenticatorsTableName,
                    options.RecoveryCodesTableName,
                };
                return names.Count == 4;
            })
            .WithMessage(
                "ChallengesTableName, SessionsTableName, AuthenticatorsTableName, and RecoveryCodesTableName must all be distinct."
            );
        // headless_schema_history stores SchemaContribution.FeatureId in a 200-character column on both PostgreSQL
        // (varchar(200)) and SQL Server (nvarchar(200)); reject combinations that would overflow it during provisioning.
        RuleFor(x => x)
            .Must(static options => options.SchemaHistoryFeatureId().Length <= _SchemaHistoryFeatureMaxLength)
            .WithMessage(
                $"The combined length of customized authentication table names exceeds the {_SchemaHistoryFeatureMaxLength}-character schema history feature identifier limit."
            );
    }
}
