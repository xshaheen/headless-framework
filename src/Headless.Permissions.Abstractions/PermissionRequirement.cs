// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Authorization;

namespace Headless.Permissions;

/// <summary>
/// ASP.NET Core authorization requirement that demands a single permission. Add it to an authorization policy; the
/// handler that <c>AddHeadlessPermissions</c> registers resolves the permission for the current user through
/// <see cref="IPermissionManager"/>. An undefined or disabled permission is never granted.
/// </summary>
[PublicAPI]
public sealed class PermissionRequirement(Permission permission) : IAuthorizationRequirement
{
    /// <summary>The permission that the current user must be granted.</summary>
    public Permission Permission { get; } = Argument.IsNotNull(permission);

    public override string ToString()
    {
        return $"PermissionRequirement: {Permission}";
    }
}
