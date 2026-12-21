// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Headless.Tabular.Imports.SqlServer;

/// <summary>Connection and command options for the SQL Server tabular import ledger provider.</summary>
[PublicAPI]
public sealed class SqlServerTabularOptions : RelationalTabularOptions;

internal sealed class SqlServerTabularOptionsValidator()
    : RelationalTabularOptionsValidator<SqlServerTabularOptions>("SQL Server");

internal sealed class SqlServerTabularStorageOptionsValidator : AbstractValidator<TabularStorageOptions>
{
    public SqlServerTabularStorageOptionsValidator()
    {
        RuleFor(x => x.Schema).IsValidIdentifierFor(StorageProvider.SqlServer);
    }
}
