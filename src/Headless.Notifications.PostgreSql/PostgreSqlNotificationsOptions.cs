// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using FluentValidation;
using Headless.Sql;
using Npgsql;

namespace Headless.Notifications.PostgreSql;

/// <summary>Connection and command options for the PostgreSQL notification ledger provider.</summary>
public sealed class PostgreSqlNotificationsOptions : RelationalNotificationsOptions
{
    /// <summary>
    /// Gets or sets a pre-configured <see cref="NpgsqlDataSource"/>. Takes precedence over
    /// <see cref="RelationalNotificationsOptions.ConnectionString"/> when set. Use this to share a data source with
    /// connection pooling already configured. The provider does not own or dispose this instance.
    /// </summary>
    public NpgsqlDataSource? DataSource { get; set; }

    internal override bool HasExternalConnection => DataSource is not null;

    internal override DbConnection CreateConnection(ISqlDialect dialect) =>
        DataSource is not null ? DataSource.CreateConnection() : base.CreateConnection(dialect);
}

internal sealed class PostgreSqlNotificationsOptionsValidator
    : RelationalNotificationsOptionsValidator<PostgreSqlNotificationsOptions>;

internal sealed class PostgreSqlNotificationsStorageOptionsValidator : AbstractValidator<NotificationsStorageOptions>
{
    public PostgreSqlNotificationsStorageOptionsValidator()
    {
        RuleFor(x => x.Schema).IsValidIdentifierFor(StorageProvider.PostgreSql);
    }
}
