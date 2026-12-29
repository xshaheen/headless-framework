// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.ConfigurationSchema;
using Headless.Sql;
using Npgsql;

namespace Headless.Settings.PostgreSql;

/// <summary>Options for the PostgreSQL settings storage provider.</summary>
[ConfigurationSchema(SectionPath, ExclusionPaths = [nameof(DataSource)])]
public sealed class PostgreSqlSettingsOptions : RelationalSettingsOptions
{
    /// <summary>The canonical configuration section path for PostgreSQL settings storage options (<c>Headless:Settings:Storage:PostgreSql</c>).</summary>
    public const string SectionPath = "Headless:Settings:Storage:PostgreSql";

    /// <summary>
    /// Gets or sets a pre-configured <see cref="NpgsqlDataSource"/>. Takes precedence over
    /// <see cref="RelationalSettingsOptions.ConnectionString"/> when set. Use this to share a data source with
    /// connection pooling already configured. The provider does not own or dispose this instance.
    /// </summary>
    public NpgsqlDataSource? DataSource { get; set; }

    internal override bool HasExternalConnection => DataSource is not null;

    internal override DbConnection CreateConnection(ISqlDialect dialect) =>
        DataSource is not null ? DataSource.CreateConnection() : base.CreateConnection(dialect);
}

internal sealed class PostgreSqlSettingsOptionsValidator
    : RelationalSettingsOptionsValidator<PostgreSqlSettingsOptions>;
