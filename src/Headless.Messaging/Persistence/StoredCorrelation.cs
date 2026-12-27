// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Persistence;

/// <summary>
/// The correlation and causation ids a store keeps in columns of their own, so a lookup seeks an index instead of
/// reading envelopes.
/// </summary>
internal static class StoredCorrelation
{
    /// <summary>
    /// The longest id a column holds. A longer id, or one that cannot round-trip through every database column
    /// (containing a NUL character or an unpaired UTF-16 surrogate), is stored as <see langword="null"/>, never cut
    /// short: a sized parameter truncates silently on SQL Server, and a prefix would make the row findable by an id it
    /// never carried.
    /// </summary>
    public const int MaxLength = 200;

    /// <summary>
    /// Returns whether <paramref name="value"/> fits in the correlation and causation columns across every storage
    /// provider: non-empty, at most <see cref="MaxLength"/> characters, with no NUL character (which PostgreSQL rejects
    /// with SQLSTATE 22021) and no unpaired UTF-16 surrogate (which Npgsql rejects and SqlClient rewrites to U+FFFD).
    /// Leading and trailing spaces are allowed because correlation queries compare ordinally and never trim.
    /// </summary>
    public static bool CanStore(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength)
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];

            if (c == '\0')
            {
                return false;
            }

            if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                i++;
                continue;
            }

            if (char.IsSurrogate(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Returns the correlation id <paramref name="headers"/> carry, or <see langword="null"/> when it is absent or
    /// cannot be stored in the column.
    /// </summary>
    public static string? CorrelationId(IDictionary<string, string?> headers) => _Of(headers, Headers.CorrelationId);

    /// <summary>
    /// Returns the causation id <paramref name="headers"/> carry, or <see langword="null"/> when it is absent or
    /// cannot be stored in the column.
    /// </summary>
    public static string? CausationId(IDictionary<string, string?> headers) => _Of(headers, Headers.CausationId);

    private static string? _Of(IDictionary<string, string?> headers, string name)
    {
        return headers.TryGetValue(name, out var value) && CanStore(value) ? value : null;
    }
}
