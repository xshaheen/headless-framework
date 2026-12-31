// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Messaging.Transport;
using Headless.Reliability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Messaging;

/// <summary>
/// Changes the deployment settings of one declared consumer, identified by its consumer identity. Tuning cannot declare
/// a consumer or change its identity, lane, or messages; the consumer's attribute owns those.
/// </summary>
/// <remarks>
/// Each call replaces the previous value of that setting for this tuning. Middleware accumulates. When several
/// <c>Tune</c> calls name the same identity, they apply in registration order, so a later value wins, and
/// <c>Headless:Messaging:Consumers:{identity}</c> configuration applies after all of them. A consumer that handles
/// several messages takes the settings for every one of them.
/// </remarks>
public sealed class ConsumerTuningBuilder : IConsumerProviderConfigBuilder
{
    /// <summary>The most messages a batch consumer receives in one batch when it is not tuned.</summary>
    public const int DefaultBatchMaxSize = 100;

    /// <summary>The largest batch a consumer can be tuned to receive.</summary>
    /// <remarks>It keeps the bulk statement that settles one batch within the limits of every supported database.</remarks>
    public const int MaxBatchSize = 1000;

    /// <summary>How long the first message of a batch waits for more when the consumer is not tuned.</summary>
    internal static readonly TimeSpan DefaultBatchMaxWait = TimeSpan.FromSeconds(1);

    private readonly List<Type> _middleware = [];
    private readonly List<Type> _batchMiddleware = [];
    private readonly ProviderConfigBag _providerConfigs = new();
    private byte? _concurrency;
    private TimeSpan? _inboxRetention;
    private ConsumerCircuitBreakerOptions? _circuitBreaker;
    private FailurePolicyDefinition? _failurePolicy;
    private ConsumerRateLimit? _rateLimit;
    private bool? _sequential;
    private KeyFailure? _keyFailure;
    private bool? _rehearse;
    private string? _transport;
    private int? _batchMaxSize;
    private TimeSpan? _batchMaxWait;
    private byte? _batchIntake;

    internal ConsumerTuningBuilder(string identity)
    {
        Identity = identity;
    }

    internal string Identity { get; }

    /// <summary>
    /// Sets how a batch consumer, one that implements <see cref="IConsumeBatch{TMessage}"/>, groups its messages: a
    /// batch is handed to the consumer once it holds <paramref name="maxSize"/> messages, or once its oldest message has
    /// waited <paramref name="maxWait"/>, whichever comes first. A batch consumer that is not tuned uses
    /// <see cref="DefaultBatchMaxSize"/> messages and a one-second wait.
    /// </summary>
    /// <remarks>
    /// <see cref="Concurrency"/> on a batch consumer counts batches in flight, not messages. Startup fails when
    /// <paramref name="maxWait"/> is not shorter than <see cref="RetryPolicyOptions.InitialDispatchGrace"/>, because a
    /// message still waiting in a batch past that grace would be picked up again as crash-recovery work. Tuning a consumer
    /// that does not implement <see cref="IConsumeBatch{TMessage}"/> fails startup.
    /// </remarks>
    /// <param name="maxSize">The most messages in one batch, from 1 to <see cref="MaxBatchSize"/>.</param>
    /// <param name="maxWait">How long the first message of a batch waits for more; must be positive.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="maxSize"/> is outside 1 to <see cref="MaxBatchSize"/>, or <paramref name="maxWait"/> is not positive.
    /// </exception>
    public ConsumerTuningBuilder Batch(int maxSize, TimeSpan maxWait)
    {
        _batchMaxSize = Argument.IsInclusiveBetween(maxSize, 1, MaxBatchSize);
        _batchMaxWait = Argument.IsPositive(maxWait);
        return this;
    }

