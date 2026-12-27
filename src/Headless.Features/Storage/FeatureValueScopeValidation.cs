// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Features;

/// <summary>Shared scope key checks for relational and EF Core feature value repositories.</summary>
internal static class FeatureValueScopeValidation
{
    public static void ValidateScope(string? providerName, string? providerKey)
    {
        Argument.IsPortableKey(providerName);
        Argument.IsPortableKey(providerKey);
    }

    public static void ValidateInsertedScopes(IReadOnlyCollection<FeatureValueRecord> inserted)
    {
        // Validate the whole batch before its first write so a caller-owned unit cannot keep a partial insert.
        foreach (var record in inserted)
        {
            ValidateScope(record.ProviderName, record.ProviderKey);
        }
    }
}
