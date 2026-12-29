// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Options;

namespace Headless.Api;

/// <summary>Stops the start of a web host that records an endpoint group and maps it nowhere.</summary>
/// <remarks>
/// A startup filter rather than an <c>IHeadlessStartupValidator</c>: a host built on a <c>Startup</c> class maps its
/// endpoints while the server starts, which is after those validators ran, and a worker with no web server may add the
/// same module for its jobs and has nothing to map on.
/// </remarks>
internal sealed class UnmappedEndpointGroupsCheck(IOptions<EndpointGroupMappings> mappings) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            next(app);
            mappings.Value.EnsureAllMapped();
        };
    }
}
