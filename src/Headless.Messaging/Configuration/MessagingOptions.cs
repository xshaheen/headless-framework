// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Checks;
using Headless.Messaging.Persistence;
using Headless.MultiTenancy;
using Headless.Reliability;
using Headless.Serializer;
using Headless.UnitOfWork;
using Polly;
using Polly.Retry;

namespace Headless.Messaging;

/// <summary>
/// Provides options to customize various aspects of the message processing pipeline. This includes settings for message expiration,
/// retry mechanisms, concurrency management, and serialization, among others. This class allows fine-tuning
/// messaging behavior to better align with specific application requirements, such as adjusting threading models for
/// subscriber message processing, setting message expiry times, and customizing serialization settings.
/// </summary>
/// <remarks>
/// <see cref="MessagingOptions"/> is a pure runtime configuration bag — it is registered through the
/// standard <c>IOptions&lt;T&gt;</c> pipeline. Setup-time state (the service collection, consumer registry,
/// circuit-breaker registry, options-extension list) lives on <see cref="MessagingSetupBuilder"/> so it
/// cannot leak into the runtime instance. The <c>CopyTo</c> below must propagate every public mutable
/// property; a reflection-based test guards against drift.
/// </remarks>
[PublicAPI]
public sealed class MessagingOptions
{
    /// <summary>
    /// The DI key of the <see cref="TimeProvider"/> that messaging's failure waits run on: the in-process retries of a
    /// failed inbox admission, the in-memory transport's redelivery delay, the timeout around each lease renewal, the
    /// wait of a committed publish for room in a full publish channel, the transport publish timeout
    /// (<see cref="TransportPublishTimeout"/>), the messaging core's waits that <see cref="ShutdownTimeout"/> bounds, the
    /// in-memory and RabbitMQ handler drains, and the deletion of Azure Service Bus every-instance subscriptions. The
    /// handler drains of the other broker transports always run in real time.
    /// </summary>
    /// <remarks>
    /// <para>
    /// These waits ride out a store or broker that stopped answering, so they must pass in real time even when a test
    /// host registers a fake app <see cref="TimeProvider"/> and never advances it. <c>AddHeadlessMessaging</c> therefore
    /// registers <see cref="TimeProvider.System"/> under this key, separate from the app clock, and production code
    /// never needs to touch it.
    /// </para>
    /// <para>
    /// A test that wants to step through these waits instead of sleeping registers its own clock under the key, such
    /// as <c>services.AddKeyedSingleton&lt;TimeProvider&gt;(MessagingOptions.BackoffClockServiceKey, fakeClock)</c>.
    /// It replaces the default whether it comes before or after <c>AddHeadlessMessaging</c>.
    /// </para>
    /// </remarks>
    public const string BackoffClockServiceKey = "Headless:Messaging:BackoffClock";

    internal MessagingConventions Conventions { get; set; } = new();

    /// <summary>
    /// Gets or sets the prefix of every message name, such as <c>prod</c> for <c>prod.order-created</c>. Names have no
    /// prefix by default.
    /// </summary>
    /// <remarks>
    /// The framework adds the dot between the prefix and the name. The prefix follows the rules of a message name, so a
    /// value with its own dot at the end, such as <c>prod.</c>, fails startup.
    /// </remarks>
    public string? MessageNamePrefix { get; set; }

    /// <summary>
    /// Gets or sets the version identifier for messages, used to isolate data between different instances or deployments.
    /// This allows multiple instances to coexist without message conflicts. Maximum length is 20 characters.
    /// Default is "v1".
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="Version"/> also acts as the cross-process isolation key for the messaging
    /// distributed-lock resources. The two retry-pickup loops acquire locks named
    /// <c>messaging.publish-retry-{Version}</c> and <c>messaging.receive-retry-{Version}</c>
    /// (see <see cref="Headless.Messaging.Internal.MessagingKeys.PublishRetryResource(string, MessageLane)"/> and
    /// <see cref="Headless.Messaging.Internal.MessagingKeys.ReceiveRetryResource"/>).
    /// </para>
    /// <para>
    /// If two distinct messaging services share a single lock store (for example, two apps pointed
    /// at the same Redis), they MUST set distinct <see cref="Version"/> values — otherwise their
    /// retry processors will fight over the same lock resource and starve each other. The default
    /// <c>"v1"</c> is only safe for a single-service deployment.
    /// </para>
    /// <para>
    /// See also <c>docs/llms/messaging.md</c> for the deployment guidance.
    /// </para>
    /// </remarks>
    public string Version { get; set; } = "v1";

    /// <summary>
    /// Gets or sets how long the storage keeps a successfully processed message before it is automatically deleted.
    /// This helps manage storage by removing old successfully delivered messages.
    /// Default is one day.
    /// </summary>
    /// <remarks>Must be positive, and at most <see cref="int.MaxValue"/> seconds (about 68 years).</remarks>
    public TimeSpan SucceededMessageRetention { get; set; } = TimeSpan.FromDays(1);

    /// <summary>
    /// Gets or sets how long the storage keeps a failed message before it is automatically deleted.
    /// This allows cleanup of old failed messages that exceed the retry threshold.
    /// Default is 15 days.
    /// </summary>
    /// <remarks>Must be positive, and at most <see cref="int.MaxValue"/> seconds (about 68 years).</remarks>
    public TimeSpan FailedMessageRetention { get; set; } = TimeSpan.FromDays(15);

