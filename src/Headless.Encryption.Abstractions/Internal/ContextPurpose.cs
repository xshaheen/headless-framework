// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Encryption.Internal;

internal static class ContextPurpose
{
    /// <summary>Returns <paramref name="purpose" /> when it is non-blank, well-formed UTF-16.</summary>
    /// <remarks>
    /// The purpose is UTF-8 encoded into the subkey derivation and the authenticated data. The lenient encoder turns
    /// every lone surrogate into U+FFFD, so <c>"a\uD800"</c> and <c>"a\uDC00"</c> would select one subkey and a value
    /// encrypted under one would decrypt under the other.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// <paramref name="purpose" /> is <see langword="null" />, white space, or contains a lone surrogate.
    /// </exception>
    public static string Validate(string purpose)
    {
        Argument.IsNotNullOrWhiteSpace(purpose);

        for (var i = 0; i < purpose.Length; i++)
        {
            var c = purpose[i];

            if (char.IsHighSurrogate(c) && i + 1 < purpose.Length && char.IsLowSurrogate(purpose[i + 1]))
            {
                i++;

                continue;
            }

            if (char.IsSurrogate(c))
            {
                throw new ArgumentException(
                    "The purpose is not valid UTF-16: it contains a lone surrogate.",
                    nameof(purpose)
                );
            }
        }

        return purpose;
    }
}
