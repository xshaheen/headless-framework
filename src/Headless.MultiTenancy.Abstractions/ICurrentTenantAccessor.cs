// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.MultiTenancy;

/// <summary>
/// Low-level storage slot for the ambient <see cref="TenantInformation"/> in the current
/// execution context. Higher-level code should prefer <see cref="ICurrentTenant"/>;
/// this interface is intended for framework infrastructure that needs direct access
/// to the raw tenant slot (for example, middleware that sets the tenant from a JWT claim
/// before the request handler runs).
/// </summary>
public interface ICurrentTenantAccessor
{
    /// <summary>
    /// Gets the ambient tenant information for the current execution context.
    /// <para>A <see langword="null"/> value indicates that the tenant has not been set explicitly.</para>
    /// <para>A non-<see langword="null"/> value with a <see langword="null"/> <see cref="TenantInformation.TenantId"/>
    /// indicates that the tenant context has been explicitly cleared (null tenant id set).</para>
    /// <para>A non-<see langword="null"/> value with a non-<see langword="null"/> <see cref="TenantInformation.TenantId"/>
    /// indicates an active, identified tenant context.</para>
    /// </summary>
    TenantInformation? Current { get; }

    /// <summary>
    /// Makes <paramref name="tenant"/> the ambient tenant information until the returned handle is disposed.
    /// </summary>
    /// <param name="tenant">
    /// The tenant information to make current, or <see langword="null"/> to report the tenant as not set for the scope.
    /// </param>
    /// <returns>
    /// A handle that ends the scope. Disposing it ends the scope in every task the scope started, so a task that
    /// outlives the scope sees the enclosing scope's tenant.
    /// </returns>
    [MustDisposeResource]
    IDisposable Change(TenantInformation? tenant);
}