    /// <summary>Minimum lifetime of cleanup receipts from their immutable creation time. Defaults to seven days.</summary>
    /// <remarks>Must be positive. Audit references extend residence; replay does not reset age. Changes apply to existing history.</remarks>
    public TimeSpan InboxCleanupReceiptRetention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>Minimum lifetime of cleanup audit evidence from immutable creation time. Defaults to seven days.</summary>
    /// <remarks>Must be positive. Changes apply to existing history. Deletion removes evidence without releasing generation holds.</remarks>
    public TimeSpan InboxCleanupAuditRetention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>Minimum lifetime of operator receipts. Surviving audit references extend this lifetime. Defaults to thirty days.</summary>
    /// <remarks>Any positive duration is valid. Age uses immutable creation time, including existing history. After physical deletion, an operation ID can be evaluated as a new request.</remarks>
    public TimeSpan InboxOperatorReceiptRetention { get; set; } = TimeSpan.FromDays(30);

    /// <summary>Minimum lifetime of operator audit evidence from immutable creation time. Defaults to ninety days.</summary>
    /// <remarks>Must be positive. Changes apply to existing history. Holds do not pin evidence; deleting evidence does not release holds.</remarks>
    public TimeSpan InboxOperatorAuditRetention { get; set; } = TimeSpan.FromDays(90);

    /// <summary>
    /// Gets or sets the number of concurrent consumer threads for message consumption from the transport.
    /// Higher values increase parallelism but consume more resources; lower values reduce resource usage but may lower throughput.
    /// Default is 1.
    /// </summary>
    public int ConsumerThreadCount { get; set; } = 1;

    /// <summary>
    /// Gets or sets a value indicating whether to enable parallel execution of subscriber methods using an in-memory queue.
    /// When enabled, received messages are buffered in memory and processed concurrently by multiple worker threads.
    /// Use <see cref="SubscriberParallelExecuteThreadCount"/> to configure the number of parallel threads.
    /// Default is false.
    /// </summary>
    public bool EnableSubscriberParallelExecute { get; set; }

    /// <summary>
    /// Gets or sets the number of parallel worker threads for subscriber message execution when <see cref="EnableSubscriberParallelExecute"/> is enabled.
    /// This controls the degree of parallelism when processing subscriber handlers.
    /// Default is the number of logical processors (<see cref="Environment.ProcessorCount"/>).
    /// </summary>
    public int SubscriberParallelExecuteThreadCount { get; set; } = Environment.ProcessorCount;

    /// <summary>
    /// Gets or sets a multiplier factor for determining the in-memory buffer capacity when <see cref="EnableSubscriberParallelExecute"/> is enabled.
    /// The actual buffer capacity is calculated as: <c>SubscriberParallelExecuteThreadCount × SubscriberParallelExecuteBufferFactor</c>.
    /// This controls how many messages can be queued before blocking new incoming messages.
    /// Default is 1.
    /// </summary>
    public int SubscriberParallelExecuteBufferFactor { get; set; } = 1;

    /// <summary>
    /// Gets or sets a value indicating whether stored messages are sent side by side, without an order.
    /// When disabled, the next send starts once the broker accepted the previous one, so messages leave the host in the
    /// order they were handed over, while up to 8 accepted messages are still being marked as sent in storage. A host
    /// that dies then leaves those messages unmarked, and they are sent again.
    /// Enable it only when one broker round trip per message limits throughput and no consumer needs the send order.
    /// Default is false.
    /// </summary>
    public bool EnablePublishParallelSend { get; set; }

    /// <summary>
    /// Gets or sets the number of sends that may be in flight at once when <see cref="EnablePublishParallelSend"/> is enabled.
    /// A slot frees as soon as its send completes, so one slow send does not hold the others back.
    /// When null, the width is automatically calculated using a logarithmic formula based on channel capacity.
    /// The automatic calculation uses: Math.Min(500, Math.Max(10, (int)Math.Log2(channelSize) * 10)).
    /// Use this property to override the automatic calculation for custom tuning.
    /// Valid range: 1-500. Values outside this range will be clamped.
    /// Default is null (auto-calculate).
    /// </summary>
    public int? PublishBatchSize { get; set; }

    /// <summary>
    /// Gets or sets how long the cleanup pauses after a pass that finds nothing more to delete. A pass deletes expired
    /// messages, inbox audits, and inbox receipts from the message storage. Default is 5 minutes.
    /// </summary>
    /// <remarks>
    /// Must not be negative, and must not exceed the longest wait a .NET timer accepts (about 49.7 days). Zero cleans
    /// again as soon as a pass ends.
    /// </remarks>
    public TimeSpan CleanupInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Gets or sets the maximum number of delayed or failed messages to fetch in a single scheduler cycle.
    /// Larger batches improve throughput but consume more memory; smaller batches reduce memory usage but may lower throughput.
    /// Default is 1,000.
    /// </summary>
    public int SchedulerBatchSize { get; set; } = 1000;

    /// <summary>
    /// Gets or sets the maximum number of messages leased in a single retry-pickup batch.
    /// Larger batches process more per cycle but increase memory and lock contention; smaller batches
    /// reduce contention but may lower retry throughput. Default is 200.
    /// </summary>
    public int RetryBatchSize { get; set; } = 200;

    /// <summary>Delay before probing a missing inbox registration again. Defaults to five minutes.</summary>
    /// <remarks>Must be positive. Deferral releases the exact attempt without consuming failure retries. This delay is not a recovery deadline.</remarks>
    public TimeSpan OrphanProbeInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Maximum known orphans claimed per lane per retry cycle, independently of the ordinary retry batch. Defaults to 10.</summary>
    /// <remarks>Valid values are 1 through 100,000. Known orphans are excluded from ordinary retry pickup.</remarks>
    public int OrphanProbeBatchSize { get; set; } = 10;

