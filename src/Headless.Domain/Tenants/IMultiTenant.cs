// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Domain;

/// <summary>Defines multi-tenant scoping for an entity with a strongly typed tenant identifier.</summary>
/// <typeparam name="TTenantId">
/// The tenant identifier type. Use a nullable type (for example <c>OrganizationId?</c> or <c>string?</c>) for
/// entities that also allow host-level rows.
/// </typeparam>
public interface IMultiTenant<out TTenantId>
{
    /// <summary>Gets the associated tenant identifier.</summary>
    TTenantId TenantId { get; }
}

/// <summary>Defines multi-tenant scoping for an entity with a string tenant identifier.</summary>
public interface IMultiTenant : IMultiTenant<string?>;
