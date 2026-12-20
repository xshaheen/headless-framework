// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Hosting;

namespace Headless.Authentication;

#pragma warning disable MA0048 // Validator lives alongside its options class by repository convention.

/// <summary>Configures common relational database settings for authentication challenge and session stores.</summary>
[PublicAPI]
public abstract class RelationalAuthenticationOptions(
    string defaultChallengesTableName,
    string defaultSessionsTableName
)
{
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

    internal int CommandTimeoutSeconds => (int)Math.Ceiling(CommandTimeout.TotalSeconds);
}

internal abstract class RelationalAuthenticationOptionsValidator<TOptions> : AbstractValidator<TOptions>
    where TOptions : RelationalAuthenticationOptions
{
    protected RelationalAuthenticationOptionsValidator(StorageProvider provider, string displayName)
    {
        RuleFor(x => x.ConnectionString)
            .NotEmpty()
            .Must(static value => !string.IsNullOrWhiteSpace(value))
            .WithMessage($"A {displayName} connection string is required.");
        RuleFor(x => x.CommandTimeout).GreaterThan(TimeSpan.Zero).LessThanOrEqualTo(TimeSpan.FromHours(1));
        RuleFor(x => x.Schema).IsValidIdentifierFor(provider);
        RuleFor(x => x.ChallengesTableName).IsValidIdentifierFor(provider);
        RuleFor(x => x.SessionsTableName).IsValidIdentifierFor(provider);
        RuleFor(x => x.SessionsTableName)
            .Must(
                (options, name) => !string.Equals(name, options.ChallengesTableName, StringComparison.OrdinalIgnoreCase)
            )
            .WithMessage("The sessions table must differ from the challenges table.");
    }
}
