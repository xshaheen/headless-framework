// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Api;

/// <summary>Which endpoint groups one host records, and which of them it has mapped.</summary>
/// <remarks>
/// An options object, as <c>RouteOptions</c> is for route data sources: the options system gives every host one instance
/// of its own, also when no module registered anything. Mapping runs on one thread, before the host serves requests.
/// </remarks>
internal sealed class EndpointGroupMappings
{
    private readonly List<RecordedModule> _modules = [];
    private readonly HashSet<Type> _mapped = [];
    private readonly HashSet<MethodInfo> _maps = [];
    private bool _mappedAll;

    public static EndpointGroupMappings Of(IEndpointRouteBuilder endpoints) =>
        endpoints.ServiceProvider.GetRequiredService<IOptions<EndpointGroupMappings>>().Value;

    public void Record<TModule>(Type[] groups)
        where TModule : IEndpointGroup
    {
        _modules.Add(new RecordedModule(groups, GeneratedEndpointGroups.MapUnlessMapped<TModule>));
    }

    /// <summary>
    /// Marks a group as mapped, or returns <see langword="false"/> when its endpoints already are. The method that maps them
    /// decides, not the type: a base and the groups that inherit its <c>Map</c> have the same endpoints, so mapping one of
    /// them under a policy must keep the others from adding those endpoints again without it.
    /// </summary>
    public bool TryClaim<TGroup>()
        where TGroup : IEndpointGroup, allows ref struct
    {
#pragma warning disable HE006 // Reads which method the group runs and never calls it.
        Action<IEndpointRouteBuilder> map = TGroup.Map;
#pragma warning restore HE006

        _mapped.Add(typeof(TGroup));

        return _maps.Add(map.Method);
    }

    public void MapRecorded(IEndpointRouteBuilder endpoints)
    {
        if (_modules.Count == 0)
        {
            throw new InvalidOperationException(
                "MapEndpoints() found no endpoint group. Add the module of each project that declares one, with "
                    + "services.AddModule<AppModule>(), before the application is built. A project gets an AppModule when "
                    + "a class in it implements IEndpointGroup."
            );
        }

        if (_mappedAll)
        {
            throw new InvalidOperationException(
                "MapEndpoints() already mapped every endpoint group, so this call would map nothing and its route prefix "
                    + "and policies would not apply. Call it once. To map some groups under a prefix or a policy, call "
                    + "MapEndpoints<TGroup>() on that route group before MapEndpoints()."
            );
        }

        _mappedAll = true;

        foreach (var module in _modules)
        {
            module.MapUnlessMapped(endpoints);
        }
    }

    /// <summary>Fails when a recorded group is mapped nowhere, because each of its routes would answer 404.</summary>
    public void EnsureAllMapped()
    {
        var unmapped = _modules.SelectMany(module => module.Groups).Where(group => !_mapped.Contains(group)).ToList();

        if (unmapped.Count > 0)
        {
            throw new InvalidOperationException(
                "These endpoint groups are in an added module and are mapped nowhere, so each of their routes would "
                    + $"answer 404: {string.Join(", ", unmapped)}. Call app.MapEndpoints() before the application starts."
            );
        }
    }

    private sealed record RecordedModule(Type[] Groups, Action<IEndpointRouteBuilder> MapUnlessMapped);
}
