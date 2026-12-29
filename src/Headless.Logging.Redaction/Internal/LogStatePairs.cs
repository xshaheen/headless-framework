// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;

namespace Headless.Logging.Internal;

/// <summary>Reads key-value pairs out of a log or scope state so every logger stage handles the same shapes.</summary>
internal static class LogStatePairs
{
    /// <summary>
    /// Returns <see langword="true"/> with the state's pairs when <paramref name="state"/> is a list or enumerable of
    /// key-value pairs: an <see cref="IReadOnlyList{T}"/> is returned as is, and any other enumerable of pairs is copied
    /// once.
    /// </summary>
    public static bool TryRead<TState>(
        TState state,
        [NotNullWhen(true)] out IReadOnlyList<KeyValuePair<string, object?>>? values
    )
    {
        values = state switch
        {
            IReadOnlyList<KeyValuePair<string, object?>> list => list,
            IEnumerable<KeyValuePair<string, object?>> pairs => [.. pairs],
            // KeyValuePair is a struct, so a string-valued dictionary is not covariant with the object-valued case.
            IEnumerable<KeyValuePair<string, string>> pairs =>
            [
                .. pairs.Select(static pair => new KeyValuePair<string, object?>(pair.Key, pair.Value)),
            ],
            _ => null,
        };

        return values is not null;
    }
}
