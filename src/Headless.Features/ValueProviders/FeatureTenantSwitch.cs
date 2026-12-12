// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Threading;

namespace Headless.Features;

/// <summary>
/// Remembers the tenant the feature manager switched to for an operation on another tenant's features, so the
/// lower providers it then reads know the current principal does not describe that tenant.
/// </summary>
internal static class FeatureTenantSwitch
{
    private static readonly AmbientValue<string> _SwitchedTo = new();

    /// <summary>The tenant the current scope switched to, or <see langword="null"/> outside such a scope.</summary>
    public static string? SwitchedTo => _SwitchedTo.Current;

    /// <summary>
    /// Marks the current flow as acting for <paramref name="tenantId"/> until the returned handle is disposed.
    /// </summary>
    [MustDisposeResource]
    public static IDisposable Enter(string tenantId) => _SwitchedTo.Push(tenantId);
}
