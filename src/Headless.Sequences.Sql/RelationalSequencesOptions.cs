// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using FluentValidation;
using Headless.Hosting;
using Headless.Sql;

namespace Headless.Sequences;

/// <summary>Configures common relational database settings for sequence providers.</summary>
/// <param name="defaultTableName">The default table name for the specific database dialect.</param>
public abstract class RelationalSequencesOptions(string defaultTableName)
{
    /// <summary>
    /// Gets or sets the database connection string. Fast-mode operations open dedicated connections with it,
    /// and a gap-free allocation is accepted only on a unit whose connection reaches the same database. Required.
    /// </summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>Gets or sets the database command timeout. The default is 30 seconds.</summary>
    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets the schema that holds the counter table. The default is
    /// <see cref="HeadlessStorageDefaults.Schema" /> (<c>headless</c>), the schema every Headless feature shares.
    /// </summary>
    public string Schema { get; set; } = HeadlessStorageDefaults.Schema;

    /// <summary>
    /// Gets or sets the name of the counter table. The default is <c>sequences</c> on PostgreSQL and SQLite,
    /// <c>Sequences</c> on SQL Server.
    /// </summary>
    public string TableName { get; set; } = defaultTableName;

    internal int CommandTimeoutSeconds => (int)Math.Ceiling(CommandTimeout.TotalSeconds);

    internal virtual bool HasExternalConnection => false;

    internal virtual DbConnection CreateConnection(ISqlDialect dialect) => dialect.CreateConnection(ConnectionString);
}

internal abstract class RelationalSequencesOptionsValidator<TOptions> : AbstractValidator<TOptions>
    where TOptions : RelationalSequencesOptions
{
    protected RelationalSequencesOptionsValidator(StorageProvider provider, string displayName)
    {
        RuleFor(x => x.ConnectionString)
            .NotEmpty()
            .Must(static value => !string.IsNullOrWhiteSpace(value))
            .WithMessage($"A {displayName} connection string is required.")
            .When(static x => !x.HasExternalConnection);
        RuleFor(x => x.CommandTimeout).GreaterThan(TimeSpan.Zero).LessThanOrEqualTo(TimeSpan.FromHours(1));
        // Every provider measures derived names against PostgreSQL's limit, so a table name valid on one database
        // stays valid on the others.
        RuleFor(x => x.Schema).IsValidIdentifierFor(provider);
        RuleFor(x => x.TableName).IsValidIdentifierFor(provider).FitsDerivedPostgreSqlNames();
    }
}
