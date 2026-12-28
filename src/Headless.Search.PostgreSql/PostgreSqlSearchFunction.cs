// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text;
using Headless.Checks;
using Headless.Sql.PostgreSql;

namespace Headless.Search.PostgreSql;

/// <summary>
/// Renders PostgreSQL identifier calls and idempotent <c>IMMUTABLE STRICT PARALLEL SAFE</c> SQL functions from any
/// <see cref="SearchRuleSet" />.
/// </summary>
public static class PostgreSqlSearchFunction
{
    /// <summary>
    /// Formats a PostgreSQL function reference, quoting both schema (when provided) and function name.
    /// </summary>
    /// <param name="schema">Optional schema name; <see langword="null" /> for an unqualified function name.</param>
    /// <param name="functionName">The PostgreSQL function name.</param>
    /// <returns>The formatted function reference (for example <c>"headless"."latin_norm_v1"</c>).</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="functionName" /> is blank, or <paramref name="schema" /> is provided and blank.
    /// </exception>
    public static string QualifiedName(string? schema, string functionName)
    {
        Argument.IsNotNullOrWhiteSpace(functionName);

        if (schema is not null)
        {
            Argument.IsNotNullOrWhiteSpace(schema);

            return PostgreSqlDialect.Instance.Qualify(schema, functionName);
        }

        return PostgreSqlDialect.Instance.Quote(functionName);
    }

    /// <summary>
    /// Formats a PostgreSQL function call against a column: <c>"schema"."fn"("column")</c> or <c>"fn"("column")</c>.
    /// Used for stored generated columns and <c>SET EXPRESSION</c> migrations.
    /// </summary>
    /// <param name="schema">Optional schema name; <see langword="null" /> for an unqualified function name.</param>
    /// <param name="functionName">The PostgreSQL function name.</param>
    /// <param name="column">The source column name.</param>
    /// <returns>The formatted SQL call expression.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="functionName" /> or <paramref name="column" /> is blank, or <paramref name="schema" /> is
    /// provided and blank.
    /// </exception>
    public static string Call(string? schema, string functionName, string column)
    {
        Argument.IsNotNullOrWhiteSpace(column);

        return $"{QualifiedName(schema, functionName)}({PostgreSqlDialect.Instance.Quote(column)})";
    }

    /// <summary>
    /// Renders the idempotent DDL that creates an <c>IMMUTABLE STRICT PARALLEL SAFE</c> PostgreSQL function for
    /// <paramref name="rules" /> when <paramref name="schema" /> lacks <paramref name="functionName" />.
    /// </summary>
    /// <param name="schema">The schema that will hold the function.</param>
    /// <param name="functionName">The unqualified PostgreSQL function name.</param>
    /// <param name="rules">The character-folding rule set to compile into SQL.</param>
    /// <returns>The idempotent DDL block.</returns>
    /// <remarks>
    /// Never uses <c>CREATE OR REPLACE</c>: stored generated columns and indexes depend on the function, and replacing
    /// its body would leave stored keys stale with no error. Ship rule changes under a new function name.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// <paramref name="schema" /> or <paramref name="functionName" /> is not a valid PostgreSQL identifier (at most 63
    /// ASCII identifier characters).
    /// </exception>
    /// <exception cref="ArgumentNullException"><paramref name="rules" /> is <see langword="null" />.</exception>
    public static string CreateSql(string schema, string functionName, SearchRuleSet rules)
    {
        return CreateSql(schema, functionName, rules, quoteFunctionName: true);
    }

    internal static void ValidateIdentifier(string identifier, string paramName)
    {
        Argument.IsNotNullOrWhiteSpace(identifier, paramName);

        if (
            identifier.Length > StorageIdentifier.PostgreSql.IdentifierMaxLength
            || !StorageIdentifier.PostgreSql.IdentifierPattern.IsMatch(identifier)
        )
        {
            throw new ArgumentException(
                $"'{identifier}' is not a valid PostgreSQL identifier (must start with an ASCII letter or underscore, "
                    + $"contain only ASCII letters, digits, or underscores, and be at most "
                    + $"{StorageIdentifier.PostgreSql.IdentifierMaxLength} characters).",
                paramName
            );
        }
    }

