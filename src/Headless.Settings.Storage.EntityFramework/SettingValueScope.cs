// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Settings;

/// <summary>
/// The lock row of one setting scope, a provider name and key. Every write to the scope's values updates it first, so
/// two writers of one scope never run at once and a versioned save cannot miss a change.
/// </summary>
/// <remarks>
/// <c>ConfigureHeadlessSettings</c> maps it, and the settings storage is its only writer. Do not delete its rows: a
/// transaction that started before the deletion could then save over values it has not read.
/// </remarks>
[PublicAPI]
public sealed class SettingValueScope
{
    /// <summary>The name of the provider the scope belongs to.</summary>
    public required string ProviderName { get; init; }

    /// <summary>The provider's key, or an empty string for a scope without one.</summary>
    public required string ProviderKey { get; init; }

    /// <summary>The number of times a write held the scope.</summary>
    public long Revision { get; init; }
}
