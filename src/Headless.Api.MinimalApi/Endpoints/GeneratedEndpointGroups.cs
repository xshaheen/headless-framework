// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.Checks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Api;

/// <summary>What a generated <c>AppModule</c> calls for the endpoint groups of its project. Application code never does.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class GeneratedEndpointGroups
{
    /// <summary>
    /// Records the groups of a module, so that <c>app.MapEndpoints()</c> maps them and the host refuses to start while
    /// <c>MapEndpoints()</c> never ran.
    /// </summary>
    /// <param name="services">The service collection of the host.</param>
    /// <param name="map">Maps every group of the module with <see cref="Map{TGroup}"/>.</param>
    /// <param name="groups">Every group of the module.</param>
    public static void Record(IServiceCollection services, Action<IEndpointRouteBuilder> map, params Type[] groups)
    {
        Argument.IsNotNull(services);
        Argument.IsNotNull(map);
        Argument.IsNotNull(groups);

        services.Configure<EndpointGroupMappings>(mappings => mappings.Record(map, groups));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStartupFilter, UnmappedEndpointGroupsCheck>());
    }

    /// <summary>Maps a group of the module.</summary>
    /// <typeparam name="TGroup">The group to map.</typeparam>
    /// <param name="endpoints">The application or route group to map on.</param>
    public static void Map<TGroup>(IEndpointRouteBuilder endpoints)
        where TGroup : IEndpointGroup, allows ref struct
    {
        Argument.IsNotNull(endpoints);

#pragma warning disable HE006 // The generated module is the one caller that maps a group, and a constrained call reaches an explicit Map.
        TGroup.Map(endpoints);
#pragma warning restore HE006
    }
}
