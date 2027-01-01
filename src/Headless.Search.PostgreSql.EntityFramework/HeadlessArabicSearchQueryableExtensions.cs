// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Linq.Expressions;
using Headless.Checks;
using Headless.Search;

namespace System.Linq;

/// <summary>Filters and ranks an EF Core query by an Arabic search key.</summary>
public static class HeadlessArabicSearchQueryableExtensions
{
    private static readonly Expression<Func<string?, string?>> _ArabicNormalizer = static term =>
        ArabicSearchFunctions.Key(term);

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
    /// Whether to require a normalized substring match (<see cref="SearchMatchMode.Substring" />, the default) or also
    /// accept <c>pg_trgm</c> word-similarity matches (<see cref="SearchMatchMode.WordSimilarity" />).
    /// </param>
    /// <returns>The filtered query.</returns>
    /// <remarks>
    /// <para>
    /// A term with no searchable character (<c>"!!!"</c>, only tashkeel, or <see langword="null" />) matches no rows.
    /// Its key is empty, and a bare <c>LIKE '%%'</c> would match every row.
    /// </para>
    /// <para>
    /// Both <see cref="SearchMatchMode.Substring" /> (<c>LIKE</c>) and <see cref="SearchMatchMode.WordSimilarity" />
    /// (<c>LIKE</c> or <c>&lt;%</c>) are served by the key's GIN <c>gin_trgm_ops</c> index. A term whose key is shorter
    /// than three characters gives the index nothing to look up, so the database scans the table; require a minimum
    /// length where the table is large. For <see cref="SearchMatchMode.WordSimilarity" />, pair with
    /// <c>PostgreSqlSearch.WithWordSimilarityThreshold</c> on the connection string (default <c>0.5</c>) and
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
    [MustUse("assign or enumerate the returned query")]
    public static IQueryable<T> WhereArabicSearchMatches<T>(
        this IQueryable<T> query,
        Expression<Func<T, string?>> searchKey,
        string? term,
        SearchMatchMode mode = SearchMatchMode.Substring
    )
    {
        return query.WhereNormalizedSearchMatches(searchKey, term, _ArabicNormalizer, mode);
    }

    /// <summary>
    /// Keeps the rows where at least one of <paramref name="searchKeys" /> matches the search key of
    /// <paramref name="term" />, as <see cref="WhereArabicSearchMatches{T}" /> does for one key.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="query">The query to filter.</param>
    /// <param name="searchKeys">The stored search key columns, each declared with <c>HasArabicSearchKey</c>.</param>
    /// <param name="term">The text the user searched for.</param>
    /// <param name="mode">How each key must match; the same mode applies to every key.</param>
    /// <returns>The filtered query.</returns>
    /// <remarks>
    /// The whole term must match inside one key; words of the term are not spread over several keys. A term with no
    /// searchable character (<c>"!!!"</c>, only tashkeel, or <see langword="null" />) matches no rows. PostgreSQL can
    /// combine the trigram indexes of the keys, and scans the table when one of them has no index. Usable only in a
    /// model that calls <c>HasHeadlessArabicSearch</c>.
    /// </remarks>
    /// <example>
    /// <c>db.Articles.WhereArabicSearchMatchesAny([a => a.TitleSearch, a => a.KeywordSearch], term)</c>
    /// </example>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="query" /> or <paramref name="searchKeys" /> is <see langword="null" />.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="searchKeys" /> is empty or contains <see langword="null" />.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode" /> is not a defined match mode.</exception>
    [MustUse("assign or enumerate the returned query")]
    public static IQueryable<T> WhereArabicSearchMatchesAny<T>(
        this IQueryable<T> query,
        IReadOnlyCollection<Expression<Func<T, string?>>> searchKeys,
        string? term,
        SearchMatchMode mode = SearchMatchMode.Substring
    )
    {
        return query.WhereNormalizedSearchMatchesAny(searchKeys, term, _ArabicNormalizer, mode);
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
    /// <c>db.People.WhereArabicSearchMatches(p => p.NameSearch, term, SearchMatchMode.WordSimilarity).OrderByArabicSearchRank(p => p.NameSearch, term).ThenBy(p => p.Id)</c>
    /// </example>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="query" /> or <paramref name="searchKey" /> is <see langword="null" />.
    /// </exception>
    [MustUse("assign or enumerate the returned query")]
    public static IOrderedQueryable<T> OrderByArabicSearchRank<T>(
        this IQueryable<T> query,
        Expression<Func<T, string?>> searchKey,
        string? term
    )
    {
        return query.OrderByNormalizedSearchRank(searchKey, term, _ArabicNormalizer);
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
    [MustUse("assign or enumerate the returned query")]
    public static IOrderedQueryable<T> ThenByArabicSearchRank<T>(
        this IOrderedQueryable<T> query,
        Expression<Func<T, string?>> searchKey,
        string? term
    )
    {
        return query.ThenByNormalizedSearchRank(searchKey, term, _ArabicNormalizer);
    }
}
