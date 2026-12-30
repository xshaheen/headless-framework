// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Hosting;
using Headless.Logging;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tests.Hosting;

[Collection(HostConsoleCollection.Name)]
public sealed class RunHeadlessAsyncTests : TestBase
{
    [Fact]
    public async Task should_fail_before_any_section_runs_when_a_startup_validator_fails()
    {
        // given
        var section = new StubSection("jobs");

        // when
        var run = await HostConsoleRun.DescribeAsync(
            builder =>
            {
                builder.Services.AddStubSection(section);
                builder.Services.AddStartupValidator(_ => new FailingValidator("The cache provider is missing."));
            },
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(1);
        section.Calls.Should().Be(0);
        run.StandardError.Should().Contain("The cache provider is missing.");
    }

    [Fact]
    public async Task should_print_the_catalog_error_to_stderr_and_nothing_to_stdout_when_the_jobs_catalog_is_rejected()
    {
        // given
        const string catalogError =
            "Jobs catalog validation failed: function 'send-invoices' has no handler registered.";

        // when
        var run = await HostConsoleRun.DescribeAsync(
            builder =>
            {
                builder.Services.AddStubSection(new StubSection("jobs"));
                builder.Services.AddStartupValidator(_ => new FailingValidator(catalogError));
            },
            AbortToken
        );

        // then
        run.StandardOutput.Should().BeEmpty();
        run.StandardError.Should().Contain(catalogError);
        run.ExitCode.Should().Be(1);
    }

    [Fact]
    public async Task should_fail_when_an_option_validated_on_start_is_invalid()
    {
        // given
        var section = new StubSection("jobs");

        // when
        var run = await HostConsoleRun.DescribeAsync(
            builder =>
            {
                builder.Services.AddStubSection(section);
                builder
                    .Services.AddOptions<SampleOptions>()
                    .Validate(options => options.Concurrency > 0, "Concurrency must be positive.")
                    .ValidateOnStart();
            },
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(1);
        section.Calls.Should().Be(0);
        run.StandardOutput.Should().BeEmpty();
        run.StandardError.Should().Contain("Concurrency must be positive.");
    }

    [Fact]
    public async Task should_name_configuration_key_on_describe_stderr_when_section_bound_option_is_invalid()
    {
        // given
        var section = new StubSection("jobs");

        // when
        var run = await HostConsoleRun.DescribeAsync(
            builder =>
            {
                builder.Configuration.AddInMemoryCollection([new("Sms:Twilio:From", "")]);
                builder.Services.AddStubSection(section);
                builder.Services.Configure<SampleSmsOptions, SampleSmsOptionsValidator>(
                    builder.Configuration.GetSection("Sms:Twilio")
                );
            },
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(1);
        section.Calls.Should().Be(0);
        run.StandardOutput.Should().BeEmpty();
        run.StandardError.Should().Contain("describe failed:").And.Contain("Sms:Twilio:From");
    }

    [Fact]
    public async Task should_keep_default_console_logging_off_stdout_while_describing()
    {
        // when
        var run = await HostConsoleRun.DescribeAsync(
            builder =>
            {
                builder.Services.AddStubSection(new StubSection("jobs"));
                builder.Services.AddStartupValidator(sp => new LoggingValidator(
                    sp.GetRequiredService<ILogger<LoggingValidator>>()
                ));
            },
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(0);
        using var document = run.ParseStandardOutput();
        document.RootElement.GetProperty("schemaVersion").GetInt32().Should().Be(1);
        run.StandardError.Should().Contain(LoggingValidator.Message);
    }

    [Fact]
    public async Task should_warn_on_stderr_when_a_default_builder_host_cannot_move_console_logging_off_stdout()
    {
        // given a legacy generic host, whose console logger captured standard output when it was built
        var originalOut = Console.Out;
        var originalError = Console.Error;
        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();
        Console.SetOut(stdout);
        Console.SetError(stderr);

        int exitCode;
        try
        {
            var host = Host.CreateDefaultBuilder().Build();

            // when
            exitCode = await host.RunHeadlessAsync(["describe"], AbortToken);
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }

        // then - the manifest is still written, and the operator is told why a piped parse may break
        exitCode.Should().Be(0);
        stderr.ToString().Should().Contain("cannot be moved off standard output");
        stdout.ToString().Should().Contain("\"schemaVersion\"");
    }

    [Fact]
    public async Task should_keep_headless_logging_console_output_off_stdout_while_describing()
    {
        // when
        var run = await HostConsoleRun.DescribeAsync(
            builder =>
            {
                builder.AddHeadlessLogging(new HeadlessLoggingOptions { ConsoleFormat = HeadlessConsoleFormat.Json });
                builder.Services.AddStubSection(new StubSection("jobs"));
                builder.Services.AddStartupValidator(sp => new LoggingValidator(
                    sp.GetRequiredService<ILogger<LoggingValidator>>()
                ));
            },
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(0);
        using var document = run.ParseStandardOutput();
        document.RootElement.GetProperty("schemaVersion").GetInt32().Should().Be(1);
        run.StandardError.Should().Contain(LoggingValidator.Message);
    }

    [Fact]
    public async Task should_never_start_a_hosted_service_while_describing()
    {
        // given
        var worker = new StoppingHostedService();

        // when
        var run = await HostConsoleRun.DescribeAsync(
            builder => builder.Services.AddHostedService(sp => worker.Bind(sp)),
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(0);
        worker.Started.Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("--urls http://localhost:5000")]
    [InlineData("Describe")]
    public async Task should_run_the_host_when_the_first_argument_is_not_describe(string commandLine)
    {
        // given
        var args = commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var worker = new StoppingHostedService();
        var section = new StubSection("jobs");

        // when
        var run = await HostConsoleRun.RunAsync(
            builder =>
            {
                builder.Services.AddHostedService(sp => worker.Bind(sp));
                builder.Services.AddStubSection(section);
            },
            args,
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(0);
        worker.Started.Should().BeTrue();
        section.Calls.Should().Be(0);
    }

    [Fact]
    public async Task should_exit_1_when_a_background_service_fault_stops_the_host()
    {
        // when
        var run = await HostConsoleRun.RunAsync(
            builder => builder.Services.AddHostedService<FaultingBackgroundService>(),
            [],
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(1, "an orchestrator must see a host that stopped on a fault as a failed process");
        run.StandardError.Should().Contain(nameof(FaultingBackgroundService)).And.Contain("queue is missing");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_exit_1_when_a_background_service_faults_while_the_host_is_running(bool aggregate)
    {
        // given: a service that faults only once the run is waiting for the host to stop, when the fault's own throw
        // is no longer recorded and the stop rethrows it
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // when
        var run = await HostConsoleRun.RunStartedAsync(
            builder =>
                builder.Services.AddHostedService(_ => new GatedFaultingBackgroundService(release.Task, aggregate)),
            _ => release.SetResult(),
            AbortToken,
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(1);
        run.StandardError.Should().Contain("Host stopped:").And.Contain(nameof(GatedFaultingBackgroundService));
    }

    [Theory]
    [InlineData(StopRequest.TokenCancelledBeforeTheRun)]
    [InlineData(StopRequest.TokenCancelledWhileRunning)]
    [InlineData(StopRequest.ApplicationStoppedWhileRunning)]
    public async Task should_stop_the_host_and_exit_0_when_a_stop_is_requested_after_the_start(StopRequest request)
    {
        // given
        using var cancellation = new CancellationTokenSource();
        var service = new FaultingOnStopBackgroundService();

        if (request is StopRequest.TokenCancelledBeforeTheRun)
        {
            await cancellation.CancelAsync();
        }

        // when
        var run = await HostConsoleRun.RunStartedAsync(
            builder => builder.Services.AddHostedService(_ => service),
            host =>
            {
                if (request is StopRequest.TokenCancelledWhileRunning)
                {
                    cancellation.Cancel();
                }
                else if (request is StopRequest.ApplicationStoppedWhileRunning)
                {
                    host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
                }
            },
            AbortToken,
            cancellation.Token
        );

        // then: the service throws once stopped, so a faulted task shows the host really was stopped
        service.ExecuteTask!.IsFaulted.Should().BeTrue();
        run.ExitCode.Should().Be(0);
        run.StandardError.Should().NotContain("Host stopped:");
    }

    [Fact]
    public async Task should_exit_1_when_a_background_service_fails_with_an_aggregate_of_several_failures()
    {
        // when
        var run = await HostConsoleRun.RunAsync(
            builder => builder.Services.AddHostedService<AggregateFaultingBackgroundService>(),
            [],
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(1, "a service whose processors fail together has still faulted");
        run.StandardError.Should().Contain("Host stopped:").And.Contain(nameof(AggregateFaultingBackgroundService));
    }

    [Fact]
    public async Task should_throw_when_a_hosted_service_fails_to_start_with_an_empty_aggregate()
    {
        // when
        var act = () =>
            HostConsoleRun.RunAsync(
                builder =>
                {
                    builder.Services.AddHostedService<FaultingBackgroundService>();
                    builder.Services.AddHostedService<EmptyAggregateOnStartHostedService>();
                },
                [],
                AbortToken
            );

        // then: an aggregate that wraps nothing names no background service, so it is not one of their faults
        await act.Should().ThrowAsync<AggregateException>();
    }

    [Fact]
    public async Task should_throw_when_a_stop_failure_accompanies_a_background_service_fault()
    {
        // when
        var act = () =>
            HostConsoleRun.RunAsync(
                builder =>
                {
                    builder.Services.AddHostedService<FaultingBackgroundService>();
                    builder.Services.AddHostedService<FailingOnStopHostedService>();
                },
                [],
                AbortToken
            );

        // then: the assertion unwraps the host's aggregate, so the stop failure is one of the exceptions it sees
        var thrown = await act.Should().ThrowAsync<InvalidOperationException>();
        thrown.Subject.Should().Contain(x => x.Message == FailingOnStopHostedService.Message);
    }

    [Fact]
    public async Task should_report_the_manifest_failure_when_the_run_is_cancelled_meanwhile()
    {
        // given: a run cancelled while the validator that fails it is still running
        using var cancellation = new CancellationTokenSource();

        // when
        var run = await HostConsoleRun.RunAsync(
            builder =>
                builder.Services.AddStartupValidator(_ => new CancellingValidator(
                    cancellation,
                    "The cache provider is missing."
                )),
            ["describe"],
            cancellation.Token
        );

        // then
        run.ExitCode.Should().Be(1);
        run.StandardError.Should().Contain("describe failed:").And.Contain("The cache provider is missing.");
    }

    [Fact]
    public async Task should_exit_0_when_a_background_service_faults_only_while_the_host_shuts_down()
    {
        // given: a clean stop, during which the service throws (a disposed client, say)
        var worker = new StoppingHostedService();

        // when
        var run = await HostConsoleRun.RunAsync(
            builder =>
            {
                builder.Services.AddHostedService<FaultingOnStopBackgroundService>();
                builder.Services.AddHostedService(sp => worker.Bind(sp));
            },
            [],
            AbortToken
        );

        // then
        worker.Started.Should().BeTrue();
        run.ExitCode.Should()
            .Be(0, "a fault raised by the shutdown itself must not turn a clean rollout into a failure");
        run.StandardError.Should().NotContain("Host stopped:");
    }

    [Fact]
    public async Task should_exit_0_when_a_stop_requested_during_startup_makes_a_background_service_fault()
    {
        // given: a service that throws as soon as its stopping token is cancelled, and a stop requested while the host
        // is still starting, once that service is listening
        using var service = new FaultingOnCancellationBackgroundService();
        var stopper = new StopWhenReadyHostedService(service.Listening);

        // when
        var run = await HostConsoleRun.RunAsync(
            builder =>
            {
                builder.Services.AddHostedService(_ => service);
                builder.Services.AddHostedService(sp => stopper.Bind(sp));
            },
            [],
            AbortToken
        );

        // then
        service
            .ExecuteTask!.IsFaulted.Should()
            .BeTrue("the service must have thrown for the exit code to mean anything");
        run.ExitCode.Should().Be(0, "a fault raised by the stop itself must not turn a clean stop into a failure");
        run.StandardError.Should().NotContain("Host stopped:");
    }

    [Fact]
    public async Task should_report_invalid_options_before_building_any_hosted_service()
    {
        // given: a hosted service that cannot be built while the option it reads is invalid
        var constructions = 0;

        // when
        var act = () =>
            HostConsoleRun.RunAsync(
                builder =>
                {
                    builder
                        .Services.AddOptions<SampleOptions>()
                        .Validate(options => options.Concurrency > 0, "Concurrency must be positive.")
                        .ValidateOnStart();
                    builder.Services.AddSingleton<IHostedService>(_ =>
                    {
                        constructions++;

                        throw new InvalidOperationException("The hosted service was built.");
                    });
                },
                [],
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<OptionsValidationException>().WithMessage("*Concurrency must be positive.*");
        constructions.Should().Be(0);
    }

    [Fact]
    public async Task should_build_no_hosted_service_when_the_host_lifetime_aborts_the_start()
    {
        // given
        var constructions = 0;

        // when
        var act = () =>
            HostConsoleRun.RunAsync(
                builder =>
                {
                    builder.Services.AddSingleton<IHostLifetime, AbortingHostLifetime>();
                    builder.Services.AddSingleton<IHostedService>(_ =>
                    {
                        constructions++;

                        return new StoppingHostedService();
                    });
                },
                [],
                AbortToken
            );

        // then
        await act.Should().ThrowAsync<HostAbortedException>();
        constructions.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_exit_1_when_a_background_service_fault_stops_the_host_while_it_is_still_starting(
        bool observesTheFault
    )
    {
        // given: the next service finishes starting only once the fault has stopped the host, and may rethrow it then
        var faulting = new FaultingBackgroundService();
        var waiter = new WaitForStopHostedService(observesTheFault ? faulting : null);

        // when
        var run = await HostConsoleRun.RunAsync(
            builder =>
            {
                builder.Services.AddHostedService(_ => faulting);
                builder.Services.AddHostedService(sp => waiter.Bind(sp));
            },
            [],
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(1);
        run.StandardError.Should().Contain("Host stopped:").And.Contain("queue is missing");
    }

    [Fact]
    public async Task should_exit_0_when_the_caller_cancels_during_startup_and_a_background_service_faults_on_it()
    {
        // given: a service that throws as soon as its stopping token is cancelled, and the caller's token cancelled
        // while the host is still starting, once that service is listening
        using var service = new FaultingOnCancellationBackgroundService();
        using var cancellation = new CancellationTokenSource();
        var canceller = new CancelDuringStartHostedService(service, cancellation);

        // when
        var run = await HostConsoleRun.RunAsync(
            builder =>
            {
                builder.Services.AddHostedService(_ => service);
                builder.Services.AddHostedService(_ => canceller);
            },
            [],
            cancellation.Token
        );

        // then
        service
            .ExecuteTask!.IsFaulted.Should()
            .BeTrue("the service must have thrown for the exit code to mean anything");
        run.ExitCode.Should().Be(0, "a fault raised by the stop itself must not turn a clean stop into a failure");
        run.StandardError.Should().NotContain("Host stopped:");
    }

    [Fact]
    public async Task should_exit_1_when_an_ignored_background_service_fault_happens_while_the_host_is_starting()
    {
        // given: a host that ignores background faults, and is stopped cleanly only after the service has faulted
        var faulting = new FaultingBackgroundService();

        // when
        var run = await HostConsoleRun.RunAsync(
            builder =>
            {
                builder.Services.Configure<HostOptions>(options =>
                    options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore
                );
                builder.Services.AddHostedService(_ => faulting);
                builder.Services.AddHostedService(sp => new StopAfterFaultHostedService(
                    faulting,
                    sp.GetRequiredService<IHostApplicationLifetime>()
                ));
            },
            [],
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(1);
        run.StandardError.Should().Contain("Host stopped:").And.Contain("queue is missing");
    }

    public enum StopRequest
    {
        TokenCancelledBeforeTheRun,
        TokenCancelledWhileRunning,
        ApplicationStoppedWhileRunning,
    }

    private sealed class GatedFaultingBackgroundService(Task release, bool aggregate) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await release.WaitAsync(stoppingToken);

            var failure = new InvalidOperationException("The queue is missing.");

            throw aggregate
                ? new AggregateException(failure, new InvalidOperationException("So is the topic."))
                : failure;
        }
    }

    private sealed class CancelDuringStartHostedService(
        FaultingOnCancellationBackgroundService service,
        CancellationTokenSource run
    ) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await service.Listening.Bounded();
            await run.CancelAsync();
            await service.ExecuteTask!.ContinueWith(static _ => { }, TaskScheduler.Default).Bounded();
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class StopAfterFaultHostedService(BackgroundService faulting, IHostApplicationLifetime lifetime)
        : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await faulting.ExecuteTask!.ContinueWith(static _ => { }, TaskScheduler.Default).Bounded();
            lifetime.StopApplication();
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    // Stands in for the lifetime a test host installs to stop the entry point before the start.
    private sealed class AbortingHostLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) =>
            Task.FromException(new HostAbortedException());

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    // Holds the start open until the host is stopping, then optionally awaits the faulted task itself.
    private sealed class WaitForStopHostedService(BackgroundService? observed) : IHostedService
    {
        private IHostApplicationLifetime? _lifetime;

        public WaitForStopHostedService Bind(IServiceProvider services)
        {
            _lifetime = services.GetRequiredService<IHostApplicationLifetime>();

            return this;
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            await using (_lifetime!.ApplicationStopping.Register(() => stopping.TrySetResult()))
            {
                await stopping.Task.Bounded();
            }

            if (observed is not null)
            {
                await observed.ExecuteTask!.ContinueWith(static _ => { }, TaskScheduler.Default);

                try
                {
                    await observed.ExecuteTask!;
                }
                catch (InvalidOperationException)
                {
                    // Thrown again while the host is stopping, which must not read as a fault the stop caused.
                }
            }
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    // Throws from inside the stopping-token callback chain: a stop requested while the host starts cancels that token
    // before RunHeadlessAsync's stopping callback, so the fault is already visible when the faults are counted.
    private sealed class FaultingOnCancellationBackgroundService : BackgroundService
    {
        private readonly TaskCompletionSource _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Listening => _listening.Task;

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // Synchronous continuations: the throw below runs inside the cancellation itself.
            var cancelled = new TaskCompletionSource();

            await using (stoppingToken.Register(() => cancelled.TrySetResult()))
            {
                _listening.TrySetResult();
                await cancelled.Task.Bounded();
            }

            throw new ObjectDisposedException("The client was disposed.");
        }
    }

    // Requests the stop from its StartAsync, so the host is still starting, after the faulting service is listening.
    private sealed class StopWhenReadyHostedService(Task ready) : IHostedService
    {
        private IHostApplicationLifetime? _lifetime;

        public StopWhenReadyHostedService Bind(IServiceProvider services)
        {
            _lifetime = services.GetRequiredService<IHostApplicationLifetime>();

            return this;
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await ready.WaitAsync(cancellationToken);
            _lifetime!.StopApplication();
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FaultingOnStopBackgroundService : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            throw new ObjectDisposedException("The client was disposed.");
        }
    }

    private sealed class AggregateFaultingBackgroundService : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();

            throw new AggregateException(
                new InvalidOperationException("The orders processor failed."),
                new InvalidOperationException("The invoices processor failed.")
            );
        }
    }

    private sealed class EmptyAggregateOnStartHostedService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.FromException(new AggregateException());

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FailingOnStopHostedService : IHostedService
    {
        public const string Message = "The broker connection could not close.";

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) =>
            Task.FromException(new InvalidOperationException(Message));
    }

    private sealed class FaultingBackgroundService : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();

            throw new InvalidOperationException("The queue is missing. Run 'resources provision'.");
        }
    }

    private sealed class SampleOptions
    {
        public int Concurrency { get; set; }
    }

    private sealed class SampleSmsOptions
    {
        public string? From { get; set; }
    }

    private sealed class SampleSmsOptionsValidator : AbstractValidator<SampleSmsOptions>
    {
        public SampleSmsOptionsValidator()
        {
            RuleFor(x => x.From).NotEmpty().WithMessage("From is required.");
        }
    }

    private sealed class CancellingValidator(CancellationTokenSource run, string message) : IHeadlessStartupValidator
    {
        public async Task ValidateAsync(CancellationToken cancellationToken)
        {
            await run.CancelAsync();

            throw new InvalidOperationException(message);
        }
    }

    private sealed class FailingValidator(string message) : IHeadlessStartupValidator
    {
        public Task ValidateAsync(CancellationToken cancellationToken) =>
            Task.FromException(new InvalidOperationException(message));
    }

    private sealed class LoggingValidator(ILogger<LoggingValidator> logger) : IHeadlessStartupValidator
    {
        public const string Message = "advisory finding from a passing validator";

        public Task ValidateAsync(CancellationToken cancellationToken)
        {
#pragma warning disable CA1848, CA2254 // CA2254 is a false positive (the template is a const); CA1848's LoggerMessage delegate would make this test stub worse.
            logger.LogWarning(Message);
#pragma warning restore CA1848, CA2254

            return Task.CompletedTask;
        }
    }

    private sealed class StoppingHostedService : IHostedService
    {
        private IHostApplicationLifetime? _lifetime;

        public bool Started { get; private set; }

        public StoppingHostedService Bind(IServiceProvider services)
        {
            _lifetime = services.GetRequiredService<IHostApplicationLifetime>();

            return this;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Started = true;
            _lifetime?.StopApplication();

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
