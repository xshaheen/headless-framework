// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Permissions;

/// <summary>
/// Marks an endpoint that deliberately requires no permission, so an endpoint permission inventory accepts it without
/// a permission, a named policy, or <c>[AllowAnonymous]</c>.
/// </summary>
/// <remarks>
/// <para>
/// The attribute changes nothing at run time: the endpoint's own authorization metadata still decides every request.
/// It only records the decision for <c>EndpointPermissionAssertions</c> in <c>Headless.Permissions.Testing</c>, which
/// fails a host with an endpoint that declares neither a permission nor an exemption.
/// </para>
/// <para>
/// Put it on a controller or action, or add it to a Minimal API endpoint or route group with
/// <c>.WithMetadata(new ExemptFromPermissionsAttribute("..."))</c>.
/// </para>
/// </remarks>
/// <param name="reason">Why the endpoint needs no permission, such as "every signed-in user reads their own profile".</param>
/// <exception cref="ArgumentNullException"><paramref name="reason"/> is <see langword="null"/>.</exception>
/// <exception cref="ArgumentException"><paramref name="reason"/> is empty or white space.</exception>
[PublicAPI]
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class ExemptFromPermissionsAttribute(string reason) : Attribute
{
    /// <summary>Why the endpoint needs no permission.</summary>
    public string Reason { get; } = Argument.IsNotNullOrWhiteSpace(reason);
}
