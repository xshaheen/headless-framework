// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Context;
using Microsoft.AspNetCore.Authorization;

namespace Headless.Permissions;

/// <summary>
/// Handles every <see cref="PermissionRequirement"/> and <see cref="PermissionsRequirement"/> in the evaluated policy
/// with one <see cref="IPermissionManager.GetAllAsync(IReadOnlyCollection{Permission}, ICurrentUser, string?, CancellationToken)"/>
/// read, then decides each requirement from that result.
/// </summary>
/// <remarks>
/// A route group, an endpoint, and a surface policy each add their own requirement to the combined policy; reading per
/// requirement would repeat the grant cache reads once for each. An undefined or disabled permission is never granted.
/// The handler never fails the evaluation, so a requirement it does not satisfy stays pending.
/// </remarks>
[PublicAPI]
public sealed class PermissionRequirementHandler(IPermissionManager permissionManager) : IAuthorizationHandler
{
    private readonly IPermissionManager _permissionManager = Argument.IsNotNull(permissionManager);

    public async Task HandleAsync(AuthorizationHandlerContext context)
    {
        Argument.IsNotNull(context);

        List<IAuthorizationRequirement>? requirements = null;
        Dictionary<string, Permission>? permissions = null;

        foreach (var requirement in context.Requirements)
        {
            switch (requirement)
            {
                case PermissionRequirement single:
                    (requirements ??= []).Add(single);
                    add(ref permissions, single.Permission);
                    break;
                case PermissionsRequirement multiple:
                    (requirements ??= []).Add(multiple);
                    foreach (var permission in multiple.Permissions)
                    {
                        add(ref permissions, permission);
                    }

                    break;
            }
        }

        if (requirements is null || permissions is null)
        {
            return;
        }

        // The handler contract carries no token; a grant read is a cache hit after the first request.
        var results = await _permissionManager
            .GetAllAsync(permissions.Values, new PrincipalCurrentUser(context.User))
            .ConfigureAwait(false);

        var granted = new HashSet<string>(StringComparer.Ordinal);

        foreach (var result in results)
        {
            if (result.IsGranted)
            {
                granted.Add(result.Name);
            }
        }

        foreach (var requirement in requirements)
        {
            var isSatisfied = requirement switch
            {
                PermissionRequirement single => granted.Contains(single.Permission.Name),
                PermissionsRequirement { RequiresAll: true } multiple => multiple.Permissions.All(isGranted),
                PermissionsRequirement multiple => multiple.Permissions.Any(isGranted),
                _ => false,
            };

            if (isSatisfied)
            {
                context.Succeed(requirement);
            }
        }

        bool isGranted(Permission permission) => granted.Contains(permission.Name);

        // Two keys with one name are one permission, and the grant is read once for each.
        static void add(ref Dictionary<string, Permission>? permissions, Permission permission) =>
            (permissions ??= [with(StringComparer.Ordinal)]).TryAdd(permission.Name, permission);
    }
}
