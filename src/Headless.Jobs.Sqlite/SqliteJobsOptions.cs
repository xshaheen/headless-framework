// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Jobs.Sqlite;

/// <summary>Connection and command options for the SQLite Jobs provider.</summary>
/// <remarks>
/// <see cref="RelationalJobsOptions.ConnectionString" /> is the SQLite connection string of the database that holds
/// the jobs. The schema that holds the job tables is configured through <see cref="JobsStorageOptions" />.
/// SQLite has no schemas, so the schema name is a prefix of each table name.
/// </remarks>
[ConfigurationSchema(SectionPath)]
public sealed class SqliteJobsOptions : RelationalJobsOptions
{
    /// <summary>The canonical configuration section path for SQLite Jobs options (<c>Headless:Jobs:Sqlite</c>).</summary>
    public const string SectionPath = "Headless:Jobs:Sqlite";
}

internal sealed class SqliteJobsOptionsValidator() : RelationalJobsOptionsValidator<SqliteJobsOptions>("SQLite");

/// <summary>
/// Checks the Jobs schema name against PostgreSQL's identifier rules: SQLite accepts any quoted name, and the
/// dialect's snake_case convention is PostgreSQL's.
/// </summary>
internal sealed class SqliteJobsStorageOptionsValidator : AbstractValidator<JobsStorageOptions>
{
    public SqliteJobsStorageOptionsValidator()
    {
        RuleFor(x => x.Schema).IsValidIdentifierFor(StorageProvider.PostgreSql);
    }
}
