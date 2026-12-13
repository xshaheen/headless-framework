// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Hosting;

/// <summary>Registers <see cref="IHostCommand" />s, the verbs a package adds to <c>RunHeadlessAsync</c>.</summary>
[PublicAPI]
public static class HeadlessHostCommandServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers <typeparamref name="TCommand" /> as the <c>RunHeadlessAsync</c> verb <paramref name="name" />.
        /// Registering the same type under the same name again does nothing, so a feature's setup may run more than once.
        /// </summary>
        /// <typeparam name="TCommand">The command; resolved from a new scope only when the verb runs.</typeparam>
        /// <param name="name">
        /// The first process argument that selects the command, matched case-sensitively like the built-in verbs.
        /// </param>
        /// <returns>The same service collection.</returns>
        /// <exception cref="ArgumentNullException">The service collection or <paramref name="name" /> is <see langword="null" />.</exception>
        /// <exception cref="ArgumentException">
        /// <paramref name="name" /> is empty, holds white space, starts with <c>-</c>, or is a built-in verb
        /// (<c>describe</c>, <c>check</c>, <c>resources</c>, <c>seed</c>, or <c>deploy</c>).
        /// </exception>
        /// <exception cref="InvalidOperationException">Another command type is already registered under <paramref name="name" />.</exception>
        public IServiceCollection AddHostCommand<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TCommand
        >(string name)
            where TCommand : class, IHostCommand
        {
            Argument.IsNotNull(services);
            HostCommandRegistration.ValidateName(name);

            var existing = services
                .Where(static d => d.ServiceType == typeof(HostCommandRegistration))
                .Select(static d => d.ImplementationInstance)
                .OfType<HostCommandRegistration>()
                .FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.Ordinal));

            if (existing is not null)
            {
                return existing.CommandType == typeof(TCommand)
                    ? services
                    : throw new InvalidOperationException(
                        $"The host verb '{name}' is already registered for {existing.CommandType.FullName}; "
                            + $"{typeof(TCommand).FullName} needs another name."
                    );
            }

            services.AddSingleton(new HostCommandRegistration(name, typeof(TCommand)));
            services.TryAddScoped<TCommand>();

            return services;
        }
    }
}

/// <summary>One registered verb: its name and the command type that answers it.</summary>
internal sealed record HostCommandRegistration(string Name, Type CommandType)
{
    // The verbs RunHeadlessAsync answers itself; a registered command with one of these names could never run.
    private static readonly string[] _BuiltInVerbs =
    [
        Microsoft.Extensions.Hosting.HeadlessHostRunExtensions.DescribeCommand,
        Microsoft.Extensions.Hosting.HeadlessHostRunExtensions.CheckCommand,
        ResourcesCommand.Name,
        SeedCommand.Name,
        Microsoft.Extensions.Hosting.HeadlessHostRunExtensions.DeployCommand,
    ];

    public static void ValidateName(string name)
    {
        Argument.IsNotNullOrWhiteSpace(name);

        if (name.Any(char.IsWhiteSpace) || name.StartsWith('-'))
        {
            throw new ArgumentException(
                $"The host verb '{name}' must be one argument that does not start with '-'.",
                nameof(name)
            );
        }

        if (_BuiltInVerbs.Contains(name, StringComparer.Ordinal))
        {
            throw new ArgumentException($"'{name}' is a built-in host verb.", nameof(name));
        }
    }
}