    /// <summary>
    /// Sets how many messages a batch consumer takes from the transport at once on this host. The messages that arrive
    /// while one inbox write runs are stored together by the next, so a wider intake fills batches with fewer storage
    /// calls. A batch consumer that is not tuned takes in as many as its <see cref="Concurrency"/>.
    /// </summary>
    /// <remarks>
    /// Above 1, messages are taken in side by side, so a batch may not hold them in the order the transport delivered
    /// them. The limit applies to each client the host opens for the subscription, as many as
    /// <see cref="MessagingOptions.ConsumerThreadCount"/>, and a transport may fetch more ahead of it: RabbitMQ holds four
    /// times as many unacknowledged messages by default. Tuning a consumer that does not implement <see cref="IConsumeBatch{TMessage}"/> fails startup.
    /// </remarks>
    /// <param name="maxMessages">The most messages taken in at once; must be greater than zero.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxMessages"/> is zero.</exception>
    public ConsumerTuningBuilder Intake(byte maxMessages)
    {
        _batchIntake = Argument.IsPositive(maxMessages);
        return this;
    }

    /// <summary>Limits the number of messages this consumer handles concurrently on this host.</summary>
    /// <param name="maxConcurrent">Maximum concurrent deliveries; must be greater than zero.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxConcurrent"/> is zero.</exception>
    public ConsumerTuningBuilder Concurrency(byte maxConcurrent)
    {
        _concurrency = Argument.IsPositive(maxConcurrent);
        return this;
    }

    /// <summary>
    /// Overrides how long the consumer's terminal inbox rows are kept, for inbox generations admitted from now on. The
    /// default is 30 days. An every-instance consumer keeps no inbox, so tuning its retention fails startup.
    /// </summary>
    /// <param name="retention">A positive whole-second duration no greater than <see cref="int.MaxValue"/> seconds.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="retention"/> is not a positive whole-second duration.</exception>
    public ConsumerTuningBuilder InboxRetention(TimeSpan retention)
    {
        _inboxRetention = ValidateInboxRetention(retention);
        return this;
    }

    /// <summary>
    /// Overrides the host circuit breaker for this consumer. A setting left <see langword="null"/> falls back to
    /// <see cref="CircuitBreakerOptions"/>. An every-instance consumer has no retry backlog to protect, so tuning its
    /// circuit breaker fails startup.
    /// </summary>
    /// <param name="configure">Changes the consumer's circuit breaker overrides.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    public ConsumerTuningBuilder CircuitBreaker(Action<ConsumerCircuitBreakerOptions> configure)
    {
        Argument.IsNotNull(configure);

        var options = new ConsumerCircuitBreakerOptions();
        configure(options);
        _circuitBreaker = options;
        return this;
    }

    /// <summary>
    /// Replaces the failure policy the consumer declares, or the host default when it declares none, on this host.
    /// <c>Headless:Messaging:Consumers:{identity}:FailurePolicy</c> configuration still adjusts its retry counts and
    /// delays. An every-instance consumer never retries, so tuning its failure policy fails startup.
    /// </summary>
    /// <typeparam name="TPolicy">The policy type; it is built once, during this call.</typeparam>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentException">The policy's retry counts or delays are out of range.</exception>
    public ConsumerTuningBuilder FailurePolicy<TPolicy>()
        where TPolicy : Reliability.FailurePolicy, new()
    {
        _failurePolicy = FailurePolicyDefinition.Create<TPolicy>();
        return this;
    }

    /// <summary>
    /// Replaces the consumer's failure policy with one described inline. See <see cref="FailurePolicy{TPolicy}"/>.
    /// </summary>
    /// <param name="configure">Describes the policy; it runs once, synchronously, during this call.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The policy's retry counts or delays are out of range.</exception>
    public ConsumerTuningBuilder FailurePolicy(Action<FailurePolicyBuilder> configure)
    {
        _failurePolicy = FailurePolicyDefinition.Create(configure);
        return this;
    }

