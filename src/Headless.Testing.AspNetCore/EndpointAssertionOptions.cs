// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Checks;

namespace Headless.Testing.AspNetCore;

/// <summary>Turns on the optional checks of <see cref="EndpointAssertions.ShouldBeValid"/>.</summary>
public sealed class EndpointAssertionOptions
{
    internal EndpointAssertionOptions() { }

    internal HashSet<Assembly> ValidatedAssemblies { get; } = [];

    internal HashSet<Type> AllowedTypes { get; } = [];

    internal HashSet<Assembly> WalkedAssemblies { get; } = [];

    internal HashSet<(string Endpoint, string Code)> AllowedUndeclared { get; } = [];

    internal HashSet<(string Endpoint, string Code)> AllowedUnreachable { get; } = [];

    internal HashSet<string> AllowedUnseen { get; } = [with(StringComparer.Ordinal)];

    /// <summary>
    /// Requires a registered <c>IValidator&lt;T&gt;</c> for each mediator request that <paramref name="assemblies"/>
    /// declare with at least one public property.
    /// </summary>
    /// <param name="assemblies">The assemblies that declare the messages.</param>
    /// <returns>These options.</returns>
    /// <remarks>
    /// Abstract, open generic, private nested, and file-local types are left out. An assembly is named instead of read
    /// from the endpoints, because a request that a handler creates itself appears in no endpoint.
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

    /// <summary>
    /// Compares the error codes each endpoint declares, with <c>ProducesErrorCode(...)</c> or
    /// <c>[ProducesErrorCode]</c>, with the codes its code can create.
    /// </summary>
    /// <param name="assemblies">
    /// The application's assemblies: the ones that map endpoints, handle requests, and create errors.
    /// </param>
    /// <returns>These options.</returns>
    /// <remarks>
    /// <para>
    /// The check reads the compiled code of <paramref name="assemblies"/>. It starts at each endpoint or MVC action,
    /// follows calls, lambdas, interfaces to the implementations the host registers, a sent mediator request to its
    /// handler and the application's behaviors, and a raised domain event to its handlers. It creates the services it
    /// follows once, in a scope of their own.
    /// </para>
    /// <para>
    /// An endpoint must declare a code when the application's own code creates the error, whichever catalog the code
    /// comes from. Codes the framework answers itself (authorization, preconditions, idempotency, rate limits) are never
    /// reported, nor are validation codes and the common codes such as <c>g:not_found</c>, which say no more than the
    /// status. The statuses are not compared.
    /// </para>
    /// <para>
    /// It does not run the code, so an error that a caller replaces still counts. A call it cannot follow fails the
    /// assertion instead of passing in silence.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="assemblies"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="assemblies"/> has a <see langword="null"/> element.</exception>
    public EndpointAssertionOptions RequireErrorCodes(params Assembly[] assemblies)
    {
        Argument.HasNoNulls(assemblies);

        WalkedAssemblies.UnionWith(assemblies);

        return this;
    }

    /// <summary>Accepts a code an endpoint can create but does not declare, because no client ever gets it.</summary>
    /// <param name="endpoint">The endpoint as the failure writes it, such as <c>POST /orders/{id}</c>.</param>
    /// <param name="code">The error code.</param>
    /// <param name="reason">Why the code never reaches a client.</param>
    /// <returns>These options.</returns>
    /// <remarks>An entry that excuses nothing fails the assertion.</remarks>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">An argument is empty or white space.</exception>
    public EndpointAssertionOptions AllowUndeclared(string endpoint, string code, string reason)
    {
        Argument.IsNotNullOrWhiteSpace(endpoint);
        Argument.IsNotNullOrWhiteSpace(code);
        Argument.IsNotNullOrWhiteSpace(reason);

        AllowedUndeclared.Add((endpoint, code));

        return this;
    }

    /// <summary>Accepts a code an endpoint declares although the check finds no code that creates it.</summary>
    /// <param name="endpoint">The endpoint as the failure writes it, such as <c>POST /orders/{id}</c>.</param>
    /// <param name="code">The error code.</param>
    /// <param name="reason">What answers the code, such as a middleware.</param>
    /// <returns>These options.</returns>
    /// <remarks>An entry that excuses nothing fails the assertion.</remarks>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">An argument is empty or white space.</exception>
    public EndpointAssertionOptions AllowUnreachable(string endpoint, string code, string reason)
    {
        Argument.IsNotNullOrWhiteSpace(endpoint);
        Argument.IsNotNullOrWhiteSpace(code);
        Argument.IsNotNullOrWhiteSpace(reason);

        AllowedUnreachable.Add((endpoint, code));

        return this;
    }

    /// <summary>Accepts the calls of one method, or of one endpoint's own lambda, that the check cannot follow.</summary>
    /// <param name="caller">
    /// The method or the endpoint as the failure writes it, such as <c>OrderImport.Run</c> or <c>POST /orders/{id}</c>.
    /// </param>
    /// <param name="reason">Which codes the calls can answer, or why they answer none.</param>
    /// <returns>These options.</returns>
    /// <remarks>
    /// An endpoint that reaches the method may then declare codes the check cannot find. An entry that excuses nothing
    /// fails the assertion.
    /// </remarks>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">An argument is empty or white space.</exception>
    public EndpointAssertionOptions AllowUnseenCalls(string caller, string reason)
    {
        Argument.IsNotNullOrWhiteSpace(caller);
        Argument.IsNotNullOrWhiteSpace(reason);

        AllowedUnseen.Add(caller);

        return this;
    }
}
