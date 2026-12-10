// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Context;
using Headless.Hosting;
using Headless.Testing.AspNetCore;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class HeadlessTestServerDeriveTests : TestBase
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
    public async Task should_layer_variant_settings_over_base_settings()
    {
        // given
        var baseMarker = new BaseMarker();
        _server = new HeadlessTestServer<Program>(
            configureTestServices: services => services.AddSingleton(baseMarker),
            configureWebHost: builder =>
                builder.UseSetting("Variant:Setting", "base").UseSetting("Base:Setting", "base")
        );
        await _server.InitializeAsync();
        var variantMarker = new VariantMarker();

        // when
        await using var variant = await _server.DeriveAsync(
            services => services.AddSingleton(variantMarker),
            builder => builder.UseSetting("Variant:Setting", "variant")
        );

        // then
        variant.Services.GetRequiredService<BaseMarker>().Should().BeSameAs(baseMarker);
        variant.Services.GetRequiredService<VariantMarker>().Should().BeSameAs(variantMarker);
        var configuration = variant.Services.GetRequiredService<IConfiguration>();
        configuration["Variant:Setting"].Should().Be("variant");
        configuration["Base:Setting"].Should().Be("base");
        _server.Services.GetService<VariantMarker>().Should().BeNull();
    }

    [Fact]
    public async Task should_share_the_clock_with_the_variant()
    {
        // given
        _server = new HeadlessTestServer<Program>();
        await _server.InitializeAsync();

        // when
        await using var variant = await _server.DeriveAsync();
        var advanced = _server.AdvanceTime(TimeSpan.FromHours(3));

        // then
        variant.TimeProvider.Should().BeSameAs(_server.TimeProvider);
        variant.Services.GetRequiredService<TimeProvider>().GetUtcNow().Should().Be(advanced);
    }

    [Fact]
    public async Task should_share_the_clock_when_the_base_services_construct_their_own()
    {
        // given
        _server = new HeadlessTestServer<Program>(configureTestServices: services =>
            services.AddSingleton<TimeProvider>(new FakeTimeProvider())
        );
        await _server.InitializeAsync();

        // when
        await using var variant = await _server.DeriveAsync();
        var advanced = _server.AdvanceTime(TimeSpan.FromHours(1));

        // then
        variant.TimeProvider.Should().BeSameAs(_server.TimeProvider);
        variant.Services.GetRequiredService<TimeProvider>().GetUtcNow().Should().Be(advanced);
    }

    [Fact]
    public async Task should_run_the_variant_on_the_clock_it_was_given()
    {
        // given
        _server = new HeadlessTestServer<Program>();
        await _server.InitializeAsync();
        var variantClock = new FakeTimeProvider(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var variantStart = variantClock.GetUtcNow();

        // when
        await using var variant = await _server.DeriveAsync(timeProvider: variantClock);
        _server.AdvanceTime(TimeSpan.FromHours(3));

        // then
        variant.TimeProvider.Should().BeSameAs(variantClock);
        variant.Services.GetRequiredService<TimeProvider>().Should().BeSameAs(variantClock);
        variantClock.GetUtcNow().Should().Be(variantStart);
        variant.AdvanceTime(TimeSpan.FromMinutes(5)).Should().Be(variantStart.AddMinutes(5));
        _server.TimeProvider.Should().NotBeSameAs(variantClock);
    }

    [Fact]
    public async Task should_run_the_variant_on_the_given_clock_when_base_host_configuration_registers_its_own()
    {
        // given
        _server = new HeadlessTestServer<Program>(configureHost: builder =>
            builder.ConfigureServices(services => services.AddSingleton<TimeProvider>(new FakeTimeProvider()))
        );
        await _server.InitializeAsync();
        var variantClock = new FakeTimeProvider();

        // when
        await using var variant = await _server.DeriveAsync(timeProvider: variantClock);

        // then
        variant.Services.GetRequiredService<TimeProvider>().Should().BeSameAs(variantClock);
    }

    [Fact]
    public async Task should_give_the_variant_its_own_host_name()
    {
        // given - the application registers its host identity, and the variant re-runs that registration
        _server = new HeadlessTestServer<Program>(configureTestServices: services =>
            services.AddHeadlessHostIdentity(options => options.ApplicationName = "orders")
        );
        await _server.InitializeAsync();
        var parentIdentity = _server.Services.GetRequiredService<IHostIdentityAccessor>();

        // when
        await using var first = await _server.DeriveAsync();
        await using var second = await _server.DeriveAsync();

        // then
        var firstIdentity = first.Services.GetRequiredService<IHostIdentityAccessor>();
        var secondIdentity = second.Services.GetRequiredService<IHostIdentityAccessor>();
        firstIdentity.HostName.Should().NotBe(parentIdentity.HostName);
        secondIdentity.HostName.Should().NotBe(parentIdentity.HostName).And.NotBe(firstIdentity.HostName);
        firstIdentity.ApplicationName.Should().Be("orders");
        secondIdentity.ApplicationName.Should().Be("orders");
    }

    [Fact]
    public async Task should_give_the_variant_its_own_host_name_when_variant_services_register_an_identity()
    {
        // given
        _server = new HeadlessTestServer<Program>(configureTestServices: services =>
            services.AddHeadlessHostIdentity()
        );
        await _server.InitializeAsync();
        var parentHostName = _server.Services.GetRequiredService<IHostIdentityAccessor>().HostName;

        // when - a host-configuration delegate runs after the test services
        await using var variant = await _server.DeriveAsync(configureHost: builder =>
            builder.ConfigureServices(services =>
                services.AddHeadlessHostIdentity(options => options.HostName = parentHostName)
            )
        );

        // then
        variant.Services.GetRequiredService<IHostIdentityAccessor>().HostName.Should().NotBe(parentHostName);
    }

    [Fact]
    public async Task should_dispose_an_undisposed_variant_with_the_server()
    {
        // given
        _server = new HeadlessTestServer<Program>();
        await _server.InitializeAsync();
        var variant = await _server.DeriveAsync();

        // when
        await _server.DisposeAsync();

        // then
        var act = () => variant.Services;
        act.Should().ThrowExactly<ObjectDisposedException>();
    }

    [Fact]
    public async Task should_stop_the_server_when_disposing_a_variant_fails()
    {
        // given
        _server = new HeadlessTestServer<Program>();
        await _server.InitializeAsync();
        var failing = await _server.DeriveAsync(services => services.AddHostedService<FailingStopService>());
        var healthy = await _server.DeriveAsync();

        // when
        Exception? thrown = null;

        try
        {
            await _server.DisposeAsync();
        }
        catch (Exception ex)
        {
            thrown = ex;
        }

        // then
        thrown.Should().BeOfType<AggregateException>().Which.InnerExceptions.Should().ContainSingle();
        var server = _server;
        ((Func<IServiceProvider>)(() => server.Services)).Should().ThrowExactly<ObjectDisposedException>();
        ((Func<IServiceProvider>)(() => healthy.Services)).Should().ThrowExactly<ObjectDisposedException>();
        ((Func<IServiceProvider>)(() => failing.Services)).Should().ThrowExactly<ObjectDisposedException>();
    }

    [Fact]
    public async Task should_report_the_variant_and_server_failures_when_both_fail_to_stop()
    {
        // given
        var stops = new StopLog();
        stops.Fail("server");
        stops.Fail("variant");
        _server = new HeadlessTestServer<Program>(configureTestServices: services =>
            stops.Register(services, "server")
        );
        await _server.InitializeAsync();
        await _server.DeriveAsync(services => services.AddSingleton(new HostLabel("variant")));

        // when
        Exception? thrown = null;

        try
        {
            await _server.DisposeAsync();
        }
        catch (Exception ex)
        {
            thrown = ex;
        }

        // then
        thrown
            .Should()
            .BeOfType<AggregateException>()
            .Which.Flatten()
            .InnerExceptions.Select(exception => exception.Message)
            .Should()
            .Contain(["variant failed to stop.", "server failed to stop."]);
        var server = _server;
        ((Func<IServiceProvider>)(() => server.Services)).Should().ThrowExactly<ObjectDisposedException>();
    }

    [Fact]
    public async Task should_report_the_server_failure_as_thrown_when_its_variants_stop()
    {
        // given
        var stops = new StopLog();
        stops.Fail("server");
        _server = new HeadlessTestServer<Program>(configureTestServices: services =>
            stops.Register(services, "server")
        );
        await _server.InitializeAsync();
        await _server.DeriveAsync(services => services.AddSingleton(new HostLabel("variant")));

        // when
        var act = async () => await _server.DisposeAsync();

        // then
        await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("server failed to stop.");
        stops.Stopped.Should().Equal("variant", "server");
    }

    [Fact]
    public async Task should_stop_a_variant_before_the_server_when_both_are_disposed_at_once()
    {
        // given
        var stops = new StopLog();
        var variantStop = stops.Hold("variant");
        _server = new HeadlessTestServer<Program>(configureTestServices: services =>
            stops.Register(services, "server")
        );
        await _server.InitializeAsync();
        var variant = await _server.DeriveAsync(services => services.AddSingleton(new HostLabel("variant")));

        // when - the server's disposal reaches the variant while the variant's own disposal is still stopping it
        var disposingVariant = variant.DisposeAsync().AsTask();
        var disposingServer = _server.DisposeAsync().AsTask();
        variantStop.SetResult();
        await Task.WhenAll(disposingVariant, disposingServer);

        // then
        stops.Stopped.Should().Equal("variant", "server");
    }

    [Fact]
    public async Task should_dispose_a_variant_once_when_the_server_starts_disposing_while_the_variant_starts()
    {
        // given - the server's disposal will hold in its own host stop, so it is still running when the variant is ready
        var stops = new StopLog();
        var serverStop = stops.Hold("server");
        var server = new HeadlessTestServer<Program>(configureTestServices: services =>
            stops.Register(services, "server")
        );
        _server = server;
        await server.InitializeAsync();
        var disposingServer = Task.CompletedTask;
        server.VariantStarted = () =>
        {
            disposingServer = server.DisposeAsync().AsTask();
            return Task.CompletedTask;
        };

        try
        {
            // when
            var act = async () => await server.DeriveAsync(services => services.AddSingleton(new HostLabel("variant")));

            // then
            await act.Should().ThrowExactlyAsync<ObjectDisposedException>();
            stops.Stopped.Should().Equal("variant");
        }
        finally
        {
            serverStop.SetResult();
        }

        await disposingServer;
        stops.Stopped.Should().Equal("variant", "server");
    }

    [Fact]
    public async Task should_share_a_clock_that_is_not_fake_with_the_variant()
    {
        // given
        _server = new HeadlessTestServer<Program>(configureTestServices: services =>
            services.AddSingleton(TimeProvider.System)
        );
        await _server.InitializeAsync();

        // when
        await using var variant = await _server.DeriveAsync();

        // then
        variant.TimeProvider.Should().BeSameAs(TimeProvider.System);
    }

    [Fact]
    public async Task should_layer_variant_host_configuration_over_base_host_configuration()
    {
        // given
        var baseMarker = new BaseMarker();
        _server = new HeadlessTestServer<Program>(configureHost: builder =>
            builder
                .ConfigureServices(services => services.AddSingleton(baseMarker))
                .ConfigureHostOptions(options => options.ShutdownTimeout = TimeSpan.FromSeconds(10))
        );
        await _server.InitializeAsync();
        var variantMarker = new VariantMarker();

        // when
        await using var variant = await _server.DeriveAsync(configureHost: builder =>
            builder
                .ConfigureServices(services => services.AddSingleton(variantMarker))
                .ConfigureHostOptions(options => options.ShutdownTimeout = TimeSpan.FromSeconds(20))
        );

        // then
        variant.Services.GetRequiredService<BaseMarker>().Should().BeSameAs(baseMarker);
        variant.Services.GetRequiredService<VariantMarker>().Should().BeSameAs(variantMarker);
        variant
            .Services.GetRequiredService<IOptions<HostOptions>>()
            .Value.ShutdownTimeout.Should()
            .Be(TimeSpan.FromSeconds(20));
        _server.Services.GetService<VariantMarker>().Should().BeNull();
    }

    [Fact]
    public async Task should_share_the_base_clock_when_base_host_configuration_registers_its_own_clock()
    {
        // given - the delegate builds a new clock each time it runs, and the variant re-runs it
        _server = new HeadlessTestServer<Program>(configureHost: builder =>
            builder.ConfigureServices(services => services.AddSingleton<TimeProvider>(new FakeTimeProvider()))
        );
        await _server.InitializeAsync();

        // when
        await using var variant = await _server.DeriveAsync();

        // then
        variant.Services.GetRequiredService<TimeProvider>().Should().BeSameAs(_server.TimeProvider);
    }

    [Fact]
    public async Task should_await_warmups_and_readiness_checks_in_the_variant()
    {
        // given
        var readinessRuns = 0;
        var warmup = new CountingWarmup();
        _server = new HeadlessTestServer<Program>(configureTestServices: services => services.AddWarmup(_ => warmup));
        _server.AddReadinessCheck(_ =>
        {
            Interlocked.Increment(ref readinessRuns);
            return Task.CompletedTask;
        });
        await _server.InitializeAsync();

        // when
        await using var variant = await _server.DeriveAsync();

        // then
        readinessRuns.Should().Be(2);
        warmup.Runs.Should().Be(2);
    }

    [Fact]
    public async Task should_leave_the_base_server_running_when_the_variant_is_disposed()
    {
        // given
        _server = new HeadlessTestServer<Program>();
        await _server.InitializeAsync();
        var variant = await _server.DeriveAsync();

        // when
        await variant.DisposeAsync();

        // then
        using var client = _server.CreateClient();
        using var response = await client.GetAsync("/", AbortToken);
        response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
    }

    [Fact]
    public async Task should_throw_when_deriving_from_an_uninitialized_server()
    {
        // given
        _server = new HeadlessTestServer<Program>();

        // when
        var act = async () => await _server.DeriveAsync();

        // then
        await act.Should().ThrowExactlyAsync<InvalidOperationException>().WithMessage("*InitializeAsync*");
    }

    [Fact]
    public async Task should_throw_when_deriving_from_a_disposed_server()
    {
        // given
        _server = new HeadlessTestServer<Program>();
        await _server.InitializeAsync();
        await _server.DisposeAsync();

        // when
        var act = async () => await _server.DeriveAsync();

        // then
        await act.Should().ThrowExactlyAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task should_surface_variant_initialization_failure()
    {
        // given
        _server = new HeadlessTestServer<Program>(warmupTimeout: TimeSpan.FromMilliseconds(500));
        await _server.InitializeAsync();

        // when
        var act = async () => await _server.DeriveAsync(services => services.AddWarmup(_ => new FaultingWarmup()));

        // then
        await act.Should()
            .ThrowExactlyAsync<TimeoutException>()
            .WithMessage("*Faulting (last error: Initialization failed.)*");
    }

    private sealed class BaseMarker;

    private sealed record HostLabel(string Name);

    /// <summary>Records the order hosts stop in, and holds or fails the stop of the hosts a test names.</summary>
    private sealed class StopLog
    {
        private readonly ConcurrentQueue<string> _stopped = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _holds = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, byte> _failing = new(StringComparer.Ordinal);

        public IReadOnlyList<string> Stopped => [.. _stopped];

        public TaskCompletionSource Hold(string host)
        {
            var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _holds[host] = hold;

            return hold;
        }

        public void Fail(string host) => _failing[host] = 0;

        // A variant re-runs these registrations, then registers its own HostLabel, which wins.
        public void Register(IServiceCollection services, string host)
        {
            services.AddSingleton(this);
            services.AddSingleton(new HostLabel(host));
            services.AddHostedService<RecordingStopService>();
        }

        public async Task StopAsync(string host, bool record)
        {
            if (_holds.TryGetValue(host, out var hold))
            {
                await hold.Task;
            }

            if (record)
            {
                _stopped.Enqueue(host);
            }

            if (_failing.ContainsKey(host))
            {
                throw new InvalidOperationException($"{host} failed to stop.");
            }
        }
    }

    private sealed class RecordingStopService(HostLabel label, StopLog log) : IHostedService
    {
        private int _stopCalls;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        // Disposing a test host stops its services twice: the factory stops the host, then the application's own run
        // loop stops it again. Only the first call records, so each stopped host appears once.
        public Task StopAsync(CancellationToken cancellationToken) =>
            log.StopAsync(label.Name, record: Interlocked.Increment(ref _stopCalls) == 1);
    }

    private sealed class FailingStopService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) =>
            Task.FromException(new InvalidOperationException("Stop failed."));
    }

    private sealed class VariantMarker;

    private sealed class CountingWarmup : IWarmup
    {
        private int _runs;

        public int Runs => Volatile.Read(ref _runs);

        public string Name => "Counting";

        public Task WarmUpAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _runs);

            return Task.CompletedTask;
        }
    }

    private sealed class FaultingWarmup : IWarmup
    {
        public string Name => "Faulting";

        public Task WarmUpAsync(CancellationToken cancellationToken) =>
            Task.FromException(new InvalidOperationException("Initialization failed."));
    }
}
