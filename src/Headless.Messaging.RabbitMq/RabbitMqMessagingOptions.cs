// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Headless.Messaging.RabbitMq;

/// <summary>
/// Configuration options for the RabbitMQ messaging transport.
/// </summary>
/// <remarks>
/// Credentials (<see cref="UserName"/> and <see cref="Password"/>) are <see langword="required"/> and
/// must be set explicitly. The validator rejects the RabbitMQ default credentials
/// (<c>guest</c>/<c>guest</c>) to prevent accidental use in production environments.
/// </remarks>
// ReSharper disable once InconsistentNaming
[ConfigurationSchema(
    SectionPath,
    AllowNamedSections = true,
    ExclusionPaths = [nameof(CustomHeadersBuilder), nameof(ConnectionFactoryOptions), nameof(BasicQosOptions)]
)]
public sealed class RabbitMqMessagingOptions
{
    /// <summary>
    /// The canonical configuration section path for RabbitMQ messaging options (<c>Headless:Messaging:RabbitMq</c>).
    /// Default registrations bind this section; named transports bind <c>Headless:Messaging:RabbitMq:{name}</c>.
    /// </summary>
    public const string SectionPath = "Headless:Messaging:RabbitMq";

    /// <summary>
    /// Default virtual host (value: "/").
    /// </summary>
    /// <remarks> PLEASE KEEP THIS MATCHING THE DOC ABOVE.</remarks>
    public const string DefaultVHost = "/";

    /// <summary>
    /// Default exchange name (value: "messaging.default.router").
    /// </summary>
    public const string DefaultExchangeName = "messaging.default.router";

    /// <summary>The AMQP exchange type used when declaring the topic exchange (<c>"topic"</c>).</summary>
    public const string ExchangeType = "topic";

    /// <summary>The default value of <see cref="ChannelPoolSize"/>.</summary>
    public const int DefaultChannelPoolSize = 15;

    /// <summary>
    /// The broker hostname to connect to. For cluster connectivity, supply a comma-separated list
    /// of hostnames (for example <c>"192.168.1.111,192.168.1.112"</c>). Defaults to <c>"localhost"</c>.
    /// </summary>
    public string HostName { get; set; } = "localhost";

    /// <summary>
    /// Password used to authenticate to the broker. Required — must be configured explicitly with no
    /// default value. The validator rejects <c>"guest"</c> for production safety.
    /// </summary>
    public required string Password { get; set; }

    /// <summary>
    /// Username used to authenticate to the broker. Required — must be configured explicitly with no
    /// default value. The validator rejects <c>"guest"</c> for production safety.
    /// </summary>
    public required string UserName { get; set; }

    /// <summary>
    /// The RabbitMQ virtual host to access on this connection. Defaults to <see cref="DefaultVHost"/> (<c>"/"</c>).
    /// </summary>
    public string VirtualHost { get; set; } = DefaultVHost;

    /// <summary>
    /// The base exchange name used for lane-qualified exchanges. Defaults to <see cref="DefaultExchangeName"/>.
    /// The lane suffix is appended to it (for example <c>"messaging.default.router.bus"</c>).
    /// </summary>
    public string ExchangeName { get; set; } = DefaultExchangeName;

    /// <summary>
    /// When <see langword="true"/> (default), enables publisher confirms on the AMQP channel so that a publish
    /// completes only after the broker acknowledges it, and fails when the broker negatively acknowledges it or returns
    /// an unroutable Queue-lane message. Turning it off trades those guarantees for lower publish latency: a publish
    /// then succeeds once the client has written it to the socket, even when the broker drops it.
    /// </summary>
    public bool PublishConfirms { get; set; } = true;

    /// <summary>
    /// The most AMQP channels the publish pool holds and hands out at once. Defaults to <c>15</c>. A publish rents a
    /// channel for its duration, so this also caps the publishes in flight on one connection: a publisher that waits
    /// on broker confirms under load raises it, a host that wants fewer channels on the broker lowers it.
    /// </summary>
    public int ChannelPoolSize { get; set; } = DefaultChannelPoolSize;

    /// <summary>
    /// The host isolation prefix (<c>Headless:Prefix</c>) the base exchange and every queue start with, or empty for
    /// none. Set after every configuration step, never by the application.
    /// </summary>
    internal string HostPrefix { get; set; } = "";

    /// <summary>
    /// The TCP port to connect on. Use <c>-1</c> (default) to let the client choose the default
    /// AMQP port (5672) or the TLS port when TLS is configured.
    /// </summary>
    public int Port { get; set; } = -1;

