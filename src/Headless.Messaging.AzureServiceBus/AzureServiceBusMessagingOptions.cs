// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure.Core;
using Azure.Messaging.ServiceBus;
using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Messaging.AzureServiceBus;

/// <summary>
/// Configuration options for the Azure Service Bus messaging transport.
/// </summary>
/// <remarks>
/// Authentication is an either/or contract: supply either a <see cref="ConnectionString"/> or both a
/// <see cref="Namespace"/> and a <see cref="TokenCredential"/>. Both are nullable because neither is
/// universally required, and the validator enforces that exactly one authentication mode is configured.
/// Mixing both authentication modes is not supported.
/// </remarks>
[ConfigurationSchema(
    SectionPath,
    ExclusionPaths = [nameof(ClientOptions), nameof(TokenCredential), nameof(CustomHeadersBuilder), nameof(SqlFilters)]
)]
public sealed class AzureServiceBusMessagingOptions
{
    /// <summary>
    /// The canonical configuration section path for Azure Service Bus messaging options
    /// (<c>Headless:Messaging:AzureServiceBus</c>).
    /// </summary>
    public const string SectionPath = "Headless:Messaging:AzureServiceBus";

    /// <summary>The default topic path used for messaging (<c>"messaging"</c>).</summary>
    public const string DefaultTopicPath = "messaging";

    /// <summary>
    /// The Service Bus namespace connection string. Must target the namespace, not a specific
    /// entity. Leave <see langword="null"/> when using <see cref="TokenCredential"/> with
    /// <see cref="Namespace"/> instead. Defaults to <see langword="null"/>.
    /// </summary>
    public string? ConnectionString { get; set; }

    /// <summary>
    /// The connection string the administration client uses to verify, provision, purge, and delete the topology,
    /// when it differs from the one publishers and consumers use. Defaults to <see langword="null"/>, which makes the
    /// administration client use <see cref="ConnectionString"/>, or <see cref="Namespace"/> with
    /// <see cref="TokenCredential"/>.
    /// </summary>
    /// <remarks>
    /// Set it for the Azure Service Bus emulator, which serves AMQP on one port (5672) and its management API on another
    /// (5300): <see cref="ConnectionString"/> names the AMQP port, and this one names the management port. When set, it
    /// takes precedence over <see cref="TokenCredential"/> for administration calls only; publishers and consumers keep
    /// their own authentication.
    /// </remarks>
    public string? AdministrationConnectionString { get; set; }

    /// <summary>
    /// The fully-qualified Service Bus namespace hostname
    /// (for example <c>"mybus.servicebus.windows.net"</c>). Required when authenticating via
    /// <see cref="TokenCredential"/>; mutually exclusive with <see cref="ConnectionString"/> (setting both fails
    /// validation). Defaults to <see langword="null"/>.
    /// </summary>
    public string? Namespace { get; set; }

    /// <summary>
    /// Whether Service Bus sessions are enabled. If enabled, all messages must contain a
    /// <see cref="AzureServiceBusMessagingHeaders.SessionId" /> header. Defaults to false.
    /// </summary>
    public bool EnableSessions { get; set; }

    /// <summary>
    /// The name of the topic relative to the service namespace base address.
    /// </summary>
    public string TopicPath { get; set; } = DefaultTopicPath;

    /// <summary>
    /// The <see cref="TimeSpan" /> idle interval after which the subscription is automatically deleted.
    /// </summary>
    /// <remarks>The minimum duration is 5 minutes. Default value is <see cref="TimeSpan.MaxValue" />.</remarks>
    public TimeSpan SubscriptionAutoDeleteOnIdle { get; set; } = TimeSpan.MaxValue;

