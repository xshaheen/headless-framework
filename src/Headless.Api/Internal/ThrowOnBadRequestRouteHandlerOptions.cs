// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

namespace Headless.Api;

/// <summary>
/// Turns on <see cref="RouteHandlerOptions.ThrowOnBadRequest"/> in every environment once <c>UseHeadless</c> has wired
/// the exception handler, so a Minimal API request that cannot be bound reaches <see cref="HeadlessApiExceptionHandler"/>
/// as a <see cref="BadHttpRequestException"/>.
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
/// which closes the connection. So the option stays at ASP.NET Core's default until <c>UseHeadless</c> sets
/// <see cref="ExceptionHandlerWired"/> as it adds that middleware; an application that registers the services but
/// builds its own pipeline keeps the bare status codes. ASP.NET Core reads the option at the first Minimal API
/// <c>Map*</c> call, so it is turned on only when <c>UseHeadless</c> runs before any endpoint is mapped, the order the
/// guide prescribes. MVC's form-limit check reads the same flag and option, so both stacks answer alike.
/// </para>
/// </remarks>
internal sealed class ThrowOnBadRequestRouteHandlerOptions : IConfigureOptions<RouteHandlerOptions>
{
    /// <summary>Whether <c>UseHeadless</c> added the exception handler middleware, which turns the option on.</summary>
    public bool ExceptionHandlerWired { get; set; }

    public void Configure(RouteHandlerOptions options)
    {
        if (ExceptionHandlerWired)
        {
            options.ThrowOnBadRequest = true;
        }
    }
}
