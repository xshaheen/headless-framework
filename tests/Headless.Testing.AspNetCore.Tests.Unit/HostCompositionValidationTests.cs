// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api.ServiceDefaults;
using Headless.Hosting;
using Headless.Hosting.Testing;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

#pragma warning disable CA2025 // False positive: every act is awaited before its host or factory is disposed.

namespace Tests;

public sealed class HostCompositionValidationTests : TestBase
{
    [Fact]
    public async Task should_validate_an_entry_point_without_starting_its_workers_or_probing_resources()
    {
        // given
        var worker = new RecordingWorker();
        var provisioner = new RecordingProvisioner();
        await using var factory = _Factory(services =>
        {
            services.AddSingleton<IHostedService>(worker);
            services.AddResourceProvisioner(_ => provisioner);
        });

        // when
        await factory.ValidateCompositionAsync(cancellationToken: AbortToken);

        // then
        worker.Started.Should().BeFalse();
        provisioner.Calls.Should().Be(0);
    }

    [Fact]
    public async Task should_start_no_worker_and_probe_no_resource_on_a_web_application()
    {
        // given
        var worker = new RecordingWorker();
        var provisioner = new RecordingProvisioner();
        var builder = _CreateBuilder();
        builder.AddHeadless();
        builder.Services.AddSingleton<IHostedService>(worker);
        builder.Services.AddResourceProvisioner(_ => provisioner);
        await using var app = builder.Build();
        app.UseHeadless();
        app.MapHeadlessEndpoints();

        // when
        await HostCompositionValidator.ValidateAsync(app, cancellationToken: AbortToken);

        // then
        worker.Started.Should().BeFalse();
        provisioner.Calls.Should().Be(0);
    }

