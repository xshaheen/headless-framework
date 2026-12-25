// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Logging;

/// <summary>
/// Finds the sensitive parts of a text without replacing them, so several scanners can look at the same original text and
/// their overlapping matches are masked as one.
/// </summary>
/// <remarks>
/// Register a group with <c>AddHeadlessRedaction(setup =&gt; setup.MaskText([scanner, …], replacement, scope))</c>. Use
/// <see cref="RegexLogTextScanner"/> for a pattern. An implementation is called from several threads at once.
/// </remarks>
[PublicAPI]
public interface ILogTextScanner
{
    /// <summary>Returns the ranges of <paramref name="text"/> to mask, in any order, or an empty list when nothing matched.</summary>
    /// <remarks>
    /// Return <c>[]</c> when nothing matched: it allocates nothing, and this runs on every scanned string. An empty
    /// range masks nothing. When this method throws, or a range ends outside the text, the whole text is replaced.
    /// </remarks>
    /// <param name="text">The original text, before any scanner of the group changed it.</param>
    /// <returns>The ranges to mask.</returns>
    IReadOnlyList<Range> Scan(ReadOnlySpan<char> text);
}
