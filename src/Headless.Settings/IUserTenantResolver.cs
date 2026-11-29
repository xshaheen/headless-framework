// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Settings;

/// <summary>
/// Maps a user to the tenant it belongs to, so a setting read or write for a named user from host scope (no ambient
/// tenant), such as an admin endpoint or a system job, falls back through that user's tenant instead of the host's.
/// </summary>
/// <remarks>
/// <para>
/// Optional. Register one implementation as a singleton (<c>services.AddSingleton&lt;IUserTenantResolver, …&gt;()</c>).
/// Without one, the Tenant level of a host-scope user read resolves the host's value, and a host-scope user write
/// stores the value without comparing it against what the user inherits.
/// </para>
/// <para>
/// The manager asks it only when a call names a user, such as <c>GetForUserAsync</c> or <c>SetForUserAsync</c> with a
/// user id, and no tenant is ambient. Calls inside a tenant, and calls for the current user, use the ambient tenant. Implementations that read a store should cache the answer.
/// </para>
/// </remarks>
[PublicAPI]
public interface IUserTenantResolver
{
    /// <summary>Returns the tenant <paramref name="userId"/> belongs to.</summary>
    /// <param name="userId">The user identifier, as the User provider stores it.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>
    /// The tenant identifier, or <see langword="null"/> when the user belongs to no tenant (a host user), whose
    /// fallback is the host's chain.
    /// </returns>
    ValueTask<string?> GetTenantIdAsync(string userId, CancellationToken cancellationToken = default);
}
