// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Coordination.SqlServer;

/// <summary>Connection and command options for the SQL Server coordination backing store.</summary>
/// <remarks>
/// <see cref="RelationalCoordinationOptions.ConnectionString" /> is required. The schema that holds the membership
/// tables is configured through <see cref="CoordinationStorageOptions" />.
/// </remarks>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class SqlServerCoordinationOptions : RelationalCoordinationOptions
{
    /// <summary>
    /// The canonical configuration section path for SQL Server coordination options
    /// (<c>Headless:Coordination:SqlServer</c>).
    /// </summary>
    public const string SectionPath = "Headless:Coordination:SqlServer";
}

internal sealed class SqlServerCoordinationOptionsValidator
    : RelationalCoordinationOptionsValidator<SqlServerCoordinationOptions>
{
    public SqlServerCoordinationOptionsValidator()
    {
        RuleFor(x => x.ConnectionString)
            .NotEmpty()
            .Must(static value => !string.IsNullOrWhiteSpace(value))
            .WithMessage("A SQL Server connection string is required.");
    }
}

/// <summary>Checks the shared coordination schema name against SQL Server's identifier rules.</summary>
internal sealed class SqlServerCoordinationStorageOptionsValidator : AbstractValidator<CoordinationStorageOptions>
{
    public SqlServerCoordinationStorageOptionsValidator()
    {
        RuleFor(x => x.Schema).IsValidIdentifierFor(StorageProvider.SqlServer);
    }
}
