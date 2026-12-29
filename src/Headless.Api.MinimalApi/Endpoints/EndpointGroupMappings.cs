// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Api;

/// <summary>Which endpoint groups one host records, and whether it has mapped them.</summary>
/// <remarks>
/// An options object, as <c>RouteOptions</c> is for route data sources: the options system gives every host one instance
/// of its own, also when no module registered anything. Mapping runs on one thread, before the host serves requests.
/// </remarks>
internal sealed class EndpointGroupMappings
{
    private readonly List<RecordedModule> _modules = [];
    private bool _mappedAll;

    public static EndpointGroupMappings Of(IEndpointRouteBuilder endpoints) =>
        endpoints.ServiceProvider.GetRequiredService<IOptions<EndpointGroupMappings>>().Value;

    public void Record(Action<IEndpointRouteBuilder> map, Type[] groups)
    {
        _modules.Add(new RecordedModule(groups, map));
    }

    public void MapRecorded(IEndpointRouteBuilder endpoints)
    {
        if (_modules.Count == 0)
        {
            throw new InvalidOperationException(
                "MapEndpoints() found no endpoint group. Add the module of each project that declares one, with "
                    + "services.AddModule<TModule>(), before the application is built. A project has a module when it "
                    + "declares a partial class that implements IModule."
            );
        }

        if (_mappedAll)
        {
            throw new InvalidOperationException(
                "MapEndpoints() already mapped every endpoint group, so this call would map nothing and its route prefix "
                    + "and policies would not apply. Call it once."
            );
        }

        _mappedAll = true;

        foreach (var module in _modules)
        {
            module.Map(endpoints);
        }
    }

    /// <summary>Fails when recorded groups exist and <c>MapEndpoints()</c> never ran, because each of its routes would answer 404.</summary>
    public void EnsureAllMapped()
    {
        if (_mappedAll)
        {
            return;
        }

        var unmapped = _modules.SelectMany(module => module.Groups).ToList();

        if (unmapped.Count > 0)
        {
            throw new InvalidOperationException(
                "These endpoint groups are in an added module and are mapped nowhere, so each of their routes would "
                    + $"answer 404: {string.Join(", ", unmapped)}. Call app.MapEndpoints() before the application starts."
            );
        }
    }

    private sealed record RecordedModule(Type[] Groups, Action<IEndpointRouteBuilder> Map);
}
