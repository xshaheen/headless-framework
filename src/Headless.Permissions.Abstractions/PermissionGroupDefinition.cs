// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives;

namespace Headless.Permissions;

/// <summary>
/// A named container that groups related permissions for display and organization. Permissions are added with
/// <see cref="AddChild"/> and may themselves nest further children to form a tree. Instances are created through
/// <see cref="IPermissionDefinitionContext.AddGroup"/> rather than constructed directly.
/// </summary>
public sealed class PermissionGroupDefinition : ICanAddChildPermission, IHasExtraProperties
{
    private readonly List<PermissionDefinition> _permissions;

    internal PermissionGroupDefinition(string name, string? displayName = null)
    {
        Name = Argument.IsNotNullOrWhiteSpace(name);
        DisplayName = displayName ?? name;
        _permissions = [];
    }

    /// <summary>Unique name of the group.</summary>
    public string Name { get; }

    /// <summary>The display name of the group.</summary>
    [field: AllowNull, MaybeNull]
    public string DisplayName
    {
        get;
        set => field = Argument.IsNotNullOrWhiteSpace(value);
    }

    /// <summary>Bag of custom properties for this permission group.</summary>
    public ExtraProperties ExtraProperties { get; } = [];

    /// <summary>List of permissions in this group.</summary>
    public IReadOnlyList<PermissionDefinition> Permissions => _permissions;

    /// <summary>Gets/sets a key-value on the <see cref="ExtraProperties"/>.</summary>
    /// <param name="name">Name of the property</param>
    /// <returns>
    /// Returns the value in the <see cref="ExtraProperties"/> dictionary by given <paramref name="name"/>.
    /// Returns null if given <paramref name="name"/> is not present in the <see cref="ExtraProperties"/> dictionary.
    /// </returns>
    public object? this[string name]
    {
        get => ExtraProperties.GetOrDefault(name);
        set => ExtraProperties[name] = value;
    }

    /// <summary>Returns every permission in this group, flattening nested children into a single pre-order list.</summary>
    public List<PermissionDefinition> GetFlatPermissions()
    {
        var permissions = new List<PermissionDefinition>();

        foreach (var permission in _permissions)
        {
            _AddPermissionToListRecursively(permissions, permission);
        }

        return permissions;
    }

    /// <summary>Finds a permission by name within this group, searching nested children recursively.</summary>
    /// <returns>The matching permission, or <see langword="null"/> if none is found in this group.</returns>
    public PermissionDefinition? GetPermissionOrDefault(string name)
    {
        Argument.IsNotNull(name);

        return _GetPermissionOrDefaultRecursively(Permissions, name);
    }

    /// <summary>
    /// Adds a top-level permission to this group and returns it for chaining. Unlike
    /// <see cref="PermissionDefinition.AddChild"/>, the created permission has no <see cref="PermissionDefinition.Parent"/>.
    /// </summary>
    public PermissionDefinition AddChild(Permission permission, string? displayName = null, bool isEnabled = true)
    {
        var definition = new PermissionDefinition(Argument.IsNotNull(permission).Name, displayName, isEnabled);
        _permissions.Add(definition);

        return definition;
    }

    private static PermissionDefinition? _GetPermissionOrDefaultRecursively(
        IReadOnlyList<PermissionDefinition> permissions,
        string name
    )
    {
        foreach (var permission in permissions)
        {
            if (string.Equals(permission.Name, name, StringComparison.Ordinal))
            {
                return permission;
            }

            var childPermission = _GetPermissionOrDefaultRecursively(permission.Children, name);

            if (childPermission is not null)
            {
                return childPermission;
            }
        }

        return null;
    }

    private static void _AddPermissionToListRecursively(
        List<PermissionDefinition> list,
        PermissionDefinition permission
    )
    {
        list.Add(permission);

        foreach (var child in permission.Children)
        {
            _AddPermissionToListRecursively(list, child);
        }
    }

    public override string ToString()
    {
        return $"[{nameof(PermissionGroupDefinition)} {Name}]";
    }
}
