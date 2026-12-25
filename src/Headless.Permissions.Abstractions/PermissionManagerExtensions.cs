// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;

namespace Headless.Permissions;

/// <summary>
/// Convenience helpers over <see cref="IPermissionManager"/>: boolean grant checks and the common
/// User/Role grant operations. The <c>Set</c>/<c>Grant</c>/<c>Revoke</c> helpers delegate to
/// <see cref="IPermissionManager.SetAsync(string, string, string, bool, CancellationToken)"/> and therefore
/// surface its <see cref="Headless.Primitives.ConflictException"/> for undefined or disabled permissions and
/// unknown providers. The <c>Unset</c> helpers accept a permission name that is no longer defined, so an
/// application can remove the grant of a permission it retired.
/// </summary>
public static class PermissionManagerExtensions
{
    /// <summary>Shorthand for resolving a single permission and returning its <see cref="GrantedPermissionResult.IsGranted"/> flag.</summary>
    /// <returns><see langword="true"/> if the permission is effectively granted; an undefined or disabled permission returns <see langword="false"/>.</returns>
    public static async Task<bool> IsGrantedAsync(
        this IPermissionManager permissionManager,
        ICurrentUser currentUser,
        string name,
        CancellationToken cancellationToken = default
    )
    {
        var result = await permissionManager
            .GetAsync(name, currentUser, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        return result.IsGranted;
    }

    /// <summary>Resolves several permissions at once and projects the results into a name-to-granted map.</summary>
    public static async Task<MultiplePermissionGrantResult> IsGrantedAsync(
        this IPermissionManager permissionManager,
        ICurrentUser currentUser,
        IReadOnlyCollection<string> name,
        CancellationToken cancellationToken = default
    )
    {
        var grantResults = await permissionManager
            .GetAllAsync(name, currentUser, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        var result = new MultiplePermissionGrantResult();

        foreach (var grantResult in grantResults)
        {
            result.Add(grantResult.Name, grantResult.IsGranted);
        }

        return result;
    }

    /// <summary>Grants or prohibits a permission for a specific user (sets the <see cref="PermissionGrantProviderNames.User"/> grant).</summary>
    public static Task SetToUserAsync(
        this IPermissionManager permissionManager,
        string permissionName,
        string userId,
        bool isGranted,
        CancellationToken cancellationToken = default
    )
    {
        return permissionManager.SetAsync(
            permissionName,
            PermissionGrantProviderNames.User,
            userId,
            isGranted,
            cancellationToken
        );
    }

    /// <summary>Grants or prohibits several permissions for a specific user as one all-or-nothing batch.</summary>
    public static Task SetToUserAsync(
        this IPermissionManager permissionManager,
        IReadOnlyCollection<string> permissionNames,
        string userId,
        bool isGranted,
        CancellationToken cancellationToken = default
    )
    {
        return permissionManager.SetAsync(
            permissionNames,
            PermissionGrantProviderNames.User,
            userId,
            isGranted,
            cancellationToken
        );
    }

    /// <summary>Grants a permission to a specific user.</summary>
    public static Task GrantToUserAsync(
        this IPermissionManager permissionManager,
        string permissionName,
        string userId,
        CancellationToken cancellationToken = default
    )
    {
        return permissionManager.SetAsync(
            permissionName,
            PermissionGrantProviderNames.User,
            userId,
            isGranted: true,
            cancellationToken
        );
    }

    /// <summary>Grants several permissions to a specific user as one all-or-nothing batch.</summary>
    public static Task GrantToUserAsync(
        this IPermissionManager permissionManager,
        IReadOnlyCollection<string> permissionNames,
        string userId,
        CancellationToken cancellationToken = default
    )
    {
        return permissionManager.SetAsync(
            permissionNames,
            PermissionGrantProviderNames.User,
            userId,
            isGranted: true,
            cancellationToken
        );
    }

    /// <summary>
    /// Explicitly prohibits a permission for a specific user. This writes a denial (not just the absence of a
    /// grant), which overrides grants from other providers during resolution.
    /// </summary>
    public static Task RevokeFromUserAsync(
        this IPermissionManager permissionManager,
        string permissionName,
        string userId,
        CancellationToken cancellationToken = default
    )
    {
        return permissionManager.SetAsync(
            permissionName,
            PermissionGrantProviderNames.User,
            userId,
            isGranted: false,
            cancellationToken
        );
    }

    /// <summary>
    /// Explicitly prohibits several permissions for a specific user as one all-or-nothing batch. This writes denials
    /// that override grants from other providers during resolution.
    /// </summary>
    public static Task RevokeFromUserAsync(
        this IPermissionManager permissionManager,
        IReadOnlyCollection<string> permissionNames,
        string userId,
        CancellationToken cancellationToken = default
    )
    {
        return permissionManager.SetAsync(
            permissionNames,
            PermissionGrantProviderNames.User,
            userId,
            isGranted: false,
            cancellationToken
        );
    }

    /// <summary>Grants or prohibits a permission for a specific role (sets the <see cref="PermissionGrantProviderNames.Role"/> grant).</summary>
    public static Task SetToRoleAsync(
        this IPermissionManager permissionManager,
        string permissionName,
        string roleName,
        bool isGranted,
        CancellationToken cancellationToken = default
    )
    {
        return permissionManager.SetAsync(
            permissionName,
            PermissionGrantProviderNames.Role,
            roleName,
            isGranted,
            cancellationToken
        );
    }

    /// <summary>Grants or prohibits several permissions for a specific role as one all-or-nothing batch.</summary>
    public static Task SetToRoleAsync(
        this IPermissionManager permissionManager,
        IReadOnlyCollection<string> permissionNames,
        string roleName,
        bool isGranted,
        CancellationToken cancellationToken = default
    )
    {
        return permissionManager.SetAsync(
            permissionNames,
            PermissionGrantProviderNames.Role,
            roleName,
            isGranted,
            cancellationToken
        );
    }

    /// <summary>Grants a permission to a specific role.</summary>
    public static Task GrantToRoleAsync(
        this IPermissionManager permissionManager,
        string permissionName,
        string roleName,
        CancellationToken cancellationToken = default
    )
    {
        return permissionManager.SetAsync(
            permissionName,
            PermissionGrantProviderNames.Role,
            roleName,
            isGranted: true,
            cancellationToken
        );
    }

    /// <summary>Grants several permissions to a specific role as one all-or-nothing batch.</summary>
    public static Task GrantToRoleAsync(
        this IPermissionManager permissionManager,
        IReadOnlyCollection<string> permissionNames,
        string roleName,
        CancellationToken cancellationToken = default
    )
    {
        return permissionManager.SetAsync(
            permissionNames,
            PermissionGrantProviderNames.Role,
            roleName,
            isGranted: true,
            cancellationToken
        );
    }

    /// <summary>
    /// Explicitly prohibits a permission for a specific role. This writes a denial that overrides grants from
    /// other providers during resolution.
    /// </summary>
    public static Task RevokeFromRoleAsync(
        this IPermissionManager permissionManager,
        string permissionName,
        string roleName,
        CancellationToken cancellationToken = default
    )
    {
        return permissionManager.SetAsync(
            permissionName,
            PermissionGrantProviderNames.Role,
            roleName,
            isGranted: false,
            cancellationToken
        );
    }

    /// <summary>
    /// Explicitly prohibits several permissions for a specific role as one all-or-nothing batch. This writes denials
    /// that override grants from other providers during resolution.
    /// </summary>
    public static Task RevokeFromRoleAsync(
        this IPermissionManager permissionManager,
        IReadOnlyCollection<string> permissionNames,
        string roleName,
        CancellationToken cancellationToken = default
    )
    {
        return permissionManager.SetAsync(
            permissionNames,
            PermissionGrantProviderNames.Role,
            roleName,
            isGranted: false,
            cancellationToken
        );
    }

    /// <summary>
    /// Removes a user's own grant or prohibition of a permission, so the user inherits it again from its other
    /// providers. Other permissions of the user stay as they are.
    /// </summary>
    public static Task UnsetForUserAsync(
        this IPermissionManager permissionManager,
        string permissionName,
        string userId,
        CancellationToken cancellationToken = default
    )
    {
        return permissionManager.UnsetAsync(
            permissionName,
            PermissionGrantProviderNames.User,
            userId,
            cancellationToken
        );
    }

    /// <summary>
    /// Removes a user's own grants or prohibitions for <paramref name="permissionNames"/>, returning only those
    /// permissions to their undefined (inherited) state while leaving other permissions of the user intact.
    /// </summary>
    public static Task UnsetForUserAsync(
        this IPermissionManager permissionManager,
        IReadOnlyCollection<string> permissionNames,
        string userId,
        CancellationToken cancellationToken = default
    )
    {
        return permissionManager.UnsetAsync(
            permissionNames,
            PermissionGrantProviderNames.User,
            userId,
            cancellationToken
        );
    }

    /// <summary>
    /// Removes a role's own grant or prohibition of a permission, returning it to undefined for that role. Other
    /// permissions of the role stay as they are.
    /// </summary>
    public static Task UnsetForRoleAsync(
        this IPermissionManager permissionManager,
        string permissionName,
        string roleName,
        CancellationToken cancellationToken = default
    )
    {
        return permissionManager.UnsetAsync(
            permissionName,
            PermissionGrantProviderNames.Role,
            roleName,
            cancellationToken
        );
    }

    /// <summary>
    /// Removes a role's own grants or prohibitions for <paramref name="permissionNames"/>, returning only those
    /// permissions to undefined for that role while leaving other permissions of the role intact.
    /// </summary>
    public static Task UnsetForRoleAsync(
        this IPermissionManager permissionManager,
        IReadOnlyCollection<string> permissionNames,
        string roleName,
        CancellationToken cancellationToken = default
    )
    {
        return permissionManager.UnsetAsync(
            permissionNames,
            PermissionGrantProviderNames.Role,
            roleName,
            cancellationToken
        );
    }
}
