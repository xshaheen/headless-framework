// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.ConfigurationSchema;
using Headless.Sql;
using Npgsql;

namespace Headless.AuditLog.PostgreSql;

/// <summary>Connection and command options for the PostgreSql audit-log storage provider.</summary>
[ConfigurationSchema(SectionPath, ExclusionPaths = [nameof(DataSource)])]
public sealed class PostgreSqlAuditLogOptions : RelationalAuditLogOptions
{
    /// <summary>The canonical configuration section path for PostgreSQL audit-log storage options (<c>Headless:AuditLog:Storage:PostgreSql</c>).</summary>
    public const string SectionPath = "Headless:AuditLog:Storage:PostgreSql";

    /// <summary>
    /// Gets or sets a pre-configured <see cref="NpgsqlDataSource"/>. Takes precedence over
    /// <see cref="RelationalAuditLogOptions.ConnectionString"/> when set. Use this to share a data source with
    /// connection pooling already configured. The provider does not own or dispose this instance.
    /// </summary>
    public NpgsqlDataSource? DataSource { get; set; }

    internal override bool HasExternalConnection => DataSource is not null;

    internal override DbConnection CreateConnection(ISqlDialect dialect) =>
        DataSource is not null ? DataSource.CreateConnection() : base.CreateConnection(dialect);
}

internal sealed class PostgreSqlAuditLogOptionsValidator
    : RelationalAuditLogOptionsValidator<PostgreSqlAuditLogOptions>;
