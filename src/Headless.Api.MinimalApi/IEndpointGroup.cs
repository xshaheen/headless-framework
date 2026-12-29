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
/// Never call <see cref="Map"/> yourself: <c>MapEndpoints()</c> maps every group once, so a direct call maps the group a
/// second time. To put every group under a route prefix or a policy, call <c>MapEndpoints()</c> on a route group. To
/// give one group its own prefix or policy, apply it inside its <see cref="Map"/>.
/// </para>
/// </remarks>
public interface IEndpointGroup
{
    /// <summary>Maps this group's endpoints on <paramref name="endpoints"/>.</summary>
    /// <param name="endpoints">The application or route group to map the endpoints on.</param>
    static abstract void Map(IEndpointRouteBuilder endpoints);
}
