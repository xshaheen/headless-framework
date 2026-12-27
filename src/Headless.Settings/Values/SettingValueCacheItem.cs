// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Settings;

/// <summary>Cached representation of a single setting value for a specific provider and key.</summary>
public sealed record SettingValueCacheItem
{
    private const string _Prefix = "settings:p";

    /// <summary>Creates an entry holding <paramref name="value"/> under a new <see cref="Stamp"/>.</summary>
    public SettingValueCacheItem(string? value)
    {
        Value = value;
    }

    /// <summary>Gets the cached setting value, or <see langword="null"/> if no value was stored.</summary>
    public string? Value { get; }

    /// <summary>
    /// Tells this write apart from every other write of an equal value. A writer swaps an entry only while it still
    /// holds the exact write it read, so a slow writer cannot overwrite a newer entry that happens to hold the value it
    /// read. A new entry gets a random stamp; deserialization restores the stored one.
    /// </summary>
    public Guid Stamp { get; init; } = Guid.NewGuid();

    /// <summary>Computes the cache key for a setting value entry.</summary>
    /// <param name="name">The setting name.</param>
    /// <param name="providerName">The provider name (e.g. <c>Global</c>, <c>Tenant</c>).</param>
    /// <param name="providerKey">The provider-scoped key, or <see langword="null"/> for global providers.</param>
    /// <returns>A deterministic cache key string.</returns>
    public static string CalculateCacheKey(string name, string providerName, string? providerKey)
    {
        Argument.IsNotNull(name);
        Argument.IsNotNull(providerName);

        return providerKey is null
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{_Prefix}{providerName.Length}:{providerName}:k-,n{name.Length}:{name}"
            )
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{_Prefix}{providerName.Length}:{providerName}:k{providerKey.Length}:{providerKey},n{name.Length}:{name}"
            );
    }

    /// <summary>Extracts the setting name from a cache key produced by <see cref="CalculateCacheKey"/>.</summary>
    /// <param name="cacheKey">The cache key to parse.</param>
    /// <returns>The setting name, or <see langword="null"/> if the key does not match the expected format.</returns>
    public static string? GetSettingNameFromCacheKey(string cacheKey)
    {
        if (cacheKey is null || !cacheKey.StartsWith(_Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var span = cacheKey.AsSpan(_Prefix.Length);

        if (!_TrySkipSegment(ref span, ":k", allowNull: false) || !_TrySkipSegment(ref span, ",n", allowNull: true))
        {
            return null;
        }

        var colon = span.IndexOf(':');

        if (
            colon <= 0
            || !int.TryParse(span[..colon], NumberStyles.None, CultureInfo.InvariantCulture, out var nameLength)
        )
        {
            return null;
        }

        var remainder = span[(colon + 1)..];

        return remainder.Length == nameLength ? remainder.ToString() : null;
    }

    private static bool _TrySkipSegment(ref ReadOnlySpan<char> span, ReadOnlySpan<char> delimiter, bool allowNull)
    {
        if (allowNull && span.StartsWith('-'))
        {
            span = span[1..];
        }
        else
        {
            var colon = span.IndexOf(':');

            if (
                colon <= 0
                || !int.TryParse(span[..colon], NumberStyles.None, CultureInfo.InvariantCulture, out var length)
            )
            {
                return false;
            }

            var afterColon = span[(colon + 1)..];

            if (afterColon.Length < length)
            {
                return false;
            }

            span = afterColon[length..];
        }

        if (!span.StartsWith(delimiter, StringComparison.Ordinal))
        {
            return false;
        }

        span = span[delimiter.Length..];

        return true;
    }
}
