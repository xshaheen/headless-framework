// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Messaging.AzureServiceBus;

/// <summary>
/// Fluent builder for a custom Azure Service Bus producer descriptor, used with
/// <see cref="AzureServiceBusMessagingOptions.ConfigureCustomProducer{T}"/>.
/// </summary>
/// <typeparam name="T">The message type this producer will publish.</typeparam>
public sealed class ServiceBusProducerDescriptorBuilder<T>
{
    private string? TopicPath { get; set; }
    private bool CreateSubscription { get; set; }
    private bool EnableSessions { get; set; }

    /// <summary>
    /// Sets the Service Bus topic path that messages of type <typeparamref name="T"/> are published to.
    /// </summary>
    /// <param name="topicPath">The topic path relative to the Service Bus namespace.</param>
    /// <returns>The same builder for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="topicPath"/> is null, empty, or whitespace.</exception>
    public ServiceBusProducerDescriptorBuilder<T> UseTopic(string topicPath)
    {
        TopicPath = Argument.IsNotNullOrWhiteSpace(topicPath);
        return this;
    }

    /// <summary>
    /// Makes <c>resources provision</c> also create, on this topic, a subscription for each competing Bus consumer
    /// identity of the host.
    /// </summary>
    /// <returns>The same builder for chaining.</returns>
    public ServiceBusProducerDescriptorBuilder<T> WithSubscription()
    {
        CreateSubscription = true;
        return this;
    }

    /// <summary>
    /// Enables session-aware processing for this producer's topic. Every message published to
    /// this topic must include a <see cref="AzureServiceBusMessagingHeaders.SessionId"/> header.
    /// </summary>
    /// <returns>The same builder for chaining.</returns>
    public ServiceBusProducerDescriptorBuilder<T> WithSessions()
    {
        EnableSessions = true;
        return this;
    }

    /// <summary>Builds the configured <see cref="ServiceBusProducerDescriptor{T}"/>.</summary>
    /// <exception cref="InvalidOperationException"><see cref="UseTopic"/> was not called.</exception>
    public ServiceBusProducerDescriptor<T> Build()
    {
        if (string.IsNullOrWhiteSpace(TopicPath))
        {
            throw new InvalidOperationException(
                "A custom Azure Service Bus producer requires a topic path. Call UseTopic(...) before building."
            );
        }

        return new ServiceBusProducerDescriptor<T>(TopicPath, CreateSubscription, EnableSessions);
    }
}
