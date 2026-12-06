// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Headless.Checks;
using Headless.Hosting;
using Headless.Sql.PostgreSql;
using Npgsql;

namespace Headless.Search.PostgreSql;

/// <summary>
/// Runtime helpers for PostgreSQL trigram and normalized-key search: setting the session's <c>pg_trgm</c>
/// word-similarity threshold and verifying that a database has <c>pg_trgm</c> (with a UTF-8-aware <c>LC_CTYPE</c>)
/// and any configured search function ready.
/// </summary>
[PublicAPI]
public static partial class PostgreSqlSearch
{
    /// <summary>
    /// The recommended session default for PostgreSQL's <c>pg_trgm.word_similarity_threshold</c> when matching words
    /// with <see cref="SearchMatchMode.WordSimilarity" />.
    /// </summary>
    /// <remarks>
    /// PostgreSQL's built-in default (<c>0.6</c>) misses common single-character typos on short words (a 6–7 character
    /// word with one missing or transposed letter commonly scores <c>0.5</c>). <c>0.5</c> raises single-typo recall
    /// without the high false-positive rate of lower thresholds.
    /// </remarks>
    public const double DefaultWordSimilarityThreshold = 0.5;

    private const string _ArabicNormalizationProbeInput = "أحمد";

    // A pure non-ASCII UTF-8 word: under libc LC_CTYPE = 'C', pg_trgm ignores all non-ASCII letters and produces 0
    // trigrams (whereas a partially-ASCII word like "café" would still emit ASCII trigrams and mask the misconfiguration).
    private const string _Utf8TrigramProbeInput = "محمد";

    /// <summary>
    /// Returns <paramref name="connectionString" /> with PostgreSQL's startup <c>Options</c> parameter setting
    /// <c>pg_trgm.word_similarity_threshold</c> to <paramref name="threshold" /> for every session opened on the pool.
    /// </summary>
    /// <param name="connectionString">The Npgsql connection string.</param>
    /// <param name="threshold">
    /// The word-similarity floor, in the range <c>(0, 1]</c>. Defaults to
    /// <see cref="DefaultWordSimilarityThreshold" /> (<c>0.5</c>).
    /// </param>
    /// <returns>
    /// A connection string whose <c>Options</c> sets <c>pg_trgm.word_similarity_threshold</c>. When
    /// <paramref name="connectionString" /> already sets <c>pg_trgm.word_similarity_threshold</c> in its <c>Options</c>,
    /// that operator-supplied value is preserved unchanged.
    /// </returns>
    /// <remarks>
    /// Setting the threshold through the connection startup <c>Options</c> makes it the session's reset default, so
    /// pooled connections keep it across <c>DISCARD ALL</c> resets with no extra round trip per query.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="connectionString" /> is <see langword="null" /> or whitespace.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="threshold" /> is not in <c>(0, 1]</c> (including <see cref="double.NaN" />).
    /// </exception>
    public static string WithWordSimilarityThreshold(
        string connectionString,
        double threshold = DefaultWordSimilarityThreshold
    )
    {
        Argument.IsNotNullOrWhiteSpace(connectionString);
        Argument.IsGreaterThan(threshold, 0d);
        Argument.IsLessThanOrEqualTo(threshold, 1d);

        var builder = new NpgsqlConnectionStringBuilder(connectionString);

        if (!string.IsNullOrWhiteSpace(builder.Options) && WordSimilarityThresholdOptionRegex.IsMatch(builder.Options))
        {
            return builder.ConnectionString;
        }

        var flag = string.Create(CultureInfo.InvariantCulture, $"-c pg_trgm.word_similarity_threshold={threshold:G}");

        builder.Options = string.IsNullOrWhiteSpace(builder.Options) ? flag : $"{flag} {builder.Options}";

        return builder.ConnectionString;
    }

