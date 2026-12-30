// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using FluentValidation;
using Headless.Sql;

namespace Headless.Jobs;

/// <summary>The settings every raw-SQL Jobs provider shares.</summary>
public abstract class RelationalJobsOptions
{
    /// <summary>Gets or sets the connection string of the database that holds the job tables.</summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>Gets or sets the timeout of each store command. The default is 30 seconds.</summary>
    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromSeconds(30);

    // ADO.NET counts a command timeout in whole seconds, and zero means no limit, so a part of a second rounds up.
    internal int CommandTimeoutSeconds => (int)Math.Ceiling(CommandTimeout.TotalSeconds);

    // True when a provider supplies connections without a connection string, such as a data source the host built.
    internal virtual bool HasExternalConnection => false;

    internal virtual DbConnection CreateConnection(ISqlDialect dialect) => dialect.CreateConnection(ConnectionString);
}

internal abstract class RelationalJobsOptionsValidator<TOptions> : AbstractValidator<TOptions>
    where TOptions : RelationalJobsOptions
{
    protected RelationalJobsOptionsValidator(string engine)
    {
        RuleFor(x => x.ConnectionString)
            .NotEmpty()
            .WithMessage($"A {engine} connection string is required.")
            .When(x => !x.HasExternalConnection);

        RuleFor(x => x.CommandTimeout).GreaterThan(TimeSpan.Zero).LessThanOrEqualTo(TimeSpan.FromHours(1));
    }
}
