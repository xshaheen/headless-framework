// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Permissions;

/// <summary>
/// Cache value that records the three-state grant status for a single (permission, provider, providerKey) tuple:
/// <see langword="true"/> = Granted, <see langword="false"/> = Prohibited (explicit denial),
/// <see langword="null"/> = Undefined (no record in the store).
/// </summary>
public sealed record PermissionGrantCacheItem
{
    private const string _Prefix = "permissions:p";

    /// <summary>Creates an entry holding <paramref name="isGranted"/> under a new <see cref="Stamp"/>.</summary>
    public PermissionGrantCacheItem(bool? isGranted)
    {
        IsGranted = isGranted;
    }

    /// <summary>
    /// True = granted, False = explicit denial, null = undefined (no cached record).
    /// </summary>
    public bool? IsGranted { get; }

    /// <summary>
    /// Tells this write apart from every other write of an equal value. A writer swaps an entry only while it still
    /// holds the exact write it read, so a slow writer cannot overwrite a newer entry that happens to hold the value it
    /// read. A new entry gets a random stamp; deserialization restores the stored one.
    /// </summary>
    public Guid Stamp { get; init; } = Guid.NewGuid();

    /// <summary>
    /// Computes the cache key for a (name, providerName, providerKey) tuple.
    /// The key format embeds all three components so it is unique across tenants when the cache is already scoped.
    /// </summary>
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

    /// <summary>
    /// Extracts the permission name from a key produced by <see cref="CalculateCacheKey"/>, or
    /// returns <see langword="null"/> if the key does not match the expected format.
    /// </summary>
    public static string? GetPermissionNameFormCacheKeyOrDefault(string cacheKey)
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