    /// <summary>
    /// Limits how fast this consumer starts handling deliveries on this host. A delivery over the rate waits for a permit
    /// before its consume middleware and handler run, and before it takes its inbox lease or transaction, so it is never
    /// dropped or rejected. The wait honors host shutdown. Every message and lane of the consumer share one limiter, and
    /// each host enforces the rate on its own.
    /// </summary>
    /// <param name="limit">
    /// The rate, from <see cref="ConsumerRateLimit.FixedWindow"/> or <see cref="ConsumerRateLimit.TokenBucket"/>.
    /// </param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="limit"/> is <see langword="null"/>.</exception>
    public ConsumerTuningBuilder RateLimit(ConsumerRateLimit limit)
    {
        _rateLimit = Argument.IsNotNull(limit);
        return this;
    }

    /// <summary>
    /// Handles the messages that share a <see cref="MessageOptions.RoutingAffinityKey"/> one at a time, in the order
    /// they were admitted to the inbox, while messages with different keys run side by side up to
    /// <see cref="Concurrency"/>. A message without a key is not ordered against any other, and still takes one of
    /// those concurrency slots.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The order is kept in this process, so it holds on every transport. Across hosts it is kept through the store:
    /// before a message with a key runs, the host checks that no earlier message of that key and consumer is
    /// unfinished in the store, on any host, and otherwise puts it back to run later. Hosts that share one store
    /// therefore never run two messages of a key at once, and run them in the order the store admitted them. The check
    /// is one indexed read per message with a key. A store that does not implement
    /// <see cref="Persistence.IDataStorage.GetSequenceBlockAsync"/> keeps the order per host only: two hosts that share
    /// the subscription each order what they receive, unless the broker routes one key to one host (a Kafka partition
    /// key, an Azure Service Bus session, an SQS FIFO message group).
    /// </para>
    /// <para>
    /// The host reads the consumer's subscription through one client, one delivery at a time, so the broker's order
    /// is the order messages are admitted in: <see cref="MessagingOptions.ConsumerThreadCount"/> does not apply to it,
    /// and each delivery is stored and acknowledged before the next is read. Immediate retries keep the key, and so does a
    /// message waiting for a delayed retry: later messages of the key wait until it succeeds or fails for good, while
    /// other keys keep running. A message that keeps failing stalls only its own key. An every-instance consumer cannot
    /// be sequential, and tuning it so fails startup.
    /// </para>
    /// <para>
    /// With <see cref="KeyFailure.Park"/>, a message that fails for good keeps its key: later messages of the key wait
    /// in the store, with no time limit, until an operator replays or discards the failed one. Startup fails when the
    /// storage cannot park (<see cref="Persistence.IKeyParkingStorage"/>) or the consumer is not sequential.
    /// </para>
    /// </remarks>
    /// <param name="enabled">
    /// <see langword="false"/> turns off sequencing an earlier <c>Tune</c> call turned on, and parking with it.
    /// </param>
    /// <param name="onTerminalFailure">
    /// What happens to a key once one of its messages fails for good. <see langword="null"/> keeps what an earlier
    /// <c>Tune</c> call set, which is <see cref="KeyFailure.Release"/> when none did.
    /// </param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="System.ComponentModel.InvalidEnumArgumentException">
    /// <paramref name="onTerminalFailure"/> is not a defined value.
    /// </exception>
    public ConsumerTuningBuilder Sequential(bool enabled = true, KeyFailure? onTerminalFailure = null)
    {
        if (onTerminalFailure is { } keyFailure)
        {
            _keyFailure = Argument.IsInEnum(keyFailure, paramName: nameof(onTerminalFailure));
        }
        else if (!enabled)
        {
            // An earlier call on this builder may have asked to park, which a consumer that is not sequential cannot.
            _keyFailure = null;
        }

        _sequential = enabled;
        return this;
    }

