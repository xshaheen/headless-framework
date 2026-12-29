// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using FluentValidation;
using Headless.ConfigurationSchema;
using Headless.Sql;
using Npgsql;

namespace Headless.Fencing.PostgreSql;

/// <summary>Connection and command options for the PostgreSQL fencing provider.</summary>
/// <remarks>
/// Either <see cref="RelationalFencingOptions.ConnectionString" /> or <see cref="DataSource" /> must be provided;
/// <see cref="DataSource" /> takes precedence when both are set. The schema that holds the lease table is shared by
/// every fencing provider and configured through <see cref="FencingStorageOptions" />.
/// </remarks>
[ConfigurationSchema(SectionPath, ExclusionPaths = [nameof(DataSource)])]
public sealed class PostgreSqlFencingOptions : RelationalFencingOptions
{
    /// <summary>
    /// The canonical configuration section path for PostgreSQL fencing options (<c>Headless:Fencing:PostgreSql</c>).
    /// </summary>
    public const string SectionPath = "Headless:Fencing:PostgreSql";

    /// <summary>
    /// Gets or sets a pre-configured <see cref="NpgsqlDataSource"/>. Takes precedence over
    /// <see cref="RelationalFencingOptions.ConnectionString"/> when set. Use this to share a data source with
    /// connection pooling already configured. The provider does not own or dispose this instance.
    /// </summary>
    public NpgsqlDataSource? DataSource { get; set; }

    internal override bool HasExternalConnection => DataSource is not null;

    internal override DbConnection CreateConnection(ISqlDialect dialect) =>
        DataSource is not null ? DataSource.CreateConnection() : base.CreateConnection(dialect);
}

internal sealed class PostgreSqlFencingOptionsValidator()
    : RelationalFencingOptionsValidator<PostgreSqlFencingOptions>("PostgreSQL");

/// <summary>Checks the shared fencing schema name against PostgreSQL's identifier rules.</summary>
internal sealed class PostgreSqlFencingStorageOptionsValidator : AbstractValidator<FencingStorageOptions>
{
    public PostgreSqlFencingStorageOptionsValidator()
    {
        RuleFor(x => x.Schema).IsValidIdentifierFor(StorageProvider.PostgreSql);
    }
}
