// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using System.Text;
using Headless.Checks;
using Headless.Search;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace System.Linq;

/// <summary>
/// Filters and ranks an EF Core query on PostgreSQL using <c>pg_trgm</c> trigram indexes, without requiring any
/// language-specific normalization function.
/// </summary>
public static class HeadlessPostgreSqlSearchQueryableExtensions
{
    private const string _EscapeChar = "\\";

    private static readonly Expression<Func<string?, string, bool>> _SubstringMatch = (column, pattern) =>
        EF.Functions.ILike(column!, pattern, _EscapeChar);

    private static readonly Expression<Func<string?, string, string, bool>> _WordSimilarityMatch = (
        column,
        pattern,
        term
    ) => EF.Functions.ILike(column!, pattern, _EscapeChar) || EF.Functions.TrigramsAreWordSimilar(term, column!);

    // Coalesce to 0 so nullable columns never float above exact matches under PostgreSQL's DESC NULLS FIRST.
    private static readonly Expression<Func<string?, string, double>> _Rank = (column, term) =>
        ((double?)EF.Functions.TrigramsWordSimilarity(term, column!)) ?? 0d;

    // Normalized-key templates: normalizedTerm is replaced with the caller's mapped DbFunction expression.
    private static readonly Expression<Func<string?, string?, bool>> _NormalizedSubstringMatch = (
        key,
        normalizedTerm
    ) => EF.Functions.Like(key, "%" + normalizedTerm + "%") && normalizedTerm!.Length > 0;

    private static readonly Expression<Func<string?, string?, bool>> _NormalizedWordSimilarityMatch = (
        key,
        normalizedTerm
    ) =>
        (
            EF.Functions.Like(key, "%" + normalizedTerm + "%")
            || EF.Functions.TrigramsAreWordSimilar(normalizedTerm!, key!)
        )
        && normalizedTerm!.Length > 0;

    private static readonly Expression<Func<string?, string?, double>> _NormalizedRank = (key, normalizedTerm) =>
        ((double?)EF.Functions.TrigramsWordSimilarity(normalizedTerm!, key!)) ?? 0d;

    /// <summary>
    /// Keeps the rows whose stored normalized <paramref name="searchKey" /> matches the normalized
    /// <paramref name="term" />, normalizing <paramref name="term" /> in the database via <paramref name="normalizer" />.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="query">The query to filter.</param>
    /// <param name="searchKey">
    /// The stored search key column, declared with <c>HasNormalizedSearchKey</c> or <c>HasArabicSearchKey</c>.
    /// </param>
    /// <param name="term">The text the user searched for.</param>
    /// <param name="normalizer">
    /// An expression invoking the EF Core-mapped database normalization function (for example
    /// <c>t =&gt; MySearchFunctions.Normalize(t)</c>).
    /// </param>
    /// <param name="mode">
    /// Whether to require a normalized substring match (<see cref="SearchMatchMode.Substring" />, the default) or also
    /// accept <c>pg_trgm</c> word-similarity matches (<see cref="SearchMatchMode.WordSimilarity" />).
    /// </param>
    /// <returns>The filtered query.</returns>
    /// <remarks>
    /// <para>
    /// A term whose normalized key is empty or <see langword="null" /> matches no rows, avoiding a bare
    /// <c>LIKE '%%'</c> that would match every row. Expects a search-key normalizer that strips punctuation and
    /// <c>LIKE</c> metacharacters (such as a function compiled from <see cref="SearchRuleSet" />); for raw un-normalized
    /// text columns, use <see cref="WhereTrigramMatches{T}" /> instead.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="query" />, <paramref name="searchKey" />, or <paramref name="normalizer" /> is
    /// <see langword="null" />.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode" /> is not a defined match mode.</exception>
    [MustUse("assign or enumerate the returned query")]
    public static IQueryable<T> WhereNormalizedSearchMatches<T>(
        this IQueryable<T> query,
        Expression<Func<T, string?>> searchKey,
        string? term,
        Expression<Func<string?, string?>> normalizer,
        SearchMatchMode mode = SearchMatchMode.Substring
    )
    {
        Argument.IsNotNull(query);
        Argument.IsNotNull(searchKey);
        Argument.IsNotNull(normalizer);

        var template = mode switch
        {
            SearchMatchMode.Substring => _NormalizedSubstringMatch,
            SearchMatchMode.WordSimilarity => _NormalizedWordSimilarityMatch,
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown search match mode."),
        };

        var normalizedTerm = _BindNormalizer(normalizer, term);

        var body = ReplacingExpressionVisitor.Replace(
            [template.Parameters[0], template.Parameters[1]],
            [searchKey.Body, normalizedTerm],
            template.Body
        );

        return query.Where(Expression.Lambda<Func<T, bool>>(body, searchKey.Parameters));
    }

