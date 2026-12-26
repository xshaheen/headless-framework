// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Modules.SourceGenerator.Messaging;

/// <summary>The metadata names and the fact kinds of the messaging section.</summary>
internal static class SourceGeneratorConstants
{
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
}
