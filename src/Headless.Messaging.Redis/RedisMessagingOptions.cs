// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;
using Headless.Messaging.Transport;
using StackExchange.Redis;

namespace Headless.Messaging.Redis;

/// <summary>
/// Configuration options for the Redis Streams queue transport.
/// </summary>
/// <remarks>
/// When <see cref="Configuration"/> is <see langword="null"/> and no endpoints are specified,
/// a post-configure step defaults the connection to <c>localhost</c> on the standard Redis port.
/// </remarks>
[ConfigurationSchema(
    SectionPath,
    ExclusionPaths = [
        nameof(Configuration),
        nameof(ConnectionMultiplexer),
        nameof(CustomHeadersBuilder),
        nameof(OnConsumeError),
    ]
)]
public sealed class RedisMessagingOptions
{
    /// <summary>
    /// The canonical configuration section path for Redis Streams messaging options (<c>Headless:Messaging:Redis</c>).
    /// </summary>
    public const string SectionPath = "Headless:Messaging:Redis";

    /// <summary>
    /// The native StackExchange.Redis connection options for a connection the transport opens and owns. Leave it
    /// <see langword="null"/> to share <see cref="ConnectionMultiplexer"/> or the <see cref="IConnectionMultiplexer"/>
    /// registered in the service collection; with neither, the transport connects to <c>localhost</c> on the default
    /// Redis port.
    /// </summary>
    /// <remarks>
    /// This is a deliberate full-fidelity pass-through of the StackExchange.Redis type
    /// <see cref="ConfigurationOptions"/>: the whole connection-configuration surface is exposed verbatim so no
    /// StackExchange.Redis option is lost behind a lossy Headless wrapper. It intentionally couples this option to
    /// <c>StackExchange.Redis</c>.
    /// </remarks>
    public ConfigurationOptions? Configuration { get; set; }

    /// <summary>
    /// A connection multiplexer the transport shares instead of opening its own. Left unset while
    /// <see cref="Configuration"/> is also unset, it resolves to the <see cref="IConnectionMultiplexer"/> registered in
    /// the service collection, the same one the Redis cache, lock, coordination, and blob providers use.
    /// </summary>
    /// <remarks>
    /// The transport never disposes a shared multiplexer, and <see cref="ConnectionPoolSize"/> does not apply to it.
    /// Sharing costs no throughput: the transport sends no blocking command, so its stream reads pipeline with the other
    /// packages' traffic, and its wake-up and reply channels use the multiplexer's one subscription connection. Set only
    /// one of <see cref="Configuration"/> and this property.
    /// </remarks>
    public IConnectionMultiplexer? ConnectionMultiplexer { get; set; }

    // BrokerAddress is emitted to telemetry and dashboards, so expose only broker endpoints here.
    internal string DisplayEndpoint =>
        Configuration?.EndPoints.Count > 0
            ? string.Join(',', Configuration.EndPoints.Select(BrokerAddressDisplay.Format))
        : ConnectionMultiplexer?.GetEndPoints() is { Length: > 0 } endPoints
            ? string.Join(',', endPoints.Select(BrokerAddressDisplay.Format))
        : string.Empty;

    /// <summary>
    /// The maximum number of stream entries one read takes from each stream. A read that returns a full batch is
    /// followed at once by the next read, so a backlog drains without waiting a poll interval per batch.
    /// Must be greater than <c>0</c>. Defaults to <c>100</c>.
    /// </summary>
    /// <remarks>
    /// Every entry a consumer-group read returns stays pending until the core admits it, so keep the time the core
    /// takes to admit one batch well below <see cref="PendingClaimMinIdleTime"/>; otherwise another consumer claims
    /// entries still waiting their turn and the inbox discards the duplicates.
    /// </remarks>
    public int StreamEntriesCount { get; set; } = 100;

