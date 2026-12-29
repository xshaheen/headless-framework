// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;

namespace Tests;

/// <summary>Classifies a captured command by the statement it runs, across the providers the harness covers.</summary>
public static partial class SqlStatementKind
{
    /// <summary>Whether <paramref name="commandText"/> is an <c>UPDATE</c> statement.</summary>
    public static bool IsUpdate(string commandText) => Is(commandText, "UPDATE");

    /// <summary>Whether <paramref name="commandText"/> is a <paramref name="verb"/> statement.</summary>
    public static bool Is(string commandText, string verb)
    {
        // A statement that reads the store clock starts with the dialect's declaration of it, not with its verb.
        var body = commandText.AsSpan().TrimStart();

        foreach (var match in _ClockPreamble.EnumerateMatches(body))
        {
            body = body[match.Length..].TrimStart();
        }

        return body.StartsWith(verb, StringComparison.Ordinal);
    }

    /// <summary>Whether <paramref name="commandText"/> changes rows of a table.</summary>
    public static bool IsWrite(string commandText) => _Write.IsMatch(commandText);

    [GeneratedRegex(
        @"^(WITH clock AS MATERIALIZED \(SELECT clock_timestamp\(\) AS now\)|DECLARE @now [^;]+;)",
        RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex _ClockPreamble { get; }

    // Row locks (FOR UPDATE, FOR NO KEY UPDATE) and SQL Server table variables are not writes. A write can sit inside
    // a common table expression, so the verb is searched for anywhere in the command.
    [GeneratedRegex(
        @"(?<!\b(FOR|KEY)\s+)\b(INSERT\s+INTO|UPDATE|DELETE\s+FROM|DELETE|MERGE)\s+(?!@|SKIP\b|SET\b|OF\b|NOWAIT\b)[\w""\[\(]",
        RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex _Write { get; }
}
