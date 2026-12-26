// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Routing;

namespace Headless.Api;

/// <summary>
/// A set of Minimal API endpoints that one type maps. The build adds every group of a project to that project's generated
/// <c>&lt;AssemblyName&gt;.AppModule</c>, so <c>services.AddModule&lt;AppModule&gt;()</c> and
/// <see cref="RouteBuilderExtensions.MapEndpoints(IEndpointRouteBuilder)"/>, each called once, map them all.
/// </summary>
/// <remarks>
/// <para>
/// A type is a group when it implements this interface itself or through a base type. It is never constructed, so a
/// handler takes its services as parameters rather than from a constructor.
/// </para>
/// <para>
/// Never call <see cref="Map"/> yourself: <c>MapEndpoints</c> records that the group is mapped, and without that record
/// the group is mapped again without the prefix and policy of your call.
/// </para>
/// </remarks>
[PublicAPI]
public interface IEndpointGroup
{
    /// <summary>Maps this group's endpoints on <paramref name="endpoints"/>.</summary>
    /// <param name="endpoints">The application or route group to map the endpoints on.</param>
    static abstract void Map(IEndpointRouteBuilder endpoints);
}
