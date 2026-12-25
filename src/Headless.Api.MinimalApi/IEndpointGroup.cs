// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Routing;

namespace Headless.Api;

/// <summary>
/// A set of Minimal API endpoints that one type maps. The endpoint source generator collects every group in an assembly
/// into one more group, <c>&lt;AssemblyName&gt;.EndpointsModule</c>, which maps them all.
/// </summary>
/// <remarks>
/// <para>
/// Nothing maps implicitly: call <see cref="RouteBuilderExtensions.MapEndpoints{TGroup}"/> with the generated module, or
/// with a single group, on the application or on a route group whose prefix and conventions should apply to all of it.
/// </para>
/// <para>
/// The generator finds a type that names <see cref="IEndpointGroup"/> in its own base list. The type is never
/// constructed, so a handler takes its services as parameters rather than from a constructor.
/// </para>
/// </remarks>
[PublicAPI]
public interface IEndpointGroup
{
    /// <summary>Maps this group's endpoints on <paramref name="endpoints"/>.</summary>
    /// <param name="endpoints">The application or route group to map the endpoints on.</param>
    static abstract void Map(IEndpointRouteBuilder endpoints);
}
