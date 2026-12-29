// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;

namespace Headless.Modules.SourceGenerator.Messaging;

/// <summary>Everything the emitter needs about one consumer class, captured as values.</summary>
/// <param name="TypeName">
/// The fully qualified (<c>global::</c>) class name, so generated code cannot be captured by the namespace it is emitted
/// into.
/// </param>
/// <param name="DisplayName">The namespace-qualified class name, used to name the class's dispatcher.</param>
/// <param name="Identity">The identity from the attribute.</param>
/// <param name="EveryInstance">Whether the Bus consumer sees every message in every process; always false on the Queue lane.</param>
/// <param name="MessageTypeNames">
/// The fully qualified <c>T</c> of every <c>IConsume&lt;T&gt;</c> the class implements, in ordinal order.
/// </param>
/// <param name="BatchMessageTypeNames">
/// The fully qualified <c>T</c> of every <c>IConsumeBatch&lt;T&gt;</c> the class implements, in ordinal order. Never shares
/// a class with <paramref name="MessageTypeNames"/>: a class that implements both fails the build.
/// </param>
/// <param name="Responders">
/// Every <c>IRespond&lt;TRequest, TResponse&gt;</c> the class implements, in ordinal order of the request. Always empty on the
/// Bus lane, where a responder fails the build.
/// </param>
/// <param name="Disposal">How the dispatcher releases the instance it constructs.</param>
/// <param name="HasLifecycle">Whether the class implements <c>IConsumerLifecycle</c>, whose hooks run around each delivery.</param>
/// <param name="HasSubscriptionHook">
/// Whether the every-instance class implements <c>IOnSubscriptionEstablished</c>, so the module hands messaging a
/// generated call of it. Always false for any other consumer, where the hook never runs.
/// </param>
/// <param name="FailurePolicyTypeName">
/// The fully qualified (<c>global::</c>) name of the declared failure policy, which the module constructs through a
/// generated factory; null when the consumer declares none and the host default applies.
/// </param>
/// <param name="HasSingleActivationConstructor">
/// Whether the class has one public constructor, or one marked <c>[ActivatorUtilitiesConstructor]</c>. Only then does a
/// factory cached from <c>ActivatorUtilities.CreateFactory</c> pick the constructor <c>ActivatorUtilities.CreateInstance</c>
/// would; with several candidates <c>CreateFactory</c> throws, while <c>CreateInstance</c> picks the longest one it can
/// resolve for each call.
/// </param>
internal sealed record ConsumerModel(
    string TypeName,
    string DisplayName,
    ConsumerLane Lane,
    string Identity,
    bool EveryInstance,
    EquatableArray<string> MessageTypeNames,
    EquatableArray<string> BatchMessageTypeNames,
    EquatableArray<ResponderModel> Responders,
    HandlerDisposal Disposal,
    bool HasLifecycle,
    bool HasSubscriptionHook,
    string? FailurePolicyTypeName,
    bool HasSingleActivationConstructor
)
{
    /// <summary>
    /// Whether the dispatch that Messaging shares between classes runs this one. It makes the class from its one
    /// constructor and calls <c>ConsumeAsync</c>, and nothing else.
    /// </summary>
    public bool SharesDispatch =>
        MessageTypeNames.Count == 1
        && BatchMessageTypeNames.Count == 0
        && Responders.Count == 0
        && Disposal is HandlerDisposal.None
        && HasSingleActivationConstructor
        && !HasLifecycle
        && !HasSubscriptionHook;
}

/// <summary>The lane a consumer attribute names.</summary>
internal enum ConsumerLane
{
    Bus,
    Queue,
}

/// <summary>One request a consumer class answers, and the one response type it answers with.</summary>
/// <param name="RequestTypeName">The fully qualified <c>TRequest</c>.</param>
/// <param name="ResponseTypeName">The fully qualified <c>TResponse</c>.</param>
internal sealed record ResponderModel(string RequestTypeName, string ResponseTypeName);

/// <summary>
/// The transform output for one consumer attribute application: the emission model plus what only validation needs,
/// kept apart so a location change alone never invalidates emitted source.
/// </summary>
/// <param name="Consumer">
/// The emission model, or <see langword="null"/> when an error already fails the build and no dispatcher could compile.
/// </param>
/// <param name="TypeName">The fully qualified class name, kept to detect a class that carries both lane attributes.</param>
/// <param name="Identity">The declared identity, kept for duplicate detection even when <paramref name="Consumer"/> is null.</param>
/// <param name="MessageTypeNames">
/// The consumed, the batch-consumed, and the answered message types, kept to detect a second Queue consumer for one message:
/// a batch consumer is its message's Queue consumer, and a responder is its request's.
/// </param>
internal sealed record ConsumerResult(
    ConsumerModel? Consumer,
    ConsumerLane Lane,
    string TypeName,
    string? Identity,
    EquatableArray<string> MessageTypeNames,
    LocationInfo? AttributeLocation,
    EquatableArray<DiagnosticInfo> Diagnostics
);
