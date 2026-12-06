// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Search;

/// <summary>
/// How a trigram-backed query helper matches a search term against a text or search-key column.
/// </summary>
[PublicAPI]
public enum SearchMatchMode
{
    /// <summary>
    /// Keeps rows whose column contains the term (<c>LIKE</c> / <c>ILIKE</c>). Exact on the compared text; fast on a
    /// <c>gin_trgm_ops</c> index.
    /// </summary>
    Substring = 0,

    /// <summary>
    /// Keeps rows whose column either contains the term (<c>LIKE</c> / <c>ILIKE</c>) or satisfies PostgreSQL
    /// <c>pg_trgm</c> word similarity (<c>term &lt;% column</c>). Tolerates single-character typos and transpositions
    /// at the session's <c>pg_trgm.word_similarity_threshold</c> while keeping every substring and prefix match. Both
    /// arms use the same <c>gin_trgm_ops</c> index.
    /// </summary>
    WordSimilarity = 1,
}
