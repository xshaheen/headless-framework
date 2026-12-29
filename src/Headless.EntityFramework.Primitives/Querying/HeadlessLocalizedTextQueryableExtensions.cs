// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using Headless;
using Headless.Checks;
using Headless.EntityFramework;
using Headless.Primitives;
using Microsoft.EntityFrameworkCore;

namespace System.Linq;

/// <summary>
/// LINQ query extensions for filtering and ordering EF Core queries over <see cref="LocalizedText"/> columns and
/// save-synced cross-language search columns.
/// </summary>
public static class HeadlessLocalizedTextQueryableExtensions
{
    /// <summary>
    /// Orders the query ascending by the translation resolved for <paramref name="culture"/> (walking
    /// <see cref="CultureInfo.Parent"/>) then <paramref name="defaultCulture"/>, translated to SQL <c>COALESCE</c>.
    /// </summary>
    [MustUse("assign or enumerate the returned query")]
    public static IOrderedQueryable<TEntity> OrderByLocalized<TEntity>(
        this IQueryable<TEntity> query,
        Expression<Func<TEntity, LocalizedText?>> selector,
        string culture,
        string? defaultCulture = null
    )
    {
        Argument.IsNotNull(query);

        return query.OrderBy(LocalizedTextFunctions.PickExpression(selector, culture, defaultCulture));
    }

    /// <inheritdoc cref="OrderByLocalized{TEntity}(IQueryable{TEntity}, Expression{Func{TEntity, LocalizedText?}}, string, string?)"/>
    [MustUse("assign or enumerate the returned query")]
    public static IOrderedQueryable<TEntity> OrderByLocalized<TEntity>(
        this IQueryable<TEntity> query,
        Expression<Func<TEntity, LocalizedText?>> selector,
        CultureInfo culture,
        CultureInfo? defaultCulture = null
    )
    {
        Argument.IsNotNull(query);

        return query.OrderBy(LocalizedTextFunctions.PickExpression(selector, culture, defaultCulture));
    }

    /// <summary>
    /// Orders the query descending by the translation resolved for <paramref name="culture"/> then
    /// <paramref name="defaultCulture"/>, translated to SQL <c>COALESCE</c>.
    /// </summary>
    [MustUse("assign or enumerate the returned query")]
    public static IOrderedQueryable<TEntity> OrderByLocalizedDescending<TEntity>(
        this IQueryable<TEntity> query,
        Expression<Func<TEntity, LocalizedText?>> selector,
        string culture,
        string? defaultCulture = null
    )
    {
        Argument.IsNotNull(query);

        return query.OrderByDescending(LocalizedTextFunctions.PickExpression(selector, culture, defaultCulture));
    }

    /// <inheritdoc cref="OrderByLocalizedDescending{TEntity}(IQueryable{TEntity}, Expression{Func{TEntity, LocalizedText?}}, string, string?)"/>
    [MustUse("assign or enumerate the returned query")]
    public static IOrderedQueryable<TEntity> OrderByLocalizedDescending<TEntity>(
        this IQueryable<TEntity> query,
        Expression<Func<TEntity, LocalizedText?>> selector,
        CultureInfo culture,
        CultureInfo? defaultCulture = null
    )
    {
        Argument.IsNotNull(query);

        return query.OrderByDescending(LocalizedTextFunctions.PickExpression(selector, culture, defaultCulture));
    }

    /// <summary>Performs a subsequent ascending ordering by the resolved translation.</summary>
    [MustUse("assign or enumerate the returned query")]
    public static IOrderedQueryable<TEntity> ThenByLocalized<TEntity>(
        this IOrderedQueryable<TEntity> query,
        Expression<Func<TEntity, LocalizedText?>> selector,
        string culture,
        string? defaultCulture = null
    )
    {
        Argument.IsNotNull(query);

        return query.ThenBy(LocalizedTextFunctions.PickExpression(selector, culture, defaultCulture));
    }

    /// <inheritdoc cref="ThenByLocalized{TEntity}(IOrderedQueryable{TEntity}, Expression{Func{TEntity, LocalizedText?}}, string, string?)"/>
    [MustUse("assign or enumerate the returned query")]
    public static IOrderedQueryable<TEntity> ThenByLocalized<TEntity>(
        this IOrderedQueryable<TEntity> query,
        Expression<Func<TEntity, LocalizedText?>> selector,
        CultureInfo culture,
        CultureInfo? defaultCulture = null
    )
    {
        Argument.IsNotNull(query);

        return query.ThenBy(LocalizedTextFunctions.PickExpression(selector, culture, defaultCulture));
    }

    /// <summary>Performs a subsequent descending ordering by the resolved translation.</summary>
    [MustUse("assign or enumerate the returned query")]
    public static IOrderedQueryable<TEntity> ThenByLocalizedDescending<TEntity>(
        this IOrderedQueryable<TEntity> query,
        Expression<Func<TEntity, LocalizedText?>> selector,
        string culture,
        string? defaultCulture = null
    )
    {
        Argument.IsNotNull(query);

        return query.ThenByDescending(LocalizedTextFunctions.PickExpression(selector, culture, defaultCulture));
    }

    /// <inheritdoc cref="ThenByLocalizedDescending{TEntity}(IOrderedQueryable{TEntity}, Expression{Func{TEntity, LocalizedText?}}, string, string?)"/>
    [MustUse("assign or enumerate the returned query")]
    public static IOrderedQueryable<TEntity> ThenByLocalizedDescending<TEntity>(
        this IOrderedQueryable<TEntity> query,
        Expression<Func<TEntity, LocalizedText?>> selector,
        CultureInfo culture,
        CultureInfo? defaultCulture = null
    )
    {
        Argument.IsNotNull(query);

        return query.ThenByDescending(LocalizedTextFunctions.PickExpression(selector, culture, defaultCulture));
    }

