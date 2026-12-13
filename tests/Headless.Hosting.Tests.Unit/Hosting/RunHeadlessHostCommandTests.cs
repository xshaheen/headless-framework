// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests.Hosting;

[Collection(HostConsoleCollection.Name)]
public sealed class RunHeadlessHostCommandTests : TestBase
{
    [Fact]
    public async Task should_run_a_registered_verb_with_the_arguments_after_it_instead_of_the_host()
    {
        // given
        var hosted = new RecordingHostedService();

        // when
        var run = await HostConsoleRun.RunAsync(
            builder =>
            {
                builder.Services.AddHostedService(_ => hosted);
                builder.Services.AddScoped<ScopedCounter>();
                builder.Services.AddHostCommand<EchoCommand>("echo");
            },
            ["echo", "one", "--two", "3"],
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(7);
        run.StandardOutput.Should().Be("one --two 3\n");
        hosted.Started.Should().BeFalse();
    }

    [Fact]
    public async Task should_fail_before_the_verb_runs_when_a_startup_validator_fails()
    {
        // given
        EchoCommand.Runs = 0;

        // when
        var run = await HostConsoleRun.RunAsync(
            builder =>
            {
                builder.Services.AddScoped<ScopedCounter>();
                builder.Services.AddHostCommand<EchoCommand>("echo");
                builder.Services.AddStartupValidator(_ => new FailingValidator("The key store is missing."));
            },
            ["echo"],
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(1);
        run.StandardOutput.Should().BeEmpty();
        run.StandardError.Should().Contain("echo failed: The key store is missing.");
        EchoCommand.Runs.Should().Be(0);
    }

    [Fact]
    public async Task should_print_the_message_and_exit_1_when_the_verb_throws()
    {
        // when
        var run = await HostConsoleRun.RunAsync(
            builder => builder.Services.AddHostCommand<ThrowingCommand>("explode"),
            ["explode"],
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(1);
        run.StandardOutput.Should().BeEmpty();
        run.StandardError.Should().Contain("explode failed: The vault is sealed.");
        run.StandardError.Should().NotContain("   at ");
    }

    [Fact]
    public async Task should_run_the_host_when_the_first_argument_matches_a_verb_only_ignoring_case()
    {
        // given
        var hosted = new StoppingHostedService();

        // when
        var run = await HostConsoleRun.RunAsync(
            builder =>
            {
                builder.Services.AddHostedService(sp => hosted.Bind(sp));
                builder.Services.AddHostCommand<ThrowingCommand>("explode");
            },
            ["Explode"],
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(0);
        hosted.Started.Should().BeTrue();
    }

    [Theory]
    [InlineData("describe")]
    [InlineData("check")]
    [InlineData("resources")]
    [InlineData("seed")]
    [InlineData("deploy")]
    [InlineData("--keys")]
    [InlineData("two words")]
    public void should_refuse_a_verb_name_that_could_never_run(string name)
    {
        // given
        var services = new ServiceCollection();

        // when
        var register = () => services.AddHostCommand<ThrowingCommand>(name);

        // then
        register.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_refuse_a_second_command_type_under_one_name_and_accept_the_same_one_again()
    {
        // given
        var services = new ServiceCollection();
        services.AddHostCommand<ThrowingCommand>("keys");

        // when
        var again = () => services.AddHostCommand<ThrowingCommand>("keys");
        var other = () => services.AddHostCommand<EchoCommand>("keys");

        // then
        again.Should().NotThrow();
        other.Should().Throw<InvalidOperationException>().WithMessage("*'keys' is already registered*");
        services.Count(static d => d.ServiceType == typeof(ThrowingCommand)).Should().Be(1);
    }

    private sealed class ScopedCounter;

    // Takes a scoped dependency, so the run also proves the command is resolved from a scope.
    private sealed class EchoCommand(ScopedCounter counter) : IHostCommand
    {
        public static int Runs;

        public async Task<int> RunAsync(HostCommandContext context, CancellationToken cancellationToken)
        {
            _ = counter;
            Interlocked.Increment(ref Runs);
            await context.Output.WriteLineAsync(string.Join(' ', context.Arguments));

            return 7;
        }
    }

    private sealed class ThrowingCommand : IHostCommand
    {
        public Task<int> RunAsync(HostCommandContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The vault is sealed.");
    }

    private sealed class FailingValidator(string message) : IHeadlessStartupValidator
    {
        public Task ValidateAsync(CancellationToken cancellationToken) =>
            Task.FromException(new InvalidOperationException(message));
    }

    private sealed class RecordingHostedService : IHostedService
    {
        public bool Started { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Started = true;

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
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
            _lifetime!.StopApplication();

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
