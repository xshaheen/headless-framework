// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Headless.Tabular.Imports.PostgreSql;

/// <summary>Connection and command options for the PostgreSQL tabular import ledger provider.</summary>
[PublicAPI]
public sealed class PostgreSqlTabularOptions : RelationalTabularOptions;

internal sealed class PostgreSqlTabularOptionsValidator()
    : RelationalTabularOptionsValidator<PostgreSqlTabularOptions>("PostgreSQL");

internal sealed class PostgreSqlTabularStorageOptionsValidator : AbstractValidator<TabularStorageOptions>
{
    public PostgreSqlTabularStorageOptionsValidator()
    {
        RuleFor(x => x.Schema).IsValidIdentifierFor(StorageProvider.PostgreSql);
    }
}
