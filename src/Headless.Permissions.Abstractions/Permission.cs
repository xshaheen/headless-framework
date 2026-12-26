// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Permissions;

/// <summary>
/// Names one permission. Declare it once in a <c>static readonly</c> field:
/// <c>public static readonly Permission Edit = new("Orders.Edit");</c>
/// </summary>
/// <remarks>
/// An attribute argument must be a constant, so <c>[Authorize("Orders.Edit")]</c> takes the name instead of the field.
/// Declare the name once as a <c>const string</c> and build the field from it, so both say the same.
/// </remarks>
/// <param name="name">The name the permission is defined and granted under. A blank one is refused.</param>
[PublicAPI]
public sealed class Permission(string name)
{
    /// <summary>Gets the name the permission is defined and granted under.</summary>
    public string Name { get; } = Argument.IsNotNullOrWhiteSpace(name);

    /// <summary>
    /// Makes the key of a permission whose name is known only at run time, such as one an administrator grants from a
    /// list.
    /// </summary>
    /// <param name="name">The name of the permission.</param>
    /// <returns>The key. It says nothing about whether the permission is defined.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or white space.</exception>
    public static Permission FromRuntimeName(string name)
    {
        return new Permission(name);
    }

    /// <summary>Returns the name.</summary>
    public override string ToString() => Name;
}
