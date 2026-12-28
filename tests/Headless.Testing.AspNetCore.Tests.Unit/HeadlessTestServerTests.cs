// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using Headless.Hosting;
using Headless.MultiTenancy;
using Headless.Testing;
using Headless.Testing.AspNetCore;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class HeadlessTestServerTests : TestBase
{
    private HeadlessTestServer<Program>? _server;

    protected override async ValueTask DisposeAsyncCore()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_create_working_http_client()
    {
        _server = new HeadlessTestServer<Program>();
        await _server.InitializeAsync();

        using var client = _server.CreateClient();
        using var response = await client.GetAsync("/", AbortToken);

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync(AbortToken);
        content.Should().Be("ok");
    }

    [Fact]
    public async Task should_auto_register_fake_time_provider()
    {
        _server = new HeadlessTestServer<Program>();
        await _server.InitializeAsync();

        var resolved = _server.Services.GetRequiredService<TimeProvider>();

        resolved.Should().BeOfType<FakeTimeProvider>();
        resolved.Should().BeSameAs(_server.TimeProvider);
        resolved.GetUtcNow().Should().Be(new FakeTimeProvider().Start);
    }

    [Fact]
    public async Task should_start_and_derive_hosts_on_the_supplied_clock()
    {
        var start = new DateTimeOffset(1998, 12, 31, 23, 59, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(start);
        _server = new HeadlessTestServer<Program>(configureHost: builder =>
            builder.ConfigureServices(services => services.AddSingleton(TimeProvider.System))
        )
        {
            InitialTimeProvider = clock,
        };
        await _server.InitializeAsync();
        using var client = _server.CreateClient();
        (await client.GetStringAsync("/time", AbortToken))
            .Should()
            .Be(start.ToString("O", CultureInfo.InvariantCulture));

        await using var variant = await _server.DeriveAsync();
        variant.TimeProvider.Should().BeSameAs(clock);
        _server.AdvanceTime(TimeSpan.FromMinutes(1));
        variant.TimeProvider.GetUtcNow().Should().Be(start.AddMinutes(1));
    }

    [Fact]
    public async Task should_execute_scope_with_result()
    {
        _server = new HeadlessTestServer<Program>();
        await _server.InitializeAsync();

        var resolved = await _server.ExecuteScopeAsync(sp =>
        {
            var tp = sp.GetRequiredService<TimeProvider>();
            return Task.FromResult(tp);
        });

        resolved.Should().BeOfType<FakeTimeProvider>();
    }

    [Fact]
    public async Task should_execute_scope_without_result()
    {
        _server = new HeadlessTestServer<Program>();
        await _server.InitializeAsync();

        TimeProvider? captured = null;
        await _server.ExecuteScopeAsync(sp =>
        {
            captured = sp.GetRequiredService<TimeProvider>();
            return Task.CompletedTask;
        });

        captured.Should().BeOfType<FakeTimeProvider>();
    }

    [Fact]
    public async Task should_advance_time()
    {
        _server = new HeadlessTestServer<Program>();
        await _server.InitializeAsync();

        var before = _server.TimeProvider.GetUtcNow();
        var returned = _server.AdvanceTime(TimeSpan.FromMinutes(5));
        var after = _server.TimeProvider.GetUtcNow();

        (after - before).Should().Be(TimeSpan.FromMinutes(5));
        returned.Should().Be(after);
    }

    [Fact]
    public async Task should_set_time()
    {
        _server = new HeadlessTestServer<Program>();
        await _server.InitializeAsync();

        var target = new DateTimeOffset(2030, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var returned = _server.SetTime(target);

        _server.TimeProvider.GetUtcNow().Should().Be(target);
        returned.Should().Be(target);
    }

    [Fact]
    public async Task should_execute_scope_with_principal()
    {
        _server = new HeadlessTestServer<Program>();
        await _server.InitializeAsync();
        var principal = new System.Security.Claims.ClaimsPrincipal(
            new System.Security.Claims.ClaimsIdentity([new System.Security.Claims.Claim("sub", "user-1")], "Test")
        );

        await _server.ExecuteScopeAsync(
            sp =>
            {
                var accessor = sp.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>();
                accessor.HttpContext.Should().NotBeNull();
                accessor.HttpContext!.User.Should().BeSameAs(principal);
                return Task.CompletedTask;
            },
            principal
        );
    }

    [Fact]
    public async Task should_execute_scope_with_principal_and_result()
    {
        _server = new HeadlessTestServer<Program>();
        await _server.InitializeAsync();
        var principal = new System.Security.Claims.ClaimsPrincipal(
            new System.Security.Claims.ClaimsIdentity(
                [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, "user-1")],
                "TestAuth"
            )
        );

        var result = await _server.ExecuteScopeAsync(
            sp =>
            {
                var accessor = sp.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>();
                return Task.FromResult(accessor.HttpContext!.User.Identity!.Name);
            },
            principal
        );

        result.Should().Be("user-1");
    }

    [Fact]
    public async Task should_execute_scope_as_tenant_and_restore_the_outer_tenant()
    {
        // given
        var currentTenant = new TestCurrentTenant();
        _server = new HeadlessTestServer<Program>(configureTestServices: services =>
            services.AddSingleton<ICurrentTenant>(currentTenant)
        );
        await _server.InitializeAsync();
        using var outer = currentTenant.Change("outer");

        // when
        var inside = await _server.ExecuteScopeAsync(
            sp => Task.FromResult(sp.GetRequiredService<ICurrentTenant>().Id),
            tenantId: "t1"
        );

        // then
        inside.Should().Be("t1");
        currentTenant.Id.Should().Be("outer");
    }

    [Fact]
    public async Task should_restore_the_outer_tenant_when_the_tenant_scope_action_throws()
    {
        // given
        var currentTenant = new TestCurrentTenant();
        _server = new HeadlessTestServer<Program>(configureTestServices: services =>
            services.AddSingleton<ICurrentTenant>(currentTenant)
        );
        await _server.InitializeAsync();
        using var outer = currentTenant.Change("outer");
        string? inside = null;

        // when
        var act = () =>
            _server.ExecuteScopeAsync(
                sp =>
                {
                    inside = sp.GetRequiredService<ICurrentTenant>().Id;
                    throw new InvalidOperationException("boom");
                },
                tenantId: "t1"
            );

        // then
        await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("boom");
        inside.Should().Be("t1");
        currentTenant.Id.Should().Be("outer");
    }

    [Fact]
    public async Task should_throw_when_executing_a_tenant_scope_without_a_current_tenant()
    {
        // given
        _server = new HeadlessTestServer<Program>();
        await _server.InitializeAsync();
        var invoked = false;

        // when
        var act = () =>
            _server.ExecuteScopeAsync(
                _ =>
                {
                    invoked = true;
                    return Task.CompletedTask;
                },
                tenantId: "t1"
            );

        // then
        await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("*ICurrentTenant*");
        invoked.Should().BeFalse();
    }

    [Fact]
    public async Task should_throw_when_the_current_tenant_ignores_the_change()
    {
        // given
        _server = new HeadlessTestServer<Program>(configureTestServices: services =>
            services.AddSingleton<ICurrentTenant>(new NullCurrentTenant())
        );
        await _server.InitializeAsync();
        var invoked = false;

        // when
        var act = () =>
            _server.ExecuteScopeAsync(
                _ =>
                {
                    invoked = true;
                    return Task.CompletedTask;
                },
                tenantId: "t1"
            );

        // then
        await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("*NullCurrentTenant*'t1'*");
        invoked.Should().BeFalse();
    }

    [Fact]
    public async Task should_send_requests_from_the_given_remote_ip_address()
    {
        // given
        _server = new HeadlessTestServer<Program>();
        await _server.InitializeAsync();
        var remoteIp = System.Net.IPAddress.Parse("10.0.0.7");

        // when
        using var client = _server.CreateClient(remoteIp);
        var seen = await client.GetStringAsync("/remote-ip", AbortToken);

        // then
        seen.Should().Be("10.0.0.7");
    }

    [Fact]
    public async Task should_keep_client_options_when_sending_from_a_remote_ip_address()
    {
        // given
        _server = new HeadlessTestServer<Program>();
        await _server.InitializeAsync();
        var options = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("http://tenant-a.localhost"),
            AllowAutoRedirect = false,
        };

        // when
        using var client = _server.CreateClient(System.Net.IPAddress.IPv6Loopback, options);
        var seen = await client.GetStringAsync("/remote-ip", AbortToken);

        // then
        client.BaseAddress.Should().Be(options.BaseAddress);
        seen.Should().Be("::1");
    }

    [Fact]
    public async Task should_send_requests_from_given_remote_ip_using_web_application_factory_extension()
    {
        // given
        await using var baseFactory = new WebApplicationFactory<Program>();
        await using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton(TimeProvider.System))
        );
        var options = new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("http://direct.localhost"),
            AllowAutoRedirect = false,
        };

        // when
        using var client = factory.CreateClient(System.Net.IPAddress.Parse("198.51.100.42"), options);
        var seen = await client.GetStringAsync("/remote-ip", AbortToken);

        // then
        client.BaseAddress.Should().Be(options.BaseAddress);
        seen.Should().Be("198.51.100.42");
    }

    [Fact]
    public async Task should_invoke_configure_test_services()
    {
        var marker = new MarkerService();
        _server = new HeadlessTestServer<Program>(configureTestServices: services => services.AddSingleton(marker));
        await _server.InitializeAsync();

        var resolved = _server.Services.GetRequiredService<MarkerService>();

        resolved.Should().BeSameAs(marker);
    }

    [Fact]
    public async Task should_apply_generic_host_configuration()
    {
        // given
        var marker = new MarkerService();
        var shutdownTimeout = TimeSpan.FromSeconds(42);
        _server = new HeadlessTestServer<Program>(configureHost: builder =>
            builder
                .ConfigureHostOptions(options => options.ShutdownTimeout = shutdownTimeout)
                .ConfigureServices(services => services.AddSingleton(marker))
        );

        // when
        await _server.InitializeAsync();

        // then
        _server
            .Services.GetRequiredService<IOptions<HostOptions>>()
            .Value.ShutdownTimeout.Should()
            .Be(shutdownTimeout);
        _server.Services.GetRequiredService<MarkerService>().Should().BeSameAs(marker);
    }

    [Fact]
    public async Task should_start_on_a_time_provider_registered_by_configure_test_services()
    {
        // given
        _server = new HeadlessTestServer<Program>(configureTestServices: services =>
            services.AddSingleton(TimeProvider.System)
        );

        // when
        await _server.InitializeAsync();

        // then
        _server.TimeProvider.Should().BeSameAs(TimeProvider.System);
        _server.Services.GetRequiredService<TimeProvider>().Should().BeSameAs(TimeProvider.System);
    }

    [Fact]
    public async Task should_throw_when_moving_time_on_a_clock_that_is_not_fake()
    {
        // given
        _server = new HeadlessTestServer<Program>(configureTestServices: services =>
            services.AddSingleton(TimeProvider.System)
        );
        await _server.InitializeAsync();

        // when
        var advance = () => _server.AdvanceTime(TimeSpan.FromMinutes(1));
        var set = () => _server.SetTime(DateTimeOffset.UnixEpoch);

        // then
        advance
            .Should()
            .ThrowExactly<InvalidOperationException>()
            .WithMessage("*FakeTimeProvider*SystemTimeProvider*");
        set.Should().ThrowExactly<InvalidOperationException>().WithMessage("*FakeTimeProvider*SystemTimeProvider*");
    }

    [Fact]
    public void should_throw_when_moving_time_before_initialization()
    {
        // given
        _server = new HeadlessTestServer<Program>();

        // when
        var act = () => _server.AdvanceTime(TimeSpan.FromMinutes(1));

        // then
        act.Should().ThrowExactly<InvalidOperationException>().WithMessage("*InitializeAsync*");
    }

    [Fact]
    public async Task should_run_readiness_check()
    {
        var checkRan = false;
        _server = new HeadlessTestServer<Program>();
        _server.AddReadinessCheck(_ =>
        {
            checkRan = true;
            return Task.CompletedTask;
        });
        await _server.InitializeAsync();

        checkRan.Should().BeTrue();
    }

    [Fact]
    public async Task should_throw_timeout_when_readiness_check_exceeds_timeout()
    {
        // given - a check that finishes only when the test releases it
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server = new HeadlessTestServer<Program>();
        _server.AddReadinessCheck(_ => release.Task, timeout: TimeSpan.FromMilliseconds(50));

        // The check never finishes on its own, so only the server's own timeout can end the start; the bound turns a
        // missing timeout into a failed test instead of a hang, and its message differs from the server's.
        var act = async () => await _server.InitializeAsync().Bounded();

        try
        {
            await act.Should().ThrowExactlyAsync<TimeoutException>().WithMessage("Readiness check timed out after*");
        }
        finally
        {
            // A start that is still waiting on the check would otherwise block the teardown too.
            release.SetResult();
        }
    }

    [Fact]
    public async Task should_leave_time_provider_uninitialized_when_readiness_check_times_out()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server = new HeadlessTestServer<Program>();
        _server.AddReadinessCheck(_ => release.Task, timeout: TimeSpan.FromMilliseconds(50));

        try
        {
            var init = async () => await _server.InitializeAsync().Bounded();
            await init.Should().ThrowExactlyAsync<TimeoutException>();

            _server.TimeProvider.Should().BeNull();
            var advance = () => _server.AdvanceTime(TimeSpan.FromMinutes(1));
            var set = () => _server.SetTime(DateTimeOffset.UnixEpoch);
            advance.Should().ThrowExactly<InvalidOperationException>().WithMessage("*InitializeAsync*");
            set.Should().ThrowExactly<InvalidOperationException>().WithMessage("*InitializeAsync*");
        }
        finally
        {
            release.SetResult();
        }
    }

    [Fact]
    public async Task should_observe_fault_from_abandoned_readiness_check_after_timeout()
    {
        var abandoned = new ObjectDisposedException("abandoned-readiness-check");
        var control = new InvalidOperationException("control-unobserved-readiness-check");
        var unobserved = new ConcurrentQueue<Exception>();

        void handler(object? _, UnobservedTaskExceptionEventArgs args)
        {
            foreach (var exception in args.Exception.Flatten().InnerExceptions)
            {
                unobserved.Enqueue(exception);
                if (ReferenceEquals(exception, abandoned) || ReferenceEquals(exception, control))
                {
                    args.SetObserved();
                }
            }
        }

        TaskScheduler.UnobservedTaskException += handler;

        try
        {
            var weakTask = await Task.Run(() => _RunTimedOutReadinessCheckAndFaultAsync(abandoned), AbortToken);

            // The control is never observed. Its report proves that collection reached abandoned tasks.
            await Task.Run(
                () =>
                {
                    _ = Task.FromException(control);
                },
                AbortToken
            );

            for (var i = 0; i < 50; i++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);

                if (unobserved.Contains(control) && !weakTask.IsAlive)
                {
                    break;
                }

                // real-wait: allow Task.WaitAsync's timer cleanup or queued continuations to release the task before retrying GC.
                await Task.Delay(10, AbortToken);
            }

            weakTask.IsAlive.Should().BeFalse();
            unobserved.Should().Contain(control).And.NotContain(abandoned);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> _RunTimedOutReadinessCheckAndFaultAsync(Exception fault)
    {
        TaskCompletionSource? tcs = null;
        await using var server = new HeadlessTestServer<Program>();
        server.AddReadinessCheck(
            _ =>
            {
                // Run continuations inline on the pool thread so Forget() observes the fault before returning.
                tcs = new TaskCompletionSource();
                return tcs.Task;
            },
            timeout: TimeSpan.FromMilliseconds(50)
        );

        var act = async () => await server.InitializeAsync().Bounded();
        await act.Should().ThrowExactlyAsync<TimeoutException>();

        var weakTask = new WeakReference(tcs!.Task, trackResurrection: true);
        tcs.SetException(fault);
        tcs = null;
        return weakTask;
    }

    [Fact]
    public async Task should_be_safe_to_dispose_twice()
    {
        _server = new HeadlessTestServer<Program>();
        await _server.InitializeAsync();

        await _server.DisposeAsync();
        await _server.DisposeAsync(); // Should not throw
    }

    [Fact]
    public async Task should_be_idempotent_on_double_init()
    {
        _server = new HeadlessTestServer<Program>();
        await _server.InitializeAsync();
        var factory = _server.Factory;

        await _server.InitializeAsync();

        _server.Factory.Should().BeSameAs(factory);
    }

    [Fact]
    public async Task should_provide_independent_scopes_for_concurrent_calls()
    {
        _server = new HeadlessTestServer<Program>();
        await _server.InitializeAsync();

        var providers = new ConcurrentBag<IServiceProvider>();

        await Task.WhenAll(
            _server.ExecuteScopeAsync(sp =>
            {
                providers.Add(sp);
                return Task.CompletedTask;
            }),
            _server.ExecuteScopeAsync(sp =>
            {
                providers.Add(sp);
                return Task.CompletedTask;
            }),
            _server.ExecuteScopeAsync(sp =>
            {
                providers.Add(sp);
                return Task.CompletedTask;
            })
        );

        providers.Should().HaveCount(3);
        providers.Distinct().Should().HaveCount(3);
    }

    [Fact]
    public async Task should_throw_timeout_naming_the_warmup_when_it_exceeds_the_timeout()
    {
        _server = new HeadlessTestServer<Program>(
            configureTestServices: services => services.AddWarmup(_ => new NeverCompletesWarmup()),
            warmupTimeout: TimeSpan.FromMilliseconds(100)
        );

        var act = async () => await _server.InitializeAsync();

        await act.Should().ThrowExactlyAsync<TimeoutException>().WithMessage("*NeverCompletes*");
    }

    [Fact]
    public async Task should_throw_timeout_naming_the_last_error_when_a_warmup_keeps_failing()
    {
        _server = new HeadlessTestServer<Program>(
            configureTestServices: services => services.AddWarmup(_ => new FaultingWarmup()),
            warmupTimeout: TimeSpan.FromMilliseconds(500)
        );

        var act = async () => await _server.InitializeAsync();

        await act.Should()
            .ThrowExactlyAsync<TimeoutException>()
            .WithMessage("*Faulting (last error: Warm-up exploded)*");
    }

    private sealed class MarkerService;

    private sealed class NeverCompletesWarmup : IWarmup
    {
        public string Name => "NeverCompletes";

        public Task WarmUpAsync(CancellationToken cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken);
    }

    private sealed class FaultingWarmup : IWarmup
    {
        public string Name => "Faulting";

        public Task WarmUpAsync(CancellationToken cancellationToken) =>
            Task.FromException(new InvalidOperationException("Warm-up exploded"));
    }
}