    /// <summary>
    /// How long a stored message waits for a host that runs its runtime subscription before it ends as failed. Defaults
    /// to 24 hours.
    /// </summary>
    /// <remarks>
    /// Must be positive and at most 3,650 days. A runtime subscription exists only on the hosts that attached it, so when
    /// its host stops, a message that still has a retry due waits in the store without spending a retry and runs on the
    /// next host that attaches the subscription. The wait counts from the message's due time. When a host runs another
    /// message under the same identity, it also counts from when the message was stored.
    /// </remarks>
    public TimeSpan MissingSubscriptionTimeout { get; set; } = TimeSpan.FromHours(24);

    /// <summary>
    /// Gets the JSON serialization options used for message content serialization and deserialization.
    /// Customize this to control JSON formatting, naming policies, converters, and other serialization behavior.
    /// </summary>
    /// <remarks>
    /// Starts from <see cref="JsonConstants.CreateStorageJsonOptions"/>. A message outlives the code that wrote it and
    /// is read by consumers deployed on their own schedule, so a member a consumer does not know yet is skipped rather
    /// than failing the message, nulls are written so required constructor parameters read back, and a repeated
    /// property is refused.
    /// </remarks>
    public JsonSerializerOptions JsonSerializerOptions { get; } = JsonConstants.CreateStorageJsonOptions();

    /// <summary>
    /// Gets or sets a value indicating whether to use distributed storage locking when retrying failed messages.
    /// When enabled, each retry quadrant takes a messaging-keyed distributed lock before its claim, so one replica
    /// claims it per tick. The claim already skips rows another replica holds and leases what it returns, so the lock
    /// adds no exclusion: it trades backlog drain rate (replicas take turns) and a lock round trip per tick for one
    /// claim per quadrant across the fleet. Message delivery remains at-least-once and consumers must stay idempotent.
    /// Default is false.
    /// </summary>
    public bool UseStorageLock { get; set; }

    /// <summary>
    /// Gets a value indicating whether publish calls require a resolved tenant identifier.
    /// When <see langword="true"/>, the publish wrapper rejects calls where neither
    /// <see cref="MessageOptions.TenantId"/> nor the ambient <c>ICurrentTenant.Id</c> resolves a
    /// tenant, throwing <see cref="MissingTenantContextException"/>. Sibling of the EF write guard
    /// (#234) and the HTTP authorization requirement for cross-layer tenant safety.
    /// </summary>
    /// <remarks>
    /// Enabled through <c>HeadlessTenancyBuilder.Messaging(m => m.RequireTenantOnPublish())</c>.
    /// Defaults to <see langword="false"/>. Background workers and
    /// <c>IHostedService</c> callers without an ambient request scope must wrap publishes in
    /// <c>using (currentTenant.Change(tenantId))</c> or set <see cref="MessageOptions.TenantId"/>
    /// explicitly when this flag is enabled.
    /// </remarks>
    public bool TenantContextRequired { get; internal set; }

    /// <summary>
    /// Gets or sets a value indicating whether publishing captures the ambient
    /// <see cref="System.Globalization.CultureInfo.CurrentCulture"/> and
    /// <see cref="System.Globalization.CultureInfo.CurrentUICulture"/> into the <c>headless-culture</c> and
    /// <c>headless-ui-culture</c> headers when no explicit override is supplied. Defaults to <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// Setting this to <see langword="false"/> disables automatic ambient capture on publish; explicit
    /// <see cref="MessageOptions.Culture"/> and <see cref="MessageOptions.UICulture"/> overrides still apply, and
    /// incoming messages carrying culture headers are still restored on consume.
    /// </remarks>
    public bool PropagateCulture { get; set; } = true;

    /// <summary>
    /// Gets or sets the maximum time the framework waits for a transport publish before treating it as a failed attempt.
    /// Default is 10 seconds.
    /// </summary>
    /// <remarks>
    /// Host shutdown does not cancel a send already handed to the transport: this timeout alone bounds its confirm wait.
    /// Some broker clients do not fully honor cancellation while publishing; this timeout is the framework-level bound
    /// for cooperative transports.
    /// </remarks>
    public TimeSpan TransportPublishTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets or sets the ADO.NET command timeout applied by SQL-backed messaging storage providers.
    /// Default is 30 seconds.
    /// </summary>
    /// <remarks>
    /// Terminal state writes intentionally use <see cref="CancellationToken.None"/> after cancellation
    /// classification so shutdown cannot orphan a final state transition. This timeout is the wall-clock
    /// safety net for those commands.
    /// </remarks>
    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets the maximum end-to-end time messaging shutdown waits for background loops and
    /// in-flight handlers to observe cancellation. Default is 30 seconds.
    /// </summary>
    /// <remarks>
    /// The deadline runs on the clock registered under <see cref="BackoffClockServiceKey"/>, so it passes in real time
    /// even when the host's app <see cref="TimeProvider"/> is a fake that never advances.
    /// One monotonic deadline first closes broker and retry pickup, then drains locally accepted work,
    /// concurrent consumer-client disposal, provider-specific in-flight handlers, and dispatcher loops.
    /// When the deadline expires, remaining cleanup continues fault-observed in the background so host
    /// shutdown can proceed. Configure the outer host or orchestrator termination grace above this value;
    /// an earlier process kill intentionally falls back to normal lease-expiry recovery.
    /// </remarks>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets how long one <see cref="IOnSubscriptionEstablished"/> hook may run before the framework stops
    /// waiting for it. Default is 30 seconds.
    /// </summary>
    /// <remarks>
    /// Host startup waits for the hooks of every every-instance subscription, so a hook that never returns would
    /// otherwise hold startup forever. When the bound expires the hook's token is canceled, the expiry is logged, and
    /// startup and later establishments continue without it.
    /// </remarks>
    public TimeSpan SubscriptionEstablishedTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets the cadence of the dead-owner recovery reconcile backstop.
    /// </summary>
    /// <remarks>
    /// The dead-owner recovery bridge reclaims orphaned outbox/inbox rows on two triggers: a low-latency
    /// <c>NodeLeft</c> membership-watch path and this periodic liveness-snapshot reconcile. The reconcile is
    /// the authoritative backstop that catches any death missed while the watch loop was not subscribed; the
    /// watch path is best-effort acceleration. Defaults to <see langword="null"/>, which means half the coordination
    /// <c>DeadRetentionWindow</c> (15 seconds with default coordination options): relational providers keep a dead
    /// identity observable for only that window, so a slower reconcile could miss it and leave its rows to wait for
    /// their lease to expire. An explicit value above that ceiling is clamped to it with a warning.
    /// </remarks>
    public TimeSpan? DeadNodeReconcileInterval { get; set; }

