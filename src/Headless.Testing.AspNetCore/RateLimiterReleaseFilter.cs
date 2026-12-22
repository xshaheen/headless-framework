// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Builder.Extensions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Testing.AspNetCore;

/// <summary>
/// Disposes the limiter each <c>UseRateLimiter</c> middleware creates, once the host is disposed, so the garbage
/// collector can free that host.
/// </summary>
/// <remarks>
/// The middleware never disposes its limiter. The limiter's running timer then keeps the middleware, the pipeline, and
/// the host's services in memory for the rest of the process, which costs a test process one whole host per server.
/// Neither the middleware nor the limiter is reachable through public API: the application's own pipeline bypasses any
/// replaced <see cref="IApplicationBuilder" />, so this filter reads the built pipeline by reflection. It leaves
/// <see cref="RateLimiterOptions.GlobalLimiter" /> alone, because the application owns it and hosts may share it.
/// </remarks>
internal sealed class RateLimiterReleaseFilter : IStartupFilter, IDisposable
{
    private const BindingFlags _InstanceFields =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    /// <summary>The middleware's limiter field, or <see langword="null" /> when ASP.NET Core renamed it or its type.</summary>
    internal static readonly FieldInfo? EndpointLimiterField = typeof(RateLimiterOptions)
        .Assembly.GetType("Microsoft.AspNetCore.RateLimiting.RateLimitingMiddleware")
        ?.GetField("_endpointLimiter", _InstanceFields);

    private RequestDelegate? _pipeline;

    /// <summary>
    /// Registers the filter ahead of every other startup filter, so the pipeline it captures includes the middleware
    /// they add. The container creates it, and so disposes it with the host.
    /// </summary>
    /// <param name="services">The host's services.</param>
    public static void AddTo(IServiceCollection services)
    {
        services.Insert(0, ServiceDescriptor.Singleton<IStartupFilter, RateLimiterReleaseFilter>());
    }

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            // Adds no middleware: it keeps a reference to the pipeline behind it and returns that pipeline unchanged.
            app.Use(pipeline => _pipeline = pipeline);
            next(app);
        };
    }

    public void Dispose()
    {
        var pipeline = Interlocked.Exchange(ref _pipeline, value: null);

        if (pipeline is null || EndpointLimiterField is not { DeclaringType: { } middlewareType })
        {
            return;
        }

        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<object>();
        pending.Push(pipeline);

        while (pending.TryPop(out var node))
        {
            if (!visited.Add(node))
            {
                continue;
            }

            if (node is Delegate link)
            {
                if (link.Target is { } target)
                {
                    pending.Push(target);
                }

                continue;
            }

            if (middlewareType.IsInstanceOfType(node))
            {
                (EndpointLimiterField.GetValue(node) as IDisposable)?.Dispose();
            }

            for (var type = node.GetType(); type is not null; type = type.BaseType)
            {
                foreach (var field in type.GetFields(_InstanceFields))
                {
                    if (_LeadsToMiddleware(field.FieldType) && field.GetValue(node) is { } value)
                    {
                        pending.Push(value);
                    }
                }
            }
        }
    }

    // The ways one middleware holds the next. Following every field instead would walk into the host's services.
    private static bool _LeadsToMiddleware(Type fieldType)
    {
        return fieldType.IsAssignableTo(typeof(Delegate))
            // The closure ASP.NET Core wraps around a middleware whose Invoke takes extra parameters holds it as object.
            || fieldType == typeof(object)
            // A closure nested in another one, as in a lambda that captures variables of two scopes.
            || fieldType.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false)
            || fieldType == typeof(MapOptions)
            || fieldType == typeof(MapWhenOptions);
    }
}
