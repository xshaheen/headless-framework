// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Logging.Internal;

/// <summary>
/// A redactor that can look for a match in a span, so a number with no match is scanned without allocating its text.
/// </summary>
internal interface ISpanLogTextRedactor : ILogTextRedactor
{
    /// <summary>
    /// Whether <see cref="ILogTextRedactor.Redact"/> may change <paramref name="text"/>. Never throws for a failed scan:
    /// it returns <see langword="true"/>, so <see cref="ILogTextRedactor.Redact"/> runs and withholds the text.
    /// </summary>
    bool IsMatch(ReadOnlySpan<char> text);
}
