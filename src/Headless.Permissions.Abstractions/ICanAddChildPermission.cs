// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Permissions;

/// <summary>
/// Implemented by containers that can host permissions — a <see cref="PermissionGroupDefinition"/> (top-level
/// permissions) and a <see cref="PermissionDefinition"/> (nested child permissions) — so both can be built with
/// the same fluent <c>AddChild</c> call.
/// </summary>
public interface ICanAddChildPermission
{
    /// <summary>Creates a permission under this container and returns it so further children can be chained onto it.</summary>
    /// <param name="permission">The key, which gives the definition its name.</param>
    /// <param name="displayName">Optional localized display name; defaults to the permission's name when omitted.</param>
    /// <param name="isEnabled">Whether the permission starts enabled. A disabled permission can never be granted.</param>
    PermissionDefinition AddChild(Permission permission, string? displayName = null, bool isEnabled = true);
}
