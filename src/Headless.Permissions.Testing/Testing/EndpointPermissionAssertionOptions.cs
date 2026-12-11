// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;

namespace Headless.Permissions.Testing;

/// <summary>Configures which endpoints and authorization declarations the permission assertion accepts.</summary>
[PublicAPI]
public sealed class EndpointPermissionAssertionOptions
{
    /// <summary>
    /// Requires a policy name matching a defined permission, unless the endpoint allows
    /// anonymous callers or has an authorized exemption. Defaults to <see langword="false"/>, which also accepts
    /// registered named policies and attached policies or requirements.
    /// </summary>
    public bool RequirePermissionName { get; set; }

    /// <summary>
    /// Skips an endpoint when the predicate returns <see langword="true"/>. Use this for routes authorized separately,
    /// such as framework-mapped endpoints. The default, <see langword="null"/>, evaluates every endpoint.
    /// </summary>
    public Func<Endpoint, bool>? Exclude { get; set; }
}