    /// <summary>
    /// Orders the rows by PostgreSQL <c>pg_trgm</c> word similarity between <paramref name="searchKey" /> and the
    /// database-normalized <paramref name="term" />, highest first.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="query">The query to order.</param>
    /// <param name="searchKey">The stored search key column.</param>
    /// <param name="term">The text the user searched for.</param>
    /// <param name="normalizer">
    /// An expression invoking the EF Core-mapped database normalization function (for example
    /// <c>t =&gt; MySearchFunctions.Normalize(t)</c>).
    /// </param>
    /// <returns>The ordered query. Chain <c>ThenBy</c> for deterministic tie-breaking.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="query" />, <paramref name="searchKey" />, or <paramref name="normalizer" /> is
    /// <see langword="null" />.
    /// </exception>
    [MustUse("assign or enumerate the returned query")]
    public static IOrderedQueryable<T> OrderByNormalizedSearchRank<T>(
        this IQueryable<T> query,
        Expression<Func<T, string?>> searchKey,
        string? term,
        Expression<Func<string?, string?>> normalizer
    )
    {
        Argument.IsNotNull(query);
        Argument.IsNotNull(searchKey);
        Argument.IsNotNull(normalizer);

        return query.OrderByDescending(_NormalizedRankSelector(searchKey, term, normalizer));
    }

    /// <summary>
    /// Performs a subsequent descending ordering by PostgreSQL <c>pg_trgm</c> word similarity between
    /// <paramref name="searchKey" /> and the database-normalized <paramref name="term" />.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="query">The already-ordered query.</param>
    /// <param name="searchKey">The stored search key column.</param>
    /// <param name="term">The text the user searched for.</param>
    /// <param name="normalizer">An expression invoking the EF Core-mapped database normalization function.</param>
    /// <returns>The ordered query.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="query" />, <paramref name="searchKey" />, or <paramref name="normalizer" /> is
    /// <see langword="null" />.
    /// </exception>
    [MustUse("assign or enumerate the returned query")]
    public static IOrderedQueryable<T> ThenByNormalizedSearchRank<T>(
        this IOrderedQueryable<T> query,
        Expression<Func<T, string?>> searchKey,
        string? term,
        Expression<Func<string?, string?>> normalizer
    )
    {
        Argument.IsNotNull(query);
        Argument.IsNotNull(searchKey);
        Argument.IsNotNull(normalizer);

        return query.ThenByDescending(_NormalizedRankSelector(searchKey, term, normalizer));
    }

    private static Expression _BindNormalizer(Expression<Func<string?, string?>> normalizer, string? term)
    {
        // A captured variable, not a constant: EF Core sends it as a parameter, so every term shares one plan.
        Expression<Func<string?>> termAccess = () => term;

        return ReplacingExpressionVisitor.Replace(normalizer.Parameters[0], termAccess.Body, normalizer.Body);
    }

    private static Expression<Func<T, double>> _NormalizedRankSelector<T>(
        Expression<Func<T, string?>> searchKey,
        string? term,
        Expression<Func<string?, string?>> normalizer
    )
    {
        var normalizedTerm = _BindNormalizer(normalizer, term);

        var body = ReplacingExpressionVisitor.Replace(
            [_NormalizedRank.Parameters[0], _NormalizedRank.Parameters[1]],
            [searchKey.Body, normalizedTerm],
            _NormalizedRank.Body
        );

        return Expression.Lambda<Func<T, double>>(body, searchKey.Parameters);
    }

    /// <summary>
    /// Keeps the rows whose <paramref name="column" /> matches <paramref name="term" /> case-insensitively using
    /// PostgreSQL <c>pg_trgm</c>.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="query">The query to filter.</param>
    /// <param name="column">The text column, typically indexed with <c>HasTrigramIndex</c>.</param>
    /// <param name="term">The text the user searched for.</param>
    /// <param name="mode">
    /// Whether to require a case-insensitive substring match (<see cref="SearchMatchMode.Substring" />, the default) or
    /// also accept <c>pg_trgm</c> word-similarity matches (<see cref="SearchMatchMode.WordSimilarity" />).
    /// </param>
    /// <returns>The filtered query.</returns>
    /// <remarks>
    /// <para>
    /// A <see langword="null" />, empty, or whitespace-only <paramref name="term" /> matches no rows, avoiding a bare
    /// <c>ILIKE '%%'</c> that would match every row. Special <c>LIKE</c> metacharacters (<c>%</c>, <c>_</c>, <c>\</c>)
    /// in <paramref name="term" /> are escaped so user input is matched literally.
    /// </para>
    /// <para>
    /// Both <see cref="SearchMatchMode.Substring" /> (<c>ILIKE</c>) and <see cref="SearchMatchMode.WordSimilarity" />
    /// (<c>ILIKE</c> or <c>&lt;%</c>) are served by a GIN <c>gin_trgm_ops</c> index. For
    /// <see cref="SearchMatchMode.WordSimilarity" />, pair with <c>PostgreSqlSearch.WithWordSimilarityThreshold</c> on
    /// the connection string (default <c>0.5</c>) and <see cref="OrderByTrigramRank{T}" /> to put exact matches ahead
    /// of typos.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="query" /> or <paramref name="column" /> is <see langword="null" />.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode" /> is not a defined match mode.</exception>
    [MustUse("assign or enumerate the returned query")]
    public static IQueryable<T> WhereTrigramMatches<T>(
        this IQueryable<T> query,
        Expression<Func<T, string?>> column,
        string? term,
        SearchMatchMode mode = SearchMatchMode.Substring
    )
    {
        Argument.IsNotNull(query);
        Argument.IsNotNull(column);

        if (mode is not (SearchMatchMode.Substring or SearchMatchMode.WordSimilarity))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown search match mode.");
        }

