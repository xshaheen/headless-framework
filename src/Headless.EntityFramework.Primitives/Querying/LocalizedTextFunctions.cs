// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using System.Reflection;
using Headless.Checks;
using Headless.Primitives;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

namespace Headless.EntityFramework;

/// <summary>
/// EF Core query functions and expression builders for <see cref="LocalizedText"/> columns.
/// </summary>
/// <remarks>
/// <para>
/// <c>HeadlessDbContext</c> registers the provider translation automatically. Plain <c>DbContext</c>
/// models opt in by calling <c>modelBuilder.HasHeadlessLocalizedText(Database.ProviderName)</c>.
/// </para>
/// <para>
/// On SQL Server, <c>JSON_VALUE</c> returns <c>nvarchar(4000)</c> and evaluates to <see langword="null"/> for a single
/// translation longer than 4,000 characters. PostgreSQL (<c>jsonb_extract_path_text</c>) and SQLite
/// (<c>json_extract</c>) have no 4,000-character ceiling.
/// </para>
/// </remarks>
[PublicAPI]
public static class LocalizedTextFunctions
{
    internal static readonly MethodInfo ValueMethod = typeof(LocalizedTextFunctions).GetMethod(
        nameof(Value),
        BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly,
        [typeof(LocalizedText), typeof(string)]
    )!;

    /// <summary>
    /// Extracts the exact translation for <paramref name="culture"/> from a <see cref="LocalizedText"/> column inside
    /// an EF Core query. Translates to <c>jsonb_extract_path_text</c> on PostgreSQL, <c>JSON_VALUE</c> on SQL Server,
    /// and <c>json_extract</c> on SQLite.
    /// </summary>
    /// <param name="text">The entity's <see cref="LocalizedText"/> column expression.</param>
    /// <param name="culture">The canonical BCP-47 culture key (for example <c>"ar-EG"</c> or <c>"en"</c>).</param>
    /// <returns>The stored translation for <paramref name="culture"/>, or <see langword="null"/> when absent.</returns>
    /// <exception cref="InvalidOperationException">
    /// Always thrown when called outside an EF Core query; use <see cref="LocalizedText.Pick(string, string?, bool)"/>
    /// or <see cref="LocalizedText.TryGetValue(string, out string)"/> in memory.
    /// </exception>
    public static string? Value(LocalizedText? text, string culture)
    {
        _ = text;
        _ = culture;

        throw new InvalidOperationException(
            $"{nameof(LocalizedTextFunctions)}.{nameof(Value)} runs only inside an EF Core query whose model calls "
                + "HasHeadlessLocalizedText (registered automatically by HeadlessDbContext). Use LocalizedText.Pick in memory."
        );
    }

    /// <summary>
    /// Builds a LINQ projection expression that resolves a translation from <paramref name="selector"/> using the
    /// explicit fallback chain of <paramref name="culture"/> (walking <see cref="CultureInfo.Parent"/>) followed by
    /// <paramref name="defaultCulture"/>, translated to SQL <c>COALESCE</c> over <see cref="Value"/>.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="selector">The entity's <see cref="LocalizedText"/> property selector.</param>
    /// <param name="culture">The explicit target culture tag.</param>
    /// <param name="defaultCulture">Optional fallback culture tag.</param>
    /// <returns>An expression suitable for <c>Select</c>, <c>Where</c>, or <c>OrderBy</c> in EF Core queries.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="selector"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="culture"/> is blank or malformed, or <paramref name="defaultCulture"/> is provided and malformed.
    /// </exception>
    [Pure]
    public static Expression<Func<TEntity, string?>> PickExpression<TEntity>(
        Expression<Func<TEntity, LocalizedText?>> selector,
        string culture,
        string? defaultCulture = null
    )
    {
        Argument.IsNotNull(selector);

        var chain = LocalizedText.GetFallbackChain(culture, defaultCulture);

        return _BuildCoalesceExpression(selector, chain);
    }

