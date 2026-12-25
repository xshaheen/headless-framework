// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Sockets;
using System.Text;
using Headless;
using Headless.Api;
using Headless.Api.ServiceDefaults;
using Headless.Context;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>Proves over a real connection what a client's disconnect stops on an endpoint that runs to completion.</summary>
public sealed class RunToCompletionTests : TestBase
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _handling = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Theory]
    [InlineData("/orders/detached", false)]
    [InlineData("/orders/attached", true)]
    [InlineData("/mvc/orders", false)]
    public async Task should_finish_the_write_after_the_client_disconnects(string path, bool expectedCancelled)
    {
        // given
        var observed = new List<bool>();
        await using var app = await _CreateAppAsync(observed);
        using var client = await _ConnectAsync(app);
        await client.SendAsync(_Request(path, """{"name":"Pen"}""", missingBytes: 0), AbortToken);
        await _handling.Task.WaitAsync(AbortToken);

        // when
        _Reset(client);
        await _finished.Task.WaitAsync(AbortToken);

        // then: the handler's token, the request's token, and the one application services read
        observed.Should().Equal(expectedCancelled, expectedCancelled, expectedCancelled);
    }

    [Fact]
    public async Task should_not_run_the_handler_when_the_client_disconnects_while_it_sends_the_body()
    {
        // given
        var observed = new List<bool>();
        await using var app = await _CreateAppAsync(observed);
        using var client = await _ConnectAsync(app);
        await client.SendAsync(_Request("/orders/detached", """{"name":"Pen"}""", missingBytes: 100), AbortToken);
        await _entered.Task.WaitAsync(AbortToken);

        // when
        _Reset(client);
        await _finished.Task.WaitAsync(AbortToken);

        // then
        _handling.Task.IsCompleted.Should().BeFalse();
        observed.Should().BeEmpty();
    }

    private async Task<WebApplication> _CreateAppAsync(List<bool> observed)
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.AddHeadless(options => options.OpenTelemetry.Enabled = false);
        builder.Services.AddControllers().AddApplicationPart(typeof(OrderWritesController).Assembly);
        builder.Services.AddSingleton(new OrderWork(saveAsync));

        var app = builder.Build();
        app.UseHeadless();
        app.MapHeadlessEndpoints();
        app.Use(
            async (context, next) =>
            {
                await using var registration = context.RequestAborted.Register(() => _disconnected.TrySetResult());
                _entered.TrySetResult();

                try
                {
                    await next(context);
                }
                finally
                {
                    _finished.TrySetResult();
                }
            }
        );

        var save = async (OrderBody body, HttpContext context, OrderWork work, CancellationToken cancellationToken) =>
        {
            await work.SaveAsync(context, cancellationToken);

            return body.Name;
        };

        app.MapPost("/orders/detached", save).RunToCompletion();
        app.MapPost("/orders/attached", save);
        app.MapControllers().RunToCompletion();
        await app.StartAsync(AbortToken);

        return app;

        async Task saveAsync(HttpContext context, CancellationToken cancellationToken)
        {
            _handling.TrySetResult();
            await _disconnected.Task.WaitAsync(AbortToken);
            var tokens = context.RequestServices.GetRequiredService<ICancellationTokenProvider>();
            observed.Add(cancellationToken.IsCancellationRequested);
            observed.Add(context.RequestAborted.IsCancellationRequested);
            observed.Add(tokens.Token.IsCancellationRequested);
        }
    }

    private static async Task<Socket> _ConnectAsync(WebApplication app)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await socket.ConnectAsync(IPAddress.Loopback, new Uri(app.Urls.Single()).Port, AbortToken);

        return socket;
    }

    private static byte[] _Request(string path, string json, int missingBytes)
    {
        return Encoding.ASCII.GetBytes(
            $"POST {path} HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/json\r\nContent-Length: {json.Length + missingBytes}\r\n\r\n{json}"
        );
    }

    // A zero linger time resets the connection at once, as a client that vanishes does.
    private static void _Reset(Socket client)
    {
        client.LingerState = new LingerOption(enable: true, seconds: 0);
        client.Close();
    }

    internal sealed record OrderBody(string Name);
}

public sealed record OrderWork(Func<HttpContext, CancellationToken, Task> SaveAsync);

[ApiController]
[Route("mvc/orders")]
public sealed class OrderWritesController(OrderWork work) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> SaveAsync(CancellationToken cancellationToken)
    {
        await work.SaveAsync(HttpContext, cancellationToken);

        return NoContent();
    }
}
