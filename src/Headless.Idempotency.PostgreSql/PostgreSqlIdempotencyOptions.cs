// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using FluentValidation;
using Headless.ConfigurationSchema;
using Headless.Sql;
using Npgsql;

namespace Headless.Idempotency.PostgreSql;

/// <summary>Connection and command options for the PostgreSQL idempotency provider.</summary>
/// <remarks>
/// Either <see cref="RelationalIdempotencyOptions.ConnectionString" /> or <see cref="DataSource" /> must be provided;
/// <see cref="DataSource" /> takes precedence when both are set. The schema that holds the record table is shared by
/// every idempotency provider and configured through <see cref="IdempotencyStorageOptions" />.
/// </remarks>
[ConfigurationSchema(SectionPath, ExclusionPaths = [nameof(DataSource)])]
public sealed class PostgreSqlIdempotencyOptions : RelationalIdempotencyOptions
{
    /// <summary>
    /// The canonical configuration section path for PostgreSQL idempotency options
    /// (<c>Headless:Idempotency:PostgreSql</c>).
    /// </summary>
    public const string SectionPath = "Headless:Idempotency:PostgreSql";

    /// <summary>
    /// Gets or sets a pre-configured <see cref="NpgsqlDataSource"/>. Takes precedence over
    /// <see cref="RelationalIdempotencyOptions.ConnectionString"/> when set. Use this to share a data source with
    /// connection pooling already configured. The provider does not own or dispose this instance.
    /// </summary>
    public NpgsqlDataSource? DataSource { get; set; }

    internal override bool HasExternalConnection => DataSource is not null;

    internal override DbConnection CreateConnection(ISqlDialect dialect) =>
        DataSource is not null ? DataSource.CreateConnection() : base.CreateConnection(dialect);
}

internal sealed class PostgreSqlIdempotencyOptionsValidator()
    : RelationalIdempotencyOptionsValidator<PostgreSqlIdempotencyOptions>("PostgreSQL");

/// <summary>Checks the shared idempotency schema name against PostgreSQL's identifier rules.</summary>
internal sealed class PostgreSqlIdempotencyStorageOptionsValidator : AbstractValidator<IdempotencyStorageOptions>
{
    public PostgreSqlIdempotencyStorageOptionsValidator()
    {
        RuleFor(x => x.Schema).IsValidIdentifierFor(StorageProvider.PostgreSql);
    }
}