    /// <summary>
    /// Builds a LINQ projection expression that resolves a translation from <paramref name="selector"/> using the
    /// explicit fallback chain of <paramref name="culture"/> followed by <paramref name="defaultCulture"/>.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="selector">The entity's <see cref="LocalizedText"/> property selector.</param>
    /// <param name="culture">The explicit target culture.</param>
    /// <param name="defaultCulture">Optional fallback culture.</param>
    /// <returns>An expression suitable for <c>Select</c>, <c>Where</c>, or <c>OrderBy</c> in EF Core queries.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="selector"/> or <paramref name="culture"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="culture"/> or <paramref name="defaultCulture"/> is <see cref="CultureInfo.InvariantCulture"/>.</exception>
    [Pure]
    public static Expression<Func<TEntity, string?>> PickExpression<TEntity>(
        Expression<Func<TEntity, LocalizedText?>> selector,
        CultureInfo culture,
        CultureInfo? defaultCulture = null
    )
    {
        Argument.IsNotNull(selector);

        var chain = LocalizedText.GetFallbackChain(culture, defaultCulture);

        return _BuildCoalesceExpression(selector, chain);
    }

    internal static Microsoft.EntityFrameworkCore.Storage.RelationalTypeMapping CreateParameterTypeMapping(
        string storeType
    )
    {
        var baseMapping = string.Equals(storeType, "nvarchar(max)", StringComparison.OrdinalIgnoreCase)
            ? _SqlServerTextMapping
            : new Microsoft.EntityFrameworkCore.Storage.StringTypeMapping(
                storeType,
                dbType: System.Data.DbType.String,
                unicode: true
            );

        return (Microsoft.EntityFrameworkCore.Storage.RelationalTypeMapping)
            baseMapping.WithComposedConverter(new LocalizedTextValueConverter());
    }

    private static readonly Microsoft.EntityFrameworkCore.Storage.RelationalTypeMapping _PostgreSqlTextMapping =
        new Microsoft.EntityFrameworkCore.Storage.StringTypeMapping(
            "text",
            dbType: System.Data.DbType.String,
            unicode: true
        );

    private static readonly Microsoft.EntityFrameworkCore.Storage.RelationalTypeMapping _SqlServerTextMapping =
        new SqlServerUnicodeStringTypeMapping();

    private static readonly Microsoft.EntityFrameworkCore.Storage.RelationalTypeMapping _SqliteTextMapping =
        new Microsoft.EntityFrameworkCore.Storage.StringTypeMapping(
            "TEXT",
            dbType: System.Data.DbType.String,
            unicode: true
        );

    internal static SqlExpression TranslatePostgreSql(IReadOnlyList<SqlExpression> arguments)
    {
        var textExpr = arguments[0];
        var cultureExpr = _NormalizeConstantCulture(arguments[1]);

        return new SqlFunctionExpression(
            "jsonb_extract_path_text",
            [textExpr, cultureExpr],
            nullable: true,
            argumentsPropagateNullability: [false, false],
            typeof(string),
            _PostgreSqlTextMapping
        );
    }

    internal static SqlExpression TranslateSqlServer(IReadOnlyList<SqlExpression> arguments)
    {
        var textExpr = arguments[0];
        var cultureExpr = _NormalizeConstantCulture(arguments[1]);
        var pathExpr = _BuildJsonPathExpression(cultureExpr, replaceFunctionName: "REPLACE", _SqlServerTextMapping);

        return new SqlFunctionExpression(
            "JSON_VALUE",
            [textExpr, pathExpr],
            nullable: true,
            argumentsPropagateNullability: [false, false],
            typeof(string),
            _SqlServerTextMapping
        );
    }

    internal static SqlExpression TranslateSqlite(IReadOnlyList<SqlExpression> arguments)
    {
        var textExpr = arguments[0];
        var cultureExpr = _NormalizeConstantCulture(arguments[1]);
        var pathExpr = _BuildJsonPathExpression(cultureExpr, replaceFunctionName: "replace", _SqliteTextMapping);

        return new SqlFunctionExpression(
            "json_extract",
            [textExpr, pathExpr],
            nullable: true,
            argumentsPropagateNullability: [false, false],
            typeof(string),
            _SqliteTextMapping
        );
    }

