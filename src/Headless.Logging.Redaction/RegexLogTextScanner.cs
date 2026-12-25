// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using Headless.Checks;

namespace Headless.Logging;

/// <summary>An <see cref="ILogTextScanner"/> that finds every match of a pattern.</summary>
/// <remarks>
/// Give the pattern a match timeout, because it runs on every scanned string: a timed-out match replaces the whole text.
/// One pattern's matches never overlap each other, as with <see cref="Regex.Matches(string)"/>.
/// </remarks>
/// <param name="pattern">The shape to find.</param>
/// <exception cref="ArgumentNullException"><paramref name="pattern"/> is <see langword="null"/>.</exception>
[PublicAPI]
public sealed class RegexLogTextScanner(Regex pattern) : ILogTextScanner
{
    private readonly Regex _pattern = Argument.IsNotNull(pattern);

    /// <inheritdoc />
    /// <exception cref="RegexMatchTimeoutException">The pattern exceeded its match timeout.</exception>
    public IReadOnlyList<Range> Scan(ReadOnlySpan<char> text)
    {
        List<Range>? ranges = null;

        foreach (var match in _pattern.EnumerateMatches(text))
        {
            ranges ??= [];
            ranges.Add(match.Index..(match.Index + match.Length));
        }

        if (ranges is null)
        {
            // Not a conditional expression: its type would be List<Range>, and [] would allocate one on every scan.
            return [];
        }

        return ranges;
    }
}
