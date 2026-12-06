// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using Headless.Checks;
using Headless.Search;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace System.Linq;

/// <summary>Filters and ranks an EF Core query by an Arabic search key.</summary>
[PublicAPI]
public static class HeadlessArabicSearchQueryableExtensions
{
    // The key and term slots are swapped for the caller's key selector body and the captured term.
    private static readonly Expression<Func<string?, string?, bool>> _SubstringMatch = (key, term) =>
        EF.Functions.Like(key, "%" + ArabicSearchFunctions.Key(term) + "%")
        && ArabicSearchFunctions.Key(term)!.Length > 0;

    private static readonly Expression<Func<string?, string?, bool>> _WordSimilarityMatch = (key, term) =>
        (
            EF.Functions.Like(key, "%" + ArabicSearchFunctions.Key(term) + "%")
            || EF.Functions.TrigramsAreWordSimilar(ArabicSearchFunctions.Key(term)!, key!)
        )
        && ArabicSearchFunctions.Key(term)!.Length > 0;

    // Coalesce to 0 so a nullable key (or null term) never floats above exact matches under PostgreSQL's DESC NULLS FIRST.
    private static readonly Expression<Func<string?, string?, double>> _Rank = (key, term) =>
        ((double?)EF.Functions.TrigramsWordSimilarity(ArabicSearchFunctions.Key(term)!, key!)) ?? 0d;

    /// <summary>
    /// Keeps the rows whose stored search key matches the search key of <paramref name="term" />. The database
    /// normalizes the term with the function that built the stored keys, so a spelling variant matches:
    /// <c>احمد</c> finds <c>أحمد علي</c>.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="query">The query to filter.</param>
    /// <param name="searchKey">The stored search key column, declared with <c>HasArabicSearchKey</c>.</param>
    /// <param name="term">The text the user searched for.</param>
    /// <param name="mode">
    /// Whether to require a normalized substring match (<see cref="ArabicSearchMatchMode.Substring" />, the default)
    /// or also accept <c>pg_trgm</c> word-similarity matches (<see cref="ArabicSearchMatchMode.WordSimilarity" />).
    /// </param>
    /// <returns>The filtered query.</returns>
    /// <remarks>
    /// <para>
    /// A term with no searchable character (<c>"!!!"</c>, only tashkeel, or <see langword="null" />) matches no rows.
    /// Its key is empty, and a bare <c>LIKE '%%'</c> would match every row.
    /// </para>
    /// <para>
    /// Both <see cref="ArabicSearchMatchMode.Substring" /> (<c>LIKE</c>) and
    /// <see cref="ArabicSearchMatchMode.WordSimilarity" /> (<c>LIKE</c> or <c>&lt;%</c>) are served by the key's GIN
    /// <c>gin_trgm_ops</c> index. A term whose key is shorter than three characters gives the index nothing to look
    /// up, so the database scans the table; require a minimum length where the table is large. For
    /// <see cref="ArabicSearchMatchMode.WordSimilarity" />, pair with
    /// <c>PostgreSqlArabicSearch.WithWordSimilarityThreshold</c> on the connection string (default <c>0.5</c>) and
    /// <see cref="OrderByArabicSearchRank{T}" /> to put exact matches ahead of typos. Usable only in a model that
    /// calls <c>HasHeadlessArabicSearch</c>.
    /// </para>
    /// </remarks>
    /// <example>
    /// <c>db.People.WhereArabicSearchMatches(p => p.NameSearch, term).ToListAsync(cancellationToken)</c>
    /// </example>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="query" /> or <paramref name="searchKey" /> is <see langword="null" />.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode" /> is not a defined match mode.</exception>
    [MustUseReturnValue]
    public static IQueryable<T> WhereArabicSearchMatches<T>(
        this IQueryable<T> query,
        Expression<Func<T, string?>> searchKey,
        string? term,
        ArabicSearchMatchMode mode = ArabicSearchMatchMode.Substring
    )
    {
        Argument.IsNotNull(query);
        Argument.IsNotNull(searchKey);

        var template = mode switch
        {
            ArabicSearchMatchMode.Substring => _SubstringMatch,
            ArabicSearchMatchMode.WordSimilarity => _WordSimilarityMatch,
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown Arabic search match mode."),
        };

        // A captured variable, not a constant: EF Core sends it as a parameter, so every term shares one plan.
        Expression<Func<string?>> termAccess = () => term;

        var body = ReplacingExpressionVisitor.Replace(
            [template.Parameters[0], template.Parameters[1]],
            [searchKey.Body, termAccess.Body],
            template.Body
        );

        return query.Where(Expression.Lambda<Func<T, bool>>(body, searchKey.Parameters));
    }