    /// <summary>
    /// Sets whether this consumer is rehearsed. In the <c>Development</c> and <c>Test</c> environments a consumer on the
    /// transactional inbox runs twice for each attempt: the first pass is rolled back and the second, in a new service
    /// scope, commits. Pass <see langword="false"/> for a consumer that must not repeat an effect its transaction cannot
    /// undo, such as a charge against a live payment sandbox.
    /// </summary>
    /// <remarks>
    /// Opting out hides the problem only on a developer's machine: production still runs the consumer again after a crash
    /// or a failed attempt. <see cref="Headless.UnitOfWork.IUnitOfWork.PreventRetry(string)"/> does not opt a consumer
    /// out, and <see cref="Headless.UnitOfWork.UnitOfWorkRehearsalOptions"/> turns the rehearsal off for the whole host.
    /// An every-instance consumer has no inbox and is never rehearsed, so tuning this on it fails startup.
    /// </remarks>
    /// <param name="enabled"><see langword="false"/> runs the consumer once per attempt.</param>
    /// <returns>This builder, for chaining.</returns>
    public ConsumerTuningBuilder Rehearse(bool enabled)
    {
        _rehearse = enabled;
        return this;
    }

    /// <summary>
    /// Binds this consumer to the named transport registered with <c>setup.AddTransport(name)</c>, so it subscribes on
    /// that broker only, for example <c>Tune("partner.order-sync", consumer =&gt; consumer.Transport("partner"))</c>.
    /// </summary>
    /// <remarks>
    /// A consumer that is not bound subscribes on the default transport. The name is checked when messaging starts: a
    /// name no <c>AddTransport</c> call registers fails startup. <see cref="MessagingSetupBuilder.DefaultTransportName"/>
    /// binds the consumer back to the default transport.
    /// </remarks>
    /// <param name="name">The transport's name, as passed to <c>setup.AddTransport(name)</c>.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is not a valid transport name.</exception>
    public ConsumerTuningBuilder Transport(string name)
    {
        _transport = MessagingSetupBuilder.ValidateTransportName(name);
        return this;
    }

    /// <summary>
    /// Runs <typeparamref name="TMiddleware"/> around every delivery to this consumer on this host, inside the global and
    /// per-message consume middleware. The middleware is resolved from each attempt's own service scope, the one the
    /// consumer runs in; when it is not registered yet, it is registered as scoped.
    /// </summary>
    /// <typeparam name="TMiddleware">
    /// The consume middleware type. It sees the untyped <see cref="ConsumeContext"/> because one consumer may handle
    /// several messages.
    /// </typeparam>
    /// <returns>This builder, for chaining.</returns>
    public ConsumerTuningBuilder UseMiddleware<TMiddleware>()
        where TMiddleware : class, IConsumeMiddleware<ConsumeContext>
    {
        // The same middleware tuned twice onto one consumer still runs once.
        if (!_middleware.Contains(typeof(TMiddleware)))
        {
            _middleware.Add(typeof(TMiddleware));
        }

        return this;
    }

    /// <summary>
    /// Runs <typeparamref name="TMiddleware"/> once around every batch this consumer handles on this host, inside the
    /// lane-wide and per-message batch middleware. The middleware is resolved from each batch's own service scope; when
    /// it is not registered yet, it is registered as scoped. Per-message consume middleware never runs around a batch,
    /// so this is the way to wrap one consumer's batches. Tuning a consumer that does not implement
    /// <see cref="IConsumeBatch{TMessage}"/> with it fails startup.
    /// </summary>
    /// <typeparam name="TMiddleware">
    /// The batch middleware type. It sees the untyped <see cref="ConsumeBatchContext"/> because one consumer may handle
    /// several messages.
    /// </typeparam>
    /// <returns>This builder, for chaining.</returns>
    public ConsumerTuningBuilder UseBatchMiddleware<TMiddleware>()
        where TMiddleware : class, IConsumeBatchMiddleware<ConsumeBatchContext>
    {
        // The same middleware tuned twice onto one consumer still runs once.
        if (!_batchMiddleware.Contains(typeof(TMiddleware)))
        {
            _batchMiddleware.Add(typeof(TMiddleware));
        }

        return this;
    }

