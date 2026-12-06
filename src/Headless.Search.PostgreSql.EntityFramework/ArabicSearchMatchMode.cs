// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Search;

/// <summary>
/// How <see cref="System.Linq.HeadlessArabicSearchQueryableExtensions.WhereArabicSearchMatches{T}" /> matches a
/// normalized query term against a stored Arabic search key.
/// </summary>
[PublicAPI]
public enum ArabicSearchMatchMode
{
    /// <summary>
    /// Keeps rows whose stored search key contains the normalized term (<c>LIKE '%' || key || '%'</c>). Exact on
    /// normalized text; fast on the <c>gin_trgm_ops</c> index.
    /// </summary>
    Substring = 0,

    /// <summary>
    /// Keeps rows whose stored search key either contains the normalized term (<c>LIKE '%' || key || '%'</c>) or
    /// satisfies PostgreSQL <c>pg_trgm</c> word similarity (<c>key &lt;% stored_key</c>). Tolerates single-character
    /// typos and transpositions at the session's <c>pg_trgm.word_similarity_threshold</c> while keeping every
    /// substring and prefix match. Both arms use the same <c>gin_trgm_ops</c> index.
    /// </summary>
    WordSimilarity = 1,
}
