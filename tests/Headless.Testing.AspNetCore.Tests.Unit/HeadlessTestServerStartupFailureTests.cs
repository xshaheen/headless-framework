// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using Headless.Testing.AspNetCore;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>
/// Drives the race in which the application's entry point disposes a host whose start failed before
/// <c>WebApplicationFactory</c>'s deferred host reads its services.
/// </summary>
public sealed class HeadlessTestServerStartupFailureTests : TestBase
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
    public async Task should_report_the_start_failure_when_the_host_is_disposed_before_the_server_reads_it()
    {
        // given
        using var race = new DisposeHostBeforeTheServerReadsIt();
        _server = new HeadlessTestServer<Program>(
            configureTestServices: race.Arm,
            setupResources: false,
            seed: false,
            verifyResources: false,
            waitForWarmup: false
        );

        // when
        var act = async () => await _server.InitializeAsync();

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(FailingStartService.Message);
        race.DisposedHosts.Should().Be(1);
    }

    [Fact]
    public async Task should_report_the_start_failure_when_the_test_clears_the_logging_providers()
    {
        // given
        using var race = new DisposeHostBeforeTheServerReadsIt();
        _server = new HeadlessTestServer<Program>(
            configureTestServices: services =>
            {
                services.AddLogging(logging => logging.ClearProviders());
                race.Arm(services);
            },
            setupResources: false,
            seed: false,
            verifyResources: false,
            waitForWarmup: false
        );

        // when
        var act = async () => await _server.InitializeAsync();

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(FailingStartService.Message);
        race.DisposedHosts.Should().Be(1);
    }

    [Theory]
    [InlineData("HostedServiceStartupFaulted", 11)]
    [InlineData("BackgroundServiceStoppingHost", 10)]
    public async Task should_report_the_start_failure_when_the_host_is_disposed_after_create_host(
        string eventName,
        int eventId
    )
    {
        // given
        var fault = new InvalidOperationException("Host faulted after CreateHost returned.");
        _server = new HeadlessTestServer<Program>(
            setupResources: false,
            seed: false,
            verifyResources: false,
            waitForWarmup: false
        );
        _server.AddReadinessCheck(sp =>
        {
            sp.GetRequiredService<ILoggerFactory>()
                .CreateLogger(HostStartupFaultRecorder.HostCategory)
                .LogError(new EventId(eventId, eventName), fault, "Hosting failed");
            throw new InvalidOperationException("Wrapped dispose.", new ObjectDisposedException("IServiceProvider"));
        });

        // when
        var act = async () => await _server.InitializeAsync().Bounded();

        // then
        var thrown = await act.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Should().BeSameAs(fault);
    }

    /// <summary>
    /// Starts and disposes this test's host when the generic host announces it is built, before the factory's own
    /// listener hands the host to the test thread. Diagnostic listeners call their newest subscriber first, and this
    /// one subscribes while the host's services are being configured, after the factory has subscribed.
    /// </summary>
    private sealed class DisposeHostBeforeTheServerReadsIt
        : IObserver<DiagnosticListener>,
            IObserver<KeyValuePair<string, object?>>,
            IDisposable
    {
        private readonly Marker _marker = new();
        private readonly List<IDisposable> _subscriptions = [];
        private int _disposedHosts;
        private bool _disposed;

        public int DisposedHosts => Volatile.Read(ref _disposedHosts);

        public void Arm(IServiceCollection services)
        {
            services.AddSingleton(_marker);
            services.AddHostedService<FailingStartService>();

            _Keep(DiagnosticListener.AllListeners.Subscribe(this));
        }

        public void OnNext(DiagnosticListener value)
        {
            if (!string.Equals(value.Name, "Microsoft.Extensions.Hosting", StringComparison.Ordinal))
            {
                return;
            }

            _Keep(value.Subscribe(this));
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            // Other tests build hosts in parallel; act only on the host this test configured.
            if (
                !string.Equals(value.Key, "HostBuilt", StringComparison.Ordinal)
                || value.Value is not IHost host
                || !ReferenceEquals(host.Services.GetService<Marker>(), _marker)
            )
            {
                return;
            }

            try
            {
                host.StartAsync(AbortToken).GetAwaiter().GetResult();
            }
            catch (InvalidOperationException)
            {
                // The failure the server must report; the test thread has not read the host yet.
            }

            host.Dispose();
            Interlocked.Increment(ref _disposedHosts);
        }

        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void Dispose()
        {
            IDisposable[] subscriptions;

            lock (_subscriptions)
            {
                _disposed = true;
                subscriptions = [.. _subscriptions];
                _subscriptions.Clear();
            }

            foreach (var subscription in subscriptions)
            {
                subscription.Dispose();
            }
        }

        // .NET holds one process-wide lock while it announces a listener to OnNext, and takes the same lock to subscribe
        // or unsubscribe. So never call it while holding this lock: a host built by a parallel test would deadlock.
        private void _Keep(IDisposable subscription)
        {
            lock (_subscriptions)
            {
                if (!_disposed)
                {
                    _subscriptions.Add(subscription);

                    return;
                }
            }

            subscription.Dispose();
        }

        private sealed class Marker;
    }

    // Fails in StartingAsync, as a startup validator does, so the host stops before the web server's StartAsync,
    // which needs the application WebApplicationBuilder.Build has not returned yet when the host is announced.
    private sealed class FailingStartService : IHostedLifecycleService
    {
        public const string Message = "The host failed to start.";

        public Task StartingAsync(CancellationToken cancellationToken) => throw new InvalidOperationException(Message);

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
