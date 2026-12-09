// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Cloudflare;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>Starts a test host whose pipeline begins with <c>UseCloudflareProxy()</c>.</summary>
internal static class CloudflareProxyTestHost
{
    /// <summary>An address inside the compiled-in Cloudflare range <c>173.245.48.0/20</c>.</summary>
    public const string EdgeIpv4 = "173.245.48.10";

    /// <summary>An address inside the compiled-in Cloudflare range <c>2400:cb00::/32</c>.</summary>
    public const string EdgeIpv6 = "2400:cb00::10";

    /// <summary>A documentation address Cloudflare never uses.</summary>
    public const string Stranger = "198.51.100.9";

    public static async Task<WebApplication> StartAsync(
        Action<CloudflareProxyOptions>? configure = null,
        Action<WebApplication>? map = null,
        ILoggerProvider? logs = null,
        Action<IServiceCollection>? services = null,
        CancellationToken cancellationToken = default
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        if (logs is not null)
        {
            builder.Logging.AddProvider(logs);
        }

        builder.Services.AddHeadlessCloudflare(cloudflare =>
            cloudflare.UseCloudflareProxy(options => configure?.Invoke(options))
        );
        services?.Invoke(builder.Services);

        var app = builder.Build();
        app.UseCloudflareProxy();

        if (map is null)
        {
            app.Run(static _ => Task.CompletedTask);
        }
        else
        {
            map(app);
        }

        await app.StartAsync(cancellationToken);

        return app;
    }

    public static Task<HttpContext> SendAsync(
        this WebApplication app,
        string? peer,
        Action<HttpRequest>? request = null,
        string path = "/",
        CancellationToken cancellationToken = default
    )
    {
        return app.GetTestServer()
            .SendAsync(
                context =>
                {
                    context.Connection.RemoteIpAddress = peer is null ? null : IPAddress.Parse(peer);
                    context.Request.Path = path;
                    request?.Invoke(context.Request);
                },
                cancellationToken
            );
    }
}
