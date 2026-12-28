// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Modules.SourceGenerator.Messaging;

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>What the checks of topics read in a fact.</summary>
internal static class MessageFacts
{
    /// <summary>The message a consumer handles, which for a responder is its request.</summary>
    public static HostType? ConsumedBy(HostFact consumer) =>
        // A responder states the closed interface.
        consumer.Kind is SourceGeneratorConstants.ResponderFactKind
            ? consumer.RelatedArgument
            : consumer.Related;

    /// <summary>Whether a project names its messages in a way that only the running application knows.</summary>
    public static bool IsAnyMessage(HostType message) =>
        string.Equals(message.Name, "Headless.Messaging.Topic<>", StringComparison.Ordinal);
}
