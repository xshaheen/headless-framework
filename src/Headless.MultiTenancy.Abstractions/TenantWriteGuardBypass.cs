// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Threading;

namespace Headless.MultiTenancy;

/// <summary>Async-flow-local tenant write guard bypass.</summary>
/// <remarks>
/// Register one instance per host as a singleton. The bypass state lives in an instance field, so two
/// instances do not see each other's scopes: a store that resolves a different instance from the one the
/// caller used would still guard the write. <c>AddHeadlessTenancy</c> and <c>AddHeadlessDbContextServices</c>
/// both register it with <c>TryAddSingleton</c>; a store outside those paths registers it the same way.
/// </remarks>
[PublicAPI]
public sealed class TenantWriteGuardBypass : ITenantWriteGuardBypass
{
    private readonly AmbientValue<bool> _active = new();

    /// <inheritdoc/>
    public bool IsActive => _active.Current;

    /// <inheritdoc/>
    [MustDisposeResource]
    public IDisposable BeginBypass()
    {
        return _active.Push(value: true);
    }
}