    /// <summary>
    /// How long a stream entry must stay pending, delivered to a consumer and not acknowledged, before another consumer
    /// of the group claims it with <c>XAUTOCLAIM</c>. This is how entries held by a crashed consumer, or left pending
    /// by a rejected delivery, are delivered again. Must be greater than <see cref="TimeSpan.Zero"/>. Defaults to
    /// <c>60 seconds</c>.
    /// </summary>
    /// <remarks>
    /// A durable consumer acknowledges an entry once the core admits it into the inbox, before the handler runs, so
    /// the pending window covers admission only and does not grow with handler duration. A runtime subscription,
    /// which has no consumer identity, acknowledges after an inline handler returns: set this above that handler's
    /// longest run, or its entries are delivered twice.
    /// </remarks>
    public TimeSpan PendingClaimMinIdleTime { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The most times a consumer group hands one stream entry to this host's consumers. An entry that a claim, or a
    /// restarted consumer's read of its own pending entries, would hand out once more is acknowledged instead, logged
    /// as a warning, and reported through <see cref="OnConsumeError"/> with its id; no handler runs.
    /// <see langword="null"/> keeps redelivering until <see cref="StreamMaxAge"/> trims the entry. Must be greater than
    /// <c>0</c> when set. Defaults to <c>10</c>.
    /// </summary>
    /// <remarks>
    /// The count is the group's own delivery counter, which every read and claim raises, so a delivery the core could
    /// not take in, such as one whose inbox write failed, spends the budget too. Deliveries are spaced by
    /// <see cref="PendingClaimMinIdleTime"/>, so at the defaults an entry that keeps failing is given up on after about
    /// ten minutes. Acknowledging does not delete the entry: <c>XRANGE &lt;stream&gt; &lt;id&gt; &lt;id&gt;</c> still
    /// reads it until <see cref="StreamMaxAge"/> trims it, so the reported id is enough to inspect or republish it.
    /// Group-less, every-instance reads keep no pending entry and are never redelivered, so the budget does not apply
    /// to them.
    /// </remarks>
    public int? MaxDeliveryCount { get; set; } = 10;

    /// <summary>
    /// How long a consumer of a group must stay idle, with no pending entries, before the transport deletes it from
    /// the group. A restarted process reads under new consumer names when its machine name changes, so this removes
    /// the names it left behind. <see cref="TimeSpan.Zero"/> keeps every consumer. Defaults to <c>1 hour</c>.
    /// </summary>
    /// <remarks>
    /// The check and the delete run as one script on the server, so a consumer that holds a pending entry is never
    /// deleted, and a live consumer that is deleted while idle is created again by its next read.
    /// </remarks>
    public TimeSpan IdleConsumerDeleteAfter { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// How long a stream keeps an entry. Each publish trims, approximately, the entries older than this from the
    /// stream it appends to, so no stream grows without limit by default. <see cref="TimeSpan.Zero"/> keeps entries
    /// without an age limit. Must be <see cref="TimeSpan.Zero"/> or greater than
    /// <see cref="PendingClaimMinIdleTime"/>. Defaults to <c>7 days</c>.
    /// </summary>
    /// <remarks>
    /// Trimming removes an entry whether or not a consumer group has read or acknowledged it, so a group that stays
    /// offline longer than this misses the entries trimmed meanwhile, and an entry that keeps failing admission is
    /// dropped once it is older than this. The age is measured from the entry's id, which the Redis server stamps,
    /// against the publishing process's clock.
    /// </remarks>
    public TimeSpan StreamMaxAge { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// How long a stream that no consumer group reads keeps an entry. Only group-less every-instance readers read such a
    /// stream, such as cache invalidation and lock-release signals, and each one reads from the tail it found when it
    /// subscribed, so an entry is useful only until every live reader has polled past it. Must be at least
    /// <c>2 minutes</c>. Defaults to <c>5 minutes</c>.
    /// </summary>
    /// <remarks>
    /// A consumer group starts at the entries added after it was created, so it never reads an entry published before
    /// it existed, and trimming a stream with no group by this age loses nothing a group could read. A stream that has
    /// at least one consumer group keeps <see cref="StreamMaxAge"/>. A publisher learns whether a stream has a group with
    /// one <c>XINFO GROUPS</c> per stream at most every half of this age. An every-instance reader that could not read
    /// for half of this age, during a Redis outage for example, may have lost entries to the trim, so it raises the
    /// reconnect signal (<c>IOnSubscriptionEstablished</c> with <c>IsReconnect = true</c>) before it reads on.
    /// </remarks>
    public TimeSpan EveryInstanceStreamMaxAge { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// When <see langword="true"/> (default), each publish follows its <c>XADD</c> with a fire-and-forget
    /// <c>PUBLISH</c> on the stream's wake channel, <c>{stream}:wake</c>, and consumers subscribed to it read the stream
    /// at once instead of at their next poll. A message published to an idle stream is then read within a round trip
    /// rather than within the poll interval. When <see langword="false"/>, the process neither publishes nor subscribes
    /// to wake-ups, and its consumers read only when they poll.
    /// </summary>
    /// <remarks>
    /// An idle stream costs no extra commands. Each publish costs one <c>PUBLISH</c>, which a Redis Cluster forwards to
    /// every node, and wakes each poll loop subscribed to the stream (one per consumer group per process, plus each
    /// every-instance consumer) for one read; under steady traffic a loop reads at most once every 50 milliseconds.
    /// Pub/sub delivers at most once, so polling stays the fallback and a lost wake-up only delays a message to the
    /// next poll. Set the same value on every process: a publisher with wake-ups off leaves consumers to their poll.
    /// </remarks>
    public bool WakeConsumersOnPublish { get; set; } = true;

    /// <summary>
    /// The number of <c>IConnectionMultiplexer</c> instances the transport opens from <see cref="Configuration"/>,
    /// taken in turn. A shared <see cref="ConnectionMultiplexer"/> ignores it. Must be greater than <c>0</c>. Defaults
    /// to <c>1</c>.
    /// </summary>
    /// <remarks>
    /// One multiplexer pipelines every command on one socket per server, and the transport sends no blocking command,
    /// so more multiplexers add connections, handshakes, and heartbeats rather than throughput. Raise it only when large
    /// message bodies hold up the smaller commands queued behind them on one socket.
    /// </remarks>
    public int ConnectionPoolSize { get; set; } = 1;

    /// <summary>
    /// The host isolation prefix (<c>Headless:Prefix</c>) every stream key starts with, or empty for none. Set after
    /// every configuration step, never by the application.
    /// </summary>
    internal string HostPrefix { get; set; } = "";

    /// <summary>
    /// Optional callback that adds headers to an inbound message from its stream entry. Use this to surface the
    /// entry id or a field a foreign producer wrote as framework message headers, or to translate a foreign value.
    /// </summary>
    /// <remarks>
    /// A header the callback returns overwrites the same header read from the entry's <c>headers</c> field. The
    /// transport stamps <c>headless-transport-address</c> after the callback, so the callback cannot choose it. An
    /// exception from the callback does not settle the entry: it is logged and reported through
    /// <see cref="OnConsumeError"/>, no handler runs, and the entry stays pending, so another read claims it again after
    /// <see cref="PendingClaimMinIdleTime"/>. A builder whose lookup is briefly down therefore costs no entry, and an
    /// entry whose builder keeps failing is given up on after <see cref="MaxDeliveryCount"/> deliveries. A group-less,
    /// every-instance subscription keeps no pending entry, so its delivery is dropped.
    /// </remarks>
    public Func<StreamEntry, IServiceProvider, List<KeyValuePair<string, string>>>? CustomHeadersBuilder { get; set; }

    /// <summary>
    /// Optional callback invoked when an error occurs during message consumption. Use this to
    /// log or alert on failed entries.
    /// When <see langword="null"/>, consume errors are only logged. The callback reports an error and never decides the
    /// entry's settlement: a malformed entry is acknowledged, a <see cref="CustomHeadersBuilder"/> failure leaves it
    /// pending, and an entry past <see cref="MaxDeliveryCount"/> is acknowledged.
    /// The callback receives a sanitized exception and an entry containing only its identifier;
    /// raw headers and message bodies are never exposed through this diagnostic surface.
    /// </summary>
    public Func<ConsumeErrorContext, Task>? OnConsumeError { get; set; }

    /// <summary>
    /// Context passed to <see cref="OnConsumeError"/> when a stream entry fails processing.
    /// Transport-created contexts contain a sanitized exception and an identifier-only entry. An entry without headers or
    /// a body, or whose headers are not a valid Messaging envelope, reports a <see cref="MessageDeserializationException"/>;
    /// its <see cref="Exception.InnerException"/>, when there is one, says what the envelope check refused.
    /// </summary>
    public sealed record ConsumeErrorContext(Exception Exception, StreamEntry? Entry);
}

internal sealed class RedisMessagingOptionsValidator : AbstractValidator<RedisMessagingOptions>
{
    public RedisMessagingOptionsValidator()
    {
        RuleFor(x => x.StreamEntriesCount).GreaterThan(0);
        RuleFor(x => x.ConnectionPoolSize).GreaterThan(0);
        RuleFor(x => x.PendingClaimMinIdleTime).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.IdleConsumerDeleteAfter).GreaterThanOrEqualTo(TimeSpan.Zero);
        RuleFor(x => x.MaxDeliveryCount).GreaterThan(0).When(x => x.MaxDeliveryCount.HasValue);

        // A reader polls at most 30 seconds apart and raises the reconnect signal after a read gap of half this age, so a
        // shorter age would flush every-instance state on an ordinary poll gap.
        RuleFor(x => x.EveryInstanceStreamMaxAge).GreaterThanOrEqualTo(TimeSpan.FromMinutes(2));

        RuleFor(x => x)
            .Must(options => options.Configuration is null || options.ConnectionMultiplexer is null)
            .WithMessage("Set either Configuration or ConnectionMultiplexer, not both.");

        // A shorter age would trim an entry before any consumer could claim it from a crashed one.
        RuleFor(x => x.StreamMaxAge)
            .Must((options, maxAge) => maxAge == TimeSpan.Zero || maxAge > options.PendingClaimMinIdleTime)
            .WithMessage("StreamMaxAge must be zero, for no age limit, or greater than PendingClaimMinIdleTime.");
    }
}
