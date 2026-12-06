// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Tus.Internal;

/// <summary>
/// Tells an upload store which tenant the uploads of the current call belong to, so the store can keep each
/// tenant's uploads under a path segment of their own. A store asks on every call and keeps no answer: the store is
/// one instance for the host, and the tenant is the caller's.
/// </summary>
/// <remarks>
/// <para>
/// The upload layer names the tenant itself with <see cref="Bind"/>: an upload endpoint binds the tenant its request
/// was resolved for, and a finished upload binds the tenant it was stamped with. The stamp and the storage location
/// then come from one read of the tenant, and an upload stays reachable where no tenant is ambient.
/// </para>
/// <para>
/// A call nobody bound, such as an application's own use of the store, falls back to the ambient tenant and is
/// refused without one. A pass that covers every tenant, such as the removal of expired uploads, runs with no
/// ambient tenant and names each tenant itself.
/// </para>
/// </remarks>
internal sealed class TusTenantScope(IOptions<TusTenantScopingOptions> options, IServiceProvider services)
{
    private readonly AsyncLocal<BoundTenant?> _bound = new();
    private ICurrentTenant? _currentTenant;

    /// <summary>
    /// Names the tenant the store calls of the current asynchronous flow belong to, until the returned scope is
    /// disposed. <see langword="null"/> names the uploads kept outside any tenant.
    /// </summary>
    /// <remarks>
    /// Call it in the method that awaits the store calls: a value set inside an awaited method does not flow back to
    /// its caller. The id is checked when a store asks for it, never here, so binding cannot fail a request the
    /// store is never asked for.
    /// </remarks>
    public BoundScope Bind(string? tenantId)
    {
        var previous = _bound.Value;
        _bound.Value = new BoundTenant(string.IsNullOrWhiteSpace(tenantId) ? null : tenantId);

        return new BoundScope(_bound, previous);
    }

    /// <summary>
    /// The path segment the current call's uploads are kept under, or <see langword="null"/> when uploads are not
    /// scoped by tenant or the call was bound to the uploads kept outside any tenant.
    /// </summary>
    /// <exception cref="MissingTenantContextException">
    /// Uploads are scoped by tenant, the call is not bound, and no tenant is ambient.
    /// </exception>
    /// <exception cref="InvalidOperationException">The tenant id cannot be used as a storage path segment.</exception>
    public string? GetSegment()
    {
        if (!options.Value.Enabled)
        {
            return null;
        }

        string? tenantId;

        if (_bound.Value is { } bound)
        {
            if (bound.TenantId is null)
            {
                return null;
            }

            tenantId = bound.TenantId;
        }
        else
        {
            // Resolved on first use, and only once uploads are scoped: a host that never scopes them may have no
            // current tenant registered, or one this singleton could not hold. The tenancy setup that turns scoping
            // on registers one.
            tenantId = (_currentTenant ??= services.GetRequiredService<ICurrentTenant>()).Id;

            if (string.IsNullOrWhiteSpace(tenantId))
            {
                throw new MissingTenantContextException(
                    "A tenant-scoped upload store was used with no ambient tenant. Wrap the call in "
                        + "ICurrentTenant.Change(tenantId) with the tenant the upload belongs to."
                );
            }
        }

        // Checked, never encoded: an id rewritten to fit could become another tenant's segment.
        if (!TenantStorageSegment.IsValid(tenantId))
        {
            throw new InvalidOperationException(
                "A tenant-scoped upload store cannot use this tenant id as a path segment. A tenant id must start "
                    + "and end with a lowercase ASCII letter or digit and contain only lowercase ASCII letters, "
                    + "digits, '.', '_', and '-'."
            );
        }

        return tenantId;
    }

    /// <summary>A tenant named by <see cref="Bind"/>; a <see langword="null"/> id is the uploads kept outside any tenant.</summary>
    internal sealed record BoundTenant(string? TenantId);

    internal readonly struct BoundScope : IDisposable
    {
        private readonly AsyncLocal<BoundTenant?>? _slot;
        private readonly BoundTenant? _previous;

        internal BoundScope(AsyncLocal<BoundTenant?> slot, BoundTenant? previous)
        {
            _slot = slot;
            _previous = previous;
        }

        public void Dispose()
        {
            // A default instance, used where nothing was bound, restores nothing.
            _slot?.Value = _previous;
        }
    }
}
