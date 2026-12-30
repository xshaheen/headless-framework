// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Jobs.SqlServer;

/// <summary>Connection and command options for the SQL Server Jobs provider.</summary>
/// <remarks>
/// <see cref="RelationalJobsOptions.ConnectionString" /> is the SqlClient connection string of the database that holds
/// the jobs. The schema that holds the job tables is configured through <see cref="JobsStorageOptions" />.
/// </remarks>
[ConfigurationSchema(SectionPath)]
public sealed class SqlServerJobsOptions : RelationalJobsOptions
{
    /// <summary>The canonical configuration section path for SQL Server Jobs options (<c>Headless:Jobs:SqlServer</c>).</summary>
    public const string SectionPath = "Headless:Jobs:SqlServer";
}

internal sealed class SqlServerJobsOptionsValidator()
    : RelationalJobsOptionsValidator<SqlServerJobsOptions>("SQL Server");

/// <summary>Checks the Jobs schema name against SQL Server's identifier rules.</summary>
internal sealed class SqlServerJobsStorageOptionsValidator : AbstractValidator<JobsStorageOptions>
{
    public SqlServerJobsStorageOptionsValidator()
    {
        RuleFor(x => x.Schema).IsValidIdentifierFor(StorageProvider.SqlServer);
    }
}
