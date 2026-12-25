// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Checks;

namespace Headless.Testing.AspNetCore;

/// <summary>Turns on the optional checks of <see cref="EndpointAssertions.ShouldBeValid"/>.</summary>
[PublicAPI]
public sealed class EndpointAssertionOptions
{
    internal EndpointAssertionOptions() { }

    internal HashSet<Assembly> ValidatedAssemblies { get; } = [];

    internal HashSet<Type> AllowedTypes { get; } = [];

    /// <summary>
    /// Requires a registered <c>IValidator&lt;T&gt;</c> for each Mediator request, command, and query that
    /// <paramref name="assemblies"/> declare with at least one public property.
    /// </summary>
    /// <param name="assemblies">The assemblies that declare the messages.</param>
    /// <returns>These options.</returns>
    /// <remarks>
    /// Notifications, stream messages, and abstract, open generic, private nested, or file-local types are left out. An assembly is named instead of
    /// read from the endpoints, because a request that a handler creates itself appears in no endpoint.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="assemblies"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="assemblies"/> has a <see langword="null"/> element.</exception>
    public EndpointAssertionOptions RequireValidators(params Assembly[] assemblies)
    {
        Argument.HasNoNulls(assemblies);

        ValidatedAssemblies.UnionWith(assemblies);

        return this;
    }

    /// <summary>Accepts messages without a validator, because any value of their properties is valid.</summary>
    /// <param name="messageTypes">The message types.</param>
    /// <returns>These options.</returns>
    /// <remarks>
    /// A type that no longer needs its entry fails the assertion: one that has a validator now, has no properties, or is
    /// no message of an assembly passed to <see cref="RequireValidators"/>.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="messageTypes"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="messageTypes"/> has a <see langword="null"/> element.</exception>
    public EndpointAssertionOptions AllowWithoutValidator(params Type[] messageTypes)
    {
        Argument.HasNoNulls(messageTypes);

        AllowedTypes.UnionWith(messageTypes);

        return this;
    }
}