    internal static string CreateSql(
        string schema,
        string functionName,
        SearchRuleSet rules,
        bool quoteFunctionName,
        bool checkArgTypes = true
    )
    {
        ValidateIdentifier(schema, nameof(schema));
        ValidateIdentifier(functionName, nameof(functionName));
        Argument.IsNotNull(rules);

        // translate() deletes each source character that has no counterpart in the target string, so the deletions
        // follow the mappings in the source string. Rows are sorted so the rendered SQL, and so the step checksum,
        // depends only on the rules.
        var mappings = rules.Mappings.OrderBy(static m => m.Key).ToList();
        var from = string.Concat(mappings.Select(static m => m.Key)) + string.Concat(rules.Deletions);
        var to = string.Concat(mappings.Select(static m => m.Value));

        // Collation "C": PostgreSQL refuses regular expressions over a nondeterministic collation, and no step here
        // may depend on a locale.
        var expanded = "(value COLLATE \"C\")";

        foreach (var (source, result) in rules.Expansions.OrderBy(static e => e.Key))
        {
            expanded = $"replace({expanded}, {_Literal(source.ToString())}, {_Literal(result)})";
        }

        var separators = _Literal("[^" + _EscapeCharacterClass(rules.OutputAlphabet) + "]+");
        var tag = _DollarTag(functionName);
        var qualifiedName = quoteFunctionName
            ? PostgreSqlDialect.Instance.Qualify(schema, functionName)
            : $"{PostgreSqlDialect.Instance.Quote(schema)}.{functionName}";
        var argTypesClause = checkArgTypes ? " AND p.proargtypes = ARRAY['pg_catalog.text'::regtype]::oidvector" : "";

        return $"""
            DO ${tag}$
            BEGIN
                IF NOT EXISTS (
                    SELECT 1
                    FROM pg_catalog.pg_proc p
                    JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace
                    WHERE n.nspname = '{schema.Replace(
                "'",
                "''",
                StringComparison.Ordinal
            )}' AND p.proname = '{functionName.Replace("'", "''", StringComparison.Ordinal)}'{argTypesClause}
                ) THEN
                    CREATE FUNCTION {qualifiedName}(value text) RETURNS text
                        LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE
                        RETURN btrim(
                            regexp_replace(
                                translate(
                                    {expanded},
                                    {_Literal(from)},
                                    {_Literal(to)}
                                ),
                                {separators},
                                ' ',
                                'g'
                            ),
                            ' '
                        );
                END IF;
            END
            ${tag}$;
            """;
    }

    private static string _EscapeCharacterClass(IReadOnlyList<char> outputAlphabet)
    {
        var builder = new StringBuilder(outputAlphabet.Count);
        var hasHyphen = false;

        foreach (var c in outputAlphabet)
        {
            if (c == '-')
            {
                hasHyphen = true;

                continue;
            }

            if (c is '\\' or ']' or '^')
            {
                builder.Append('\\');
            }

            builder.Append(c);
        }

        // Placing '-' at the end of a PostgreSQL bracket expression makes it literal without ambiguity.
        if (hasHyphen)
        {
            builder.Append('-');
        }

        return builder.ToString();
    }

    private static string _DollarTag(string functionName)
    {
        var builder = new StringBuilder("headless_", "headless_".Length + functionName.Length);

        foreach (var c in functionName)
        {
            builder.Append(char.IsAsciiLetterOrDigit(c) || c == '_' ? c : '_');
        }

        return builder.ToString();
    }

    // A Unicode-escape literal keeps the SQL ASCII, so invisible characters (zero-width marks, bidi controls) stay
    // reviewable and no character can end the literal or start an escape. Letters and digits stay readable.
    private static string _Literal(string value)
    {
        var builder = new StringBuilder("U&'", (value.Length * 5) + 4);

        foreach (var c in value)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '[' or ']' or '^' or '+')
            {
                builder.Append(c);
            }
            else
            {
                builder.Append(CultureInfo.InvariantCulture, $"\\{(int)c:X4}");
            }
        }

        return builder.Append('\'').ToString();
    }
}
