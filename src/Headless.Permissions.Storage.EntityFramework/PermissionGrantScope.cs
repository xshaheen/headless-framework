// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Permissions;

/// <summary>
/// The lock row of one grant scope: a tenant, a provider name, and a provider key. Every write to the scope's grants
/// updates it first, so two writers of one scope never run at once and a versioned save cannot miss a change.
/// </summary>
/// <remarks>
/// <c>ConfigureHeadlessPermissions</c> maps it, and the permissions storage is its only writer. Do not delete its rows: a
/// transaction that started before the deletion could then save over grants it has not read. It names a tenant without
/// belonging to one, so tenant filters and write guards do not apply to it.
/// </remarks>
[PublicAPI]
public sealed class PermissionGrantScope
{
    /// <summary>The tenant the scope belongs to, or an empty string for the host.</summary>
    public required string TenantId { get; init; }

    /// <summary>The name of the provider the scope belongs to.</summary>
    public required string ProviderName { get; init; }

    /// <summary>The provider's key, such as a role name or a user identifier.</summary>
    public required string ProviderKey { get; init; }

    /// <summary>The number of times a write held the scope.</summary>
    public long Revision { get; init; }
}