    /// <summary>Keeps rows that store a non-null translation for the exact <paramref name="culture"/> key.</summary>
    [MustUse("assign or enumerate the returned query")]
    public static IQueryable<TEntity> WhereHasTranslation<TEntity>(
        this IQueryable<TEntity> query,
        Expression<Func<TEntity, LocalizedText?>> selector,
        string culture
    )
    {
        Argument.IsNotNull(query);
        Argument.IsNotNull(selector);

        var normalized = LocalizedText.NormalizeCultureKey(culture, nameof(culture));
        var parameter = selector.Parameters[0];
        var valueCall = Expression.Call(
            LocalizedTextFunctions.ValueMethod,
            selector.Body,
            Expression.Constant(normalized)
        );
        var predicate = Expression.Lambda<Func<TEntity, bool>>(
            Expression.NotEqual(valueCall, Expression.Constant(null, typeof(string))),
            parameter
        );

        return query.Where(predicate);
    }

    /// <summary>
    /// Keeps rows whose resolved translation for <paramref name="culture"/> (with optional
    /// <paramref name="defaultCulture"/> fallback) equals <paramref name="value"/>.
    /// </summary>
    [MustUse("assign or enumerate the returned query")]
    public static IQueryable<TEntity> WhereLocalizedEquals<TEntity>(
        this IQueryable<TEntity> query,
        Expression<Func<TEntity, LocalizedText?>> selector,
        string culture,
        string value,
        string? defaultCulture = null
    )
    {
        Argument.IsNotNull(query);
        Argument.IsNotNull(value);

        var pick = LocalizedTextFunctions.PickExpression(selector, culture, defaultCulture);
        var parameter = pick.Parameters[0];
        Expression<Func<string>> valueAccess = () => value;
        var predicate = Expression.Lambda<Func<TEntity, bool>>(
            Expression.Equal(pick.Body, valueAccess.Body),
            parameter
        );

        return query.Where(predicate);
    }

    /// <summary>
    /// Keeps rows whose resolved translation for <paramref name="culture"/> (with optional
    /// <paramref name="defaultCulture"/> fallback) contains <paramref name="term"/> (case-insensitive substring match).
    /// A blank or <see langword="null"/> term matches no rows.
    /// </summary>
    [MustUse("assign or enumerate the returned query")]
    public static IQueryable<TEntity> WhereLocalizedContains<TEntity>(
        this IQueryable<TEntity> query,
        Expression<Func<TEntity, LocalizedText?>> selector,
        string culture,
        string? term,
        string? defaultCulture = null
    )
    {
        Argument.IsNotNull(query);
        Argument.IsNotNull(selector);

        var pick = LocalizedTextFunctions.PickExpression(selector, culture, defaultCulture);

        return _WhereLikeIgnoreCase(query, pick, term);
    }

    /// <summary>
    /// Keeps rows whose flattened cross-language search column (configured with <c>HasLocalizedSearchColumn</c>)
    /// contains <paramref name="term"/> (case-insensitive substring match). A blank or <see langword="null"/> term
    /// matches no rows.
    /// </summary>
    /// <remarks>
    /// On PostgreSQL with <c>Headless.Search.PostgreSql.EntityFramework</c>, prefer <c>WhereTrigramMatches</c> or
    /// <c>WhereArabicSearchMatches</c> over a GIN <c>gin_trgm_ops</c> index for large tables.
    /// </remarks>
    [MustUse("assign or enumerate the returned query")]
    public static IQueryable<TEntity> WhereLocalizedSearchContains<TEntity>(
        this IQueryable<TEntity> query,
        Expression<Func<TEntity, string?>> searchColumn,
        string? term
    )
    {
        Argument.IsNotNull(query);
        Argument.IsNotNull(searchColumn);

        return _WhereLikeIgnoreCase(query, searchColumn, term);
    }

    private static readonly System.Reflection.MethodInfo _StringToLowerMethod = typeof(string).GetMethod(
        nameof(string.ToLower),
        Type.EmptyTypes
    )!;

    private static readonly System.Reflection.MethodInfo _EfLikeMethod = typeof(DbFunctionsExtensions).GetMethod(
        nameof(DbFunctionsExtensions.Like),
        [typeof(DbFunctions), typeof(string), typeof(string), typeof(string)]
    )!;

    private static IQueryable<TEntity> _WhereLikeIgnoreCase<TEntity>(
        IQueryable<TEntity> query,
        Expression<Func<TEntity, string?>> textExpression,
        string? term
    )
    {
        if (string.IsNullOrWhiteSpace(term))
        {
            return query.Where(static _ => false);
        }

        var pattern = SqlLikePattern.Contains(term.Trim());
        Expression<Func<string>> patternAccess = () => pattern;

        var parameter = textExpression.Parameters[0];
        var loweredColumn = Expression.Call(textExpression.Body, _StringToLowerMethod);
        var loweredPattern = Expression.Call(patternAccess.Body, _StringToLowerMethod);
        var efFunctions = Expression.Property(expression: null, typeof(EF), nameof(EF.Functions));
        var likeCall = Expression.Call(
            _EfLikeMethod,
            efFunctions,
            loweredColumn,
            loweredPattern,
            Expression.Constant(SqlLikePattern.EscapeCharacter)
        );

        var predicate = Expression.Lambda<Func<TEntity, bool>>(likeCall, parameter);

        return query.Where(predicate);
    }
}
