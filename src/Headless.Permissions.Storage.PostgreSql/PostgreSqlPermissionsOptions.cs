// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.ConfigurationSchema;
using Headless.Sql;
using Npgsql;

namespace Headless.Permissions.PostgreSql;

/// <summary>Connection and command options for the PostgreSQL permissions storage provider.</summary>
[ConfigurationSchema(SectionPath, ExclusionPaths = [nameof(DataSource)])]
public sealed class PostgreSqlPermissionsOptions : RelationalPermissionsOptions
{
    /// <summary>The canonical configuration section path for PostgreSQL permissions storage options (<c>Headless:Permissions:Storage:PostgreSql</c>).</summary>
    public const string SectionPath = "Headless:Permissions:Storage:PostgreSql";

    /// <summary>
    /// Gets or sets a pre-configured <see cref="NpgsqlDataSource"/>. Takes precedence over
    /// <see cref="RelationalPermissionsOptions.ConnectionString"/> when set. Use this to share a data source with
    /// connection pooling already configured. The provider does not own or dispose this instance.
    /// </summary>
    public NpgsqlDataSource? DataSource { get; set; }

    internal override bool HasExternalConnection => DataSource is not null;

    internal override DbConnection CreateConnection(ISqlDialect dialect) =>
        DataSource is not null ? DataSource.CreateConnection() : base.CreateConnection(dialect);
}

internal sealed class PostgreSqlPermissionsOptionsValidator
    : RelationalPermissionsOptionsValidator<PostgreSqlPermissionsOptions>;
