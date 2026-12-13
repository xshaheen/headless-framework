// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Hosting;

/// <summary>Registers <see cref="IHostCommand" />s, the verbs of <c>RunHeadlessAsync</c>.</summary>
[PublicAPI]
public static class HeadlessHostCommandServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers <typeparamref name="TCommand" /> as the <c>RunHeadlessAsync</c> verb its
        /// <see cref="IHostCommand.Syntax" /> names. Registering the same type again does nothing, so a feature's setup
        /// may run more than once.
        /// </summary>
        /// <typeparam name="TCommand">The command; resolved from a new scope only when the verb runs.</typeparam>
        /// <returns>The same service collection.</returns>
        /// <exception cref="ArgumentNullException">The service collection is <see langword="null" />.</exception>
        /// <exception cref="InvalidOperationException">
        /// The verb is a built-in one (<c>describe</c>, <c>check</c>, <c>resources</c>, <c>seed</c>, or <c>deploy</c>), or
        /// another command type is already registered under it.
        /// </exception>
        public IServiceCollection AddHostCommand<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TCommand
        >()
            where TCommand : class, IHostCommand
        {
            Argument.IsNotNull(services);

            var verb = TCommand.Syntax.Verb;

            if (HostCommandRunner.FindBuiltIn(verb) is not null)
            {
                throw new InvalidOperationException(
                    $"'{verb}' is a built-in host verb; {typeof(TCommand).FullName} needs another verb."
                );
            }

            var existing = services
                .Where(static d => d.ServiceType == typeof(HostCommandRegistration))
                .Select(static d => d.ImplementationInstance)
                .OfType<HostCommandRegistration>()
                .FirstOrDefault(r => string.Equals(r.Syntax.Verb, verb, StringComparison.Ordinal));

            if (existing is not null)
            {
                return existing.CommandType == typeof(TCommand)
                    ? services
                    : throw new InvalidOperationException(
                        $"The host verb '{verb}' is already registered for {existing.CommandType.FullName}; "
                            + $"{typeof(TCommand).FullName} needs another verb."
                    );
            }

            services.AddSingleton(new HostCommandRegistration(typeof(TCommand), TCommand.Syntax));
            services.TryAddScoped<TCommand>();

            return services;
        }
    }
}

/// <summary>One registered verb: the command type that answers it and its syntax.</summary>
internal sealed record HostCommandRegistration(Type CommandType, HostCommandSyntax Syntax)
{
    public HostCommandEntry ToEntry() =>
        new(
            Syntax,
            (context, cancellationToken) =>
                ((IHostCommand)context.Services.GetRequiredService(CommandType)).RunAsync(context, cancellationToken)
        );
}