    /// <summary>
    /// Verifies that the database named by <paramref name="connectionString" /> is ready for PostgreSQL search: that
    /// <c>pg_trgm</c> is installed and produces trigrams for non-ASCII UTF-8 text (catching a misconfigured
    /// <c>LC_CTYPE = 'C'</c> database), and when <paramref name="version" /> is supplied, that its Arabic normalization
    /// function is installed in <paramref name="schema" /> and returns the expected key.
    /// </summary>
    /// <param name="connectionString">The Npgsql connection string.</param>
    /// <param name="version">
    /// The Arabic search rule version to verify, or <see langword="null" /> to check only <c>pg_trgm</c> and UTF-8
    /// trigram support without requiring an <c>ar_norm</c> function. Defaults to <see cref="ArabicSearchVersion.V1" />.
    /// </param>
    /// <param name="schema">
    /// The schema holding the search function when <paramref name="version" /> is not <see langword="null" />. Defaults
    /// to <see cref="HeadlessStorageDefaults.Schema" />.
    /// </param>
    /// <param name="requireTrigrams">
    /// When <see langword="true" /> (the default), verifies that <c>pg_trgm</c> is installed on the <c>search_path</c>
    /// and produces trigrams for non-ASCII UTF-8 text. Set to <see langword="false" /> when the database does not use
    /// <c>pg_trgm</c>.
    /// </param>
    /// <param name="cancellationToken">Cancels the probe.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="connectionString" /> is blank, <paramref name="schema" /> is blank when
    /// <paramref name="version" /> is specified, or both <paramref name="version" /> is <see langword="null" /> and
    /// <paramref name="requireTrigrams" /> is <see langword="false" />.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="version" /> is not a defined version.</exception>
    /// <exception cref="InvalidOperationException">
    /// A required search function is missing or returns an unexpected key, <c>pg_trgm</c> is missing, or <c>pg_trgm</c>
    /// produces zero trigrams for non-ASCII UTF-8 text.
    /// </exception>
    public static async Task EnsureReadyAsync(
        string connectionString,
        ArabicSearchVersion? version = ArabicSearchVersion.V1,
        string schema = HeadlessStorageDefaults.Schema,
        bool requireTrigrams = true,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(connectionString);
        ValidateProbeArguments(version, schema, requireTrigrams);

        var failure = await CheckReadinessAsync(connectionString, version, schema, requireTrigrams, cancellationToken)
            .ConfigureAwait(false);

        if (failure is { } error)
        {
            throw new InvalidOperationException(error.Message, error.Exception);
        }
    }

    /// <summary>
    /// Verifies on <paramref name="connection" /> that PostgreSQL search is ready: that <c>pg_trgm</c> is installed and
    /// produces trigrams for non-ASCII UTF-8 text (catching a misconfigured <c>LC_CTYPE = 'C'</c> database), and when
    /// <paramref name="version" /> is supplied, that its Arabic normalization function is installed in
    /// <paramref name="schema" /> and returns the expected key.
    /// </summary>
    /// <param name="connection">The PostgreSQL database connection. Opened and closed only if not already open.</param>
    /// <param name="version">
    /// The Arabic search rule version to verify, or <see langword="null" /> to check only <c>pg_trgm</c> and UTF-8
    /// trigram support without requiring an <c>ar_norm</c> function. Defaults to <see cref="ArabicSearchVersion.V1" />.
    /// </param>
    /// <param name="schema">
    /// The schema holding the search function when <paramref name="version" /> is not <see langword="null" />. Defaults
    /// to <see cref="HeadlessStorageDefaults.Schema" />.
    /// </param>
    /// <param name="requireTrigrams">
    /// When <see langword="true" /> (the default), verifies that <c>pg_trgm</c> is installed on the <c>search_path</c>
    /// and produces trigrams for non-ASCII UTF-8 text. Set to <see langword="false" /> when the database does not use
    /// <c>pg_trgm</c>.
    /// </param>
    /// <param name="cancellationToken">Cancels the probe.</param>
    /// <exception cref="ArgumentNullException"><paramref name="connection" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="schema" /> is blank when <paramref name="version" /> is specified, or both
    /// <paramref name="version" /> is <see langword="null" /> and <paramref name="requireTrigrams" /> is
    /// <see langword="false" />.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="version" /> is not a defined version.</exception>
    /// <exception cref="InvalidOperationException">
    /// A required search function is missing or returns an unexpected key, <c>pg_trgm</c> is missing, or <c>pg_trgm</c>
    /// produces zero trigrams for non-ASCII UTF-8 text.
    /// </exception>
    public static async Task EnsureReadyAsync(
        DbConnection connection,
        ArabicSearchVersion? version = ArabicSearchVersion.V1,
        string schema = HeadlessStorageDefaults.Schema,
        bool requireTrigrams = true,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(connection);
        ValidateProbeArguments(version, schema, requireTrigrams);

        var failure = await CheckReadinessAsync(connection, version, schema, requireTrigrams, cancellationToken)
            .ConfigureAwait(false);

        if (failure is { } error)
        {
            throw new InvalidOperationException(error.Message, error.Exception);
        }
    }

