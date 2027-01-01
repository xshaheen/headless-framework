// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Sockets;
using System.Text;
using Headless.Api.ServiceDefaults;
using Headless.Mediator;
using Headless.Primitives;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Trace;

namespace Headless.Api.MinimalApi.Benchmarks;

/// <summary>What the host adds around the same two endpoints.</summary>
public enum HostSetup
{
    /// <summary>ASP.NET Core Minimal API alone.</summary>
    Native,

    /// <summary>The mediator endpoint methods without any host defaults.</summary>
    Helpers,

    /// <summary><see cref="Native"/> with ASP.NET Core's request tracing.</summary>
    NativeTracing,

    /// <summary><c>AddHeadless</c> with telemetry off and every <c>UseHeadless</c> step off.</summary>
    HeadlessTelemetryOff,

    /// <summary><c>AddHeadless</c> with every <c>UseHeadless</c> step off.</summary>
    HeadlessNoSteps,

    /// <summary><c>AddHeadless</c> and the whole <c>UseHeadless</c> pipeline.</summary>
    Headless,

    OnlyForwardedHeaders,
    OnlyCompression,
    OnlyStatusCodePages,
    OnlyExceptionHandler,
    OnlyNoCache,
    OnlySecurityHeaders,
}

internal static class BenchmarkHost
{
    public static async Task<WebApplication> StartAsync(HostSetup setup, Action<IEndpointRouteBuilder> map)
    {
        // Test keeps HTTPS redirection and HSTS out: loopback serves plain HTTP.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Test" });

        // A request writes no log entry at this level, as with the level the ASP.NET Core templates ship. The startup
        // measurement also reads its child's console output, which must hold nothing but the figure.
        builder.Configuration.AddInMemoryCollection([new("Logging:LogLevel:Default", "Warning")]);
        builder.WebHost.ConfigureKestrel(static kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton<ISender, StubSender>();
        // The endpoint methods read the response type from the registered handler, which the stub sender never calls.
        builder.Services.AddRequestHandler<GetOrder, Result<OrderView>, UncalledHandler<GetOrder>>();
        builder.Services.AddRequestHandler<CreateOrder, Result<OrderView>, UncalledHandler<CreateOrder>>();

        if (setup is HostSetup.NativeTracing)
        {
            builder.Services.AddOpenTelemetry().WithTracing(static tracing => tracing.AddAspNetCoreInstrumentation());
        }

        var isHeadless = setup >= HostSetup.HeadlessTelemetryOff;

        if (isHeadless)
        {
            builder.AddHeadless(options =>
            {
                options.OpenTelemetry.Enabled = setup is not HostSetup.HeadlessTelemetryOff;
                options.Validation.RequireMapHeadlessEndpoints = false;
                options.Validation.RequireStatusCodesRewriter = false;
            });
        }

        var app = builder.Build();

        if (isHeadless && setup is not HostSetup.Headless)
        {
            app.UseHeadless(options =>
            {
                options.UseForwardedHeaders = setup is HostSetup.OnlyForwardedHeaders;
                options.UseResponseCompression = setup is HostSetup.OnlyCompression;
                options.UseStatusCodePages = setup is HostSetup.OnlyStatusCodePages;
                options.UseExceptionHandler = setup is HostSetup.OnlyExceptionHandler;
                options.SetNoCacheWhenMissingCacheHeaders = setup is HostSetup.OnlyNoCache;
                options.UseSecurityHeaders = setup is HostSetup.OnlySecurityHeaders;
            });
        }
        else if (isHeadless)
        {
            app.UseHeadless();
        }

        map(app);
        await app.StartAsync().ConfigureAwait(false);

        return app;
    }

    public static void MapNative(IEndpointRouteBuilder endpoints, string prefix)
    {
        endpoints.MapGet(
            prefix + "/{id}",
            static async (
                [AsParameters] GetOrder request,
                [FromServices] ISender sender,
                CancellationToken cancellationToken
            ) =>
                TypedResults.Ok((await sender.Send(request, cancellationToken).ConfigureAwait(false)).GetValueOrThrow())
        );

        endpoints.MapPost(
            prefix,
            static async (
                [FromBody] CreateOrder request,
                [FromServices] ISender sender,
                CancellationToken cancellationToken
            ) =>
                TypedResults.Ok((await sender.Send(request, cancellationToken).ConfigureAwait(false)).GetValueOrThrow())
        );
    }

    public static void MapHelpers(IEndpointRouteBuilder endpoints, string prefix)
    {
        endpoints.MapGet<GetOrder>(prefix + "/{id}");
        endpoints.MapPost<CreateOrder>(prefix);
    }

    public static LoopbackClient Connect(WebApplication app)
    {
        var address = app
            .Services.GetRequiredService<IServer>()
            .Features.GetRequiredFeature<IServerAddressesFeature>()
            .Addresses.Single();

        return new LoopbackClient(new Uri(address).Port);
    }
}

/// <summary>
/// One keep-alive connection that sends prepared bytes and reads into a fixed buffer, so the client adds nothing to the
/// allocations the benchmark reports for the whole process.
/// </summary>
internal sealed class LoopbackClient : IDisposable
{
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    private readonly byte[] _buffer = new byte[16 * 1024];

    public LoopbackClient(int port)
    {
        _socket.NoDelay = true;
        _socket.Connect(new IPEndPoint(IPAddress.Loopback, port));
    }

    public static byte[] Get(string path, string acceptEncoding)
    {
        return Encoding.ASCII.GetBytes(
            $"GET {path} HTTP/1.1\r\nHost: localhost\r\nAccept: application/json\r\nAccept-Encoding: {acceptEncoding}\r\n\r\n"
        );
    }

    public static byte[] Post(string path, string json)
    {
        return Encoding.ASCII.GetBytes(
            $"POST {path} HTTP/1.1\r\nHost: localhost\r\nAccept: application/json\r\nContent-Type: application/json\r\nContent-Length: {json.Length}\r\n\r\n{json}"
        );
    }

    public int Send(byte[] request)
    {
        _socket.Send(request);

        var length = 0;
        var end = -1;

        while (end < 0 || length < end)
        {
            var read = _socket.Receive(_buffer.AsSpan(length));

            if (read == 0)
            {
                throw new InvalidOperationException("The server closed the connection.");
            }

            length += read;
            end = _FindEnd(_buffer.AsSpan(0, length));
        }

        if (!_buffer.AsSpan().StartsWith("HTTP/1.1 200"u8))
        {
            throw new InvalidOperationException(Encoding.ASCII.GetString(_buffer, 0, length));
        }

        return length;
    }

    public void Dispose()
    {
        _socket.Dispose();
    }

    private static int _FindEnd(ReadOnlySpan<byte> response)
    {
        var headers = response.IndexOf("\r\n\r\n"u8);

        if (headers < 0)
        {
            return -1;
        }

        var lengthHeader = response[..headers].IndexOf("Content-Length: "u8);

        if (lengthHeader >= 0)
        {
            _ = System.Buffers.Text.Utf8Parser.TryParse(response[(lengthHeader + 16)..], out int bodyLength, out _);

            return headers + 4 + bodyLength;
        }

        return response.EndsWith("\r\n0\r\n\r\n"u8) ? response.Length : -1;
    }
}
