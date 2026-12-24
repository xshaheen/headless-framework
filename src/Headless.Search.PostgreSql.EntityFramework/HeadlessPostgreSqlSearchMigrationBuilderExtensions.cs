// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Search.PostgreSql;
using Headless.Sql.PostgreSql;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Migrations.Operations.Builders;

namespace Microsoft.EntityFrameworkCore.Migrations;

/// <summary>Rebuilds stored normalized search keys in an EF Core migration on PostgreSQL.</summary>
[PublicAPI]
public static class HeadlessPostgreSqlSearchMigrationBuilderExtensions
{
    /// <summary>
    /// Rebuilds a stored search key with <paramref name="functionName" />:
    /// <c>ALTER TABLE … ALTER COLUMN … SET EXPRESSION AS (…)</c>. Use it in place of the drop-and-add EF Core scaffolds
    /// when a normalized search key's function changes.
    /// </summary>
    /// <param name="migrationBuilder">The migration builder.</param>
    /// <param name="table">The table holding the key.</param>
    /// <param name="column">The stored key column.</param>
    /// <param name="sourceColumn">The text column the key is built from.</param>
    /// <param name="functionName">The PostgreSQL normalization function name.</param>
    /// <param name="schema">The table's schema; <see langword="null" /> for the search path's default.</param>
    /// <param name="functionSchema">
    /// Optional schema holding <paramref name="functionName" />; <see langword="null" /> for an unqualified function call.
    /// </param>
    /// <returns>The operation builder.</returns>
    /// <remarks>
    /// Needs PostgreSQL 17 or later. PostgreSQL rewrites every row and rebuilds the table's indexes under an
    /// <c>ACCESS EXCLUSIVE</c> lock, so plan it like any table rewrite.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="migrationBuilder" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// A required name is <see langword="null" />, empty, or whitespace, or an optional schema is provided and blank.
    /// </exception>
    public static OperationBuilder<SqlOperation> SetNormalizedSearchKeyExpression(
        this MigrationBuilder migrationBuilder,
        string table,
        string column,
        string sourceColumn,
        string functionName,
        string? schema = null,
        string? functionSchema = null
    )
    {
        Argument.IsNotNull(migrationBuilder);
        Argument.IsNotNullOrWhiteSpace(table);
        Argument.IsNotNullOrWhiteSpace(column);
        Argument.IsNotNullOrWhiteSpace(sourceColumn);
        Argument.IsNotNullOrWhiteSpace(functionName);

        if (schema is not null)
        {
            Argument.IsNotNullOrWhiteSpace(schema);
        }

        if (functionSchema is not null)
        {
            Argument.IsNotNullOrWhiteSpace(functionSchema);
        }

        var dialect = PostgreSqlDialect.Instance;
        var qualifiedTable = schema is null ? dialect.Quote(table) : dialect.Qualify(schema, table);
        var expression = PostgreSqlSearchFunction.Call(functionSchema, functionName, sourceColumn);

        return migrationBuilder.Sql(
            $"ALTER TABLE {qualifiedTable} ALTER COLUMN {dialect.Quote(column)} SET EXPRESSION AS ({expression});"
        );
    }
}
