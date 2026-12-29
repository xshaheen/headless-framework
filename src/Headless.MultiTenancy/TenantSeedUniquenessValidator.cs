// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.MultiTenancy;

/// <summary>
/// Shared duplicate check used by <see cref="InMemoryTenantStoreOptionsValidator"/> and
/// <see cref="ConfigurationTenantStoreOptionsValidator"/>: true when every projected value is unique
/// (compared ordinally). Each validator supplies its own selector, so identifier normalization
/// (<c>Trim().ToLowerInvariant()</c>) stays scoped to the identifier check only — the id check never
/// normalizes.
/// </summary>
internal static class TenantSeedUniquenessValidator
{
    /// <summary>
    /// Whether every non-null value projected from non-null entries of <paramref name="items"/> by
    /// <paramref name="selector"/> is unique. Null items and null keys are skipped so element-level
    /// validation rules report them without crashing the collection-level uniqueness check.
    /// </summary>
    /// <param name="items">The seed collection to check.</param>
    /// <param name="selector">Projects each non-null item to the string compared for uniqueness, or <see langword="null"/> to skip.</param>
    public static bool HaveUniqueValues<T>(ICollection<T> items, Func<T, string?> selector)
    {
        var seen = new HashSet<string>(items.Count, StringComparer.Ordinal);

        foreach (var item in items)
        {
            if (item is null)
            {
                continue;
            }

            var value = selector(item);

            if (value is not null && !seen.Add(value))
            {
                return false;
            }
        }

        return true;
    }
}