    /// <summary>
    /// Orders the rows by PostgreSQL <c>pg_trgm</c> word similarity to the normalized <paramref name="term" />,
    /// highest first, so exact word matches rank ahead of fuzzy or partial matches.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="query">The query to order.</param>
    /// <param name="searchKey">The stored search key column, declared with <c>HasArabicSearchKey</c>.</param>
    /// <param name="term">The text the user searched for.</param>
    /// <returns>The ordered query. Chain <c>ThenBy</c> for deterministic tie-breaking.</returns>
    /// <remarks>
    /// Nullable keys coalesce to <c>0.0</c>, so rows without a key never sort above matches under PostgreSQL's default
    /// <c>DESC NULLS FIRST</c>. Usable only in a model that calls <c>HasHeadlessArabicSearch</c>.
    /// </remarks>
    /// <example>
    /// <c>db.People.WhereArabicSearchMatches(p => p.NameSearch, term, ArabicSearchMatchMode.WordSimilarity).OrderByArabicSearchRank(p => p.NameSearch, term).ThenBy(p => p.Id)</c>
    /// </example>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="query" /> or <paramref name="searchKey" /> is <see langword="null" />.
    /// </exception>
    [MustUseReturnValue]
    public static IOrderedQueryable<T> OrderByArabicSearchRank<T>(
        this IQueryable<T> query,
        Expression<Func<T, string?>> searchKey,
        string? term
    )
    {
        Argument.IsNotNull(query);
        Argument.IsNotNull(searchKey);

        return query.OrderByDescending(_RankSelector(searchKey, term));
    }

    /// <summary>
    /// Performs a subsequent descending ordering by PostgreSQL <c>pg_trgm</c> word similarity to the normalized
    /// <paramref name="term" />.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="query">The already-ordered query.</param>
    /// <param name="searchKey">The stored search key column, declared with <c>HasArabicSearchKey</c>.</param>
    /// <param name="term">The text the user searched for.</param>
    /// <returns>The ordered query.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="query" /> or <paramref name="searchKey" /> is <see langword="null" />.
    /// </exception>
    [MustUseReturnValue]
    public static IOrderedQueryable<T> ThenByArabicSearchRank<T>(
        this IOrderedQueryable<T> query,
        Expression<Func<T, string?>> searchKey,
        string? term
    )
    {
        Argument.IsNotNull(query);
        Argument.IsNotNull(searchKey);

        return query.ThenByDescending(_RankSelector(searchKey, term));
    }

    private static Expression<Func<T, double>> _RankSelector<T>(Expression<Func<T, string?>> searchKey, string? term)
    {
        // A captured variable, not a constant: EF Core sends it as a parameter, so every term shares one plan.
        Expression<Func<string?>> termAccess = () => term;

        var body = ReplacingExpressionVisitor.Replace(
            [_Rank.Parameters[0], _Rank.Parameters[1]],
            [searchKey.Body, termAccess.Body],
            _Rank.Body
        );

        return Expression.Lambda<Func<T, double>>(body, searchKey.Parameters);
    }
}
