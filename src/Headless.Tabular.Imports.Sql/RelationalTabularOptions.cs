// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Headless.Tabular;

/// <summary>Connection and command options shared by every relational tabular import provider.</summary>
[PublicAPI]
public abstract class RelationalTabularOptions
{
    /// <summary>
    /// Gets or sets the database connection string that holds the tabular import runs table. Enlisted chunk checkpoints
    /// require a unit of work whose connection reaches the same database, so name the database explicitly. Required.
    /// </summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>Gets or sets the timeout of every SQL command this provider runs. Default: 30 seconds.</summary>
    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromSeconds(30);

    internal int CommandTimeoutSeconds => (int)Math.Ceiling(CommandTimeout.TotalSeconds);
}

internal abstract class RelationalTabularOptionsValidator<TOptions> : AbstractValidator<TOptions>
    where TOptions : RelationalTabularOptions
{
    protected RelationalTabularOptionsValidator(string engine)
    {
        RuleFor(x => x.ConnectionString)
            .NotEmpty()
            .Must(static value => !string.IsNullOrWhiteSpace(value))
            .WithMessage($"A {engine} connection string is required.");
        RuleFor(x => x.CommandTimeout).GreaterThan(TimeSpan.Zero).LessThanOrEqualTo(TimeSpan.FromHours(1));
    }
}