    internal static void ValidateProbeArguments(ArabicSearchVersion? version, string schema, bool requireTrigrams)
    {
        if (version is { } definedVersion)
        {
            Argument.IsNotNullOrWhiteSpace(schema);
            _ = ArabicSearchRuleSet.For(definedVersion);
        }
        else if (!requireTrigrams)
        {
            throw new ArgumentException(
                "At least one readiness check must be enabled: specify a search version or set requireTrigrams to true.",
                nameof(requireTrigrams)
            );
        }
    }

    internal static async Task<ReadinessFailure?> CheckReadinessAsync(
        string connectionString,
        ArabicSearchVersion? version,
        string schema,
        bool requireTrigrams,
        CancellationToken cancellationToken
    )
    {
        await using var connection = PostgreSqlDialect.Instance.CreateConnection(connectionString);

        return await CheckReadinessAsync(connection, version, schema, requireTrigrams, cancellationToken)
            .ConfigureAwait(false);
    }

    internal static async Task<ReadinessFailure?> CheckReadinessAsync(
        DbConnection connection,
        ArabicSearchVersion? version,
        string schema,
        bool requireTrigrams,
        CancellationToken cancellationToken
    )
    {
        var opened = false;

        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            opened = true;
        }

        try
        {
            var qualifiedName = version is { } v ? PostgreSqlArabicSearchFunction.QualifiedName(schema, v) : null;
            var expectedKey = version is { } v2
                ? ArabicSearchNormalizer.Normalize(_ArabicNormalizationProbeInput, v2)
                : null;

            try
            {
                await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // False positive: schema is identifier-quoted by PostgreSqlDialect, function name comes from ArabicSearchVersion, and probe literals are compile-time constants.
                command.CommandText = (qualifiedName, requireTrigrams) switch
                {
                    (not null, true) =>
                        $"SELECT {qualifiedName}('{_ArabicNormalizationProbeInput}'), cardinality(show_trgm('{_Utf8TrigramProbeInput}'))",
                    (not null, false) => $"SELECT {qualifiedName}('{_ArabicNormalizationProbeInput}')",
                    (null, true) => $"SELECT cardinality(show_trgm('{_Utf8TrigramProbeInput}'))",
                    _ => throw new InvalidOperationException("No readiness probe selected."),
                };
#pragma warning restore CA2100

                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    return new ReadinessFailure("PostgreSQL search readiness probe returned no rows.", Exception: null);
                }

                var trigramOrdinal = 0;

                if (qualifiedName is not null)
                {
                    var normalized = await reader.IsDBNullAsync(0, cancellationToken).ConfigureAwait(false)
                        ? null
                        : reader.GetString(0);

                    if (!string.Equals(normalized, expectedKey, StringComparison.Ordinal))
                    {
                        return new ReadinessFailure(
                            $"PostgreSQL search function {qualifiedName} returned '{normalized ?? "<null>"}' for "
                                + $"'{_ArabicNormalizationProbeInput}', expected '{expectedKey}'.",
                            Exception: null
                        );
                    }

                    trigramOrdinal = 1;
                }

                if (requireTrigrams)
                {
                    var trigramCount = await reader
                        .IsDBNullAsync(trigramOrdinal, cancellationToken)
                        .ConfigureAwait(false)
                        ? 0
                        : Convert.ToInt32(reader.GetValue(trigramOrdinal), CultureInfo.InvariantCulture);

                    if (trigramCount <= 0)
                    {
                        return new ReadinessFailure(
                            "PostgreSQL pg_trgm produced zero trigrams for non-ASCII UTF-8 text. "
                                + "The database LC_CTYPE is likely 'C', which disables trigram indexing and "
                                + "word similarity for non-ASCII scripts. Recreate the database with a UTF-8 aware "
                                + "locale such as 'en_US.UTF-8' or 'C.UTF-8'.",
                            Exception: null
                        );
                    }
                }

                return null;
            }
            catch (PostgresException ex) when (ex.SqlState is "42883" or "3F000")
            {
                return await _DiagnoseMissingObjectAsync(
                        connection,
                        qualifiedName,
                        requireTrigrams,
                        ex,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            if (opened)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task<ReadinessFailure> _DiagnoseMissingObjectAsync(
        DbConnection connection,
        string? qualifiedName,
        bool requireTrigrams,
        PostgresException exception,
        CancellationToken cancellationToken
    )
    {
        if (qualifiedName is null)
        {
            return new ReadinessFailure(
                "PostgreSQL extension 'pg_trgm' is not installed on the search_path. "
                    + "Install it with 'CREATE EXTENSION pg_trgm' or apply the database migrations.",
                exception
            );
        }

        if (string.Equals(exception.SqlState, "3F000", StringComparison.Ordinal))
        {
            return new ReadinessFailure(
                $"PostgreSQL search function {qualifiedName} is missing (schema does not exist). "
                    + "Run 'resources provision' or apply the exported Headless schema script.",
                exception
            );
        }

        // Locale-independent lookup: avoids parsing localized PostgreSQL error messages.
        await using var lookup = connection.CreateCommand();
        lookup.CommandText = "SELECT to_regprocedure(@fn) IS NOT NULL, to_regprocedure('show_trgm(text)') IS NOT NULL";

        var fnParam = lookup.CreateParameter();
        fnParam.ParameterName = "fn";
        fnParam.Value = $"{qualifiedName}(text)";
        lookup.Parameters.Add(fnParam);

        await using var reader = await lookup.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var hasFunction =
                !await reader.IsDBNullAsync(0, cancellationToken).ConfigureAwait(false) && reader.GetBoolean(0);
            var hasTrgm =
                !await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false) && reader.GetBoolean(1);

            if (!hasFunction)
            {
                return new ReadinessFailure(
                    $"PostgreSQL search function {qualifiedName} is missing. "
                        + "Run 'resources provision' or apply the exported Headless schema script.",
                    exception
                );
            }

            if (requireTrigrams && !hasTrgm)
            {
                return new ReadinessFailure(
                    "PostgreSQL extension 'pg_trgm' is not installed on the search_path. "
                        + "Install it with 'CREATE EXTENSION pg_trgm' or apply the database migrations.",
                    exception
                );
            }
        }

        return new ReadinessFailure($"PostgreSQL search readiness check failed for {qualifiedName}.", exception);
    }

    [GeneratedRegex(
        @"(?:^|\s)(?:-c\s*|--)?pg_trgm\.word_similarity_threshold\s*=",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex WordSimilarityThresholdOptionRegex { get; }

    internal readonly record struct ReadinessFailure(string Message, Exception? Exception);
}