    /// <summary>
    /// Gets or sets how long a polling consumer client waits for messages before it polls again. Default is 1 second.
    /// </summary>
    /// <remarks>
    /// Each consumer client receives this value as its listening timeout. Kafka and the in-memory transport treat it as
    /// a wait bound: one poll blocks up to this long and returns as soon as a message arrives, so it does not delay
    /// delivery, and a longer value only slows the reaction to cancellation and shutdown. Redis Streams and Amazon SQS
    /// wait this long after a poll that returned nothing, so it sets an idle consumer's load: Redis reads every
    /// subscribed stream once per interval (an <c>XREADGROUP</c> plus a consumer-group check per stream), so 100
    /// milliseconds costs ten times the idle Redis load of the 1-second default. A Redis publish wakes the waiting
    /// consumer at once unless its wake-ups are turned off; without them, and on SQS, the interval is also an idle
    /// consumer's delivery latency. Push-based
    /// transports such as RabbitMQ and Azure Service Bus ignore it. Must be greater than zero and no more
    /// than 30 seconds.
    /// </remarks>
    public TimeSpan ConsumerPollTimeout { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Gets or sets how long the delayed-message processor waits between polls of storage for delayed messages that
    /// are about to come due. Default is 60 seconds.
    /// </summary>
    /// <remarks>
    /// A delayed message published by this host is scheduled in memory at once; the poll is what schedules delayed
    /// messages that outlived a restart or were stored by another host. Each poll claims messages due within the next
    /// two minutes, so the interval must be no more than two minutes or a message could come due between polls
    /// without being claimed. A shorter interval costs one storage query per poll per outbox. Must be greater than
    /// zero.
    /// </remarks>
    public TimeSpan DelayedMessagePollInterval { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Gets or sets how often the backlog sampler reads the pending outbox and inbox rows for the
    /// <c>headless.messaging.backlog.pending</c> and <c>headless.messaging.backlog.oldest_age</c> gauges. Defaults to
    /// <see langword="null"/>, which turns the sampler off.
    /// </summary>
    /// <remarks>
    /// Each tick costs one <see cref="IMonitoringApi.GetBacklogAsync"/> query on the primary storage and one on each
    /// additional outbox; the gauges report the last sample and never query storage themselves, so a metrics scrape
    /// adds no load. The first sample is taken one interval after the host starts, and the gauges report nothing
    /// before it. A failed sample is logged and the gauges keep the last good one. Must be at least one second.
    /// </remarks>
    public TimeSpan? BacklogSamplingInterval { get; set; }

    /// <summary>
    /// Gets or sets the inbox guarantee required for durable consumers. Defaults to
    /// <see cref="InboxGuarantee.Transactional"/>; selecting a weaker guarantee is an explicit opt-down.
    /// </summary>
    public InboxGuarantee MinimumInboxGuarantee { get; set; } = InboxGuarantee.Transactional;

    /// <summary>
    /// Gets or sets the delivery mode inherited by publications without a per-call override. Defaults to
    /// <see cref="DeliveryMode.Durable"/>: every default publish is stored before dispatch and the relay
    /// dispatches it. Select <see cref="DeliveryMode.Direct"/> to make fire-and-forget the host default.
    /// </summary>
    public DeliveryMode DefaultDeliveryMode { get; set; } = DeliveryMode.Durable;

    /// <summary>
    /// Gets or sets an optional bound on the received body bytes persisted in a poison-on-arrival
    /// row's <c>data:</c> URI, measured before base64 encoding. <see langword="null"/> stores the
    /// whole body unconditionally (legacy behavior). Default is 1 MB.
    /// </summary>
    /// <remarks>
    /// <para>
    /// At or below the cap the whole body is stored. Past the cap a prefix is stored with a
    /// <c>truncated</c> marker in the data URI media type; beyond four times the cap the body is
    /// omitted entirely and only the headers are persisted.
    /// </para>
    /// <para>
    /// Poison rows are built from the received envelope, whose size an external producer controls -
    /// a size-triggered reject must not amplify an oversized delivery into storage. Truncation is
    /// lossy by design; replay such rows from the broker, not from storage.
    /// </para>
    /// </remarks>
    public int? MaxPoisonEnvelopeBytes { get; set; } = 1024 * 1024;

    /// <summary>
    /// Gets the global circuit breaker configuration that applies to every consumer.
    /// Individual consumers may override specific properties via
    /// <see cref="ConsumerTuningBuilder.CircuitBreaker"/>.
    /// </summary>
    public CircuitBreakerOptions CircuitBreaker { get; } = new();

    /// <summary>
    /// Gets retry policy configuration for inline and persisted retries. Mutate the returned
    /// instance's properties; the property itself is get-only and cannot be replaced.
    /// </summary>
    /// <remarks>
    /// The non-null guarantee is enforced by <c>MessagingOptionsValidator</c> via
    /// <c>ValidateOnStart()</c>; the property never observes a null value at runtime for callers
    /// going through the standard <c>IOptions&lt;T&gt;</c> pipeline.
    /// </remarks>
    public RetryPolicyOptions RetryPolicy { get; } = new();

    /// <summary>
    /// Gets the retry processor configuration that controls adaptive polling and backpressure behavior
    /// when the circuit breaker is engaged.
    /// </summary>
    public RetryProcessorOptions RetryProcessor { get; } = new();

    /// <summary>
    /// Gets the request/reply configuration: the default request timeout and whether fault replies carry exception
    /// details. It takes effect once the host enables requests with <see cref="MessagingSetupBuilder.AddRequestReply"/>
    /// or declares a responder.
    /// </summary>
    public RequestReplyOptions RequestReply { get; } = new();

    /// <summary>
    /// The failure policy of a competing consumer that neither declares one nor has one tuned: 2 immediate retries, then
    /// 5 delayed retries from 30 seconds capped at 15 minutes, and no fail rules.
    /// </summary>
    internal static FailurePolicyDefinition FrameworkDefaultFailurePolicy { get; } =
        new FailurePolicyBuilder().Immediate(2).Delayed(5, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(15)).Build();

    /// <summary>
    /// The host's default consumer failure policy, set through <see cref="MessagingSetupBuilder.DefaultFailurePolicy{TPolicy}"/>
    /// or <see cref="MessagingSetupBuilder.DefaultFailurePolicy(Action{FailurePolicyBuilder})"/>. A competing consumer
    /// without a declared or tuned policy, and every competing runtime subscription, uses it.
    /// </summary>
    internal FailurePolicyDefinition DefaultFailurePolicy { get; set; } = FrameworkDefaultFailurePolicy;

    /// <summary>
    /// Copies all public and internal-settable runtime properties of this instance to <paramref name="target"/>.
    /// Also copies nested options via their own <c>CopyTo</c> methods and replicates collection state.
    /// </summary>
    /// <remarks>
    /// MAINTENANCE NOTE: any new public mutable property added to <see cref="MessagingOptions"/> must be
    /// added here. The reflection-based drift test in <c>MessagingOptionsCopyToTests</c> will fail otherwise.
    /// </remarks>
    internal void CopyTo(MessagingOptions target)
    {
        target.MessageNamePrefix = MessageNamePrefix;
        target.Version = Version;
        target.Conventions = Conventions;
        target.SucceededMessageRetention = SucceededMessageRetention;
        target.FailedMessageRetention = FailedMessageRetention;
        target.InboxCleanupReceiptRetention = InboxCleanupReceiptRetention;
        target.InboxCleanupAuditRetention = InboxCleanupAuditRetention;
        target.InboxOperatorReceiptRetention = InboxOperatorReceiptRetention;
        target.InboxOperatorAuditRetention = InboxOperatorAuditRetention;
        target.ConsumerThreadCount = ConsumerThreadCount;
        target.EnableSubscriberParallelExecute = EnableSubscriberParallelExecute;
        target.SubscriberParallelExecuteThreadCount = SubscriberParallelExecuteThreadCount;
        target.SubscriberParallelExecuteBufferFactor = SubscriberParallelExecuteBufferFactor;
        target.EnablePublishParallelSend = EnablePublishParallelSend;
        target.PublishBatchSize = PublishBatchSize;
        target.CleanupInterval = CleanupInterval;
        target.SchedulerBatchSize = SchedulerBatchSize;
        target.RetryBatchSize = RetryBatchSize;
        target.OrphanProbeInterval = OrphanProbeInterval;
        target.OrphanProbeBatchSize = OrphanProbeBatchSize;
        target.MissingSubscriptionTimeout = MissingSubscriptionTimeout;
        target.UseStorageLock = UseStorageLock;
        target.TenantContextRequired = TenantContextRequired;
        target.PropagateCulture = PropagateCulture;
        target.TransportPublishTimeout = TransportPublishTimeout;
        target.CommandTimeout = CommandTimeout;
        target.ShutdownTimeout = ShutdownTimeout;
        target.SubscriptionEstablishedTimeout = SubscriptionEstablishedTimeout;
        target.DeadNodeReconcileInterval = DeadNodeReconcileInterval;
        target.ConsumerPollTimeout = ConsumerPollTimeout;
        target.DelayedMessagePollInterval = DelayedMessagePollInterval;
        target.BacklogSamplingInterval = BacklogSamplingInterval;
        target.MinimumInboxGuarantee = MinimumInboxGuarantee;
        target.DefaultDeliveryMode = DefaultDeliveryMode;
        target.MaxPoisonEnvelopeBytes = MaxPoisonEnvelopeBytes;
        target.DefaultFailurePolicy = DefaultFailurePolicy;
        _CopyJsonSerializerOptions(JsonSerializerOptions, target.JsonSerializerOptions);
        RetryPolicy.CopyTo(target.RetryPolicy);
        CircuitBreaker.CopyTo(target.CircuitBreaker);
        RetryProcessor.CopyTo(target.RetryProcessor);
        RequestReply.CopyTo(target.RequestReply);
    }

    /// <summary>
    /// Copies the mutable fields of <paramref name="source"/> onto <paramref name="target"/>.
    /// Required because <see cref="JsonSerializerOptions"/> is a get-only property — we can't
    /// swap the reference, so we copy the user-configured fields onto the DI-resolved instance.
    /// </summary>
    private static void _CopyJsonSerializerOptions(JsonSerializerOptions source, JsonSerializerOptions target)
    {
        target.AllowDuplicateProperties = source.AllowDuplicateProperties;
        target.AllowOutOfOrderMetadataProperties = source.AllowOutOfOrderMetadataProperties;
        target.AllowTrailingCommas = source.AllowTrailingCommas;
        target.DefaultBufferSize = source.DefaultBufferSize;
        target.DefaultIgnoreCondition = source.DefaultIgnoreCondition;
        target.DictionaryKeyPolicy = source.DictionaryKeyPolicy;
        target.Encoder = source.Encoder;
        target.IgnoreReadOnlyFields = source.IgnoreReadOnlyFields;
        target.IgnoreReadOnlyProperties = source.IgnoreReadOnlyProperties;
        target.IncludeFields = source.IncludeFields;
        target.IndentCharacter = source.IndentCharacter;
        target.IndentSize = source.IndentSize;
        target.InferClosedTypePolymorphism = source.InferClosedTypePolymorphism;
        target.MaxDepth = source.MaxDepth;
        target.NewLine = source.NewLine;
        target.NumberHandling = source.NumberHandling;
        target.PreferredObjectCreationHandling = source.PreferredObjectCreationHandling;
        target.PropertyNameCaseInsensitive = source.PropertyNameCaseInsensitive;
        target.PropertyNamingPolicy = source.PropertyNamingPolicy;
        target.ReadCommentHandling = source.ReadCommentHandling;
        target.ReferenceHandler = source.ReferenceHandler;
        target.RespectNullableAnnotations = source.RespectNullableAnnotations;
        target.RespectRequiredConstructorParameters = source.RespectRequiredConstructorParameters;
        target.TypeInfoResolver = source.TypeInfoResolver;
        target.UnknownTypeHandling = source.UnknownTypeHandling;
        target.UnmappedMemberHandling = source.UnmappedMemberHandling;
        target.WriteIndented = source.WriteIndented;

        // The target starts with the default converters too; adding the source's on top would register them twice.
        target.Converters.Clear();

        foreach (var converter in source.Converters)
        {
            target.Converters.Add(converter);
        }

        target.TypeClassifiers.Clear();

        foreach (var classifier in source.TypeClassifiers)
        {
            target.TypeClassifiers.Add(classifier);
        }

        foreach (var modifier in source.TypeInfoResolverChain)
        {
            if (!ReferenceEquals(modifier, source.TypeInfoResolver))
            {
                target.TypeInfoResolverChain.Add(modifier);
            }
        }
    }

    internal string ApplyMessageNamePrefix(string messageName)
    {
        Argument.IsNotNullOrWhiteSpace(messageName);

        return string.IsNullOrWhiteSpace(MessageNamePrefix) ? messageName : $"{MessageNamePrefix}.{messageName}";
    }

    internal static void ValidateMessageName(string messageName) =>
        MessageContractRules.ValidateMessageName(messageName);

    internal static string ValidateContractVersion(string contractVersion) =>
        MessageContractRules.ValidateContractVersion(contractVersion);

    internal ConsumerMetadata CreateConsumerMetadata(
        Type consumerType,
        Type messageType,
        string? mappedMessageName,
        string consumerIdentity,
        string messageContractVersion,
        MessageLane lane
    )
    {
        if (string.IsNullOrWhiteSpace(consumerIdentity))
        {
            throw new MessagingConfigurationException(
                $"Durable consumer {consumerType.FullName ?? consumerType.Name} requires an explicit stable consumer identity."
            );
        }

        if (consumerIdentity.Length > ConsumerMetadata.ConsumerIdentityMaxLength)
        {
            throw new MessagingConfigurationException(
                $"Durable consumer {consumerType.FullName ?? consumerType.Name} requires a consumer identity of at most {ConsumerMetadata.ConsumerIdentityMaxLength} characters."
            );
        }

        string validatedMessageContractVersion;
        try
        {
            validatedMessageContractVersion = ValidateContractVersion(messageContractVersion);
        }
        catch (ArgumentException exception)
        {
            throw new MessagingConfigurationException(
                $"Durable consumer {consumerType.FullName ?? consumerType.Name} requires a valid message contract version.",
                exception
            );
        }

        var resolvedMessageName = mappedMessageName ?? Conventions.GetMessageName(messageType);

        return new ConsumerMetadata(
            messageType,
            consumerType,
            ApplyMessageNamePrefix(resolvedMessageName),
            Concurrency: 1,
            lane,
            consumerIdentity,
            validatedMessageContractVersion
        );
    }
}

internal sealed class MessagingOptionsValidator : AbstractValidator<MessagingOptions>
{
    // A message's expiry is the current time plus the retention, so an unbounded value would overflow the timestamp on
    // the first message it applies to instead of at startup.
    private static readonly TimeSpan _MaxMessageRetention = TimeSpan.FromSeconds(int.MaxValue);

    // The longest delay Task.Delay accepts. A longer interval would throw on every cleanup pass.
    private static readonly TimeSpan _MaxCleanupInterval = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    public MessagingOptionsValidator(IMiddlewareDescriptorRegistry? middlewareDescriptorRegistry = null)
    {
        RuleFor(x => x.SucceededMessageRetention).GreaterThan(TimeSpan.Zero).LessThanOrEqualTo(_MaxMessageRetention);
        RuleFor(x => x.FailedMessageRetention).GreaterThan(TimeSpan.Zero).LessThanOrEqualTo(_MaxMessageRetention);
        RuleFor(x => x.CleanupInterval).GreaterThanOrEqualTo(TimeSpan.Zero).LessThanOrEqualTo(_MaxCleanupInterval);
        RuleFor(x => x.InboxCleanupReceiptRetention).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.InboxCleanupAuditRetention).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.InboxOperatorReceiptRetention).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.InboxOperatorAuditRetention).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.RetryPolicy)
            .NotNull()
            .WithMessage("RetryPolicy must not be null.")
            .SetValidator(new RetryPolicyOptionsValidator());
        RuleFor(x => x.RequestReply).SetValidator(new RequestReplyOptionsValidator());
        RuleFor(x => x.TransportPublishTimeout)
            .GreaterThan(TimeSpan.Zero)
            .WithMessage("TransportPublishTimeout must be greater than zero.")
            .LessThanOrEqualTo(TimeSpan.FromMinutes(5))
            .WithMessage("TransportPublishTimeout must not exceed 5 minutes.");
        RuleFor(x => x.CommandTimeout)
            .GreaterThan(TimeSpan.Zero)
            .WithMessage("CommandTimeout must be greater than zero.")
            .LessThanOrEqualTo(TimeSpan.FromMinutes(5))
            .WithMessage("CommandTimeout must not exceed 5 minutes.");
        RuleFor(x => x.ShutdownTimeout)
            .GreaterThan(TimeSpan.Zero)
            .WithMessage("ShutdownTimeout must be greater than zero.")
            .LessThanOrEqualTo(TimeSpan.FromMinutes(5))
            .WithMessage("ShutdownTimeout must not exceed 5 minutes.");
        RuleFor(x => x.SubscriptionEstablishedTimeout)
            .GreaterThan(TimeSpan.Zero)
            .WithMessage("SubscriptionEstablishedTimeout must be greater than zero.")
            .LessThanOrEqualTo(TimeSpan.FromMinutes(5))
            .WithMessage("SubscriptionEstablishedTimeout must not exceed 5 minutes.");
        // The upper bound is not validated here: it comes from the coordination options, so the reclaimer clamps it.
        RuleFor(x => x.DeadNodeReconcileInterval)
            .GreaterThan(TimeSpan.Zero)
            .When(x => x.DeadNodeReconcileInterval.HasValue)
            .WithMessage("DeadNodeReconcileInterval must be greater than zero when set.");
        // Kafka blocks in one poll for the whole timeout without observing cancellation, so a long value would hold
        // shutdown; the bound keeps it inside the default ShutdownTimeout.
        RuleFor(x => x.ConsumerPollTimeout)
            .GreaterThan(TimeSpan.Zero)
            .WithMessage("ConsumerPollTimeout must be greater than zero.")
            .LessThanOrEqualTo(TimeSpan.FromSeconds(30))
            .WithMessage("ConsumerPollTimeout must not exceed 30 seconds.");
        RuleFor(x => x.DelayedMessagePollInterval)
            .GreaterThan(TimeSpan.Zero)
            .WithMessage("DelayedMessagePollInterval must be greater than zero.")
            .LessThanOrEqualTo(RelationalDataStorage.DelayedMessageLookahead)
            .WithMessage("DelayedMessagePollInterval must not exceed 2 minutes, the window each poll claims ahead.");
        // Every tick is a storage query per outbox, so a sub-second cadence would load the database for no reading a
        // metrics pipeline can use.
        RuleFor(x => x.BacklogSamplingInterval)
            .GreaterThanOrEqualTo(TimeSpan.FromSeconds(1))
            .When(x => x.BacklogSamplingInterval.HasValue)
            .WithMessage("BacklogSamplingInterval must be at least one second when set.");
        RuleFor(x => x.DefaultDeliveryMode).IsInEnum();
        RuleFor(x => x.MinimumInboxGuarantee)
            .IsInEnum()
            .WithMessage("MinimumInboxGuarantee must be a defined inbox guarantee.");
        // Every name is validated before the prefix joins it, and nothing validates the joined name, so a bad prefix
        // would move every message to an address nobody chose instead of failing.
        RuleFor(x => x.MessageNamePrefix)
            .Must(prefix => MessageContractRules.FindMessageNameError(prefix!) is null)
            .When(x => !string.IsNullOrWhiteSpace(x.MessageNamePrefix))
            .WithMessage(
                "MessageNamePrefix '{PropertyValue}' breaks the message-name rules: at most 255 letters, digits, dots, hyphens, and underscores, with no dot at the start, at the end, or beside another. The framework adds the dot between the prefix and the name."
            );
        // #2 — Version is persisted as a literal into a VARCHAR(20)/nvarchar(20) column by the SQL
        // storage providers; reject >20 chars at startup instead of failing every outbox insert at runtime.
        RuleFor(x => x.Version)
            .NotEmpty()
            .WithMessage("Version must not be empty.")
            .MaximumLength(20)
            .WithMessage("Version must not exceed 20 characters (it is stored in a VARCHAR(20) column).");
        RuleFor(x => x.ConsumerThreadCount)
            .InclusiveBetween(1, 1024)
            .WithMessage("ConsumerThreadCount must be between 1 and 1024.");
        RuleFor(x => x.SubscriberParallelExecuteThreadCount)
            .InclusiveBetween(1, 1024)
            .WithMessage("SubscriberParallelExecuteThreadCount must be between 1 and 1024.");
        RuleFor(x => x.SubscriberParallelExecuteBufferFactor)
            .InclusiveBetween(1, 1024)
            .WithMessage("SubscriberParallelExecuteBufferFactor must be between 1 and 1024.");
        RuleFor(x => x)
            .Must(options =>
                (long)options.SubscriberParallelExecuteThreadCount * options.SubscriberParallelExecuteBufferFactor
                <= 100_000
            )
            .WithName(nameof(MessagingOptions.SubscriberParallelExecuteBufferFactor))
            .WithMessage("Subscriber parallel buffer capacity must not exceed 100,000.");
        RuleFor(x => x.SchedulerBatchSize)
            .InclusiveBetween(1, 100_000)
            .WithMessage("SchedulerBatchSize must be between 1 and 100,000.");
        RuleFor(x => x.RetryBatchSize)
            .InclusiveBetween(1, 100_000)
            .WithMessage("RetryBatchSize must be between 1 and 100,000.");
        RuleFor(x => x).Custom((_, _) => _ValidateMiddlewareDescriptors(middlewareDescriptorRegistry));
        RuleFor(x => x.OrphanProbeInterval).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.OrphanProbeBatchSize).InclusiveBetween(1, 100_000);
        // The stores subtract the limit from their clock, so a value near TimeSpan.MaxValue would leave the range of a
        // database instant and fail every retry pickup.
        RuleFor(x => x.MissingSubscriptionTimeout)
            .GreaterThan(TimeSpan.Zero)
            .LessThanOrEqualTo(TimeSpan.FromDays(3650));
        RuleFor(x => x.MaxPoisonEnvelopeBytes)
            .GreaterThan(0)
            .When(x => x.MaxPoisonEnvelopeBytes.HasValue)
            .WithMessage("MaxPoisonEnvelopeBytes must be greater than zero when set.");
        // The dispatch lease must outlast one publish's whole inline burst, or another node reclaims a row that is
        // still publishing and sends it twice. A null policy or strategy is reported by its own rule.
        RuleFor(x => x)
            .Must(options =>
                options.RetryPolicy?.RetryStrategy is not { } strategy
                || options.RetryPolicy.DispatchTimeout > _WorstCaseInlinePublishBurst(options, strategy)
            )
            .OverridePropertyName(
                $"{nameof(MessagingOptions.RetryPolicy)}.{nameof(RetryPolicyOptions.DispatchTimeout)}"
            )
            .WithMessage(options =>
                $"RetryPolicy.DispatchTimeout ({options.RetryPolicy.DispatchTimeout}) must exceed the worst-case inline publish burst ({_WorstCaseInlinePublishBurst(options, options.RetryPolicy.RetryStrategy)}): (RetryStrategy.MaxRetryAttempts + 1) × TransportPublishTimeout ({options.TransportPublishTimeout}) plus the nominal retry delays."
            );
    }

    /// <summary>
    /// The longest one publish's inline burst can hold its dispatch lease: every attempt may run the full
    /// <see cref="MessagingOptions.TransportPublishTimeout"/>, and each retry first waits its nominal backoff capped
    /// at <c>MaxDelay</c>. Jitter and a custom <c>DelayGenerator</c> are left out because neither has a static bound,
    /// so the bound uses the configured nominal backoff only. Saturates at <see cref="TimeSpan.MaxValue"/>.
    /// </summary>
    private static TimeSpan _WorstCaseInlinePublishBurst(MessagingOptions options, RetryStrategyOptions strategy)
    {
        // Doubles absorb out-of-range inputs (their own rules reject them) without overflowing or looping per retry.
        double retries = Math.Max(0, strategy.MaxRetryAttempts);
        var ticks =
            ((retries + 1) * options.TransportPublishTimeout.Ticks) + _NominalRetryDelayTicks(strategy, retries);

        return double.IsNaN(ticks) || ticks >= TimeSpan.MaxValue.Ticks
            ? TimeSpan.MaxValue
            : TimeSpan.FromTicks((long)ticks);
    }

    private static double _NominalRetryDelayTicks(RetryStrategyOptions strategy, double retries)
    {
        double delay = Math.Max(0, strategy.Delay.Ticks);
        var cap = strategy.MaxDelay is { } maxDelay ? Math.Max(0, maxDelay.Ticks) : double.PositiveInfinity;
        if (retries == 0 || delay == 0)
        {
            return 0;
        }

        // Polly spaces retry i (zero-based) by Delay, Delay·(i+1), or Delay·2^i, each capped at MaxDelay. The terms
        // only grow, so the first `uncapped` retries sum in closed form and every later one waits exactly the cap.
        double uncapped;
        double uncappedSum;
        switch (strategy.BackoffType)
        {
            case DelayBackoffType.Linear:
                uncapped = Math.Min(retries, Math.Floor(cap / delay));
                uncappedSum = delay * uncapped * (uncapped + 1) / 2;
                break;
            case DelayBackoffType.Exponential:
                uncapped = cap < delay ? 0 : Math.Min(retries, Math.Floor(Math.Log2(cap / delay)) + 1);
                uncappedSum = delay * (Math.Pow(2, uncapped) - 1);
                break;
            default:
                uncapped = cap < delay ? 0 : retries;
                uncappedSum = delay * uncapped;
                break;
        }

        var capped = retries - uncapped;
        return capped > 0 ? uncappedSum + (capped * cap) : uncappedSum;
    }

    private static void _ValidateMiddlewareDescriptors(IMiddlewareDescriptorRegistry? registry)
    {
        if (registry is null)
        {
            return;
        }

        foreach (var descriptor in registry.Descriptors)
        {
            if (descriptor.Scope != MiddlewareScope.Bus || !_IsTypedContext(descriptor.ContextType))
            {
                continue;
            }

            throw new MessagingConfigurationException(
                $"Middleware `{descriptor.MiddlewareType.FullName}` is registered at bus scope but declares typed context `{descriptor.ContextType.FullName}`. Typed middleware must use AddConsumeMiddlewareFor<...>(lane) or AddPublishMiddlewareFor<...>(lane)."
            );
        }
    }

    private static bool _IsTypedContext(Type contextType)
    {
        return contextType.IsGenericType
            && (
                contextType.GetGenericTypeDefinition() == typeof(ConsumeContext<>)
                || contextType.GetGenericTypeDefinition() == typeof(PublishContext<>)
            );
    }
}
