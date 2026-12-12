// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.MultiTenancy;

/// <summary>
/// <see cref="ICurrentTenant"/> implementation backed by <see cref="ICurrentTenantAccessor"/>.
/// Reads and writes tenant context through the accessor, enabling AsyncLocal-scoped isolation
/// across async call chains.
/// </summary>
public sealed class CurrentTenant(ICurrentTenantAccessor currentTenantAccessor) : ICurrentTenant
{
    /// <inheritdoc/>
    public bool IsAvailable => Id is not null;

    /// <inheritdoc/>
    public string? Id => currentTenantAccessor.Current?.TenantId;

    /// <inheritdoc/>
    public string? Name => currentTenantAccessor.Current?.Name;

    /// <inheritdoc/>
    public IDisposable Change(string? id, string? name = null)
    {
        return currentTenantAccessor.Change(new TenantInformation(id, name));
    }
}

/// <summary>
/// A no-op <see cref="ICurrentTenant"/> implementation that always reports no active tenant.
/// Useful as a default/fallback registration in contexts where multi-tenancy is not required.
/// </summary>
public sealed class NullCurrentTenant : ICurrentTenant
{
    /// <inheritdoc/>
    public bool IsAvailable => false;

    /// <inheritdoc/>
    public string? Id => null;

    /// <inheritdoc/>
    public string? Name => null;

    /// <inheritdoc/>
    public IDisposable Change(string? id, string? name = null)
    {
        return DisposableFactory.Empty;
    }
}