    /// <summary>
    /// Optional AMQP x-arguments applied when queues are declared. These are passed as the
    /// <c>x-arguments</c> map in the AMQP 0-9-1 <c>queue.declare</c> method.
    /// </summary>
    public QueueArgumentsOptions QueueArguments { get; set; } = new();

    /// <summary>
    /// Optional callback that adds extra headers to an inbound message from native RabbitMQ
    /// delivery arguments. Use this to surface broker-native properties (for example delivery
    /// tags, redelivery flags, or routing keys) as framework message headers.
    /// </summary>
    public Func<
        BasicDeliverEventArgs,
        IServiceProvider,
        List<KeyValuePair<string, string>>
    >? CustomHeadersBuilder { get; set; }

    /// <summary>
    /// Optional callback that customises the underlying RabbitMQ <c>ConnectionFactory</c> before
    /// the connection is opened. Use this to configure TLS, heartbeats, or any property not
    /// directly exposed by <see cref="RabbitMqMessagingOptions"/>.
    /// </summary>
    public Action<ConnectionFactory>? ConnectionFactoryOptions { get; set; }

    /// <summary>
    /// Per-channel Quality-of-Service (prefetch) settings for consumers without their own <c>PrefetchCount</c>.
    /// When <see langword="null"/>, each consumer prefetches four deliveries per handler slot
    /// (<c>max(1, concurrency) * 4</c>).
    /// See <see href="https://www.rabbitmq.com/consumer-prefetch.html"/>.
    /// </summary>
    public BasicQos? BasicQosOptions { get; set; }

    /// <summary>AMQP x-arguments applied when declaring queues.</summary>
    public sealed class QueueArgumentsOptions
    {
        /// <summary>
        /// Sets the <c>x-queue-mode</c> declaration argument. Use <c>"lazy"</c> to keep
        /// messages on disk and reduce memory pressure. Defaults to <see langword="null"/>
        /// (the broker default is used).
        /// </summary>
        public string? QueueMode { get; set; }

        /// <summary>
        /// Sets the <c>x-message-ttl</c> declaration argument: how long a queue keeps a message before it discards it.
        /// Defaults to 10 days. Every-instance queues do not use it: they hold per-process state and always discard a
        /// message after 60 seconds.
        /// </summary>
        /// <remarks>
        /// Must be from zero to 3,650 days, the range the broker accepts. The broker counts whole milliseconds, so a
        /// fraction of a millisecond is dropped.
        /// </remarks>
        public TimeSpan MessageLifetime { get; set; } = TimeSpan.FromDays(10);

        /// <summary>
        /// Sets the <c>x-queue-type</c> declaration argument. Use <c>"quorum"</c> for
        /// replicated, durable queues or <c>"stream"</c> for append-only log semantics.
        /// Defaults to <see langword="null"/> (the broker default <c>"classic"</c> is used).
        /// </summary>
        public string? QueueType { get; set; }

        /// <summary>
        /// When <see langword="true"/>, every shared queue dead-letters to a direct exchange named
        /// <c>{lane exchange}.dlx</c>, and the transport declares a <c>headless_dlq.{queue}</c> queue that keeps what it
        /// receives. For long names the suffix is a stable hash of the live queue name.
        /// A malformed envelope the consumer rejects without requeue, a message the messaging core poisons on arrival, a
        /// message whose <see cref="MessageLifetime"/> expires, and a message past <see cref="DeliveryLimit"/> then land there
        /// instead of being dropped. Defaults to <see langword="false"/>. Nothing in the framework consumes a dead-letter queue.
        /// </summary>
        /// <remarks>
        /// Changing it on a queue that already exists fails the declare with <c>PRECONDITION_FAILED</c>, because the
        /// broker never changes a queue's arguments: delete the queue, or apply the dead-letter settings by policy.
        /// </remarks>
        public bool EnableDeadLettering { get; set; }

        /// <summary>
        /// Sets the <c>x-delivery-limit</c> declaration argument: how many times a quorum queue redelivers a message
        /// that is returned to it before it drops the message, or dead-letters it when
        /// <see cref="EnableDeadLettering"/> is on. Only quorum queues honor it, so it requires
        /// <see cref="QueueType"/> <c>"quorum"</c>. Defaults to <see langword="null"/> (the broker default is used).
        /// </summary>
        public int? DeliveryLimit { get; set; }
    }

