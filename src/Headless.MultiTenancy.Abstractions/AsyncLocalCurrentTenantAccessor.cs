// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Headless.Threading;

namespace Headless.MultiTenancy;

/// <summary>
/// <see cref="ICurrentTenantAccessor"/> implementation backed by <see cref="AmbientValue{T}"/>,
/// providing async-flow-isolated tenant context that does not leak across unrelated async
/// branches. This is the default singleton instance used by the framework.
/// </summary>
public sealed class AsyncLocalCurrentTenantAccessor : ICurrentTenantAccessor
{
    /// <summary>
    /// Gets the shared singleton instance. Use this when registering the accessor in the DI container
    /// so that all components within a process share the same ambient slot.
    /// </summary>
    public static AsyncLocalCurrentTenantAccessor Instance { get; } = new();

    private readonly AmbientValue<TenantInformation> _current = new();

    private AsyncLocalCurrentTenantAccessor() { }

    /// <inheritdoc/>
    public TenantInformation? Current => _current.Current;

    /// <inheritdoc/>
    [MustDisposeResource]
    public IDisposable Change(TenantInformation? tenant)
    {
        return _current.Push(tenant);
    }
}
