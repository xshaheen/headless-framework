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
/// <para>
/// With the option off (ASP.NET Core's default outside Development) the request delegate factory answers a bare 400
/// and keeps the cause to itself, so a form over its limits looks like a malformed one and an unsupported content
/// type gets no problem body. The handler answers the same bad-request problem the bare 400 was rewritten to.
/// Registered once, before the application's own configuration, which can still turn it off.
/// </para>
/// <para>
/// Throwing is safe only where the exception handler middleware runs: without it, the exception reaches the server,
/// which closes the connection. <c>UseHeadless</c> sets <see cref="Enabled"/> to <see langword="false"/> when its
/// exception handler step is off, which leaves ASP.NET Core's default in place. ASP.NET Core reads the option at the
/// first Minimal API <c>Map*</c> call, so that applies only when <c>UseHeadless</c> runs before any endpoint is mapped,
/// the order the guide prescribes. MVC's form-limit check reads the same option, so both stacks answer alike.
/// </para>
/// </remarks>
internal sealed class ThrowOnBadRequestRouteHandlerOptions : IConfigureOptions<RouteHandlerOptions>
{
    /// <summary>Whether the option is turned on; <c>UseHeadless</c> turns it off with its exception handler.</summary>
    public bool Enabled { get; set; } = true;

    public void Configure(RouteHandlerOptions options)
    {
        if (Enabled)
        {
            options.ThrowOnBadRequest = true;
        }
    }
}
