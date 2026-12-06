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
/// Runtime helpers for PostgreSQL Arabic search: setting the session's <c>pg_trgm</c> word-similarity threshold and
/// verifying that a database has the search function and UTF-8-aware trigram indexing ready.
/// </summary>
[PublicAPI]
public static partial class PostgreSqlArabicSearch
{
    /// <summary>
    /// The recommended session default for PostgreSQL's <c>pg_trgm.word_similarity_threshold</c> when matching Arabic
    /// words with <c>ArabicSearchMatchMode.WordSimilarity</c>.
    /// </summary>
    /// <remarks>
    /// PostgreSQL's built-in default (<c>0.6</c>) misses common single-character typos on short Arabic words (for
    /// example <c>ابرهيم</c> against <c>ابراهيم</c> scores <c>0.5</c>). <c>0.5</c> raises single-typo recall without
    /// the high false-positive rate of lower thresholds.
    /// </remarks>
    public const double DefaultWordSimilarityThreshold = 0.5;

    private const string _NormalizationProbeInput = "أحمد";
    private const string _TrigramProbeInput = "محمد";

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
    /// Verifies that the database named by <paramref name="connectionString" /> has <paramref name="version" />'s
    /// Arabic search function installed in <paramref name="schema" />, and optionally that <c>pg_trgm</c> produces
    /// non-empty trigrams for Arabic text (catching a misconfigured <c>LC_CTYPE = 'C'</c> database).
    /// </summary>
    /// <param name="connectionString">The Npgsql connection string.</param>
    /// <param name="version">The rule version to verify. Defaults to <see cref="ArabicSearchVersion.V1" />.</param>
    /// <param name="schema">
    /// The schema holding the search function. Defaults to <see cref="HeadlessStorageDefaults.Schema" />.
    /// </param>
    /// <param name="requireTrigrams">
    /// When <see langword="true" /> (the default), also verifies that <c>pg_trgm</c> is installed on the
    /// <c>search_path</c> and produces trigrams for Arabic text. Set to <see langword="false" /> when the database does
    /// not use <c>pg_trgm</c>.
    /// </param>
    /// <param name="cancellationToken">Cancels the probe.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="connectionString" /> or <paramref name="schema" /> is <see langword="null" /> or whitespace.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="version" /> is not a defined version.</exception>
    /// <exception cref="InvalidOperationException">
    /// The search function is missing or returns an unexpected key, <c>pg_trgm</c> is missing, or <c>pg_trgm</c>
    /// produces zero trigrams for Arabic text.
    /// </exception>
    public static async Task EnsureReadyAsync(
        string connectionString,
        ArabicSearchVersion version = ArabicSearchVersion.V1,
        string schema = HeadlessStorageDefaults.Schema,
        bool requireTrigrams = true,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(connectionString);
        Argument.IsNotNullOrWhiteSpace(schema);
        _ = ArabicSearchRuleSet.For(version);

        var failure = await CheckReadinessAsync(connectionString, version, schema, requireTrigrams, cancellationToken)
            .ConfigureAwait(false);

        if (failure is { } error)
        {
            throw new InvalidOperationException(error.Message, error.Exception);
        }
    }

