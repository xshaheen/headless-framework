// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using System.Threading.RateLimiting;
using Headless.Testing.AspNetCore;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>A disposed test host must leave nothing that keeps its host, and every service in it, in memory.</summary>
public sealed class HeadlessTestServerHostReleaseTests : TestBase
{
    [Theory]
    [InlineData(RateLimiterPlacement.None)]
    [InlineData(RateLimiterPlacement.Application)]
    [InlineData(RateLimiterPlacement.StartupFilter)]
    [InlineData(RateLimiterPlacement.BehindInjectedMiddleware)]
    [InlineData(RateLimiterPlacement.BehindWrappingMiddleware)]
    [InlineData(RateLimiterPlacement.MapBranch)]
    [InlineData(RateLimiterPlacement.MapWhenBranch)]
    [InlineData(RateLimiterPlacement.UseWhenBranch)]
    [InlineData(RateLimiterPlacement.ExceptionHandlerBranch)]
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

        // then
        (await _CountAliveAsync(hosts)).Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_stop_and_free_the_host_when_its_limiters_were_used(bool failsToDispose)
    {
        // given - two rate limiters, each holding the partition limiter of a served request
        await using var server = new HeadlessTestServer<Program>(services =>
        {
            services.AddRateLimiter(options =>
                options.AddPolicy(PartitionLimiter.Policy, _ =>
                    RateLimitPartition.Get("all", _ => (RateLimiter)new PartitionLimiter(failsToDispose))
                )
            );
            services.AddSingleton<IStartupFilter, LimitedEndpointFilter>();
        });
        await server.InitializeAsync();

        // when
        var host = await _StartAndDisposeVariantAsync(server);

        // then
        (await _CountAliveAsync([host])).Should().Be(0);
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

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task should_free_a_plain_factory_host_once_it_is_disposed(bool inFactory, bool inBuilder)
    {
        // given
        var hosts = new List<WeakReference>();

        // when
        for (var i = 0; i < 5; i++)
        {
            hosts.Add(await _StartAndDisposePlainHostAsync(inFactory, inBuilder));
        }

        // then
        (await _CountAliveAsync(hosts)).Should().Be(0);
    }

    [Fact]
    public async Task should_free_a_derived_host_that_also_registers_the_release_itself()
    {
        // given
        await using var server = new HeadlessTestServer<Program>(services =>
        {
            services.AddRateLimiter(_ => { });
            services.AddRateLimiterRelease();
            services.AddSingleton<IStartupFilter>(new PlacementFilter(RateLimiterPlacement.StartupFilter));
        });
        await server.InitializeAsync();

        // when
        var host = await _StartAndDisposeVariantAsync(server);

        // then
        (await _CountAliveAsync([host])).Should().Be(0);
    }

    [Fact]
    public void should_keep_one_release_ahead_of_every_startup_filter_when_registered_again()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRateLimiterRelease();
        services.Insert(
            0,
            ServiceDescriptor.Singleton<IStartupFilter>(new PlacementFilter(RateLimiterPlacement.StartupFilter))
        );

        // when
        services.AddRateLimiterRelease();

        // then
        using var provider = services.BuildServiceProvider();
        provider
            .GetServices<IStartupFilter>()
            .Select(filter => filter.GetType())
            .Should()
            .Equal(typeof(RateLimiterReleaseFilter), typeof(PlacementFilter));
    }

    private static async Task<int> _CountAliveAsync(List<WeakReference> hosts)
    {
        for (var attempt = 0; attempt < 500; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();

            if (!hosts.Exists(host => host.IsAlive))
            {
                break;
            }

            // real-wait: the runtime's file watcher thread for the host's settings files holds the host until it exits
            await Task.Delay(20, AbortToken);
        }

        return hosts.Count(host => host.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> _StartAndDisposeVariantAsync(HeadlessTestServer<Program> server)
    {
        await using var variant = await server.DeriveAsync();
        using var client = variant.CreateClient();
        (await client.GetStringAsync("/", AbortToken)).Should().Be("ok");

        return new WeakReference(variant.Services);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> _StartAndDisposePlainHostAsync(bool inFactory, bool inBuilder)
    {
        await using var root = new PlainFactory(inFactory);
        await using var factory = root.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                if (inBuilder)
                {
                    services.AddRateLimiterRelease();
                }

                // The test application resolves a clock, which only HeadlessTestServer registers for it.
                services.AddSingleton(TimeProvider.System);

                // After the release on purpose: a startup filter registered later must be covered too.
                services.AddRateLimiter(_ => { });
                services.AddSingleton<IStartupFilter>(new PlacementFilter(RateLimiterPlacement.StartupFilter));
            })
        );
        using var client = factory.CreateClient();
        (await client.GetStringAsync("/", AbortToken)).Should().Be("ok");

        return new WeakReference(factory.Services);
    }

    private sealed class PlainFactory(bool releasesRateLimiter) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            if (releasesRateLimiter)
            {
                builder.ConfigureTestServices(services => services.AddRateLimiterRelease());
            }
        }
    }

    public enum RateLimiterPlacement
    {
        None,
        Application,
        StartupFilter,
        BehindInjectedMiddleware,
        BehindWrappingMiddleware,
        MapBranch,
        MapWhenBranch,
        UseWhenBranch,
        ExceptionHandlerBranch,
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
                    case RateLimiterPlacement.BehindWrappingMiddleware:
                        app.UseMiddleware<WrappingMiddleware>();
                        app.UseRateLimiter();
                        break;
                    case RateLimiterPlacement.ExceptionHandlerBranch:
                        app.UseExceptionHandler(branch => branch.UseRateLimiter());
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

    // Keeps the next middleware only inside a helper object, as ASP.NET Core's public diagnostics middleware does.
    private sealed class WrappingMiddleware(RequestDelegate next)
    {
        private readonly Inner _inner = new(next);

        public Task InvokeAsync(HttpContext context) => _inner.InvokeAsync(context);

        private sealed class Inner(RequestDelegate next)
        {
            public Task InvokeAsync(HttpContext context) => next(context);
        }
    }

    private sealed class LimitedEndpointFilter : IStartupFilter
    {
        private static readonly Endpoint _Endpoint = new(
            context => context.Response.WriteAsync("ok", context.RequestAborted),
            new EndpointMetadataCollection(new EnableRateLimitingAttribute(PartitionLimiter.Policy)),
            "limited"
        );

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            return app =>
            {
                app.Use(
                    (context, following) =>
                    {
                        context.SetEndpoint(_Endpoint);

                        return following(context);
                    }
                );
                app.UseRateLimiter();
                app.UseRateLimiter();
                next(app);
            };
        }
    }

    private sealed class PartitionLimiter(bool failsToDispose) : RateLimiter
    {
        public const string Policy = "limited";

        private readonly RateLimiter _inner = RateLimitPartition.GetNoLimiter("all").Factory("all");

        public override TimeSpan? IdleDuration => null;

        public override RateLimiterStatistics? GetStatistics() => _inner.GetStatistics();

        protected override RateLimitLease AttemptAcquireCore(int permitCount) => _inner.AttemptAcquire(permitCount);

        protected override ValueTask<RateLimitLease> AcquireAsyncCore(
            int permitCount,
            CancellationToken cancellationToken
        ) => _inner.AcquireAsync(permitCount, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);

            if (failsToDispose)
            {
                throw new InvalidOperationException("The limiter failed to dispose.");
            }
        }
    }
}