    /// <summary>
    /// Duration of a peek lock receive. i.e., the amount of time that the message is locked by a given receiver so that
    /// no other receiver receives the same message.
    /// </summary>
    /// <remarks>Max value is 5 minutes. Default value is 60 seconds.</remarks>
    public TimeSpan SubscriptionMessageLockDuration { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The default time to live value for the messages. This is the duration after which the message expires.
    /// </summary>
    /// <remarks>
    /// This is the default value used when <see cref="ServiceBusMessage.TimeToLive"/> is not set on a
    ///  message itself. Messages older than their TimeToLive value will expire and no longer be retained in the message store.
    ///  Subscribers will be unable to receive expired messages.
    /// Default value is <see cref="TimeSpan.MaxValue"/>.
    /// </remarks>
    public TimeSpan SubscriptionDefaultMessageTimeToLive { get; set; } = TimeSpan.MaxValue;

    /// <summary>
    /// The maximum delivery count of a message before it is dead-lettered.
    /// </summary>
    /// <remarks>
    /// The delivery count is increased when a message is received in <see cref="ServiceBusReceiveMode.PeekLock"/> mode
    /// and didn't complete the message before the message lock expired.
    /// Default value is 10. Minimum value is 1.
    /// </remarks>
    public int SubscriptionMaxDeliveryCount { get; set; } = 10;

    /// <summary>
    /// Adds additional correlation properties to all correlation filters.
    /// https://learn.microsoft.com/en-us/azure/service-bus-messaging/topic-filters#correlation-filters
    /// </summary>
    public IDictionary<string, string> DefaultCorrelationHeaders { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// The number of messages each processor eagerly fetches ahead of its handlers. Defaults to 0 (no prefetch).
    /// </summary>
    /// <remarks>
    /// Prefetched messages are locked from the moment they arrive, and the processor does not renew their locks until
    /// they reach a handler, so a prefetch far above the consumer's <c>Concurrency</c> lets locks expire while messages
    /// wait, which redelivers them and counts against <see cref="SubscriptionMaxDeliveryCount"/>. Keep it near the
    /// consumer's concurrency. How many handlers run at once is the consumer's <c>Concurrency</c>, not a transport option.
    /// </remarks>
    public int PrefetchCount { get; set; }

    /// <summary>
    /// The maximum amount of time to wait for a message to be received for the
    ///  currently active session. After this time has elapsed, the processor will close the session
    ///  and attempt to process another session.
    /// </summary>
    /// <remarks>
    /// Not applicable when <see cref="EnableSessions"/> is false. A session processor holds as many sessions as the
    /// consumer's <c>Concurrency</c>, so with few slots a long idle timeout keeps other sessions waiting behind a quiet
    /// one. <see langword="null"/> keeps the SDK default, the client's try timeout.
    /// </remarks>
    public TimeSpan? SessionIdleTimeout { get; set; }

    /// <summary>
    /// The maximum duration within which the lock will be renewed automatically.
    /// </summary>
    /// <remarks>
    /// This value should be greater than the longest message lock duration; for example, the LockDuration Property.
    /// To specify an infinite duration, use <see cref="Timeout.InfiniteTimeSpan"/>.
    /// The default value is 5 minutes.
    /// </remarks>
    public TimeSpan MaxAutoLockRenewalDuration { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Configures the <see cref="ServiceBusClientOptions"/> of the shared <see cref="ServiceBusClient"/>, such as
    /// <see cref="ServiceBusClientOptions.RetryOptions"/>, <see cref="ServiceBusClientOptions.TransportType"/>
    /// (<see cref="ServiceBusTransportType.AmqpWebSockets"/> where port 5671 is blocked),
    /// <see cref="ServiceBusClientOptions.WebProxy"/>, or <see cref="ServiceBusClientOptions.Identifier"/>.
    /// Defaults to <see langword="null"/>, which keeps the SDK defaults.
    /// </summary>
    /// <remarks>
    /// Runs once, when the first publisher or consumer creates the client, and applies to every publisher and consumer
    /// of the namespace, because they share that one client.
    /// </remarks>
    public Action<ServiceBusClientOptions>? ClientOptions { get; set; }

    /// <summary>
    /// Represents the Azure Active Directory token provider for Azure Managed Service Identity integration.
    /// Requires <see cref="Namespace"/> and is mutually exclusive with <see cref="ConnectionString"/>.
    /// </summary>
    public TokenCredential? TokenCredential { get; set; }

    /// <summary>
    /// Optional callback that writes headers for an inbound message from the native <see cref="ServiceBusReceivedMessage" />,
    /// for example to translate a foreign producer's properties into framework message headers.
    /// </summary>
    /// <remarks>
    /// A header the callback returns overwrites the application property of the same name, so the callback can correct a
    /// value the producer sent. It cannot set <c>headless-transport-address</c>, which the consumer stamps afterwards. An
    /// exception from the callback is a retryable failure, such as a lookup service the callback depends on being briefly
    /// down: the consumer abandons the message without running a handler, so Service Bus delivers it again, and once the
    /// entity's max delivery count is spent Service Bus dead-letters it. A message whose envelope is malformed after the
    /// callback ran is dead-lettered at once, with the reason <c>MalformedEnvelope</c>.
    /// </remarks>
    public Func<
        ServiceBusReceivedMessage,
        IServiceProvider,
        List<KeyValuePair<string, string>>
    >? CustomHeadersBuilder { get; set; }

    /// <summary>
    /// Custom SQL Filters for topic subscription , more about SQL Filters and its rules
    /// Key: Rule Name , Value: SQL Expression
    /// https://learn.microsoft.com/en-us/azure/service-bus-messaging/service-bus-messaging-sql-filter
    /// </summary>
    public List<KeyValuePair<string, string>> SqlFilters { get; } = [];

    internal ICollection<IServiceBusProducerDescriptor> CustomProducers { get; set; } = [];

    /// <summary>
    /// The host isolation prefix (<c>Headless:Prefix</c>) every topic and Queue-lane queue starts with, or empty for
    /// none. Set after every configuration step, never by the application.
    /// </summary>
    internal string HostPrefix { get; private set; } = "";

    /// <summary>
    /// Moves <see cref="TopicPath"/> and every custom producer's topic under <paramref name="hostPrefix"/>, so every
    /// reader of the options sees the topic this host uses.
    /// </summary>
    /// <exception cref="InvalidOperationException">A prefixed topic path is longer than Service Bus allows.</exception>
    internal void ApplyHostPrefix(string hostPrefix)
    {
        HostPrefix = hostPrefix;
        if (!string.IsNullOrWhiteSpace(TopicPath))
        {
            TopicPath = AzureServiceBusPhysicalAddress.Topic(hostPrefix, TopicPath);
        }

        CustomProducers =
        [
            .. CustomProducers.Select(producer =>
                string.IsNullOrWhiteSpace(producer.TopicPath)
                    ? producer
                    : new PrefixedProducerDescriptor(
                        producer,
                        AzureServiceBusPhysicalAddress.Topic(hostPrefix, producer.TopicPath)
                    )
            ),
        ];
    }

    private sealed class PrefixedProducerDescriptor(IServiceBusProducerDescriptor inner, string topicPath)
        : IServiceBusProducerDescriptor
    {
        public string TopicPath { get; } = topicPath;

        public string MessageTypeName => inner.MessageTypeName;

        public bool CreateSubscription => inner.CreateSubscription;

        public bool EnableSessions => inner.EnableSessions;
    }

    /// <summary>
    /// Registers a custom producer for message type <typeparamref name="T"/>, directing its
    /// messages to a topic path different from the shared <see cref="TopicPath"/>. Use this when
    /// a message type must target a dedicated topic or integrate with an existing Service Bus topology.
    /// </summary>
    /// <typeparam name="T">The message type produced by the custom producer.</typeparam>
    /// <param name="configuration">A delegate that configures the producer descriptor.</param>
    /// <returns>The current options instance for chaining.</returns>
    public AzureServiceBusMessagingOptions ConfigureCustomProducer<T>(
        Action<ServiceBusProducerDescriptorBuilder<T>> configuration
    )
    {
        var builder = new ServiceBusProducerDescriptorBuilder<T>();
        configuration(builder);
        CustomProducers.Add(builder.Build());

        return this;
    }
}

internal sealed class AzureServiceBusMessagingOptionsValidator : AbstractValidator<AzureServiceBusMessagingOptions>
{
    private static readonly TimeSpan _MinAutoDeleteOnIdle = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan _MaxMessageLockDuration = TimeSpan.FromMinutes(5);

    public AzureServiceBusMessagingOptionsValidator()
    {
        RuleFor(x => x)
            .Must(x =>
            {
                var hasConnectionString = !string.IsNullOrWhiteSpace(x.ConnectionString);
                var hasNamespace = !string.IsNullOrWhiteSpace(x.Namespace);
                var hasTokenCredential = x.TokenCredential is not null;

                return (hasConnectionString && !hasNamespace && !hasTokenCredential)
                    || (!hasConnectionString && hasNamespace && hasTokenCredential);
            })
            .WithMessage(
                "Azure Service Bus requires either a ConnectionString alone, or both Namespace and TokenCredential without ConnectionString."
            );

        // Null falls back to the main authentication; a blank value is a configuration slip, not a request to fall back.
        RuleFor(x => x.AdministrationConnectionString)
            .Must(value => !string.IsNullOrWhiteSpace(value))
            .When(x => x.AdministrationConnectionString is not null)
            .WithMessage(
                "AdministrationConnectionString must not be empty when set; leave it null to use ConnectionString."
            );

        RuleFor(x => x.TopicPath).NotEmpty();
        RuleFor(x => x.PrefetchCount).GreaterThanOrEqualTo(0);
        RuleFor(x => x.SubscriptionMaxDeliveryCount).GreaterThanOrEqualTo(1);
        RuleFor(x => x.SubscriptionAutoDeleteOnIdle)
            .GreaterThanOrEqualTo(_MinAutoDeleteOnIdle)
            .WithMessage("SubscriptionAutoDeleteOnIdle must be at least 5 minutes.");
        RuleFor(x => x.SubscriptionMessageLockDuration)
            .GreaterThan(TimeSpan.Zero)
            .LessThanOrEqualTo(_MaxMessageLockDuration)
            .WithMessage("SubscriptionMessageLockDuration must be greater than zero and at most 5 minutes.");
        RuleFor(x => x.SubscriptionDefaultMessageTimeToLive)
            .GreaterThan(TimeSpan.Zero)
            .WithMessage("SubscriptionDefaultMessageTimeToLive must be greater than zero.");
        RuleFor(x => x.MaxAutoLockRenewalDuration)
            .Must(value => value >= TimeSpan.Zero || value == Timeout.InfiniteTimeSpan)
            .WithMessage("MaxAutoLockRenewalDuration must be non-negative or Timeout.InfiniteTimeSpan.");
        RuleFor(x => x.SessionIdleTimeout)
            .GreaterThan(TimeSpan.Zero)
            .When(x => x.SessionIdleTimeout.HasValue)
            .WithMessage("SessionIdleTimeout must be greater than zero when set.");

        RuleForEach(x => x.CustomProducers).ChildRules(producer => producer.RuleFor(p => p.TopicPath).NotEmpty());

        // A send picks its producer by message name, so a second producer for one name would leave the topic ambiguous.
        RuleFor(x => x.CustomProducers)
            .Must(producers =>
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                return producers.All(producer => names.Add(producer.MessageTypeName));
            })
            .WithMessage("Each message type can have only one custom producer.");
    }
}