    /// <summary>
    /// Verifies on <paramref name="connection" /> that <paramref name="version" />'s Arabic search function is
    /// installed in <paramref name="schema" />, and optionally that <c>pg_trgm</c> produces non-empty trigrams for
    /// Arabic text (catching a misconfigured <c>LC_CTYPE = 'C'</c> database).
    /// </summary>
    /// <param name="connection">The PostgreSQL database connection. Opened and closed only if not already open.</param>
    /// <param name="version">The rule version to verify. Defaults to <see cref="ArabicSearchVersion.V1" />.</param>
    /// <param name="schema">
    /// The schema holding the search function. Defaults to <see cref="HeadlessStorageDefaults.Schema" />.
    /// </param>
    /// <param name="requireTrigrams">
    /// When <see langword="true" /> (the default), also verifies that <c>pg_trgm</c> is installed on the
    /// <c>search_path</c> and produces trigrams for Arabic text. Set to <see langword="false" /> when the database does
    /// not use <c>pg_trgm</c>.
    /// </param>
    /// <param name="cancellationToken">Cancels the probe.</param>
    /// <exception cref="ArgumentNullException"><paramref name="connection" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="schema" /> is <see langword="null" /> or whitespace.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="version" /> is not a defined version.</exception>
    /// <exception cref="InvalidOperationException">
    /// The search function is missing or returns an unexpected key, <c>pg_trgm</c> is missing, or <c>pg_trgm</c>
    /// produces zero trigrams for Arabic text.
    /// </exception>
    public static async Task EnsureReadyAsync(
        DbConnection connection,
        ArabicSearchVersion version = ArabicSearchVersion.V1,
        string schema = HeadlessStorageDefaults.Schema,
        bool requireTrigrams = true,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(connection);
        Argument.IsNotNullOrWhiteSpace(schema);
        _ = ArabicSearchRuleSet.For(version);

        var failure = await CheckReadinessAsync(connection, version, schema, requireTrigrams, cancellationToken)
            .ConfigureAwait(false);

        if (failure is { } error)
        {
            throw new InvalidOperationException(error.Message, error.Exception);
        }
    }

    internal static async Task<ReadinessFailure?> CheckReadinessAsync(
        string connectionString,
        ArabicSearchVersion version,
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
        ArabicSearchVersion version,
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
            var qualifiedName = PostgreSqlArabicSearchFunction.QualifiedName(schema, version);
            var expectedKey = ArabicSearchNormalizer.Normalize(_NormalizationProbeInput, version);

            try
            {
                await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // False positive: schema is identifier-quoted by PostgreSqlDialect, function name comes from ArabicSearchVersion, and probe literals are compile-time constants.
                command.CommandText = requireTrigrams
                    ? $"SELECT {qualifiedName}('{_NormalizationProbeInput}'), cardinality(show_trgm('{_TrigramProbeInput}'))"
                    : $"SELECT {qualifiedName}('{_NormalizationProbeInput}')";
#pragma warning restore CA2100

                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    return new ReadinessFailure(
                        $"PostgreSQL Arabic search probe for {qualifiedName} returned no rows.",
                        Exception: null
                    );
                }

                var normalized = await reader.IsDBNullAsync(0, cancellationToken).ConfigureAwait(false)
                    ? null
                    : reader.GetString(0);

                if (!string.Equals(normalized, expectedKey, StringComparison.Ordinal))
                {
                    return new ReadinessFailure(
                        $"PostgreSQL Arabic search function {qualifiedName} returned '{normalized ?? "<null>"}' for "
                            + $"'{_NormalizationProbeInput}', expected '{expectedKey}'.",
                        Exception: null
                    );
                }

                if (requireTrigrams)
                {
                    var trigramCount = await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false)
                        ? 0
                        : Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture);

                    if (trigramCount <= 0)
                    {
                        return new ReadinessFailure(
                            $"PostgreSQL pg_trgm produced zero trigrams for Arabic text ('{_TrigramProbeInput}'). "
                                + "The database LC_CTYPE is likely 'C', which disables Arabic trigram indexing and "
                                + "word similarity. Recreate the database with a UTF-8 aware locale such as "
                                + "'en_US.UTF-8' or 'C.UTF-8'.",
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
        string qualifiedName,
        bool requireTrigrams,
        PostgresException exception,
        CancellationToken cancellationToken
    )
    {
        if (string.Equals(exception.SqlState, "3F000", StringComparison.Ordinal))
        {
            return new ReadinessFailure(
                $"PostgreSQL Arabic search function {qualifiedName} is missing (schema does not exist). "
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
                    $"PostgreSQL Arabic search function {qualifiedName} is missing. "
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

        return new ReadinessFailure($"PostgreSQL Arabic search readiness check failed for {qualifiedName}.", exception);
    }

    [GeneratedRegex(
        @"(?:^|\s)(?:-c\s*|--)?pg_trgm\.word_similarity_threshold\s*=",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex WordSimilarityThresholdOptionRegex { get; }

    internal readonly record struct ReadinessFailure(string Message, Exception? Exception);
}
