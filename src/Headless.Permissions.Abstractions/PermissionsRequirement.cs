// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Authorization;

namespace Headless.Permissions;

/// <summary>
/// ASP.NET Core authorization requirement that demands several permissions, evaluated by the handler
/// that <c>AddHeadlessPermissions</c> registers. When <see cref="RequiresAll"/> is <see langword="true"/>
/// all listed permissions must be granted; when <see langword="false"/> at least one must be granted.
/// </summary>
[PublicAPI]
public sealed class PermissionsRequirement : IAuthorizationRequirement
{
    /// <summary>Initializes the requirement.</summary>
    /// <param name="permissions">
    /// The permissions to evaluate, at least one. Duplicates are dropped, keeping the first occurrence's order.
    /// </param>
    /// <param name="requiresAll">
    /// <see langword="true"/> to require every permission; <see langword="false"/> to require at least one.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="permissions"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="permissions"/> is empty.</exception>
    public PermissionsRequirement(IReadOnlyCollection<Permission> permissions, bool requiresAll)
    {
        // An empty all-of set is vacuously satisfied and would authorize every caller, so it is refused here rather
        // than at request time.
        Argument.IsNotNullOrEmpty(permissions);
        Argument.HasNoNulls(permissions);

        Permissions = [.. permissions.DistinctBy(permission => permission.Name, StringComparer.Ordinal)];
        RequiresAll = requiresAll;
    }

    /// <summary>The distinct permissions to evaluate.</summary>
    public IReadOnlyList<Permission> Permissions { get; }

    /// <summary>
    /// When <see langword="true"/>, all listed permissions must be granted (AND).
    /// When <see langword="false"/>, any single granted permission satisfies the requirement (OR).
    /// </summary>
    public bool RequiresAll { get; }

    public override string ToString()
    {
        return $"PermissionsRequirement: {string.Join(", ", Permissions)}";
    }
}
