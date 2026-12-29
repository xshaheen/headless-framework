// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.ConfigurationSchema;
using Headless.Sql;
using Npgsql;

namespace Headless.Sequences.PostgreSql;

/// <summary>Connection, command, and table options for the PostgreSQL sequence provider.</summary>
[ConfigurationSchema(SectionPath, ExclusionPaths = [nameof(DataSource)])]
public sealed class PostgreSqlSequencesOptions() : RelationalSequencesOptions(DefaultTableName)
{
    /// <summary>
    /// The canonical configuration section path for PostgreSQL sequence options (<c>Headless:Sequences:PostgreSql</c>).
    /// </summary>
    public const string SectionPath = "Headless:Sequences:PostgreSql";

    /// <summary>The table used when <see cref="RelationalSequencesOptions.TableName" /> is not set.</summary>
    public const string DefaultTableName = "sequences";

    /// <summary>
    /// Gets or sets a pre-configured <see cref="NpgsqlDataSource"/>. Takes precedence over
    /// <see cref="RelationalSequencesOptions.ConnectionString"/> when set. Use this to share a data source with
    /// connection pooling already configured. The provider does not own or dispose this instance.
    /// </summary>
    public NpgsqlDataSource? DataSource { get; set; }

    internal override bool HasExternalConnection => DataSource is not null;

    internal override DbConnection CreateConnection(ISqlDialect dialect) =>
        DataSource is not null ? DataSource.CreateConnection() : base.CreateConnection(dialect);
}

internal sealed class PostgreSqlSequencesOptionsValidator()
    : RelationalSequencesOptionsValidator<PostgreSqlSequencesOptions>(StorageProvider.PostgreSql, "PostgreSQL");
