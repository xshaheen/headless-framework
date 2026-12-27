// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives;

namespace Headless.Permissions;

/// <summary>
/// A single permission within a <see cref="PermissionGroupDefinition"/>. Permissions may be nested with
/// <see cref="AddChild"/> for display and structural grouping, and may declare advisory prerequisites via
/// <see cref="DependsOn"/> or high-risk status via <see cref="IsSecurityCritical"/>. Runtime evaluation in
/// <see cref="IPermissionManager"/> is flat and independent per permission: neither <see cref="Parent"/> nor
/// <see cref="DependsOn"/> implicitly grants, denies, or blocks grants. Instances are created through
/// <see cref="AddChild"/> or <see cref="IPermissionDefinitionContext"/> rather than constructed directly.
/// </summary>
public sealed class PermissionDefinition : ICanAddChildPermission, IHasExtraProperties
{
    private readonly List<PermissionDefinition> _children;
    private readonly List<string> _dependsOn;

    internal PermissionDefinition(string name, string? displayName = null, bool isEnabled = true)
    {
        Name = Argument.IsNotNullOrWhiteSpace(name);
        DisplayName = displayName ?? name;
        IsEnabled = isEnabled;
        Providers = [];
        _children = [];
        _dependsOn = [];
    }

    /// <summary>Unique name of the permission.</summary>
    public string Name { get; }

    /// <summary>Display name of the permission.</summary>
    [field: AllowNull, MaybeNull]
    public string DisplayName
    {
        get;
        set => field = Argument.IsNotNullOrWhiteSpace(value);
    }

    /// <summary>
    /// Parent of this permission for display and structural grouping, if one exists.
    /// <see cref="IPermissionManager"/> evaluates each permission independently and does not enforce
    /// <see cref="Parent"/> grants at runtime.
    /// </summary>
    public PermissionDefinition? Parent { get; private set; }

    /// <summary>
    /// A list of allowed providers to get/set value of this permission.
    /// An empty list indicates that all providers are allowed.
    /// </summary>
    public List<string> Providers { get; }

    /// <summary>Children of this permission.</summary>
    public IReadOnlyList<PermissionDefinition> Children => _children;

    /// <summary>
    /// Advisory prerequisite permission names that a role or user typically also needs for this permission to be
    /// useful in workflows. Forms a directed acyclic graph validated when static definitions are built.
    /// Has no effect on runtime grant evaluation in <see cref="IPermissionManager"/>.
    /// </summary>
    public IReadOnlyList<string> DependsOn => _dependsOn;

    /// <summary>
    /// Advisory flag marking this permission as high-risk (for example, PII access, secret management,
    /// destructive administration, or owner-equivalent capability) so role editors and audits can highlight it.
    /// Has no effect on runtime grant evaluation. Default: <see langword="false"/>.
    /// </summary>
    public bool IsSecurityCritical { get; set; }

    /// <summary>Bag of custom properties for this permission definition.</summary>
    public ExtraProperties ExtraProperties { get; } = [];

    /// <summary>
    /// <para>
    /// Indicates whether this permission is enabled or disabled.
    /// A permission is normally enabled.
    /// A disabled permission can not be granted to anyone, but it is still
    /// will be available to check its value (while it will always be false).
    /// </para>
    /// <para>
    /// Disabling a permission would be helpful to hide a related application
    /// functionality from users/clients.
    /// </para>
    /// <para>Default: true.</para>
    /// </summary>
    public bool IsEnabled { get; set; }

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

    /// <summary>
    /// Declares an advisory prerequisite permission name for this permission and returns this instance for chaining.
    /// Duplicate names (ordinal) are ignored.
    /// </summary>
    /// <param name="permissionName">Name of the prerequisite permission.</param>
    /// <returns>This <see cref="PermissionDefinition"/> instance.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="permissionName"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="permissionName"/> is empty or white space.</exception>
    public PermissionDefinition AddDependency(string permissionName)
    {
        Argument.IsNotNullOrWhiteSpace(permissionName);

        if (!_dependsOn.Contains(permissionName, StringComparer.Ordinal))
        {
            _dependsOn.Add(permissionName);
        }

        return this;
    }

    /// <summary>
    /// Declares multiple advisory prerequisite permission names for this permission and returns this instance for
    /// chaining. Duplicate names (ordinal) are ignored.
    /// </summary>
    /// <param name="permissionNames">Names of the prerequisite permissions.</param>
    /// <returns>This <see cref="PermissionDefinition"/> instance.</returns>
    /// <exception cref="ArgumentNullException">Any element in <paramref name="permissionNames"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Any element in <paramref name="permissionNames"/> is empty or white space.</exception>
    public PermissionDefinition AddDependencies(params ReadOnlySpan<string> permissionNames)
    {
        foreach (var permissionName in permissionNames)
        {
            AddDependency(permissionName);
        }

        return this;
    }

    /// <summary>
    /// Removes an advisory prerequisite permission name from <see cref="DependsOn"/> if present, and returns this
    /// instance for chaining.
    /// </summary>
    /// <param name="permissionName">Name of the prerequisite permission to remove.</param>
    /// <returns>This <see cref="PermissionDefinition"/> instance.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="permissionName"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="permissionName"/> is empty or white space.</exception>
    public PermissionDefinition RemoveDependency(string permissionName)
    {
        Argument.IsNotNullOrWhiteSpace(permissionName);

        var index = _dependsOn.FindIndex(name => string.Equals(name, permissionName, StringComparison.Ordinal));

        if (index >= 0)
        {
            _dependsOn.RemoveAt(index);
        }

        return this;
    }

    /// <summary>Sets <see cref="IsSecurityCritical"/> and returns this instance for chaining.</summary>
    /// <param name="isSecurityCritical">Whether this permission is security-critical. Default: <see langword="true"/>.</param>
    /// <returns>This <see cref="PermissionDefinition"/> instance.</returns>
    public PermissionDefinition WithSecurityCritical(bool isSecurityCritical = true)
    {
        IsSecurityCritical = isSecurityCritical;

        return this;
    }

    /// <summary>
    /// Adds a child permission whose <see cref="Parent"/> is set to this permission for display and structural
    /// grouping, and returns it for further chaining.
    /// </summary>
    public PermissionDefinition AddChild(string name, string? displayName = null, bool isEnabled = true)
    {
        var child = new PermissionDefinition(name, displayName, isEnabled) { Parent = this };

        _children.Add(child);

        return child;
    }

    /// <summary>Removes a child permission by name.</summary>
    /// <param name="name">The name of the child permission to remove.</param>
    /// <exception cref="InvalidOperationException">No child with the given <paramref name="name"/> exists under this permission.</exception>
    public void RemoveChild(string name)
    {
        var childToRemove = _children.Find(c => string.Equals(c.Name, name, StringComparison.Ordinal))
            ?? throw new InvalidOperationException(
                $"Could not find a permission named '{name}' in the Children of this permission '{Name}'."
            );

        childToRemove.Parent = null;
        _children.Remove(childToRemove);
    }

    public override string ToString()
    {
        return $"[{nameof(PermissionDefinition)} {Name}]";
    }
}