    /// <summary>
    /// Encapsulates the arguments for a <c>basic.qos</c> request applied to each consumer channel.
    /// </summary>
    /// <remarks>
    /// Initialises a new <see cref="BasicQos"/> value.
    /// </remarks>
    /// <param name="prefetchCount">
    /// The maximum number of unacknowledged messages the broker may push to the consumer
    /// before an acknowledgement is received. A value of <c>0</c> means unlimited.
    /// </param>
    /// <param name="global">
    /// When <see langword="false"/> (default), the limit is applied per consumer on the channel.
    /// When <see langword="true"/>, the limit is shared across all consumers on the channel.
    /// </param>
    public sealed class BasicQos(ushort prefetchCount, bool global = false)
    {
        /// <summary>
        /// The maximum number of unacknowledged messages the broker delivers before waiting for
        /// an acknowledgement. <c>0</c> means unlimited. Defaults to <c>0</c>.
        /// </summary>
        public ushort PrefetchCount { get; } = prefetchCount;

        /// <summary>
        /// When <see langword="false"/> (default), the prefetch limit is applied independently
        /// to each new consumer on the channel. When <see langword="true"/>, the limit is shared
        /// across all consumers on the same channel.
        /// </summary>
        public bool Global { get; } = global;
    }
}

internal sealed class RabbitMqMessagingOptionsValidator : AbstractValidator<RabbitMqMessagingOptions>
{
    // The broker refuses to declare a queue whose x-message-ttl is above 315,360,000,000 ms ("10 years").
    private static readonly TimeSpan _MaxMessageLifetime = TimeSpan.FromDays(3650);

    public RabbitMqMessagingOptionsValidator()
    {
        RuleFor(x => x.HostName).NotEmpty().WithMessage("HostName is required");

        RuleFor(x => x.UserName).NotEmpty().WithMessage("UserName is required and must be configured explicitly");
        RuleFor(x => x.UserName)
            .Must(u => !u.Equals("guest", StringComparison.OrdinalIgnoreCase))
            .When(x => !string.IsNullOrWhiteSpace(x.UserName))
            .WithMessage("UserName cannot be 'guest' - use a secure username for production environments");

        RuleFor(x => x.Password).NotEmpty().WithMessage("Password is required and must be configured explicitly");
        RuleFor(x => x.Password)
            .Must(p => !p.Equals("guest", StringComparison.OrdinalIgnoreCase))
            .When(x => !string.IsNullOrWhiteSpace(x.Password))
            .WithMessage("Password cannot be 'guest' - use a secure password for production environments");

        RuleFor(x => x.Port)
            .Must(p => p is -1 or (>= 1 and <= 65535))
            .WithMessage("Port must be -1 (default) or between 1 and 65535");

        RuleFor(x => x.ChannelPoolSize).GreaterThan(0).WithMessage("ChannelPoolSize must be greater than 0");
        RuleFor(x => x.VirtualHost).NotEmpty().WithMessage("VirtualHost is required");
        RuleFor(x => x.ExchangeName).NotEmpty().WithMessage("ExchangeName is required");

        RuleFor(x => x.ExchangeName)
            .Must(name =>
            {
                if (name.Length > RabbitMqPhysicalAddress.MaxBaseExchangeNameLength)
                {
                    return false;
                }

                try
                {
                    RabbitMqValidation.ValidateExchangeName(name);
                    return true;
                }
                catch (ArgumentException)
                {
                    return false;
                }
            })
            .When(x => !string.IsNullOrWhiteSpace(x.ExchangeName))
            .WithMessage("Invalid ExchangeName format");

        RuleFor(x => x.QueueArguments).NotNull().WithMessage("QueueArguments is required");
        When(
            x => x.QueueArguments is not null,
            () =>
            {
                RuleFor(x => x.QueueArguments.MessageLifetime)
                    .InclusiveBetween(TimeSpan.Zero, _MaxMessageLifetime)
                    .WithMessage(
                        "QueueArguments.MessageLifetime must be from zero to 3,650 days, the range RabbitMQ accepts"
                    );
                RuleFor(x => x.QueueArguments.DeliveryLimit)
                    .GreaterThan(0)
                    .When(x => x.QueueArguments.DeliveryLimit is not null)
                    .WithMessage("QueueArguments.DeliveryLimit must be greater than 0");
                RuleFor(x => x.QueueArguments.QueueType)
                    .Equal("quorum", StringComparer.Ordinal)
                    .When(x => x.QueueArguments.DeliveryLimit is not null)
                    .WithMessage(
                        "QueueArguments.DeliveryLimit requires QueueArguments.QueueType \"quorum\": only quorum queues honor it"
                    );
            }
        );
    }
}
