// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Messaging;

/// <summary>
/// Collects one module's Messaging registrations for <c>services.ConfigureMessaging(...)</c>. Every registration is
/// recorded as an immutable descriptor in the service collection and applied when messaging starts, so a module can
/// contribute before or after the host calls <c>AddHeadlessMessaging</c>.
/// </summary>
/// <remarks>
/// A contribution never configures the Messaging runtime itself: transports, storage, and host options stay with the
/// single <c>AddHeadlessMessaging</c> call. In a host that never calls it, contributions stay inert.
/// </remarks>
[PublicAPI]
public sealed class MessagingContributionBuilder
{
    private readonly List<MessageContractBuilder> _contracts = [];

    internal MessagingContributionBuilder(IServiceCollection services)
    {
        Services = services;
    }

    /// <summary>The service collection this contribution records into, for Core's consumer tuning.</summary>
    internal IServiceCollection Services { get; }

    /// <summary>
    /// Declares the contract of one message type: the logical name publishing and consuming resolve the type to, the
    /// lanes it allows, and its schema version. Chain <see cref="IMessageContractBuilder{TMessage}.CorrelateBy"/>,
    /// <see cref="IMessageContractBuilder{TMessage}.OnBus"/>, and <see cref="IMessageContractBuilder{TMessage}.OnQueue"/>
    /// for the remaining settings.
    /// </summary>
    /// <remarks>
    /// The message type needs no attribute and no reference to Headless, so a contracts package stays framework-free.
    /// Several modules may declare the same contract: identical declarations merge, and declarations that differ in name,
    /// allowed lanes, version, correlation selector, or lane settings fail naming both when messaging builds the host's
    /// consumer registry. The declaration is recorded when the <c>ConfigureMessaging</c> callback returns, so configure
    /// it inside that callback.
    /// </remarks>
    /// <typeparam name="TMessage">The message type.</typeparam>
    /// <param name="name">The stable logical message name, for example <c>orders.placed</c>.</param>
    /// <param name="lanes">
    /// The lane or lanes the contract allows: <see cref="MessageLanes.Bus"/>, <see cref="MessageLanes.Queue"/>, or
    /// <see cref="MessageLanes.Both"/>.
    /// </param>
    /// <param name="version">The contract schema version, compared ordinally.</param>
    /// <returns>A builder for the contract's remaining settings.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> or <paramref name="version"/> is not valid.</exception>
    /// <exception cref="InvalidEnumArgumentException">
    /// <paramref name="lanes"/> is not a defined <see cref="MessageLanes"/> value, including
    /// <see langword="default"/>(<see cref="MessageLanes"/>).
    /// </exception>
    public IMessageContractBuilder<TMessage> Message<TMessage>(
        string name,
        MessageLanes lanes,
        string version = MessageOptions.InitialContractVersion
    )
        where TMessage : class
    {
        var contract = new MessageContractBuilder<TMessage>(name, lanes, version);
        _contracts.Add(contract);
        return contract;
    }

    /// <summary>
    /// Declares a contract for a first-party optional announcement whose route is skipped on startup, topology, and
    /// host-manifest output when the host's default transport does not carry its lane.
    /// </summary>
    /// <remarks>
    /// Merging with an identical explicit <see cref="Message{TMessage}"/> declaration or a host-local
    /// <see cref="RestrictTo{TMessage}"/> upgrades the folded contract to required, so explicit user contracts never
    /// lose startup validation.
    /// </remarks>
    internal IMessageContractBuilder<TMessage> OptionalMessage<TMessage>(
        string name,
        MessageLanes lanes,
        string version = MessageOptions.InitialContractVersion
    )
        where TMessage : class
    {
        var contract = new MessageContractBuilder<TMessage>(name, lanes, version, isOptional: true);
        _contracts.Add(contract);
        return contract;
    }

    /// <summary>
    /// Restricts a declared message contract to a single <see cref="MessageLane"/> on this host.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The message type must also be explicitly declared with <see cref="Message{TMessage}"/> in this host, in either
    /// order and from any <c>ConfigureMessaging</c> call. A restriction with no matching
    /// <see cref="Message{TMessage}"/> declaration — including a type named only by conventions or
    /// <c>WithMessageNameMapping&lt;T&gt;</c> — fails when the host builds its consumer registry.
    /// </para>
    /// <para>
    /// <see cref="RestrictTo{TMessage}"/> can narrow a <see cref="MessageLanes.Both"/> contract to one lane or repeat
    /// an already declared single lane; it can never widen or switch a single-lane contract to the other lane.
    /// Duplicate identical restrictions merge; conflicting restrictions for the same message type fail. Only the
    /// selected lane's route and settings become active on this host, while the full contract still participates in
    /// duplicate contract equality checks.
    /// </para>
    /// </remarks>
    /// <typeparam name="TMessage">The declared message type to restrict.</typeparam>
    /// <param name="lane">The single lane the message may use on this host.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="InvalidEnumArgumentException">
    /// <paramref name="lane"/> is not a defined <see cref="MessageLane"/>.
    /// </exception>
    public MessagingContributionBuilder RestrictTo<TMessage>(MessageLane lane)
        where TMessage : class
    {
        Services.AddSingleton<MessageDeclaration>(new MessageLaneRestrictionDeclaration(typeof(TMessage), lane));
        return this;
    }

    /// <summary>
    /// Contributes only the consumers of one generated module, and leaves a host without <c>AddHeadlessMessaging</c>
    /// running without them. An application calls <c>services.AddModule&lt;Billing.AppModule&gt;()</c> instead, which
    /// registers everything the project declares and refuses to start such a host.
    /// </summary>
    /// <remarks>
    /// For a library whose consumers are optional. Contributing a module more than once, by any of these calls, is harmless:
    /// the host registers it once. The consumers register when messaging starts, so the call may come before or after
    /// <c>AddHeadlessMessaging</c>.
    /// </remarks>
    /// <typeparam name="TModule">The generated <see cref="IMessagingModule"/> of the assembly.</typeparam>
    /// <returns>This builder, for chaining.</returns>
    public MessagingContributionBuilder AddModule<TModule>()
        where TModule : IMessagingModule
    {
        Services.AddMessagingModuleContribution<TModule>();
        return this;
    }

    /// <summary>
    /// Records every contract this contribution declared, in declaration order. Messaging merges and checks them
    /// against every other declaration when the host's consumer registry freezes.
    /// </summary>
    internal void Complete()
    {
        foreach (var contract in _contracts)
        {
            Services.AddSingleton<MessageDeclaration>(contract.Complete());
        }

        _contracts.Clear();
    }
}