    void IConsumerProviderConfigBuilder.SetConsumerProviderConfig(object config)
    {
        _providerConfigs.Set(config);
    }

    internal ConsumerTuning Build() =>
        new(
            Identity,
            _concurrency,
            [.. _middleware],
            _providerConfigs.Build(),
            _inboxRetention,
            _circuitBreaker,
            _failurePolicy,
            _rateLimit,
            _sequential,
            _transport
        )
        {
            BatchMaxSize = _batchMaxSize,
            BatchMaxWait = _batchMaxWait,
            BatchIntake = _batchIntake,
            BatchMiddleware = [.. _batchMiddleware],
            Rehearse = _rehearse,
            KeyFailure = _keyFailure,
        };

    internal static TimeSpan ValidateInboxRetention(TimeSpan retention)
    {
        const string message =
            "Inbox retention must be a positive whole-second duration no greater than Int32.MaxValue seconds.";
        Argument.IsPositive(retention, message);
        Argument.IsZero(retention.Ticks % TimeSpan.TicksPerSecond, message, nameof(retention));
        Argument.IsLessThanOrEqualTo(retention.TotalSeconds, int.MaxValue, message, nameof(retention));

        return retention;
    }
}

/// <summary>One immutable <c>Tune</c> call, applied to the host's consumers when its consumer registry is built.</summary>
internal sealed record ConsumerTuning(
    string Identity,
    byte? Concurrency,
    Type[] Middleware,
    IReadOnlyDictionary<Type, object> ProviderConfigs,
    TimeSpan? InboxRetention,
    ConsumerCircuitBreakerOptions? CircuitBreaker,
    FailurePolicyDefinition? FailurePolicy = null,
    ConsumerRateLimit? RateLimit = null,
    bool? Sequential = null,
    string? Transport = null
)
{
    /// <summary>The most messages in one batch, when this tuning sets it.</summary>
    public int? BatchMaxSize { get; init; }

    /// <summary>How long the first message of a batch waits for more, when this tuning sets it.</summary>
    public TimeSpan? BatchMaxWait { get; init; }

    /// <summary>The most messages a batch consumer takes in at once, when this tuning sets it.</summary>
    public byte? BatchIntake { get; init; }

    /// <summary>Batch middleware this tuning attaches to the consumer, in the order it runs.</summary>
    public Type[] BatchMiddleware { get; init; } = [];

    /// <summary>What a terminal failure does to its key, when this tuning sets it.</summary>
    public KeyFailure? KeyFailure { get; init; }

    /// <summary>Whether the consumer is rehearsed, when this tuning sets it.</summary>
    public bool? Rehearse { get; init; }

    /// <summary>Whether this tuning sets anything only a batch consumer can use.</summary>
    public bool TunesBatch =>
        BatchMaxSize is not null || BatchMaxWait is not null || BatchIntake is not null || BatchMiddleware.Length != 0;
}

/// <summary>One <c>Tune</c> call recorded in the service collection.</summary>
internal sealed record MessagingTuningContribution(ConsumerTuning Tuning);

/// <summary>The <c>ConsumeOnly</c> entries one <c>AddHeadlessMessaging</c> call authored.</summary>
internal sealed record MessagingConsumeOnlyContribution(string[] Entries);

internal static class MessagingTuningRecording
{
    public static void AddConsumerTuning(
        this IServiceCollection services,
        string identity,
        Action<ConsumerTuningBuilder> configure
    )
    {
        Argument.IsNotNullOrWhiteSpace(identity);
        Argument.IsNotNull(configure);

        var builder = new ConsumerTuningBuilder(identity);
        configure(builder);
        var tuning = builder.Build();

        foreach (var middleware in tuning.Middleware.Concat(tuning.BatchMiddleware))
        {
            services.TryAdd(ServiceDescriptor.Scoped(middleware, middleware));
        }

        services.AddSingleton(new MessagingTuningContribution(tuning));
    }
}
