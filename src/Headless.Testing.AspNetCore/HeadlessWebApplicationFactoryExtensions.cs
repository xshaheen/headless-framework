// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Checks;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.AspNetCore.TestHost;

namespace Microsoft.AspNetCore.Mvc.Testing;

/// <summary>
/// Extension methods for <see cref="WebApplicationFactory{TEntryPoint}"/>.
/// </summary>
[PublicAPI]
public static class HeadlessWebApplicationFactoryExtensions
{
    /// <summary>
    /// Creates an <see cref="HttpClient"/> whose requests reach the application with
    /// <see cref="Microsoft.AspNetCore.Http.ConnectionInfo.RemoteIpAddress"/> set to
    /// <paramref name="remoteIpAddress"/>, for code that reads the client IP, such as rate limiting, audit, or IP
    /// allow-lists.
    /// </summary>
    /// <remarks>
    /// The in-memory test server sets no remote address, so without this every request reaches the application with a
    /// <see langword="null"/> <see cref="Microsoft.AspNetCore.Http.ConnectionInfo.RemoteIpAddress"/>. Middleware that
    /// rewrites the address, such as forwarded-headers handling, still runs after it.
    /// </remarks>
    /// <typeparam name="TEntryPoint">The application entry point type.</typeparam>
    /// <param name="factory">The web application factory.</param>
    /// <param name="remoteIpAddress">The client address every request from this client carries.</param>
    /// <param name="options">
    /// The base address, redirect, and cookie handling. Defaults to
    /// <see cref="WebApplicationFactory{TEntryPoint}.ClientOptions"/>, the options
    /// <see cref="WebApplicationFactory{TEntryPoint}.CreateClient()"/> uses.
    /// </param>
    /// <returns>The client. Dispose it when the test ends.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="factory"/> or <paramref name="remoteIpAddress"/> is <see langword="null"/>.
    /// </exception>
    public static HttpClient CreateClient<TEntryPoint>(
        this WebApplicationFactory<TEntryPoint> factory,
        IPAddress remoteIpAddress,
        WebApplicationFactoryClientOptions? options = null
    )
        where TEntryPoint : class
    {
        Argument.IsNotNull(factory);
        Argument.IsNotNull(remoteIpAddress);

        options ??= factory.ClientOptions;

        // The same handler chain WebApplicationFactory builds for CreateClient(options), over a server handler that
        // stamps the address on each request's HttpContext before the application pipeline runs.
        var handler = factory.Server.CreateHandler(context => context.Connection.RemoteIpAddress = remoteIpAddress);

#pragma warning disable CA2000 // Each handler is owned by the one that wraps it, and the outermost by the returned client
        if (options.HandleCookies)
        {
            handler = new CookieContainerHandler { InnerHandler = handler };
        }

        if (options.AllowAutoRedirect)
        {
            handler = new RedirectHandler(options.MaxAutomaticRedirections) { InnerHandler = handler };
        }
#pragma warning restore CA2000

        return new HttpClient(handler) { BaseAddress = options.BaseAddress };
    }
}
