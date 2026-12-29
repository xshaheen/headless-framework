// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Settings;

/// <summary>Shared scope key checks for relational and EF Core setting value repositories.</summary>
internal static class SettingValueScopeValidation
{
    public static void ValidateName(string name)
    {
        Argument.IsNotNull(name);
        Argument.IsPortableKey(name);
    }

    public static void ValidateNames(IReadOnlyCollection<string> names)
    {
        Argument.IsNotNull(names);

        foreach (var name in names)
        {
            Argument.IsNotNull(name, paramName: nameof(names));
            Argument.IsPortableKey(name, paramName: nameof(names));
        }
    }

    public static void ValidateScope(string? providerName, string? providerKey)
    {
        Argument.IsPortableKey(providerName);
        Argument.IsPortableKey(providerKey);
    }

    public static void ValidateProviderKeysScope(string providerName, IReadOnlyCollection<string> providerKeys)
    {
        Argument.IsNotNullOrWhiteSpace(providerName);
        Argument.IsPortableKey(providerName);
        Argument.IsNotNull(providerKeys);

        foreach (var providerKey in providerKeys)
        {
            Argument.IsNotNullOrEmpty(providerKey, paramName: nameof(providerKeys));
            Argument.IsPortableKey(providerKey, paramName: nameof(providerKeys));
        }
    }

    public static void ValidatePrefixScope(string providerName, string providerKeyPrefix)
    {
        Argument.IsNotNullOrWhiteSpace(providerName);
        Argument.IsPortableKey(providerName);
        Argument.IsNotNullOrWhiteSpace(providerKeyPrefix);
        Argument.IsPortableKey(providerKeyPrefix);
    }

    /// <summary>
    /// Refuses prefix deletion on built-in single-identity providers (<c>Global</c>, <c>Tenant</c>, <c>Edition</c>,
    /// and <c>User</c>) before any SQL runs: setting value tables have no separate tenant column, so prefix matching on
    /// single-identity providers risks cross-scope collisions such as <c>"t1"</c> matching <c>"t10"</c>.
    /// </summary>
    public static void EnsurePrefixDeleteAllowed(string providerName)
    {
        if (
            string.Equals(providerName, SettingValueProviderNames.Global, StringComparison.Ordinal)
            || string.Equals(providerName, SettingValueProviderNames.Tenant, StringComparison.Ordinal)
            || string.Equals(providerName, "Edition", StringComparison.Ordinal)
            || string.Equals(providerName, SettingValueProviderNames.User, StringComparison.Ordinal)
        )
        {
            throw new NotSupportedException(
                $"Prefix deletion is not supported for built-in single-identity provider '{providerName}'. "
                    + "Use exact-key deletion, or a custom composite-key provider."
            );
        }
    }

    public static void ValidateInsertedScopes(IReadOnlyCollection<SettingValueRecord> inserted)
    {
        // Validate the whole batch before its first write so a caller-owned unit cannot keep a partial insert.
        foreach (var record in inserted)
        {
            Argument.IsPortableKey(record.Name);
            ValidateScope(record.ProviderName, record.ProviderKey);
        }
    }
}
