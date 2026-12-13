// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Hosting;

/// <summary>Runs an <see cref="IHostCommand" /> without a host, the way <c>RunHeadlessAsync</c> runs a verb.</summary>
[PublicAPI]
public static class HeadlessHostCommandServiceProviderExtensions
{
    extension(IServiceProvider services)
    {
        /// <summary>
        /// Runs <typeparamref name="TCommand" /> as <c>RunHeadlessAsync</c> runs a verb, without a host: parses
        /// <paramref name="args" />, answers a usage error or <c>--help</c>, runs the startup validation, then the command
        /// from a new scope. Use it to test a command.
        /// </summary>
        /// <typeparam name="TCommand">The command; resolved from the scope, or created there when it is not registered.</typeparam>
        /// <param name="args">The arguments after the verb.</param>
        /// <param name="output">Receives the command's result.</param>
        /// <param name="error">Receives diagnostics and usage errors.</param>
        /// <param name="cancellationToken">Abandons the command.</param>
        /// <returns>The exit code, one of <see cref="HostCommandExitCodes" />.</returns>
        /// <exception cref="ArgumentNullException">An argument is <see langword="null" />.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> was cancelled.</exception>
        public Task<int> RunHostCommandAsync<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TCommand
        >(
            IReadOnlyList<string> args,
            TextWriter output,
            TextWriter error,
            CancellationToken cancellationToken = default
        )
            where TCommand : class, IHostCommand
        {
            Argument.IsNotNull(services);
            Argument.IsNotNull(args);
            Argument.IsNotNull(output);
            Argument.IsNotNull(error);

            return HostCommandRunner.RunAsync(
                new HostCommandEntry(
                    TCommand.Syntax,
                    static (context, token) =>
                        ActivatorUtilities
                            .GetServiceOrCreateInstance<TCommand>(context.Services)
                            .RunAsync(context, token)
                ),
                args,
                services,
                output,
                error,
                cancellationToken
            );
        }
    }
}
