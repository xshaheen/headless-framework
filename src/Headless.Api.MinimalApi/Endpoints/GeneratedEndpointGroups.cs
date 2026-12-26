// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.Checks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Api;

/// <summary>What a generated <c>AppModule</c> calls for the endpoint groups of its project. Application code never does.</summary>
[PublicAPI]
[EditorBrowsable(EditorBrowsableState.Never)]
public static class GeneratedEndpointGroups
{
    /// <summary>
    /// Records a module and its groups, so that <c>app.MapEndpoints()</c> maps them and the host refuses to start while
    /// one of them is mapped nowhere.
    /// </summary>
    /// <typeparam name="TModule">The module, whose own <c>Map</c> maps its groups with <see cref="MapUnlessMapped{TGroup}"/>.</typeparam>
    /// <param name="services">The service collection of the host.</param>
    /// <param name="groups">Every group of the module.</param>
    public static void Record<TModule>(IServiceCollection services, params Type[] groups)
        where TModule : IEndpointGroup
    {
        Argument.IsNotNull(services);
        Argument.IsNotNull(groups);

        services.Configure<EndpointGroupMappings>(mappings => mappings.Record<TModule>(groups));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStartupFilter, UnmappedEndpointGroupsCheck>());
    }

    /// <summary>Maps a group of the module unless an earlier call mapped its endpoints.</summary>
    /// <typeparam name="TGroup">The group to map.</typeparam>
    /// <param name="endpoints">The application or route group to map on.</param>
    public static void MapUnlessMapped<TGroup>(IEndpointRouteBuilder endpoints)
        where TGroup : IEndpointGroup, allows ref struct
    {
        Argument.IsNotNull(endpoints);

        if (EndpointGroupMappings.Of(endpoints).TryClaim<TGroup>())
        {
#pragma warning disable HE006 // MapEndpoints is built on this call, which follows the record it exists to keep.
            TGroup.Map(endpoints);
#pragma warning restore HE006
        }
    }
}
