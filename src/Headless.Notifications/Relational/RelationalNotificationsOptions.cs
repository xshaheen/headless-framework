// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using FluentValidation;
using Headless.Sql;

namespace Headless.Notifications;

/// <summary>Base options shared by relational notification ledger storage providers.</summary>
public abstract class RelationalNotificationsOptions
{
    /// <summary>Gets or sets the database connection string.</summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>Gets or sets the SQL command timeout in seconds. Defaults to 30.</summary>
    public int CommandTimeoutSeconds { get; set; } = 30;

    internal virtual bool HasExternalConnection => false;

    internal virtual DbConnection CreateConnection(ISqlDialect dialect) => dialect.CreateConnection(ConnectionString);
}

/// <summary>Base validator for relational notification storage options.</summary>
internal abstract class RelationalNotificationsOptionsValidator<TOptions> : AbstractValidator<TOptions>
    where TOptions : RelationalNotificationsOptions
{
    protected RelationalNotificationsOptionsValidator()
    {
        RuleFor(x => x.ConnectionString).NotEmpty().When(static x => !x.HasExternalConnection);
        RuleFor(x => x.CommandTimeoutSeconds).InclusiveBetween(1, 600);
    }
}
