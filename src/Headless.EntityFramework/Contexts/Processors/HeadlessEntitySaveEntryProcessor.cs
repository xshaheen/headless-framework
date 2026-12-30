// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Domain;
using Headless.MultiTenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Options;

namespace Headless.EntityFramework;

/// <summary>
/// Save-entry processor that enforces tenant write isolation and stamps infrastructure fields
/// (tenant identifier and concurrency stamp) on entities before they reach the database.
/// </summary>
/// <remarks>
/// When the tenant write guard is enabled this processor rejects writes that lack an ambient tenant
/// context (<c>MissingTenantContextException</c>) and writes whose entity <c>TenantId</c> does not
/// match the current tenant's identifier (<c>CrossTenantWriteException</c>). Original tracked values
/// are also checked; crafted detached snapshots are fenced by SQL concurrency predicates. Use
/// <c>ITenantWriteGuardBypass.BeginBypass()</c> for intentional host or admin writes that must
/// operate across tenants.
/// </remarks>
public sealed class HeadlessEntitySaveEntryProcessor(
    IOptions<TenantGuardOptions> tenantGuardOptions,
    ITenantWriteGuardBypass tenantWriteGuardBypass
) : IHeadlessSaveEntryProcessor
{
    /// <summary>
    /// Enforces tenant write isolation and stamps the tenant identifier and concurrency stamp on the
    /// entry.
    /// </summary>
    /// <param name="entry">The tracked entity entry to process.</param>
    /// <param name="context">The per-save scratchpad carrying the ambient tenant identifier.</param>
    public void Process(EntityEntry entry, HeadlessSaveEntryContext context)
    {
        switch (entry.State)
        {
            case EntityState.Added:
                if (tenantGuardOptions.Value.GuardWrites && !tenantWriteGuardBypass.IsActive)
                {
                    _EnsureTenantWriteAllowed(entry, context);
                }
                else
                {
                    // Guid keys are produced by the EF Core value generator (ConfigureHeadlessValueGenerated) when the
                    // entity transitions to Added, so by the time it reaches the save pipeline the id is already set.
                    _TrySetMultiTenantId(entry, context.TenantId);
                }

                _TrySetConcurrencyStamp(entry);
                HeadlessLocalizedSearchSync.SyncEntry(entry);
                break;
            case EntityState.Modified:
                if (tenantGuardOptions.Value.GuardWrites && !tenantWriteGuardBypass.IsActive)
                {
                    _EnsureTenantWriteAllowed(entry, context);
                }

                _TrySetConcurrencyStamp(entry);
                HeadlessLocalizedSearchSync.SyncEntry(entry);
                break;
            case EntityState.Deleted:
                if (tenantGuardOptions.Value.GuardWrites && !tenantWriteGuardBypass.IsActive)
                {
                    _EnsureTenantWriteAllowed(entry, context);
                }

                break;
        }
    }

    internal void ValidateFinalWrites(HeadlessSaveEntryContext context, IReadOnlyList<EntityEntry> entries)
    {
        if (!tenantGuardOptions.Value.GuardWrites || tenantWriteGuardBypass.IsActive)
        {
            return;
        }

        // Resolve owned rows against the same tracker snapshot as the final writes.
        context.TrackedEntries = entries;

        foreach (var entry in entries)
        {
            // The state is checked first: it is a field read, while the tenant policy is a metadata lookup, and most
            // tracked entries are Unchanged.
            if (entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            {
                _EnsureTenantWriteAllowed(entry, context);
            }
        }
    }

    private static void _EnsureTenantWriteAllowed(EntityEntry entry, HeadlessSaveEntryContext context)
    {
        var plan = HeadlessTenantPlan.For(entry.Metadata);
        if (!plan.IsTenantOwned)
        {
            return;
        }

        var currentTenantId = HeadlessTenantKey.NormalizeTenantId(context.TenantId);
        var root = plan.IsOwnedType ? _ResolveOwner(entry, context) : entry;
        // The plan's tenant property is on the owning hierarchy's root, so it belongs to the resolved owner's type.
        var tenantProperty = root.Property(plan.TenantProperty!);
        var tenantKey = plan.TenantKey!;
        var entityTenantId = HeadlessTenantKey.NormalizeTenantId(tenantKey.ToTenantId(tenantProperty.CurrentValue));
        var originalTenantId =
            root.State == EntityState.Added
                ? null
                : HeadlessTenantKey.NormalizeTenantId(tenantKey.ToTenantId(tenantProperty.OriginalValue));

        if (currentTenantId is null)
        {
            throw new MissingTenantContextException(
                $"Tenant-owned {entry.State} write for entity type '{_GetEntityTypeName(entry)}' requires an ambient "
                    + "tenant context. Use ICurrentTenant.Change(tenantId) to scope the operation, or "
                    + "ITenantWriteGuardBypass.BeginBypass() for intentional host/admin writes."
            );
        }

        if (root.State == EntityState.Added && entityTenantId is null)
        {
            throw new MissingTenantContextException(
                $"Tenant-owned Added write for entity type '{_GetEntityTypeName(entry)}' has no tenant. "
                    + "The tenant must be captured before tracking; SaveChanges does not stamp guarded entries."
            );
        }

        if (
            string.Equals(entityTenantId, currentTenantId, StringComparison.Ordinal)
            && (
                root.State == EntityState.Added
                || string.Equals(originalTenantId, currentTenantId, StringComparison.Ordinal)
            )
        )
        {
            return;
        }

        throw new CrossTenantWriteException(_GetEntityTypeName(entry), entry.State.ToString());
    }

    private static EntityEntry _ResolveOwner(EntityEntry entry, HeadlessSaveEntryContext context)
    {
        // Navigation references can be stale or caller-supplied; only tracked ownership keys identify the row owner.
        // The pipeline's snapshot is reused: enumerating the tracker per owned entry reruns change detection each time.
        var tracked = context.TrackedEntries ?? context.DbContext.ChangeTracker.Entries().ToArray();
        var owners =
            context.OwnerIndex is { } cached && ReferenceEquals(cached.Tracked, tracked)
                ? cached
                : context.OwnerIndex = new HeadlessOwnerIndex(tracked);
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var current = entry;
        while (current.Metadata.FindOwnership() is { } ownership)
        {
            if (!visited.Add(current.Entity))
            {
                throw new CrossTenantWriteException(_GetEntityTypeName(entry), entry.State.ToString());
            }

            var principal = owners.FindPrincipal(current, ownership, original: false);
            if (
                principal is null
                || (
                    current.State != EntityState.Added
                    && owners.FindPrincipal(current, ownership, original: true)?.Entity != principal.Entity
                )
            )
            {
                throw new CrossTenantWriteException(_GetEntityTypeName(entry), entry.State.ToString());
            }

            current = principal;
        }

        return current;
    }

    private static string _GetEntityTypeName(EntityEntry entry)
    {
        return entry.Metadata.ClrType.FullName ?? entry.Metadata.ClrType.Name;
    }

    private static void _TrySetMultiTenantId(EntityEntry entry, string? tenantId)
    {
        var plan = HeadlessTenantPlan.For(entry.Metadata);
        if (!plan.IsTenantOwned || plan.IsOwnedType || !plan.ImplementsMultiTenant)
        {
            return;
        }

        // The mapped owner is also the property the query filter reads and SQL fences.
        var owner = entry.Property(plan.TenantProperty!);
        var tenantKey = plan.TenantKey!;
        if (HeadlessTenantKey.NormalizeTenantId(tenantKey.ToTenantId(owner.CurrentValue)) is not null)
        {
            return;
        }

        var normalizedTenantId = HeadlessTenantKey.NormalizeTenantId(tenantId);

        // Without a tenant the row is a host row. A non-nullable struct key cannot hold null, so it stays unset.
        if (normalizedTenantId is not null || plan.TenantProperty!.ClrType.IsNullableType())
        {
            owner.CurrentValue = tenantKey.ToKey(normalizedTenantId);
        }
    }

    private static void _TrySetConcurrencyStamp(EntityEntry entry)
    {
        if (entry.Entity is not IHasConcurrencyStamp stamped)
        {
            return;
        }

        // An added entity keeps a stamp the caller already chose; every other write gets a new one.
        if (entry.State == EntityState.Added && stamped.ConcurrencyStamp is not null)
        {
            return;
        }

        HeadlessEntryStamping.SetValue(
            entry,
            nameof(IHasConcurrencyStamp.ConcurrencyStamp),
            Guid.NewGuid().ToString("N")
        );
    }
}
