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
    public async Task should_run_a_registered_verb_with_its_parsed_arguments_instead_of_the_host()
    {
        // given
        var hosted = new RecordingHostedService();

        // when
        var run = await HostConsoleRun.RunAsync(
            builder =>
            {
                builder.Services.AddHostedService(_ => hosted);
                builder.Services.AddScoped<ScopedCounter>();
                builder.Services.AddHostCommand<EchoCommand>();
            },
            ["echo", "loud", "--word", "one", "--word", "two"],
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(7);
        run.StandardOutput.Should().Be("loud one two\n");
        hosted.Started.Should().BeFalse();
    }

    [Fact]
    public async Task should_fail_before_the_verb_runs_when_a_startup_validator_fails()
    {
        // given
        var validator = new FailingValidator("The key store is missing.");

        // when
        var run = await HostConsoleRun.RunAsync(
            builder =>
            {
                builder.Services.AddScoped<ScopedCounter>();
                builder.Services.AddHostCommand<EchoCommand>();
                builder.Services.AddStartupValidator(_ => validator);
            },
            ["echo"],
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(1);
        run.StandardOutput.Should().BeEmpty();
        run.StandardError.Should().Contain("echo failed: The key store is missing.");
        validator.Runs.Should().Be(1);
    }

    [Theory]
    [InlineData(new[] { "echo", "--shout" }, "Unknown echo option '--shout'.")]
    [InlineData(new[] { "echo", "quiet" }, "Unknown echo command 'quiet'.")]
    [InlineData(new[] { "echo", "--word" }, "The echo option '--word' needs a value.")]
    public async Task should_answer_a_usage_error_with_exit_2_before_startup_validation(string[] args, string error)
    {
        // given
        var validator = new FailingValidator("The key store is missing.");

        // when
        var run = await HostConsoleRun.RunAsync(
            builder =>
            {
                builder.Services.AddScoped<ScopedCounter>();
                builder.Services.AddHostCommand<EchoCommand>();
                builder.Services.AddStartupValidator(_ => validator);
            },
            args,
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(2);
        run.StandardOutput.Should().BeEmpty();
        run.StandardError.Should().Contain(error).And.Contain("Usage: echo");
        validator.Runs.Should().Be(0);
    }

    [Fact]
    public async Task should_print_the_usage_for_help_on_a_host_whose_configuration_does_not_validate()
    {
        // given
        var validator = new FailingValidator("The key store is missing.");

        // when
        var run = await HostConsoleRun.RunAsync(
            builder =>
            {
                builder.Services.AddScoped<ScopedCounter>();
                builder.Services.AddHostCommand<EchoCommand>();
                builder.Services.AddStartupValidator(_ => validator);
            },
            ["echo", "--help"],
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(0);
        run.StandardOutput.Should().Be("Usage: echo [loud] [--word <word>]...\n");
        validator.Runs.Should().Be(0);
    }

    [Fact]
    public async Task should_print_the_message_and_exit_1_when_the_verb_throws()
    {
        // when
        var run = await HostConsoleRun.RunAsync(
            builder => builder.Services.AddHostCommand<ThrowingCommand>(),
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
                builder.Services.AddHostCommand<ThrowingCommand>();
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
    [InlineData("deploy")]
    public async Task should_exit_2_when_a_built_in_verb_that_takes_no_arguments_gets_one(string verb)
    {
        // when
        var run = await HostConsoleRun.RunAsync(_ => { }, [verb, "extra"], AbortToken);

        // then
        run.ExitCode.Should().Be(2);
        run.StandardOutput.Should().BeEmpty();
        run.StandardError.Should().Contain($"Unknown {verb} command 'extra'.").And.Contain($"Usage: {verb}");
    }

    [Fact]
    public void should_refuse_a_command_whose_verb_is_built_in()
    {
        // given
        var services = new ServiceCollection();

        // when
        var register = () => services.AddHostCommand<CheckClashCommand>();

        // then
        register.Should().Throw<InvalidOperationException>().WithMessage("'check' is a built-in host verb*");
    }

    [Fact]
    public void should_refuse_a_second_command_type_under_one_verb_and_accept_the_same_one_again()
    {
        // given
        var services = new ServiceCollection();
        services.AddHostCommand<ThrowingCommand>();

        // when
        var again = () => services.AddHostCommand<ThrowingCommand>();
        var other = () => services.AddHostCommand<OtherExplodeCommand>();

        // then
        again.Should().NotThrow();
        other.Should().Throw<InvalidOperationException>().WithMessage("*'explode' is already registered*");
        services.Count(static d => d.ServiceType == typeof(ThrowingCommand)).Should().Be(1);
    }

    private sealed class ScopedCounter;

    // Takes a scoped dependency, so the run also proves the command is resolved from a scope.
    private sealed class EchoCommand(ScopedCounter counter) : IHostCommand
    {
        public static HostCommandSyntax Syntax { get; } =
            new("echo", "Usage: echo [loud] [--word <word>]...")
            {
                Subcommands = ["loud"],
                Options = [new("word", "--word") { AllowsRepeat = true }],
            };

        public async Task<int> RunAsync(HostCommandContext context, CancellationToken cancellationToken)
        {
            _ = counter;
            var words = string.Join(' ', context.Arguments.ValuesOf("word"));
            await context.WriteOutputAsync($"{context.Arguments.Subcommand} {words}\n", cancellationToken);

            return 7;
        }
    }

    private sealed class ThrowingCommand : IHostCommand
    {
        public static HostCommandSyntax Syntax { get; } = new("explode", "Usage: explode");

        public Task<int> RunAsync(HostCommandContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The vault is sealed.");
    }

    private sealed class OtherExplodeCommand : IHostCommand
    {
        public static HostCommandSyntax Syntax { get; } = new("explode", "Usage: explode");

        public Task<int> RunAsync(HostCommandContext context, CancellationToken cancellationToken) =>
            Task.FromResult(HostCommandExitCodes.Success);
    }

    private sealed class CheckClashCommand : IHostCommand
    {
        public static HostCommandSyntax Syntax { get; } = new("check", "Usage: check");

        public Task<int> RunAsync(HostCommandContext context, CancellationToken cancellationToken) =>
            Task.FromResult(HostCommandExitCodes.Success);
    }

    private sealed class FailingValidator(string message) : IHeadlessStartupValidator
    {
        public int Runs { get; private set; }

        public Task ValidateAsync(CancellationToken cancellationToken)
        {
            Runs++;

            return Task.FromException(new InvalidOperationException(message));
        }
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
