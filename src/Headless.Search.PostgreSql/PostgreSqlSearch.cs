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
/// and any configured search normalization functions ready.
/// </summary>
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

    // Pure non-ASCII UTF-8 letters: under libc LC_CTYPE = 'C', pg_trgm ignores all non-ASCII letters and produces 0
    // trigrams (whereas a partially-ASCII word like "café" would still emit ASCII trigrams and mask the misconfiguration).
    private const string _Utf8TrigramProbeInput = "éàüö";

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
    /// Verifies that the database named by <paramref name="connectionString" /> has <c>pg_trgm</c> installed and
    /// produces trigrams for non-ASCII UTF-8 text (catching a misconfigured <c>LC_CTYPE = 'C'</c> database).
    /// </summary>
    /// <param name="connectionString">The Npgsql connection string.</param>
    /// <param name="cancellationToken">Cancels the probe.</param>
    /// <exception cref="ArgumentException"><paramref name="connectionString" /> is blank.</exception>
    /// <exception cref="InvalidOperationException">
    /// <c>pg_trgm</c> is missing or produces zero trigrams for non-ASCII UTF-8 text.
    /// </exception>
    public static Task EnsureReadyAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        return _EnsureReadyAsync(connectionString, BuildPlan(configure: null), cancellationToken);
    }

    /// <summary>
    /// Verifies that the database named by <paramref name="connectionString" /> satisfies the readiness checks
    /// configured by <paramref name="configure" />: <c>pg_trgm</c> UTF-8 trigram support and any configured SQL
    /// normalization functions.
    /// </summary>
    /// <param name="connectionString">The Npgsql connection string.</param>
    /// <param name="configure">Configures the readiness checks to run.</param>
    /// <param name="cancellationToken">Cancels the probe.</param>
    /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="connectionString" /> is blank, the configured schema is blank, or no readiness checks are enabled.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// A configured search function is missing or returns an unexpected key, <c>pg_trgm</c> is missing, or
    /// <c>pg_trgm</c> produces zero trigrams for non-ASCII UTF-8 text.
    /// </exception>
    public static Task EnsureReadyAsync(
        string connectionString,
        Action<PostgreSqlSearchReadinessOptions> configure,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(configure);

        return _EnsureReadyAsync(connectionString, BuildPlan(configure), cancellationToken);
    }

    /// <summary>
    /// Verifies on <paramref name="connection" /> that <c>pg_trgm</c> is installed and produces trigrams for non-ASCII
    /// UTF-8 text (catching a misconfigured <c>LC_CTYPE = 'C'</c> database).
    /// </summary>
    /// <param name="connection">The PostgreSQL database connection. Opened and closed only if not already open.</param>
    /// <param name="cancellationToken">Cancels the probe.</param>
    /// <exception cref="ArgumentNullException"><paramref name="connection" /> is <see langword="null" />.</exception>
    /// <exception cref="InvalidOperationException">
    /// <c>pg_trgm</c> is missing or produces zero trigrams for non-ASCII UTF-8 text.
    /// </exception>
    public static Task EnsureReadyAsync(DbConnection connection, CancellationToken cancellationToken = default)
    {
        return _EnsureReadyAsync(connection, BuildPlan(configure: null), cancellationToken);
    }

    /// <summary>
    /// Verifies on <paramref name="connection" /> that PostgreSQL satisfies the readiness checks configured by
    /// <paramref name="configure" />: <c>pg_trgm</c> UTF-8 trigram support and any configured SQL normalization
    /// functions.
    /// </summary>
    /// <param name="connection">The PostgreSQL database connection. Opened and closed only if not already open.</param>
    /// <param name="configure">Configures the readiness checks to run.</param>
    /// <param name="cancellationToken">Cancels the probe.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="connection" /> or <paramref name="configure" /> is <see langword="null" />.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// The configured schema is blank, or no readiness checks are enabled.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// A configured search function is missing or returns an unexpected key, <c>pg_trgm</c> is missing, or
    /// <c>pg_trgm</c> produces zero trigrams for non-ASCII UTF-8 text.
    /// </exception>
    public static Task EnsureReadyAsync(
        DbConnection connection,
        Action<PostgreSqlSearchReadinessOptions> configure,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(configure);

        return _EnsureReadyAsync(connection, BuildPlan(configure), cancellationToken);
    }

    internal static ReadinessPlan BuildPlan(Action<PostgreSqlSearchReadinessOptions>? configure)
    {
        var options = new PostgreSqlSearchReadinessOptions();
        configure?.Invoke(options);

        if (options.Schema is not null)
        {
            Argument.IsNotNullOrWhiteSpace(options.Schema);
        }

        if (!options.RequireTrigrams && options.Functions.Count == 0)
        {
            throw new ArgumentException(
                "At least one readiness check must be enabled: keep RequireTrigrams enabled or register at least one function probe.",
                nameof(configure)
            );
        }

        return new ReadinessPlan(options.Schema, options.RequireTrigrams, [.. options.Functions]);
    }

    internal static async Task<ReadinessFailure?> CheckReadinessAsync(
        string connectionString,
        ReadinessPlan plan,
        string fallbackSchema,
        CancellationToken cancellationToken
    )
    {
        await using var connection = PostgreSqlDialect.Instance.CreateConnection(connectionString);

        return await CheckReadinessAsync(connection, plan, fallbackSchema, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<ReadinessFailure?> CheckReadinessAsync(
        DbConnection connection,
        ReadinessPlan plan,
        string fallbackSchema,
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
            var resolved = new List<ResolvedFunctionProbe>(plan.Functions.Count);
            var projections = new List<string>(plan.Functions.Count + (plan.RequireTrigrams ? 1 : 0));

            await using var command = connection.CreateCommand();

            for (var i = 0; i < plan.Functions.Count; i++)
            {
                var probe = plan.Functions[i];
                var schema = probe.Schema ?? plan.DefaultSchema ?? fallbackSchema;
                Argument.IsNotNullOrWhiteSpace(schema);

                var qualifiedName =
                    $"{PostgreSqlDialect.Instance.Quote(schema)}.{PostgreSqlDialect.Instance.Quote(probe.FunctionName)}";
                var paramName = string.Create(CultureInfo.InvariantCulture, $"p{i}");

                resolved.Add(new ResolvedFunctionProbe(qualifiedName, schema, probe));
                projections.Add(
                    probe.IsJsonbInput ? $"{qualifiedName}(@{paramName}::jsonb)" : $"{qualifiedName}(@{paramName})"
                );

                var parameter = command.CreateParameter();
                parameter.ParameterName = paramName;
                parameter.Value = probe.SampleInput;
                command.Parameters.Add(parameter);
            }

            if (plan.RequireTrigrams)
            {
                projections.Add("cardinality(show_trgm(@trgm))");

                var trgmParameter = command.CreateParameter();
                trgmParameter.ParameterName = "trgm";
                trgmParameter.Value = _Utf8TrigramProbeInput;
                command.Parameters.Add(trgmParameter);
            }

            if (!opened && connection is NpgsqlConnection)
            {
                // On a caller-supplied open connection, probe catalog existence before calling the functions so a
                // missing schema, function, or extension never aborts an active PostgreSQL transaction.
                var missing = await _CheckCatalogExistenceAsync(
                        connection,
                        resolved,
                        plan.RequireTrigrams,
                        exception: null,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                if (missing is not null)
                {
                    return missing;
                }
            }

            try
            {
#pragma warning disable CA2100 // Schema and function identifiers are identifier-quoted by PostgreSqlDialect; all probe inputs are bound as SQL parameters.
                command.CommandText = $"SELECT {string.Join(", ", projections)}";
#pragma warning restore CA2100

                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    return new ReadinessFailure("PostgreSQL search readiness probe returned no rows.", Exception: null);
                }

                for (var i = 0; i < resolved.Count; i++)
                {
                    var item = resolved[i];
                    var normalized = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
                        ? null
                        : reader.GetString(i);

                    if (!string.Equals(normalized, item.Probe.ExpectedOutput, StringComparison.Ordinal))
                    {
                        return new ReadinessFailure(
                            $"PostgreSQL search function {item.QualifiedName} returned '{normalized ?? "<null>"}' for "
                                + $"'{item.Probe.SampleInput}', expected '{item.Probe.ExpectedOutput}'.",
                            Exception: null
                        );
                    }
                }

                if (plan.RequireTrigrams)
                {
                    var trigramOrdinal = resolved.Count;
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
                        resolved,
                        plan.RequireTrigrams,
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

    private static async Task _EnsureReadyAsync(
        string connectionString,
        ReadinessPlan plan,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(connectionString);

        var failure = await CheckReadinessAsync(
                connectionString,
                plan,
                HeadlessStorageDefaults.Schema,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (failure is { } error)
        {
            throw new InvalidOperationException(error.Message, error.Exception);
        }
    }

    private static async Task _EnsureReadyAsync(
        DbConnection connection,
        ReadinessPlan plan,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(connection);

        var failure = await CheckReadinessAsync(connection, plan, HeadlessStorageDefaults.Schema, cancellationToken)
            .ConfigureAwait(false);

        if (failure is { } error)
        {
            throw new InvalidOperationException(error.Message, error.Exception);
        }
    }

    private static async Task<ReadinessFailure> _DiagnoseMissingObjectAsync(
        DbConnection connection,
        List<ResolvedFunctionProbe> resolved,
        bool requireTrigrams,
        PostgresException exception,
        CancellationToken cancellationToken
    )
    {
        if (resolved.Count == 0)
        {
            return new ReadinessFailure(
                "PostgreSQL extension 'pg_trgm' is not installed on the search_path. "
                    + "Install it with 'CREATE EXTENSION pg_trgm' or apply the database migrations.",
                exception
            );
        }

        try
        {
            var missing = await _CheckCatalogExistenceAsync(
                    connection,
                    resolved,
                    requireTrigrams,
                    exception,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (missing is not null)
            {
                return missing.Value;
            }
        }
        catch (PostgresException diagnosticEx)
            when (string.Equals(diagnosticEx.SqlState, "25P02", StringComparison.Ordinal))
        {
            // The caller's transaction was aborted by the failed probe; keep the original missing-object exception.
        }

        return new ReadinessFailure(
            $"PostgreSQL search readiness check failed for {string.Join(", ", resolved.Select(static r => r.QualifiedName))}.",
            exception
        );
    }

    private static async Task<ReadinessFailure?> _CheckCatalogExistenceAsync(
        DbConnection connection,
        List<ResolvedFunctionProbe> resolved,
        bool requireTrigrams,
        PostgresException? exception,
        CancellationToken cancellationToken
    )
    {
        // Locale-independent lookup: avoids parsing localized PostgreSQL error messages and handles missing schemas
        // without throwing (to_regprocedure / to_regnamespace return NULL when the object or schema does not exist).
        await using var lookup = connection.CreateCommand();
        var checks = new List<string>((resolved.Count * 2) + (requireTrigrams ? 1 : 0));

        for (var i = 0; i < resolved.Count; i++)
        {
            var fnParamName = string.Create(CultureInfo.InvariantCulture, $"fn{i}");
            var nsParamName = string.Create(CultureInfo.InvariantCulture, $"ns{i}");

            checks.Add($"to_regprocedure(@{fnParamName}) IS NOT NULL");
            checks.Add($"to_regnamespace(@{nsParamName}) IS NOT NULL");

            var fnParam = lookup.CreateParameter();
            fnParam.ParameterName = fnParamName;
            var argType = resolved[i].Probe.IsJsonbInput ? "jsonb" : "text";
            fnParam.Value = $"{resolved[i].QualifiedName}({argType})";
            lookup.Parameters.Add(fnParam);

            var nsParam = lookup.CreateParameter();
            nsParam.ParameterName = nsParamName;
            nsParam.Value = PostgreSqlDialect.Instance.Quote(resolved[i].Schema);
            lookup.Parameters.Add(nsParam);
        }

        if (requireTrigrams)
        {
            checks.Add("to_regprocedure('show_trgm(text)') IS NOT NULL");
        }

#pragma warning disable CA2100 // Projection list contains only internally generated parameter placeholders.
        lookup.CommandText = $"SELECT {string.Join(", ", checks)}";
#pragma warning restore CA2100

        await using var reader = await lookup.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            for (var i = 0; i < resolved.Count; i++)
            {
                var hasFunction =
                    !await reader.IsDBNullAsync(i * 2, cancellationToken).ConfigureAwait(false)
                    && reader.GetBoolean(i * 2);
                var hasSchema =
                    !await reader.IsDBNullAsync((i * 2) + 1, cancellationToken).ConfigureAwait(false)
                    && reader.GetBoolean((i * 2) + 1);

                if (!hasSchema)
                {
                    return new ReadinessFailure(
                        $"PostgreSQL search function {resolved[i].QualifiedName} is missing (schema does not exist). "
                            + "Run 'resources provision' or apply the exported Headless schema script.",
                        exception
                    );
                }

                if (!hasFunction)
                {
                    return new ReadinessFailure(
                        $"PostgreSQL search function {resolved[i].QualifiedName} is missing. "
                            + "Run 'resources provision' or apply the exported Headless schema script.",
                        exception
                    );
                }
            }

            if (requireTrigrams)
            {
                var trgmOrdinal = resolved.Count * 2;
                var hasTrgm =
                    !await reader.IsDBNullAsync(trgmOrdinal, cancellationToken).ConfigureAwait(false)
                    && reader.GetBoolean(trgmOrdinal);

                if (!hasTrgm)
                {
                    return new ReadinessFailure(
                        "PostgreSQL extension 'pg_trgm' is not installed on the search_path. "
                            + "Install it with 'CREATE EXTENSION pg_trgm' or apply the database migrations.",
                        exception
                    );
                }
            }
        }

        return null;
    }

    [GeneratedRegex(
        @"(?:^|\s)(?:-c\s*|--)?pg_trgm\.word_similarity_threshold\s*=",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: Timeout.Infinite
    )]
    private static partial Regex WordSimilarityThresholdOptionRegex { get; }

    internal sealed record ReadinessPlan(
        string? DefaultSchema,
        bool RequireTrigrams,
        IReadOnlyList<PostgreSqlSearchFunctionProbe> Functions
    );

    internal readonly record struct ReadinessFailure(string Message, Exception? Exception);

    private readonly record struct ResolvedFunctionProbe(
        string QualifiedName,
        string Schema,
        PostgreSqlSearchFunctionProbe Probe
    );
}
