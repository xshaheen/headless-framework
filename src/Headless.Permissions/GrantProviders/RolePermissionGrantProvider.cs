// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Context;

namespace Headless.Permissions;

/// <summary>
/// Grant provider that resolves permissions via the user's roles. For each role assigned to the current
/// user, it queries <see cref="IPermissionGrantStore"/> with <c>providerName = "Role"</c> and
/// <c>providerKey = role name</c>. Roles carry no order: a permission any role prohibits is
/// <c>Prohibited</c>, otherwise one any role grants is <c>Granted</c>. A permission remains <c>Undefined</c>
/// when no role has a record for it or the user has no roles.
/// </summary>
[PublicAPI]
public sealed class RolePermissionGrantProvider(IPermissionGrantStore grantStore)
    : StorePermissionGrantProvider(grantStore)
{
    /// <summary>The fixed provider name (<c>"Role"</c>) used as the <c>providerName</c> key in the grant store.</summary>
    public const string ProviderName = PermissionGrantProviderNames.Role;

    /// <inheritdoc/>
    public override string Name => ProviderName;

    public override async Task<MultiplePermissionGrantStatusResult> CheckAsync(
        IReadOnlyCollection<PermissionDefinition> permissions,
        ICurrentUser currentUser,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(permissions);

        var permissionNames = permissions.Select(static x => x.Name).Distinct(StringComparer.Ordinal).ToList();
        var roles = currentUser.Roles;

        if (roles.Count == 0)
        {
            return new MultiplePermissionGrantStatusResult(permissionNames, roles, PermissionGrantStatus.Undefined);
        }

        // One store call carries every role's grants for every pending name.
        var grantsByRole = await Store
            .IsGrantedAsync(
                names: permissionNames,
                providerName: Name,
                providerKeys: roles,
                cancellationToken: cancellationToken
            )
            .ConfigureAwait(false);

        string[] roleNames = [.. roles];
        var statuses = new List<PermissionGrantStatus>(roleNames.Length * permissionNames.Count);

        foreach (var role in roleNames)
        {
            var roleStatuses = grantsByRole.GetValueOrDefault(role);

            foreach (var permissionName in permissionNames)
            {
                statuses.Add(roleStatuses?.GetValueOrDefault(permissionName) ?? PermissionGrantStatus.Undefined);
            }
        }

        return Combine(permissionNames, roleNames, statuses);
    }

    /// <summary>
    /// Combines what each role holds into one status per name; <paramref name="statuses"/> holds the statuses of the
    /// first role in name order, then those of the second, and so on.
    /// </summary>
    /// <remarks>
    /// The user's roles are a set with no order, so "the first role decides" would let hash order pick the winner when
    /// roles conflict. Roles combine the way providers do: a prohibition from any role denies, otherwise a grant from
    /// any role grants. Every deciding role is reported, in ordinal order.
    /// </remarks>
    internal static MultiplePermissionGrantStatusResult Combine(
        List<string> permissionNames,
        string[] roles,
        List<PermissionGrantStatus> statuses
    )
    {
        // Assume all are undefined by default
        var result = new MultiplePermissionGrantStatusResult(permissionNames, roles, PermissionGrantStatus.Undefined);

        for (var n = 0; n < permissionNames.Count; n++)
        {
            List<string>? granting = null;
            List<string>? prohibiting = null;

            for (var r = 0; r < roles.Length; r++)
            {
                switch (statuses[(r * permissionNames.Count) + n])
                {
                    case PermissionGrantStatus.Granted:
                        (granting ??= []).Add(roles[r]);
                        break;
                    case PermissionGrantStatus.Prohibited:
                        (prohibiting ??= []).Add(roles[r]);
                        break;
                }
            }

            if (prohibiting is not null)
            {
                prohibiting.Sort(StringComparer.Ordinal);
                result[permissionNames[n]] = PermissionGrantResult.Prohibited(prohibiting);
            }
            else if (granting is not null)
            {
                granting.Sort(StringComparer.Ordinal);
                result[permissionNames[n]] = PermissionGrantResult.Granted(granting);
            }
        }

        return result;
    }
}
