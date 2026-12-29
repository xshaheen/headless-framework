// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;

namespace Headless.Modules.SourceGenerator.Messaging;

/// <summary>The complete input of the emitter for one assembly. Contains no locations or diagnostics.</summary>
internal sealed record MessagingRegistrationModel(
    string AssemblyName,
    EquatableArray<ConsumerRegistrationModel> Consumers
)
{
    /// <summary>
    /// How generated code names each topic field the project declares. A consumer subscribes to the name its message's topic
    /// states, and an entity event is published under it.
    /// </summary>
    public EquatableArray<string> Topics { get; init; } = EquatableArray<string>.Empty;
}

/// <summary>
/// One consumer class as the emitter writes it: its model plus the member names chosen for the assembly. The factory,
/// the dispatchers, and the subscription hook share one suffix, so each class's members stay distinct.
/// </summary>
internal sealed record ConsumerRegistrationModel(ConsumerModel Consumer, string MemberSuffix)
{
    /// <summary>Builds the class for one call, preferring the container's registration.</summary>
    public string FactoryName => "Create_" + MemberSuffix;

    /// <summary>The cached constructor call of a class with one activation constructor.</summary>
    public string ActivatorName => "Activator_" + MemberSuffix;

    /// <summary>Runs one delivery.</summary>
    public string DispatcherName => "Dispatch_" + MemberSuffix;

    /// <summary>Runs one batch.</summary>
    public string BatchDispatcherName => "DispatchBatch_" + MemberSuffix;

    /// <summary>Runs the class's <c>IOnSubscriptionEstablished</c> hook.</summary>
    public string SubscriptionHookName => "OnSubscriptionEstablished_" + MemberSuffix;
}

/// <summary>
/// The combined outcome for one assembly. <see cref="Model"/> is <see langword="null"/> when the project declares no
/// consumer.
/// </summary>
internal sealed record MessagingGenerationResult(
    MessagingRegistrationModel? Model,
    EquatableArray<DiagnosticInfo> Diagnostics
)
{
    public static MessagingGenerationResult Empty { get; } = new(Model: null, EquatableArray<DiagnosticInfo>.Empty);
}
