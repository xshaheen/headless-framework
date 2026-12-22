// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Testing.AspNetCore;

/// <summary>Extension methods that let a disposed test host leave memory when the application uses the rate limiter.</summary>
[PublicAPI]
public static class RateLimiterReleaseExtensions
{
    /// <summary>
    /// Disposes the limiter each <c>UseRateLimiter</c> middleware creates once the host is disposed, so the host can
    /// leave memory. Call it on a host you start from your own <c>WebApplicationFactory</c>;
    /// <see cref="HeadlessTestServer{TProgram}"/> already does.
    /// </summary>
    /// <remarks>
    /// ASP.NET Core never disposes that limiter, and its timer keeps the whole host in memory until the process ends.
    /// A repeated call registers no second release. It moves the existing one back ahead of every startup filter.
    /// <para>
    /// Call it from <c>ConfigureTestServices</c>. It covers a middleware any startup filter adds, also one registered
    /// later. After inserting a filter ahead of the filters already registered, call it again. It leaves
    /// <see cref="Microsoft.AspNetCore.RateLimiting.RateLimiterOptions.GlobalLimiter"/> to the application, and does
    /// not reach a rate limiter inside an endpoint's own pipeline.
    /// </para>
    /// </remarks>
    /// <param name="services">The host's services.</param>
    /// <returns>The same service collection for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    public static IServiceCollection AddRateLimiterRelease(this IServiceCollection services)
    {
        Argument.IsNotNull(services);

        // The first startup filter wraps every other one, so the pipeline it captures includes the middleware they add.
        // A repeated call moves the filter back to the front, because another filter may have been inserted there since.
        for (var i = services.Count - 1; i >= 0; i--)
        {
            if (services[i].ImplementationType == typeof(RateLimiterReleaseFilter))
            {
                services.RemoveAt(i);
            }
        }

        // Registered by type, so the container creates the filter and disposes it with the host.
        services.Insert(0, ServiceDescriptor.Singleton<IStartupFilter, RateLimiterReleaseFilter>());

        return services;
    }
}
