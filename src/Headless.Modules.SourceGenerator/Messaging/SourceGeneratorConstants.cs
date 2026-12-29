// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Modules.SourceGenerator.Messaging;

/// <summary>The metadata names and the fact kinds of the messaging section.</summary>
internal static class SourceGeneratorConstants
{
    /// <summary>The package that registers the topics and runs the consumers.</summary>
    public const string Package = "Headless.Messaging";

    public const string BusConsumerAttributeMetadataName = "Headless.Messaging.BusConsumerAttribute";
    public const string QueueConsumerAttributeMetadataName = "Headless.Messaging.QueueConsumerAttribute";
    public const string ConsumeInterfaceMetadataName = "Headless.Messaging.IConsume`1";
    public const string ConsumeBatchInterfaceMetadataName = "Headless.Messaging.IConsumeBatch`1";
    public const string RespondInterfaceMetadataName = "Headless.Messaging.IRespond`2";
    public const string RespondInterfaceTypeName = "global::Headless.Messaging.IRespond";
    public const string SubscriptionHookMetadataName = "Headless.Messaging.IOnSubscriptionEstablished";
    public const string ConsumerLifecycleMetadataName = "Headless.Messaging.IConsumerLifecycle";
    public const string RequestClientMetadataName = "Headless.Messaging.IRequestClient";
    public const string RequestMethodName = "RequestAsync";
    public const string GetReplyMethodName = "GetReplyAsync";

    public const string ActivatorUtilitiesConstructorAttributeMetadataName =
        "Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructorAttribute";

    /// <summary>A <c>[BusConsumer]</c> class and one message it consumes.</summary>
    public const string BusConsumerFactKind = "bus-consumer";

    /// <summary>A <c>[QueueConsumer]</c> class and one message it consumes.</summary>
    public const string QueueConsumerFactKind = "queue-consumer";

    /// <summary>A <c>[QueueConsumer]</c> class and one request it answers.</summary>
    public const string ResponderFactKind = "responder";

    /// <summary>Every kind that consumes a message.</summary>
    public static readonly string[] ConsumerFactKinds = [BusConsumerFactKind, QueueConsumerFactKind, ResponderFactKind];

    /// <summary>A <c>CommittedTopic&lt;T&gt;</c> field: its class, its name, its message type, and the message name.</summary>
    public const string CommittedTopicFactKind = "committed-topic";

    /// <summary>A <c>SignalTopic&lt;T&gt;</c> field, stated like a <see cref="CommittedTopicFactKind"/>.</summary>
    public const string SignalTopicFactKind = "signal-topic";

    /// <summary>Both kinds of topic.</summary>
    public static readonly string[] TopicFactKinds = [CommittedTopicFactKind, SignalTopicFactKind];
}
