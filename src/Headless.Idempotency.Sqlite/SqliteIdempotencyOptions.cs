// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Idempotency.Sqlite;

/// <summary>Connection and command options for the SQLite idempotency provider.</summary>
/// <remarks>
/// <see cref="RelationalIdempotencyOptions.ConnectionString" /> is the SQLite connection string of the database that
/// holds the records. The schema that holds the record table is shared by every idempotency provider and configured
/// through <see cref="IdempotencyStorageOptions" />.
/// </remarks>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class SqliteIdempotencyOptions : RelationalIdempotencyOptions
{
    /// <summary>
    /// The canonical configuration section path for SQLite idempotency options (<c>Headless:Idempotency:Sqlite</c>).
    /// </summary>
    public const string SectionPath = "Headless:Idempotency:Sqlite";
}

internal sealed class SqliteIdempotencyOptionsValidator()
    : RelationalIdempotencyOptionsValidator<SqliteIdempotencyOptions>("SQLite");

/// <summary>
/// Checks the shared idempotency schema name against PostgreSQL's identifier rules: SQLite accepts any quoted name,
/// and the dialect's snake_case convention is PostgreSQL's.
/// </summary>
internal sealed class SqliteIdempotencyStorageOptionsValidator : AbstractValidator<IdempotencyStorageOptions>
{
    public SqliteIdempotencyStorageOptionsValidator()
    {
        RuleFor(x => x.Schema).IsValidIdentifierFor(StorageProvider.PostgreSql);
    }
}
