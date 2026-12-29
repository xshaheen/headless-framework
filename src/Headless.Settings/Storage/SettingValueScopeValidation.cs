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
