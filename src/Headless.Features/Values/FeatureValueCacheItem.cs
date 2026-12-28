// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Features;

/// <summary>Cache entry that holds the raw string value of a feature for a specific provider/key combination.</summary>
public sealed record FeatureValueCacheItem
{
    private const string _Prefix = "features:p";

    /// <summary>Creates an entry holding <paramref name="value"/> under a new <see cref="Stamp"/>.</summary>
    public FeatureValueCacheItem(string? value)
    {
        Value = value;
    }

    /// <summary>Gets the cached feature value, or <see langword="null"/> when no value has been set for this provider/key.</summary>
    public string? Value { get; }

    /// <summary>
    /// Tells this write apart from every other write of an equal value. A writer swaps an entry only while it still
    /// holds the exact write it read, so a slow writer cannot overwrite a newer entry that happens to hold the value it
    /// read. A new entry gets a random stamp; deserialization restores the stored one.
    /// </summary>
    public Guid Stamp { get; init; } = Guid.NewGuid();

    /// <summary>Computes the cache key for the given feature <paramref name="name"/>, <paramref name="providerName"/>, and <paramref name="providerKey"/>.</summary>
    /// <param name="name">The feature name.</param>
    /// <param name="providerName">The provider name (e.g. <c>"Tenant"</c>).</param>
    /// <param name="providerKey">An optional key that qualifies the provider scope (e.g. a tenant identifier).</param>
    /// <returns>A deterministic cache key string.</returns>
    public static string CalculateCacheKey(string name, string? providerName, string? providerKey)
    {
        Argument.IsNotNull(name);

        return (providerName, providerKey) switch
        {
            (null, null) => string.Create(CultureInfo.InvariantCulture, $"{_Prefix}-:k-,n{name.Length}:{name}"),
            (null, { } pk) => string.Create(
                CultureInfo.InvariantCulture,
                $"{_Prefix}-:k{pk.Length}:{pk},n{name.Length}:{name}"
            ),
            ({ } pn, null) => string.Create(
                CultureInfo.InvariantCulture,
                $"{_Prefix}{pn.Length}:{pn}:k-,n{name.Length}:{name}"
            ),
            ({ } pn, { } pk) => string.Create(
                CultureInfo.InvariantCulture,
                $"{_Prefix}{pn.Length}:{pn}:k{pk.Length}:{pk},n{name.Length}:{name}"
            ),
        };
    }

    /// <summary>Extracts the feature name from a cache key produced by <see cref="CalculateCacheKey"/>.</summary>
    /// <param name="cacheKey">The cache key to parse.</param>
    /// <returns>The feature name, or <see langword="null"/> if the key does not match the expected format.</returns>
    public static string? GetFeatureNameFromCacheKey(string cacheKey)
    {
        if (cacheKey is null || !cacheKey.StartsWith(_Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var span = cacheKey.AsSpan(_Prefix.Length);

        if (!_TrySkipSegment(ref span, ":k") || !_TrySkipSegment(ref span, ",n"))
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

    private static bool _TrySkipSegment(ref ReadOnlySpan<char> span, ReadOnlySpan<char> delimiter)
    {
        if (span.StartsWith('-'))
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
