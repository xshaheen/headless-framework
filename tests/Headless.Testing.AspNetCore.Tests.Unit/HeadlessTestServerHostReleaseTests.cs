// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using System.Threading.RateLimiting;
using Headless.Testing.AspNetCore;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>A disposed server must leave nothing that keeps its host, and every service in it, in memory.</summary>
public sealed class HeadlessTestServerHostReleaseTests : TestBase
{
    [Theory]
    [InlineData(RateLimiterPlacement.None)]
    [InlineData(RateLimiterPlacement.Application)]
    [InlineData(RateLimiterPlacement.StartupFilter)]
    [InlineData(RateLimiterPlacement.BehindInjectedMiddleware)]
    [InlineData(RateLimiterPlacement.MapBranch)]
    [InlineData(RateLimiterPlacement.MapWhenBranch)]
    [InlineData(RateLimiterPlacement.UseWhenBranch)]
    public async Task should_free_a_derived_host_once_it_is_disposed(RateLimiterPlacement placement)
    {
        // given
        await using var server = new HeadlessTestServer<Program>(
            configureTestServices: services =>
            {
                services.AddRateLimiter(_ => { });
                services.AddSingleton(new Greeting("hello"));
                services.AddSingleton<IStartupFilter>(new PlacementFilter(placement));
            },
            configureWebHost: builder =>
                builder.UseSetting("UseRateLimiter", placement is RateLimiterPlacement.Application ? "true" : "false")
        );
        await server.InitializeAsync();
        var hosts = new List<WeakReference>();

        // when
        for (var i = 0; i < 3; i++)
        {
            hosts.Add(await _StartAndDisposeVariantAsync(server));
        }

        for (var i = 0; i < 20 && hosts.Exists(host => host.IsAlive); i++)
        {
            // Leaves the stack that disposed the host, which would otherwise keep it reachable.
            await Task.Yield();
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        // then
        hosts.Count(host => host.IsAlive).Should().Be(0);
    }

    [Fact]
    public void should_find_the_private_limiter_field_of_the_rate_limiting_middleware()
    {
        // A null field means this ASP.NET Core version renamed it or its type, so disposed hosts leak again.
        var field = RateLimiterReleaseFilter.EndpointLimiterField;

        field.Should().NotBeNull();
        field!.FieldType.Should().Be<PartitionedRateLimiter<HttpContext>>();
    }

    [Fact]
    public async Task should_leave_the_global_limiter_the_application_owns_usable()
    {
        // given
        await using var globalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(_ =>
            RateLimitPartition.GetNoLimiter("all")
        );
        await using var server = new HeadlessTestServer<Program>(
            configureTestServices: services =>
                services.AddRateLimiter(options => options.GlobalLimiter = globalLimiter),
            configureWebHost: builder => builder.UseSetting("UseRateLimiter", "true")
        );
        await server.InitializeAsync();

        // when
        await _StartAndDisposeVariantAsync(server);

        // then
        using var client = server.CreateClient();
        (await client.GetStringAsync("/", AbortToken)).Should().Be("ok");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> _StartAndDisposeVariantAsync(HeadlessTestServer<Program> server)
    {
        await using var variant = await server.DeriveAsync();
        using var client = variant.CreateClient();
        (await client.GetStringAsync("/", AbortToken)).Should().Be("ok");

        return new WeakReference(variant.Services);
    }

    public enum RateLimiterPlacement
    {
        None,
        Application,
        StartupFilter,
        BehindInjectedMiddleware,
        MapBranch,
        MapWhenBranch,
        UseWhenBranch,
    }

    private sealed class PlacementFilter(RateLimiterPlacement placement) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            return app =>
            {
                switch (placement)
                {
                    case RateLimiterPlacement.StartupFilter:
                        app.UseRateLimiter();
                        break;
                    case RateLimiterPlacement.BehindInjectedMiddleware:
                        app.UseMiddleware<InjectedMiddleware>();
                        app.UseRateLimiter();
                        break;
                    case RateLimiterPlacement.MapBranch:
                        app.Map("/branch", branch => branch.UseRateLimiter());
                        break;
                    case RateLimiterPlacement.MapWhenBranch:
                        app.MapWhen(_ => false, branch => branch.UseRateLimiter());
                        break;
                    case RateLimiterPlacement.UseWhenBranch:
                        app.UseWhen(_ => false, branch => branch.UseRateLimiter());
                        break;
                }

                next(app);
            };
        }
    }

    // The extra InvokeAsync parameter makes ASP.NET Core call it through a closure instead of a direct delegate.
    private sealed class InjectedMiddleware(RequestDelegate next)
    {
        public Task InvokeAsync(HttpContext context, Greeting greeting)
        {
            context.Response.Headers["X-Greeting"] = greeting.Text;

            return next(context);
        }
    }

    private sealed record Greeting(string Text);
}
