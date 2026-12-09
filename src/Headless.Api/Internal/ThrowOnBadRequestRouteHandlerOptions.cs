// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

namespace Headless.Api;

/// <summary>
/// Turns on <see cref="RouteHandlerOptions.ThrowOnBadRequest"/> in every environment, so a Minimal API request that
/// cannot be bound reaches <see cref="HeadlessApiExceptionHandler"/> as a <see cref="BadHttpRequestException"/>.
/// </summary>
/// <remarks>
/// With the option off (ASP.NET Core's default outside Development) the request delegate factory answers a bare 400
/// and keeps the cause to itself, so a form over its limits looks like a malformed one and an unsupported content
/// type gets no problem body. The handler answers the same bad-request problem the bare 400 was rewritten to, so
/// nothing else changes. Registered once, before the application's own configuration, which can still turn it off.
/// </remarks>
internal sealed class ThrowOnBadRequestRouteHandlerOptions : IConfigureOptions<RouteHandlerOptions>
{
    public void Configure(RouteHandlerOptions options)
    {
        options.ThrowOnBadRequest = true;
    }
}
