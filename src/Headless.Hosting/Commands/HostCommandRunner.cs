// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Hosting;

/// <summary>Finds a verb and runs it the same way for every command, built-in or registered.</summary>
internal static class HostCommandRunner
{
    // Answered without registration, so every Headless host has them; AddHostCommand refuses their verbs.
    private static readonly HostCommandEntry[] _BuiltIns =
    [
        _BuiltIn<DescribeCommand>(),
        _BuiltIn<CheckCommand>(),
        _BuiltIn<ResourcesCommand>(),
        _BuiltIn<SeedCommand>(),
        _BuiltIn<DeployCommand>(),
    ];

    public static HostCommandEntry? FindBuiltIn(string verb) =>
        Array.Find(_BuiltIns, e => string.Equals(e.Syntax.Verb, verb, StringComparison.Ordinal));

    // Only the registrations are read, never the commands, so a normal start constructs nothing extra.
    public static HostCommandEntry? Find(IServiceProvider services, string verb) =>
        FindBuiltIn(verb)
        ?? services
            .GetServices<HostCommandRegistration>()
            .FirstOrDefault(r => string.Equals(r.Syntax.Verb, verb, StringComparison.Ordinal))
            ?.ToEntry();

    public static async Task<int> RunAsync(
        HostCommandEntry entry,
        IReadOnlyList<string> args,
        IServiceProvider services,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken
    )
    {
        var syntax = entry.Syntax;

        // Before validation, so a mistyped command and --help answer even on a host whose configuration is broken.
        if (!syntax.TryParse(args, out var arguments, out var error))
        {
            await HostCommandLine
                .WriteAsync(stderr, $"{error}\n{syntax.Usage}\n", cancellationToken)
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

            return await entry
                .Run(new HostCommandContext(arguments, scope.ServiceProvider, stdout, stderr), cancellationToken)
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
            // CLI error. An AggregateException's message already names each inner failure.
            await HostCommandLine
                .WriteAsync(
                    stderr,
                    $"{syntax.Verb} failed: {HostCommandLine.SingleLine(exception.Message)}\n",
                    cancellationToken
                )
                .ConfigureAwait(false);

            return HostCommandExitCodes.Failure;
        }
#pragma warning restore CA1031, EPC12
    }

    private static HostCommandEntry _BuiltIn<TCommand>()
        where TCommand : IHostCommand, new() =>
        new(
            TCommand.Syntax,
            static (context, cancellationToken) => new TCommand().RunAsync(context, cancellationToken)
        );

    private static async Task _ValidateStartupAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        // The same order as a real start: the host validates ValidateOnStart options before any lifecycle service.
        services.GetService<IStartupValidator>()?.Validate();

        // Without the resource check: these commands run before, or instead of, the deployment that creates the
        // resources, so a missing table must not stop 'resources provision' from creating it.
        var runner = new StartupValidationRunner(
            services.GetServices<IHeadlessStartupValidator>().Where(static v => v is not ResourceStartupValidator)
        );
        await runner.StartingAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// A verb <c>RunHeadlessAsync</c> can run: its syntax, and how to create and run the command in the scope the context
/// carries. A delegate rather than a factory, because an interface with a static abstract member cannot be a type argument.
/// </summary>
internal sealed record HostCommandEntry(
    HostCommandSyntax Syntax,
    Func<HostCommandContext, CancellationToken, Task<int>> Run
);
