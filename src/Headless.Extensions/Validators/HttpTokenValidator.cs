// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;

namespace Headless.Validators;

/// <summary>Validates RFC 9110 HTTP tokens (such as header names and RFC 6265 cookie names).</summary>
public static class HttpTokenValidator
{
    // RFC 9110 §5.6.2 tchar = "!" / "#" / "$" / "%" / "&" / "'" / "*" / "+" / "-" / "." / "^" / "_" / "`" / "|" / "~" / DIGIT / ALPHA
    private static readonly SearchValues<char> _TokenChars = SearchValues.Create(
        "!#$%&'*+-.0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ^_`abcdefghijklmnopqrstuvwxyz|~"
    );

    /// <summary>
    /// Checks whether <paramref name="value"/> is a non-empty RFC 9110 HTTP token (one or more ASCII letters, digits,
    /// or <c>!#$%&amp;'*+-.^_`|~</c> characters).
    /// </summary>
    /// <param name="value">The value to validate.</param>
    /// <returns><see langword="true"/> if <paramref name="value"/> is a valid HTTP token; otherwise, <see langword="false"/>.</returns>
    public static bool IsValid(string? value)
    {
        return !string.IsNullOrEmpty(value) && !value.AsSpan().ContainsAnyExcept(_TokenChars);
    }
}
