// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.AspNetCore;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tests;

public sealed class HostStartupFaultRecorderTests : TestBase
{
    [Fact]
    public async Task should_record_the_exception_a_host_throws_when_its_start_fails()
    {
        // given
        var recorder = new HostStartupFaultRecorder();
        using var host = _BuildFailingHost(recorder, configureLogging: null);

        // when
        var act = () => host.StartAsync(AbortToken);

        // then
        var thrown = await act.Should().ThrowAsync<InvalidOperationException>();
        recorder.Fault.Should().BeSameAs(thrown.Which);
    }

    [Fact]
    public async Task should_record_the_start_failure_when_the_host_silences_its_logging()
    {
        // given
        var recorder = new HostStartupFaultRecorder();
        using var host = _BuildFailingHost(recorder, configureLogging: logging =>
            logging.SetMinimumLevel(LogLevel.None)
        );

        // when
        var act = () => host.StartAsync(AbortToken);

        // then
        var thrown = await act.Should().ThrowAsync<InvalidOperationException>();
        recorder.Fault.Should().BeSameAs(thrown.Which);
    }

    [Fact]
    public void should_throw_the_recorded_start_failure_in_place_of_a_disposed_service_provider()
    {
        // given
        var recorder = new HostStartupFaultRecorder();
        var fault = new InvalidOperationException("Schema failing");
        using var services = _BuildLoggingServices(recorder);
        services
            .GetRequiredService<ILoggerFactory>()
            .CreateLogger(HostStartupFaultRecorder.HostCategory)
            .LogError(
                new EventId(11, HostStartupFaultRecorder.StartupFaultedEventName),
                fault,
                "Hosting failed to start"
            );

        // when
        var act = () => recorder.CreateHost(static () => throw new ObjectDisposedException("IServiceProvider"));

        // then
        act.Should().Throw<InvalidOperationException>().Which.Should().BeSameAs(fault);
    }

    [Fact]
    public void should_rethrow_the_disposed_service_provider_when_no_start_failure_was_logged()
    {
        // given
        var recorder = new HostStartupFaultRecorder();
        using var services = _BuildLoggingServices(recorder);
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(HostStartupFaultRecorder.HostCategory);
        logger.LogError(
            new EventId(10, "HostedServiceStopFaulted"),
            new InvalidOperationException("stop"),
            "Hosting failed to stop"
        );
        services
            .GetRequiredService<ILoggerFactory>()
            .CreateLogger("Some.Other.Category")
            .LogError(
                new EventId(11, HostStartupFaultRecorder.StartupFaultedEventName),
                new InvalidOperationException("other"),
                "Not the host"
            );

        // when
        var act = () => recorder.CreateHost(static () => throw new ObjectDisposedException("IServiceProvider"));

        // then
        act.Should().Throw<ObjectDisposedException>();
        recorder.Fault.Should().BeNull();
    }

    [Fact]
    public async Task should_record_background_service_fault_that_stops_the_host()
    {
        // given
        var recorder = new HostStartupFaultRecorder();
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        recorder.AddTo(builder.Services);
        builder.Services.AddHostedService<FailingBackgroundService>();
        using var host = builder.Build();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        using var _ = lifetime.ApplicationStopping.Register(() => stopped.TrySetResult());

        // when
        await host.StartAsync(AbortToken);
        await stopped.Task.Bounded();

        // then
        recorder.Fault.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be("Background failed");
    }

    [Fact]
    public async Task should_not_record_background_service_fault_when_host_ignores_it()
    {
        // given
        var recorder = new HostStartupFaultRecorder();
        var faulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.Configure<HostOptions>(options =>
            options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore
        );
        recorder.AddTo(builder.Services);
        builder.Services.AddHostedService(_ => new SignaledFailingBackgroundService(faulted));
        using var host = builder.Build();

        // when
        await host.StartAsync(AbortToken);
        await faulted.Task.Bounded();
        await host.StopAsync(AbortToken);

        // then
        recorder.Fault.Should().BeNull();
    }

    [Fact]
    public void should_throw_the_recorded_start_failure_for_a_wrapped_disposed_service_provider()
    {
        // given
        var recorder = new HostStartupFaultRecorder();
        var fault = new InvalidOperationException("Schema failing");
        using var services = _BuildLoggingServices(recorder);
        services
            .GetRequiredService<ILoggerFactory>()
            .CreateLogger(HostStartupFaultRecorder.HostCategory)
            .LogError(
                new EventId(11, HostStartupFaultRecorder.StartupFaultedEventName),
                fault,
                "Hosting failed to start"
            );

        // when
        var act = () =>
            recorder.CreateHost(static () =>
                throw new InvalidOperationException("Wrapper", new ObjectDisposedException("IServiceProvider"))
            );

        // then
        act.Should().Throw<InvalidOperationException>().Which.Should().BeSameAs(fault);
    }

    private sealed class FailingBackgroundService : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();
            throw new InvalidOperationException("Background failed");
        }
    }

    private sealed class SignaledFailingBackgroundService(TaskCompletionSource faulted) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();
            faulted.TrySetResult();
            throw new InvalidOperationException("Ignored background failure");
        }
    }

    private static ServiceProvider _BuildLoggingServices(HostStartupFaultRecorder recorder)
    {
        var services = new ServiceCollection();
        recorder.AddTo(services);

        return services.BuildServiceProvider();
    }

    private static IHost _BuildFailingHost(HostStartupFaultRecorder recorder, Action<ILoggingBuilder>? configureLogging)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        configureLogging?.Invoke(builder.Logging);
        recorder.AddTo(builder.Services);
        builder.Services.AddHostedService<FailingStartService>();

        return builder.Build();
    }

    private sealed class FailingStartService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Schema failing");

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
