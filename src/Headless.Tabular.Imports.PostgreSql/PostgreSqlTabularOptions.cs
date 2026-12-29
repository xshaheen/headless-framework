// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using FluentValidation;
using Headless.Sql;
using Npgsql;

namespace Headless.Tabular.Imports.PostgreSql;

/// <summary>Connection and command options for the PostgreSQL tabular import ledger provider.</summary>
public sealed class PostgreSqlTabularOptions : RelationalTabularOptions
{
    /// <summary>
    /// Gets or sets a pre-configured <see cref="NpgsqlDataSource"/>. Takes precedence over
    /// <see cref="RelationalTabularOptions.ConnectionString"/> when set. Use this to share a data source with
    /// connection pooling already configured. The provider does not own or dispose this instance.
    /// </summary>
    public NpgsqlDataSource? DataSource { get; set; }

    internal override bool HasExternalConnection => DataSource is not null;

    internal override DbConnection CreateConnection(ISqlDialect dialect) =>
        DataSource is not null ? DataSource.CreateConnection() : base.CreateConnection(dialect);
}

internal sealed class PostgreSqlTabularOptionsValidator()
    : RelationalTabularOptionsValidator<PostgreSqlTabularOptions>("PostgreSQL");

internal sealed class PostgreSqlTabularStorageOptionsValidator : AbstractValidator<TabularStorageOptions>
{
    public PostgreSqlTabularStorageOptionsValidator()
    {
        RuleFor(x => x.Schema).IsValidIdentifierFor(StorageProvider.PostgreSql);
    }
}
