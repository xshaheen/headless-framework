// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Idempotency.SqlServer;

/// <summary>Connection and command options for the SQL Server idempotency provider.</summary>
/// <remarks>
/// <see cref="RelationalIdempotencyOptions.ConnectionString" /> is the SqlClient connection string of the database
/// that holds the records; name the database explicitly (<c>Initial Catalog</c>). The schema that holds the record
/// table is shared by every idempotency provider and configured through <see cref="IdempotencyStorageOptions" />.
/// </remarks>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class SqlServerIdempotencyOptions : RelationalIdempotencyOptions
{
    /// <summary>
    /// The canonical configuration section path for SQL Server idempotency options
    /// (<c>Headless:Idempotency:SqlServer</c>).
    /// </summary>
    public const string SectionPath = "Headless:Idempotency:SqlServer";
}

internal sealed class SqlServerIdempotencyOptionsValidator()
    : RelationalIdempotencyOptionsValidator<SqlServerIdempotencyOptions>("SQL Server");

/// <summary>Checks the shared idempotency schema name against SQL Server's identifier rules.</summary>
internal sealed class SqlServerIdempotencyStorageOptionsValidator : AbstractValidator<IdempotencyStorageOptions>
{
    public SqlServerIdempotencyStorageOptionsValidator()
    {
        RuleFor(x => x.Schema).IsValidIdentifierFor(StorageProvider.SqlServer);
    }
}