    [Fact]
    public async Task should_fail_a_web_application_that_misses_use_headless()
    {
        // given
        var builder = _CreateBuilder();
        builder.AddHeadless();
        await using var app = builder.Build();
        app.MapHeadlessEndpoints();

        // when
        var act = () => HostCompositionValidator.ValidateAsync(app, cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Call UseHeadless*");
    }

    [Fact]
    public async Task should_check_the_pipeline_calls_the_entry_point_makes()
    {
        // given
        await using var factory = _Factory(settings: ["UseHeadlessDefaults"]);

        // when
        var act = () => factory.ValidateCompositionAsync(cancellationToken: AbortToken);

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_build_no_hosted_service_of_an_entry_point_that_calls_run_headless()
    {
        // given - the service defaults switch the test entry point to RunHeadlessAsync.
        var constructions = 0;
        await using var factory = _Factory(
            services =>
                services.AddSingleton<IHostedService>(_ =>
                {
                    constructions++;

                    return new RecordingWorker();
                }),
            "UseHeadlessDefaults"
        );

        // when
        await factory.ValidateCompositionAsync(cancellationToken: AbortToken);

        // then
        constructions.Should().Be(0);
    }

    [Fact]
    public async Task should_fail_an_entry_point_that_misses_use_headless()
    {
        // given
        await using var factory = _Factory(settings: ["UseHeadlessDefaults", "SkipUseHeadless"]);

        // when
        var act = () => factory.ValidateCompositionAsync(cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Call UseHeadless*");
    }

    [Fact]
    public async Task should_fail_an_entry_point_that_misses_a_required_service()
    {
        // given
        await using var factory = _Factory(
            services => services.RequireRegisteredService<IClock>("the sample", "Register one."),
            "UseHeadlessDefaults"
        );

        // when
        var act = () => factory.ValidateCompositionAsync(cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<MissingRequiredServiceException>();
    }

    [Fact]
    public async Task should_fail_on_invalid_options_of_an_entry_point()
    {
        // given
        await using var factory = _Factory(services =>
            services.AddOptions<SampleOptions>().Validate(static _ => false, "Never valid.").ValidateOnStart()
        );

        // when
        var act = () => factory.ValidateCompositionAsync(cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<OptionsValidationException>().WithMessage("*Never valid.*");
    }

    [Fact]
    public async Task should_validate_a_partial_graph_under_service_defaults()
    {
        // given - AddHeadless turns ValidateOnBuild on, and one handler nobody selected is broken.
        await using var factory = _Factory(
            services =>
            {
                services.AddScoped<Reader>();
                services.AddSingleton<IClock, Clock>();
                services.AddScoped<BrokenHandler>();
                services.AddHostedService<BrokenWorker>();
            },
            "UseHeadlessDefaults"
        );

        // when
        var selected = () => factory.ValidateCompositionAsync([typeof(Reader)], cancellationToken: AbortToken);
        var whole = () => factory.ValidateCompositionAsync(cancellationToken: AbortToken);

        // then
        await selected.Should().NotThrowAsync();
        await whole.Should().ThrowAsync<AggregateException>().WithMessage($"*{nameof(IMissing)}*");
    }

    [Fact]
    public async Task should_keep_the_overrides_of_a_factory_subclass()
    {
        // given
        var worker = new RecordingWorker();
        await using var factory = new OverridingFactory(worker);

        // when
        await factory.ValidateCompositionAsync(cancellationToken: AbortToken);

        // then
        factory.CreatedHosts.Should().Be(1);
        factory.ConfiguredHosts.Should().Be(1);
        worker.Started.Should().BeFalse();
    }

    [Fact]
    public async Task should_validate_from_the_entry_point_type_alone()
    {
        // when
        var act = () =>
            HeadlessWebApplicationFactoryExtensions.ValidateCompositionAsync<Program>(
                builder => builder.UseSetting("UseHeadlessDefaults", "true").UseSetting("SkipUseHeadless", "true"),
                cancellationToken: AbortToken
            );

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Call UseHeadless*");
    }

    [Fact]
    public async Task should_run_the_scope_callback_on_a_partial_graph()
    {
        // given
        await using var factory = _Factory(
            services =>
            {
                services.AddSingleton<IClock, Clock>();
                services.AddScoped<BrokenHandler>();
            },
            "UseHeadlessDefaults"
        );
        object? resolved = null;

        // when
        await factory.ValidateCompositionAsync(
            validateScope: (scope, _) =>
            {
                resolved = scope.GetRequiredService<IClock>();

                return Task.CompletedTask;
            },
            cancellationToken: AbortToken
        );

        // then
        resolved.Should().NotBeNull();
    }

    [Fact]
    public async Task should_fail_when_the_factory_never_starts_its_host()
    {
        // given
        await using var factory = new NeverStartingFactory();

        // when
        var act = () => factory.ValidateCompositionAsync(cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*never started its host*");
    }

    [Fact]
    public async Task should_dispose_the_services_of_a_host_the_factory_never_received()
    {
        // given
        var tracked = new TrackedDisposable();
        await using var factory = new HostBuilderFactory(tracked);

        // when
        await factory.ValidateCompositionAsync(
            validateScope: static (scope, _) =>
            {
                scope.GetRequiredService<TrackedDisposable>();

                return Task.CompletedTask;
            },
            cancellationToken: AbortToken
        );

        // then
        tracked.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task should_not_derive_a_factory_when_already_cancelled()
    {
        // given
        await using var factory = new WebApplicationFactory<Program>();
        using var source = new CancellationTokenSource();
        await source.CancelAsync();

        // when
        var act = () => factory.ValidateCompositionAsync(cancellationToken: source.Token);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        factory.Factories.Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_derive_a_factory_when_a_scoped_service_type_is_null()
    {
        // given
        await using var factory = new WebApplicationFactory<Program>();

        // when
        var act = () => factory.ValidateCompositionAsync([typeof(Reader), null!], cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentException>().WithParameterName("scopedServiceTypes");
        factory.Factories.Should().BeEmpty();
    }

    [Fact]
    public async Task should_dispose_the_services_when_disposing_the_derived_factory_fails()
    {
        // given
        var tracked = new TrackedDisposable();
        await using var factory = new FailingStopFactory(tracked);

        // when
        var act = () =>
            factory.ValidateCompositionAsync(
                validateScope: static (scope, _) =>
                {
                    scope.GetRequiredService<TrackedDisposable>();

                    return Task.CompletedTask;
                },
                cancellationToken: AbortToken
            );

        // then
        await act.Should().ThrowAsync<NotSupportedException>().WithMessage("stop failed");
        tracked.Disposed.Should().BeTrue();
    }

    private static WebApplicationBuilder _CreateBuilder() =>
        WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });

    private static WebApplicationFactory<Program> _Factory(
        Action<IServiceCollection>? services = null,
        params string[] settings
    )
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            foreach (var setting in settings)
            {
                builder.UseSetting(setting, "true");
            }

            if (services is not null)
            {
                builder.ConfigureTestServices(services);
            }
        });
    }

    private sealed class OverridingFactory(RecordingWorker worker) : WebApplicationFactory<Program>
    {
        public int CreatedHosts { get; private set; }

        public int ConfiguredHosts { get; private set; }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            ConfiguredHosts++;
            builder.ConfigureTestServices(services => services.AddSingleton<IHostedService>(worker));
        }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            CreatedHosts++;

            return base.CreateHost(builder);
        }
    }

    private sealed class NeverStartingFactory : WebApplicationFactory<Program>
    {
        // A builder of its own, because an entry point starts its host whatever the factory does with it.
        protected override IHostBuilder CreateHostBuilder() =>
            new HostBuilder().ConfigureWebHost(static web => web.Configure(static _ => { }));

        protected override IHost CreateHost(IHostBuilder builder) => builder.Build();
    }

    private class HostBuilderFactory(TrackedDisposable tracked) : WebApplicationFactory<Program>
    {
        protected override IHostBuilder CreateHostBuilder() =>
            new HostBuilder().ConfigureWebHost(web =>
                web.Configure(static _ => { })
                    // Registered through a factory, so the container owns and disposes the instance.
                    .ConfigureServices(services => services.AddSingleton(_ => tracked))
            );
    }

    // Swallows the aborted start and hands the factory a host that fails to stop, so disposing the factory throws.
    private sealed class FailingStopFactory(TrackedDisposable tracked) : HostBuilderFactory(tracked)
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            var host = builder.Build();

            try
            {
                host.Start();
            }
            catch (HostAbortedException) { }

            return new FailingStopHost(host.Services);
        }
    }

