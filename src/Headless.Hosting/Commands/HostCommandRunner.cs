// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Hosting;

/// <summary>Finds a verb and runs it the same way for every command, built-in or registered.</summary>
internal static class HostCommandRunner
{
    // Answered without registration, so every Headless host has them; AddHostCommand refuses their verbs.
    private static readonly HostCommandRegistration[] _BuiltIns =
    [
        HostCommandRegistration.Of<DescribeCommand>(),
        HostCommandRegistration.Of<CheckCommand>(),
        HostCommandRegistration.Of<ResourcesCommand>(),
        HostCommandRegistration.Of<SeedCommand>(),
        HostCommandRegistration.Of<DeployCommand>(),
        HostCommandRegistration.Of<RetentionCommand>(),
    ];

    public static HostCommandRegistration? FindBuiltIn(string verb) =>
        Array.Find(_BuiltIns, r => string.Equals(r.Syntax.Verb, verb, StringComparison.Ordinal));

    // Only the registrations are read, never the commands, so a normal start constructs nothing extra.
    public static HostCommandRegistration? Find(IServiceProvider services, string verb) =>
        FindBuiltIn(verb)
        ?? services
            .GetServices<HostCommandRegistration>()
            .FirstOrDefault(r => string.Equals(r.Syntax.Verb, verb, StringComparison.Ordinal));

    public static async Task<int> RunAsync(
        HostCommandRegistration command,
        IReadOnlyList<string> args,
        IServiceProvider services,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken
    )
    {
        var syntax = command.Syntax;

        // Before validation, so a mistyped command and --help answer even on a host whose configuration is broken.
        if (!syntax.TryParse(args, out var arguments, out var error))
        {
            // Written without the caller's token: an operator who cancels a mistyped command still needs to see why it
            // was rejected.
            await HostCommandLine
                .WriteAsync(stderr, $"{error}\n{syntax.Usage}\n", CancellationToken.None)
                .ConfigureAwait(false);

            return HostCommandExitCodes.Usage;
        }

        if (arguments.IsHelp)
        {
            await HostCommandLine.WriteAsync(stdout, syntax.Usage + "\n", cancellationToken).ConfigureAwait(false);

            return HostCommandExitCodes.Success;
        }

        try
        {
            await _ValidateStartupAsync(services, cancellationToken).ConfigureAwait(false);

            await using var scope = services.CreateAsyncScope();

            // A registered command resolves from the scope; a built-in or an unregistered one is created there.
            var instance = (IHostCommand)
                ActivatorUtilities.GetServiceOrCreateInstance(scope.ServiceProvider, command.CommandType);

            return await instance
                .RunAsync(new HostCommandContext(arguments, scope.ServiceProvider, stdout, stderr), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031, EPC12 // False positive: the command's process boundary reports any failure as its message and an exit code, by design.
        catch (Exception exception)
        {
            // The message only: validators and commands write it for the operator, and a stack trace adds noise to a
            // CLI error. An AggregateException's message already names each inner failure. Written without the caller's
            // token, so a cancel that arrives during the failure does not hide it.
            await HostCommandLine
                .WriteAsync(
                    stderr,
                    $"{syntax.Verb} failed: {HostCommandLine.SingleLine(exception.Message)}\n",
                    CancellationToken.None
                )
                .ConfigureAwait(false);

            return HostCommandExitCodes.Failure;
        }
#pragma warning restore CA1031, EPC12
    }

    private static async Task _ValidateStartupAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        // The same order as a real start: the host validates ValidateOnStart options before any lifecycle service.
        foreach (var validator in services.GetServices<IAsyncStartupValidator>())
        {
            await validator.ValidateAsync(cancellationToken).ConfigureAwait(false);
        }

        // Without the resource check: these commands run before, or instead of, the deployment that creates the
        // resources, so a missing table must not stop 'resources provision' from creating it.
        var runner = new StartupValidationRunner(
            services.GetServices<IHeadlessStartupValidator>().Where(static v => v is not ResourceStartupValidator)
        );
        await runner.StartingAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>A verb: the command type that answers it and its syntax, for the built-ins and registered commands alike.</summary>
internal sealed record HostCommandRegistration(
    [property: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type CommandType,
    HostCommandSyntax Syntax
)
{
    // The one place a command's type and syntax pair up; reading Syntax needs the concrete type, never IHostCommand.
    public static HostCommandRegistration Of<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TCommand
    >()
        where TCommand : class, IHostCommand => new(typeof(TCommand), TCommand.Syntax);
}
