// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.ConfigurationSchema;
using Headless.Sql;
using Npgsql;

namespace Headless.Features.PostgreSql;

/// <summary>Connection and command options for the PostgreSQL features storage provider.</summary>
[ConfigurationSchema(SectionPath, ExclusionPaths = [nameof(DataSource)])]
public sealed class PostgreSqlFeaturesOptions : RelationalFeaturesOptions
{
    /// <summary>The canonical configuration section path for PostgreSQL features storage options (<c>Headless:Features:Storage:PostgreSql</c>).</summary>
    public const string SectionPath = "Headless:Features:Storage:PostgreSql";

    /// <summary>
    /// Gets or sets a pre-configured <see cref="NpgsqlDataSource"/>. Takes precedence over
    /// <see cref="RelationalFeaturesOptions.ConnectionString"/> when set. Use this to share a data source with
    /// connection pooling already configured. The provider does not own or dispose this instance.
    /// </summary>
    public NpgsqlDataSource? DataSource { get; set; }

    internal override bool HasExternalConnection => DataSource is not null;

    internal override DbConnection CreateConnection(ISqlDialect dialect) =>
        DataSource is not null ? DataSource.CreateConnection() : base.CreateConnection(dialect);
}

internal sealed class PostgreSqlFeaturesOptionsValidator
    : RelationalFeaturesOptionsValidator<PostgreSqlFeaturesOptions>;
