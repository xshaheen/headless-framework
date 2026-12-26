// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Settings;

/// <summary>A level that can hold a setting value, from the widest to the narrowest.</summary>
/// <remarks>
/// On a <see cref="Setting{T}"/> it is the narrowest level that may hold a value: a <see cref="Tenant"/> setting takes a
/// host value and a tenant value, never a user value. On a value provider it is the level the provider's values belong
/// to. The numbers are stored with each definition and compared, so they never change.
/// </remarks>
#pragma warning disable CA1008 // A zero member would let a value provider that forgot its level pass as one.
[PublicAPI]
public enum SettingScope
{
    /// <summary>One value for the whole host: a default, a configuration value, or a global value.</summary>
    Global = 1,

    /// <summary>A value for each tenant, below the global one.</summary>
    Tenant = 2,

    /// <summary>A value for each user, below the tenant's.</summary>
    User = 3,
}
#pragma warning restore CA1008