    private sealed class FailingStopHost(IServiceProvider services) : IHost
    {
        private bool _failed;

        public IServiceProvider Services => services;

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            // Fails once, so the test's own disposal of the factory still completes.
            if (_failed)
            {
                return Task.CompletedTask;
            }

            _failed = true;

            throw new NotSupportedException("stop failed");
        }

        public void Dispose() { }
    }

    private sealed class TrackedDisposable : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    private sealed class BrokenWorker(IMissing missing) : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.FromResult(missing);
    }

    private interface IClock;

    private sealed class Clock : IClock;

    private sealed class Reader(IClock clock)
    {
        public IClock Clock { get; } = clock;
    }

    private interface IMissing;

    private sealed class BrokenHandler(IMissing missing)
    {
        public IMissing Missing { get; } = missing;
    }

    private sealed class SampleOptions;

    private sealed class RecordingWorker : IHostedService
    {
        public bool Started { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Started = true;

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class RecordingProvisioner : IResourceProvisioner
    {
        public int Calls { get; private set; }

        public string Kind => "Sample";

        public string Name => "sample";

        public ResourceStartupCheck StartupCheck => ResourceStartupCheck.FailStart;

        public Task ProvisionAsync(CancellationToken cancellationToken) => _Record();

        public Task VerifyAsync(CancellationToken cancellationToken) => _Record();

        public Task PurgeAsync(CancellationToken cancellationToken) => _Record();

        public Task DeleteAsync(CancellationToken cancellationToken) => _Record();

        public Task<IReadOnlyList<KeyValuePair<string, string>>> GetStatusAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<KeyValuePair<string, string>>>([]);

        private Task _Record()
        {
            Calls++;

            return Task.CompletedTask;
        }
    }
}