    private static Expression<Func<TEntity, string?>> _BuildCoalesceExpression<TEntity>(
        Expression<Func<TEntity, LocalizedText?>> selector,
        IReadOnlyList<string> chain
    )
    {
        var parameter = selector.Parameters[0];
        var body = selector.Body;

        Expression current = Expression.Call(ValueMethod, body, Expression.Constant(chain[0]));

        for (var i = 1; i < chain.Count; i++)
        {
            var next = Expression.Call(ValueMethod, body, Expression.Constant(chain[i]));
            current = Expression.Coalesce(current, next);
        }

        return Expression.Lambda<Func<TEntity, string?>>(current, parameter);
    }

    private static SqlExpression _NormalizeConstantCulture(SqlExpression cultureExpr)
    {
        if (
            cultureExpr is SqlConstantExpression { Value: string raw }
            && LocalizedText.TryNormalizeCultureKey(raw, out var normalized)
            && !string.Equals(raw, normalized, StringComparison.Ordinal)
        )
        {
            return new SqlConstantExpression(normalized, cultureExpr.TypeMapping);
        }

        return cultureExpr;
    }

    private static SqlExpression _BuildJsonPathExpression(
        SqlExpression cultureExpr,
        string replaceFunctionName,
        Microsoft.EntityFrameworkCore.Storage.RelationalTypeMapping mapping
    )
    {
        if (cultureExpr is SqlConstantExpression { Value: string constantCulture })
        {
            var escaped = constantCulture
                .Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("\"", "\\\"", StringComparison.Ordinal);

            return new SqlConstantExpression($"$.\"{escaped}\"", mapping);
        }

        // Dynamic parameter: escape '\' then '"' and wrap in '$."' + escaped + '"' (SQL Server emits '+', SQLite emits '||').
        var escapedBackslash = new SqlFunctionExpression(
            replaceFunctionName,
            [cultureExpr, new SqlConstantExpression("\\", mapping), new SqlConstantExpression("\\\\", mapping)],
            nullable: true,
            argumentsPropagateNullability: [true, true, true],
            typeof(string),
            mapping
        );

        var escapedQuote = new SqlFunctionExpression(
            replaceFunctionName,
            [escapedBackslash, new SqlConstantExpression("\"", mapping), new SqlConstantExpression("\\\"", mapping)],
            nullable: true,
            argumentsPropagateNullability: [true, true, true],
            typeof(string),
            mapping
        );

        var prefixed = new SqlBinaryExpression(
            ExpressionType.Add,
            new SqlConstantExpression("$.\"", mapping),
            escapedQuote,
            typeof(string),
            mapping
        );

        return new SqlBinaryExpression(
            ExpressionType.Add,
            prefixed,
            new SqlConstantExpression("\"", mapping),
            typeof(string),
            mapping
        );
    }

    /// <summary>
    /// Unbounded Unicode string mapping for SQL Server that emits <c>N'...'</c> literals without depending on the
    /// SQL Server EF Core provider package.
    /// </summary>
    private sealed class SqlServerUnicodeStringTypeMapping : Microsoft.EntityFrameworkCore.Storage.StringTypeMapping
    {
        public SqlServerUnicodeStringTypeMapping()
            : base("nvarchar(max)", dbType: System.Data.DbType.String, unicode: true) { }

        private SqlServerUnicodeStringTypeMapping(RelationalTypeMappingParameters parameters)
            : base(parameters) { }

        protected override Microsoft.EntityFrameworkCore.Storage.RelationalTypeMapping Clone(
            RelationalTypeMappingParameters parameters
        ) => new SqlServerUnicodeStringTypeMapping(parameters);

        protected override string GenerateNonNullSqlLiteral(object value) => $"N'{EscapeSqlLiteral((string)value)}'";
    }
}