        var trimmed = term?.Trim();

        if (string.IsNullOrEmpty(trimmed))
        {
            return query.Where(static _ => false);
        }

        var pattern = _ToLikePattern(trimmed);

        // Captured variables, not constants: EF Core sends them as parameters, so every term shares one query plan.
        Expression<Func<string>> patternAccess = () => pattern;

        if (mode is SearchMatchMode.Substring)
        {
            var body = ReplacingExpressionVisitor.Replace(
                [_SubstringMatch.Parameters[0], _SubstringMatch.Parameters[1]],
                [column.Body, patternAccess.Body],
                _SubstringMatch.Body
            );

            return query.Where(Expression.Lambda<Func<T, bool>>(body, column.Parameters));
        }

        Expression<Func<string>> termAccess = () => trimmed;

        var wordBody = ReplacingExpressionVisitor.Replace(
            [
                _WordSimilarityMatch.Parameters[0],
                _WordSimilarityMatch.Parameters[1],
                _WordSimilarityMatch.Parameters[2],
            ],
            [column.Body, patternAccess.Body, termAccess.Body],
            _WordSimilarityMatch.Body
        );

        return query.Where(Expression.Lambda<Func<T, bool>>(wordBody, column.Parameters));
    }

    /// <summary>
    /// Orders the rows by PostgreSQL <c>pg_trgm</c> word similarity to <paramref name="term" />, highest first, so
    /// exact word matches rank ahead of fuzzy or partial matches.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="query">The query to order.</param>
    /// <param name="column">The text column.</param>
    /// <param name="term">The text the user searched for.</param>
    /// <returns>The ordered query. Chain <c>ThenBy</c> for deterministic tie-breaking.</returns>
    /// <remarks>
    /// Nullable columns coalesce to <c>0.0</c>, so rows without a value never sort above matches under PostgreSQL's
    /// default <c>DESC NULLS FIRST</c>.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="query" /> or <paramref name="column" /> is <see langword="null" />.
    /// </exception>
    [MustUse("assign or enumerate the returned query")]
    public static IOrderedQueryable<T> OrderByTrigramRank<T>(
        this IQueryable<T> query,
        Expression<Func<T, string?>> column,
        string? term
    )
    {
        Argument.IsNotNull(query);
        Argument.IsNotNull(column);

        return query.OrderByDescending(_RankSelector(column, term));
    }

    /// <summary>
    /// Performs a subsequent descending ordering by PostgreSQL <c>pg_trgm</c> word similarity to
    /// <paramref name="term" />.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="query">The already-ordered query.</param>
    /// <param name="column">The text column.</param>
    /// <param name="term">The text the user searched for.</param>
    /// <returns>The ordered query.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="query" /> or <paramref name="column" /> is <see langword="null" />.
    /// </exception>
    [MustUse("assign or enumerate the returned query")]
    public static IOrderedQueryable<T> ThenByTrigramRank<T>(
        this IOrderedQueryable<T> query,
        Expression<Func<T, string?>> column,
        string? term
    )
    {
        Argument.IsNotNull(query);
        Argument.IsNotNull(column);

        return query.ThenByDescending(_RankSelector(column, term));
    }

    private static Expression<Func<T, double>> _RankSelector<T>(Expression<Func<T, string?>> column, string? term)
    {
        var trimmed = term?.Trim() ?? string.Empty;

        // A captured variable, not a constant: EF Core sends it as a parameter, so every term shares one query plan.
        Expression<Func<string>> termAccess = () => trimmed;

        var body = ReplacingExpressionVisitor.Replace(
            [_Rank.Parameters[0], _Rank.Parameters[1]],
            [column.Body, termAccess.Body],
            _Rank.Body
        );

        return Expression.Lambda<Func<T, double>>(body, column.Parameters);
    }

    private static string _ToLikePattern(string value)
    {
        var builder = new StringBuilder(value.Length + 2);
        builder.Append('%');

        foreach (var c in value)
        {
            if (c is '\\' or '%' or '_')
            {
                builder.Append('\\');
            }

            builder.Append(c);
        }

        return builder.Append('%').ToString();
    }
}
