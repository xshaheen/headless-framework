// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using FluentValidation;
using Headless.ConfigurationSchema;
using Headless.Sql;
using Npgsql;

namespace Headless.Jobs.PostgreSql;

/// <summary>Connection and command options for the PostgreSQL Jobs provider.</summary>
/// <remarks>
/// Either <see cref="RelationalJobsOptions.ConnectionString" /> or <see cref="DataSource" /> must be provided;
/// <see cref="DataSource" /> takes precedence when both are set. The schema that holds the job tables is configured
/// through <see cref="JobsStorageOptions" />.
/// </remarks>
[ConfigurationSchema(SectionPath, ExclusionPaths = [nameof(DataSource)])]
public sealed class PostgreSqlJobsOptions : RelationalJobsOptions
{
    /// <summary>The canonical configuration section path for PostgreSQL Jobs options (<c>Headless:Jobs:PostgreSql</c>).</summary>
    public const string SectionPath = "Headless:Jobs:PostgreSql";

    /// <summary>
    /// Gets or sets a pre-configured <see cref="NpgsqlDataSource"/>. Takes precedence over
    /// <see cref="RelationalJobsOptions.ConnectionString"/> when set. Use this to share a data source with
    /// connection pooling already configured. The provider does not own or dispose this instance.
    /// </summary>
    public NpgsqlDataSource? DataSource { get; set; }

    internal override bool HasExternalConnection => DataSource is not null;

    internal override DbConnection CreateConnection(ISqlDialect dialect) =>
        DataSource is not null ? DataSource.CreateConnection() : base.CreateConnection(dialect);
}

internal sealed class PostgreSqlJobsOptionsValidator()
    : RelationalJobsOptionsValidator<PostgreSqlJobsOptions>("PostgreSQL");

/// <summary>Checks the Jobs schema name against PostgreSQL's identifier rules.</summary>
internal sealed class PostgreSqlJobsStorageOptionsValidator : AbstractValidator<JobsStorageOptions>
{
    public PostgreSqlJobsStorageOptionsValidator()
    {
        RuleFor(x => x.Schema).IsValidIdentifierFor(StorageProvider.PostgreSql);
    }
}
