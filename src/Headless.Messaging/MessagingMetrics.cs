// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Headless.Messaging.Internal;
using Headless.Messaging.Processor;

namespace Headless.Messaging;

/// <summary>
/// OpenTelemetry metric instruments for messaging operations, on the host meter named
/// <see cref="MessagingDiagnostics.SourceName"/>. The client and processing instruments are the OpenTelemetry messaging
/// semantic-convention metrics (<c>messaging.client.sent.messages</c>, <c>messaging.client.consumed.messages</c>,
/// <c>messaging.client.operation.duration</c>, <c>messaging.process.duration</c>) with their standard attributes; a
/// failed operation is recorded on the same instrument with <c>error.type</c>. Instruments the conventions do not
/// define are namespaced <c>headless.messaging.*</c>, so the <c>messaging.*</c> namespace only ever carries
/// convention names.
/// </summary>
/// <remarks>
/// Instruments are created directly on the <see cref="Meter"/> (rather than through a source generator) so the
/// hot-path early-out can read each instrument's <c>Enabled</c> flag and short-circuit before building a
/// <see cref="TagList"/> when no listener is attached.
/// </remarks>
internal sealed class MessagingMetrics
{
    // --- Instrument names -------------------------------------------------------------------------------------

    internal const string ClientSentMessagesName = "messaging.client.sent.messages";
    internal const string ClientConsumedMessagesName = "messaging.client.consumed.messages";
    internal const string ClientOperationDurationName = "messaging.client.operation.duration";
    internal const string ProcessDurationName = "messaging.process.duration";
    internal const string PersistenceDurationName = "headless.messaging.persistence.duration";
    internal const string MessageBodySizeName = "headless.messaging.message.body.size";
    internal const string InboxDuplicatesName = "headless.messaging.inbox.duplicates";
    internal const string InboxAttemptsName = "headless.messaging.inbox.attempts";
    internal const string InboxRecoveriesName = "headless.messaging.inbox.recoveries";
    internal const string InboxTerminalName = "headless.messaging.inbox.terminal";
    internal const string InboxReplaysName = "headless.messaging.inbox.replays";
    internal const string InboxRetentionName = "headless.messaging.inbox.retention";
    internal const string InboxCapabilitiesName = "headless.messaging.inbox.capabilities";
    internal const string OperatorOperationsName = "headless.messaging.operator.operations";
    internal const string ReceiveOutcomesName = "headless.messaging.receive.outcomes";
    internal const string SendExpiredName = "headless.messaging.send.expired";
    internal const string EveryInstanceDeliveriesName = "headless.messaging.every_instance.deliveries";
    internal const string RequestReplyDroppedRepliesName = "headless.messaging.request_reply.dropped_replies";
    internal const string RequestReplyRequestsName = "headless.messaging.request_reply.requests";
    internal const string RequestReplyDurationName = "headless.messaging.request_reply.duration";
    internal const string SettlementFailuresName = "headless.messaging.settlement.failures";
    internal const string OutboxTerminalName = "headless.messaging.outbox.terminal";
    internal const string ConsumeTerminalName = "headless.messaging.consume.terminal";
    internal const string BacklogPendingName = "headless.messaging.backlog.pending";
    internal const string BacklogOldestAgeName = "headless.messaging.backlog.oldest_age";
    internal const string SequentialWaitingName = "headless.messaging.sequential.waiting";
    internal const string SequentialParkedKeysName = "headless.messaging.sequential.parked_keys";
    internal const string SequentialParkedMessagesName = "headless.messaging.sequential.parked_messages";
    internal const string RetentionDeletedName = "headless.messaging.retention.deleted";

    // --- Attribute (tag) names --------------------------------------------------------------------------------

    internal const string TagOperationName = "messaging.operation.name";
    internal const string TagOperationType = "messaging.operation.type";
    internal const string TagSystem = "messaging.system";
    internal const string TagDestinationName = "messaging.destination.name";

    // The semantic-convention name for the consumer group; its value is the consumer identity, which is what a broker
    // subscription is named after.
    internal const string TagConsumerGroupName = "messaging.consumer.group.name";
    internal const string TagErrorType = "error.type";

    // The semantic-convention attribute for the number of messages one batch operation processed.
    internal const string TagBatchMessageCount = "messaging.batch.message_count";
    internal const string TagServerAddress = "server.address";
    internal const string TagServerPort = "server.port";
    internal const string TagSubscriber = "headless.messaging.subscriber";
    internal const string TagPersistenceType = "headless.messaging.persistence.type";
    internal const string TagReceiveOutcome = "headless.messaging.receive.outcome";
    internal const string TagEveryInstanceOutcome = "headless.messaging.every_instance.outcome";
    internal const string TagRequestReplyDropReason = "headless.messaging.request_reply.drop_reason";
    internal const string TagRequestReplyOutcome = "headless.messaging.request_reply.outcome";
    internal const string TagOperatorOperation = "headless.messaging.operator.operation";
    internal const string TagOperatorTargetKind = "headless.messaging.operator.target_kind";
    internal const string TagRetentionCategory = "headless.messaging.retention.category";

    // Fixed low-cardinality snake_case retention categories; outbox names are never attached as tags.
    internal const string RetentionCategoryPublished = "published";
    internal const string RetentionCategoryReceived = "received";
    internal const string RetentionCategoryInboxAudits = "inbox_audits";
    internal const string RetentionCategoryInboxReceipts = "inbox_receipts";

    // The database-conventions name for the database a storage reads; it tells one outbox's backlog from another's.
    internal const string TagDbNamespace = "db.namespace";

    // --- Persistence types ------------------------------------------------------------------------------------

    internal const string PersistenceTypePublish = "publish";
    internal const string PersistenceTypeConsume = "consume";

    // --- Operation names and types ----------------------------------------------------------------------------

    // The framework publishes through one send call per message, receives one delivery per transport callback, and
    // processes it in one handler invocation, so each phase maps to exactly one convention operation type. The names
    // are the framework's own verbs: the conventions leave messaging.operation.name to the system.
    internal const string OperationNamePublish = "publish";
    internal const string OperationNameReceive = "receive";
    internal const string OperationNameProcess = "process";
    internal const string OperationTypeSend = "send";
    internal const string OperationTypeReceive = "receive";
    internal const string OperationTypeProcess = "process";

    // A broker acknowledgement that settles a handled delivery. The conventions name no settlement operation, so this is
    // the framework's own verb, like the ones above.
    internal const string OperationNameAck = "ack";

    // A send that may or may not have reached the broker: a timeout or shutdown raced it, or the broker accepted it
    // and recording that failed. Not an exception type, so it gets a convention-style snake_case value.
    internal const string ErrorTypeAmbiguousDelivery = "ambiguous_delivery";

    // A settlement the transport could not send because the broker channel it belongs to had already closed. Not an
    // exception type, so it gets a convention-style snake_case value.
    internal const string ErrorTypeChannelClosed = "channel_closed";

    // The conventions' fallback error.type when a failure carries no exception to name, such as a received envelope
    // that arrived already marked failed.
    internal const string ErrorTypeOther = "_OTHER";

    // --- Receive outcomes ------------------------------------------------------------------------------------

    internal const string ReceiveOutcomeAccepted = "accepted";
    internal const string ReceiveOutcomeRejected = "rejected";
    internal const string ReceiveOutcomeCancelled = "cancelled";

    // A receive middleware skipped the message, so it was settled without running the consumer.
    internal const string ReceiveOutcomeSkipped = "skipped";

    // A request whose caller had already stopped waiting, settled without running the consumer.
    internal const string ReceiveOutcomeExpired = "expired";

    // A request that reached a consumer which cannot answer it, settled without running the consumer and answered with
    // a no_responder fault. Kept apart from a middleware skip so an operator can tell a deployment gap from a policy.
    internal const string ReceiveOutcomeNoResponder = "no_responder";

    // --- Request/reply drop reasons ---------------------------------------------------------------------------

    // A request named a reply destination outside the reserved reply namespace, so the responder wrote nothing.
    internal const string DropReasonInvalidReplyAddress = "invalid_reply_address";

    // The call had already ended without a reply (timed out, canceled, or aborted) when the reply arrived.
    internal const string DropReasonLate = "late";

    // No call in this process ever waited on the reply's request id, or the reply named none.
    internal const string DropReasonUnknown = "unknown";

    // The call had already been completed by an earlier reply.
    internal const string DropReasonDuplicate = "duplicate";

    // The reply's tenant differs from the tenant the request was sent under, so it cannot answer that call.
    internal const string DropReasonTenantMismatch = "tenant_mismatch";

    // --- Request/reply call outcomes --------------------------------------------------------------------------

    internal const string RequestOutcomeReplied = "replied";
    internal const string RequestOutcomeReturnedError = "returned_error";
    internal const string RequestOutcomeFaulted = "faulted";
    internal const string RequestOutcomeContractMismatch = "contract_mismatch";
    internal const string RequestOutcomeTimedOut = "timed_out";
    internal const string RequestOutcomeCanceled = "canceled";
    internal const string RequestOutcomeAborted = "aborted";
    internal const string RequestOutcomeNotSent = "not_sent";

    // The send failed or the reply could not be read: the call ended with an exception outside the request/reply set.
    internal const string RequestOutcomeFailed = "failed";

    // --- Instruments ------------------------------------------------------------------------------------------

    // The bucket boundaries the messaging conventions advise for their duration histograms, in seconds. The
    // framework's own durations use them too, so every messaging latency shares one resolution.
    internal static readonly IReadOnlyList<double> DurationBucketBoundaries =
    [
        0.005,
        0.01,
        0.025,
        0.05,
        0.075,
        0.1,
        0.25,
        0.5,
        0.75,
        1,
        2.5,
        5,
        7.5,
        10,
    ];

    // Standalone callers have no host to own the instruments. Keep their fallback off the DI path.
    private static readonly Lazy<MessagingMetrics> _Default = new(() => new(MessagingDiagnostics.Meter));
    internal static MessagingMetrics Default => _Default.Value;

    internal static MessagingMetrics Create(IMeterFactory? factory)
    {
#pragma warning disable CA2000 // The factory owns and disposes the meter with its host.
        return factory is null ? Default : new MessagingMetrics(MessagingDiagnostics.MeterFor(factory));
#pragma warning restore CA2000
    }

    // A collection only reads the snapshots of this host's active samplers and dispatchers.
    private readonly ConcurrentDictionary<BacklogSamplingProcessor, byte> _backlogSamplers = new();
    private readonly ConcurrentDictionary<ConsumerKeySequencers, byte> _sequencers = new();
    private readonly Counter<long> _clientSentMessages;
    private readonly Counter<long> _clientConsumedMessages;
    private readonly Histogram<double> _clientOperationDuration;
    private readonly Histogram<double> _processDuration;
    private readonly Histogram<double> _persistenceDuration;
    private readonly Histogram<long> _messageBodySize;
    private readonly Counter<long> _inboxDuplicates;
    private readonly Counter<long> _inboxAttempts;
    private readonly Counter<long> _inboxRecoveries;
    private readonly Counter<long> _inboxTerminal;
    private readonly Counter<long> _inboxReplays;
    private readonly Counter<long> _inboxRetention;
    private readonly Counter<long> _inboxCapabilities;
    private readonly Counter<long> _operatorOperations;
    private readonly Counter<long> _receiveOutcomes;
    private readonly Counter<long> _sendExpired;
    private readonly Counter<long> _everyInstanceDeliveries;
    private readonly Counter<long> _requestReplyDroppedReplies;
    private readonly Counter<long> _requestReplyRequests;
    private readonly Histogram<double> _requestReplyDuration;
    private readonly Counter<long> _settlementFailures;
    private readonly Counter<long> _outboxTerminal;
    private readonly Counter<long> _consumeTerminal;
    private readonly ObservableGauge<long> _backlogPending;
    private readonly ObservableGauge<double> _backlogOldestAge;
    private readonly ObservableGauge<long> _sequentialParkedKeys;
    private readonly ObservableGauge<long> _sequentialParkedMessages;
    private readonly ObservableGauge<long> _sequentialWaiting;
    private readonly Counter<long> _retentionDeleted;

    private MessagingMetrics(Meter meter)
    {
        _clientSentMessages = meter.CreateCounter<long>(
            ClientSentMessagesName,
            unit: "{message}",
            description: "Number of messages producers attempted to send to the broker."
        );
        _clientConsumedMessages = meter.CreateCounter<long>(
            ClientConsumedMessagesName,
            unit: "{message}",
            description: "Number of messages delivered to consumers by the broker."
        );
        _clientOperationDuration = _CreateDurationHistogram(
            meter,
            ClientOperationDurationName,
            "Duration of messaging operations initiated by a producer or consumer client."
        );
        _processDuration = _CreateDurationHistogram(meter, ProcessDurationName, "Duration of processing operations.");
        _persistenceDuration = _CreateDurationHistogram(
            meter,
            PersistenceDurationName,
            "Duration of writing a message to the outbox or inbox store."
        );
        _messageBodySize = meter.CreateHistogram<long>(
            MessageBodySizeName,
            unit: "By",
            description: "Size of published message bodies."
        );
        _inboxDuplicates = meter.CreateCounter<long>(InboxDuplicatesName);
        _inboxAttempts = meter.CreateCounter<long>(InboxAttemptsName);
        _inboxRecoveries = meter.CreateCounter<long>(InboxRecoveriesName);
        _inboxTerminal = meter.CreateCounter<long>(InboxTerminalName);
        _inboxReplays = meter.CreateCounter<long>(InboxReplaysName);
        _inboxRetention = meter.CreateCounter<long>(InboxRetentionName);
        _inboxCapabilities = meter.CreateCounter<long>(InboxCapabilitiesName);
        _operatorOperations = meter.CreateCounter<long>(OperatorOperationsName);
        _receiveOutcomes = meter.CreateCounter<long>(ReceiveOutcomesName);
        _sendExpired = meter.CreateCounter<long>(SendExpiredName);
        _everyInstanceDeliveries = meter.CreateCounter<long>(EveryInstanceDeliveriesName);
        _requestReplyDroppedReplies = meter.CreateCounter<long>(RequestReplyDroppedRepliesName);
        _requestReplyRequests = meter.CreateCounter<long>(RequestReplyRequestsName);
        _requestReplyDuration = _CreateDurationHistogram(
            meter,
            RequestReplyDurationName,
            "Duration of request calls, from send to reply or failure."
        );
        _settlementFailures = meter.CreateCounter<long>(
            SettlementFailuresName,
            unit: "{failure}",
            description: "Number of broker settlements, such as acknowledgements, that did not reach the broker; the broker redelivers the message."
        );
        _outboxTerminal = meter.CreateCounter<long>(
            OutboxTerminalName,
            unit: "{message}",
            description: "Number of stored published messages the framework stopped trying to send: retries spent, a failure that is not retried, a passed delivery deadline, or no transport for the message's lane."
        );
        _consumeTerminal = meter.CreateCounter<long>(
            ConsumeTerminalName,
            unit: "{message}",
            description: "Number of stored received messages the framework stopped trying to handle: retries spent, a failure that is not retried, a passed deadline, or a delivery stored as poison on arrival."
        );
        _backlogPending = meter.CreateObservableGauge(
            BacklogPendingName,
            _ObserveBacklogPending,
            unit: "{message}",
            description: "Stored messages still waiting, per outbox and inbox, as of the backlog sampler's last read."
        );
        _backlogOldestAge = meter.CreateObservableGauge(
            BacklogOldestAgeName,
            _ObserveBacklogOldestAge,
            unit: "s",
            description: "How long the oldest still-waiting stored message has waited, per outbox and inbox, as of the backlog sampler's last read; zero when none waits."
        );
        _sequentialWaiting = meter.CreateObservableGauge(
            SequentialWaitingName,
            _ObserveSequentialWaiting,
            unit: "{message}",
            description: "Messages a sequential consumer has stored and taken in on this host that wait to run, behind an earlier message of their key or for a free concurrency slot."
        );
        _sequentialParkedKeys = meter.CreateObservableGauge(
            SequentialParkedKeysName,
            () => _ObserveParkedKeys(static parked => parked.Keys),
            unit: "{key}",
            description: "Keys of a sequential consumer that a message which failed for good holds back until an operator replays or discards it, as of the backlog sampler's last read. Every host reports the shared store, so take the maximum across hosts."
        );
        _sequentialParkedMessages = meter.CreateObservableGauge(
            SequentialParkedMessagesName,
            () => _ObserveParkedKeys(static parked => parked.Messages),
            unit: "{message}",
            description: "Messages of a sequential consumer that wait behind its parked keys, as of the backlog sampler's last read. Every host reports the shared store, so take the maximum across hosts."
        );
        _retentionDeleted = meter.CreateCounter<long>(
            RetentionDeletedName,
            unit: "{row}",
            description: "Number of expired rows deleted by messaging retention cleanup, by category."
        );
    }

    /// <summary>Whether any messaging instrument currently has a subscribed listener.</summary>
    internal bool AnyEnabled =>
        _clientSentMessages.Enabled
        || _clientConsumedMessages.Enabled
        || _clientOperationDuration.Enabled
        || _processDuration.Enabled
        || _persistenceDuration.Enabled
        || _messageBodySize.Enabled
        || _inboxDuplicates.Enabled
        || _inboxAttempts.Enabled
        || _inboxRecoveries.Enabled
        || _inboxTerminal.Enabled
        || _inboxReplays.Enabled
        || _inboxRetention.Enabled
        || _inboxCapabilities.Enabled
        || _operatorOperations.Enabled
        || _receiveOutcomes.Enabled
        || _sendExpired.Enabled
        || _everyInstanceDeliveries.Enabled
        || _requestReplyDroppedReplies.Enabled
        || _requestReplyRequests.Enabled
        || _requestReplyDuration.Enabled
        || _settlementFailures.Enabled
        || _outboxTerminal.Enabled
        || _consumeTerminal.Enabled
        || _backlogPending.Enabled
        || _backlogOldestAge.Enabled
        || _sequentialWaiting.Enabled
        || _sequentialParkedKeys.Enabled
        || _sequentialParkedMessages.Enabled
        || _retentionDeleted.Enabled;

    internal void RegisterBacklogSampler(BacklogSamplingProcessor sampler)
    {
        _backlogSamplers.TryAdd(sampler, 0);
    }

    internal void RegisterSequencers(ConsumerKeySequencers sequencers)
    {
        _sequencers.TryAdd(sequencers, 0);
    }

    internal void UnregisterSequencers(ConsumerKeySequencers sequencers)
    {
        _sequencers.TryRemove(sequencers, out _);
    }

    internal void UnregisterBacklogSampler(BacklogSamplingProcessor sampler)
    {
        _backlogSamplers.TryRemove(sampler, out _);
    }

    internal void RecordInbox(
        InboxMetricKind kind,
        string consumerIdentity,
        MessageLane lane,
        InboxMetricOutcome outcome,
        InboxGuarantee guarantee,
        string provider,
        string? tenantId = null,
        string? tenantTagName = null
    )
    {
        var instrument = kind switch
        {
            InboxMetricKind.Duplicate => _inboxDuplicates,
            InboxMetricKind.Attempt => _inboxAttempts,
            InboxMetricKind.Recovery => _inboxRecoveries,
            InboxMetricKind.Terminal => _inboxTerminal,
            InboxMetricKind.Replay => _inboxReplays,
            InboxMetricKind.Retention => _inboxRetention,
            InboxMetricKind.Capability => _inboxCapabilities,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, message: null),
        };
        if (!instrument.Enabled)
        {
            return;
        }

        var tags = new TagList
        {
            { MessagingTags.InboxConsumer, consumerIdentity },
            { MessagingTags.Lane, LaneTagEnricher.ToTagValues(lane).Lane },
            { MessagingTags.InboxOutcome, outcome.ToString("G") },
            { MessagingTags.InboxGuarantee, guarantee.ToString("G") },
            { MessagingTags.InboxProvider, provider },
        };
        if (tenantTagName is not null && tenantId is not null)
        {
            tags.Add(tenantTagName, tenantId);
        }

        instrument.Add(1, tags);
    }

    internal void RecordScheduledOperation(
        MessagingOperationType operationType,
        MessageLane lane,
        InboxOperationOutcome outcome,
        string provider
    )
    {
        if (!_operatorOperations.Enabled)
        {
            return;
        }

        var tags = new TagList
        {
            { TagOperatorTargetKind, "ScheduledDelivery" },
            { TagOperatorOperation, operationType.ToString("G") },
            { MessagingTags.Lane, LaneTagEnricher.ToTagValues(lane).Lane },
            { MessagingTags.InboxOutcome, outcome.ToString("G") },
            { MessagingTags.InboxProvider, provider },
        };

        _operatorOperations.Add(1, tags);
    }

    // --- Record helpers ---------------------------------------------------------------------------------------

    /// <summary>
    /// Records one send attempt on <c>messaging.client.sent.messages</c> and, when timed, its duration on
    /// <c>messaging.client.operation.duration</c>. A failed send carries <paramref name="errorType"/>.
    /// </summary>
    internal void RecordPublish(
        string destinationName,
        BrokerAddress broker,
        MessageLane lane,
        in DeliveryMetadataValues delivery,
        long? elapsedMs,
        string? errorType = null
    )
    {
        // Guard before building tags: with no listener attached, tag construction (TagList array, endpoint lookup,
        // DeliveryMetadata read) is pure per-publish waste.
        var recordDuration = elapsedMs.HasValue && _clientOperationDuration.Enabled;
        if (!_clientSentMessages.Enabled && !recordDuration)
        {
            return;
        }

        var tags = _CreateClientTags(
            OperationNamePublish,
            OperationTypeSend,
            destinationName,
            broker,
            consumerIdentity: null,
            errorType
        );
        tags.Add(MessagingTags.Lane, LaneTagEnricher.ToTagValues(lane).Lane);
        _AddDeliveryTags(ref tags, delivery);

        if (_clientSentMessages.Enabled)
        {
            _clientSentMessages.Add(1, tags);
        }

        if (recordDuration)
        {
            _clientOperationDuration.Record(_ToSeconds(elapsedMs!.Value), tags);
        }
    }

    /// <summary>
    /// Records one transport delivery on <c>messaging.client.consumed.messages</c> and, when timed, its receive
    /// duration on <c>messaging.client.operation.duration</c>. A failed receive carries <paramref name="errorType"/>.
    /// </summary>
    internal void RecordReceive(
        string destinationName,
        BrokerAddress broker,
        string? consumerIdentity,
        long? elapsedMs,
        string? errorType = null
    )
    {
        var recordDuration = elapsedMs.HasValue && _clientOperationDuration.Enabled;
        if (!_clientConsumedMessages.Enabled && !recordDuration)
        {
            return;
        }

        var tags = _CreateClientTags(
            OperationNameReceive,
            OperationTypeReceive,
            destinationName,
            broker,
            consumerIdentity ?? "",
            errorType
        );

        if (_clientConsumedMessages.Enabled)
        {
            _clientConsumedMessages.Add(1, tags);
        }

        if (recordDuration)
        {
            _clientOperationDuration.Record(_ToSeconds(elapsedMs!.Value), tags);
        }
    }

    /// <summary>
    /// Records one subscriber invocation on <c>messaging.process.duration</c>. A failed invocation carries
    /// <paramref name="errorType"/>; the histogram's count is the invocation count.
    /// </summary>
    internal void RecordProcess(
        string destinationName,
        string? system,
        string? consumerIdentity,
        string subscriber,
        long elapsedMs,
        string? errorType = null
    )
    {
        if (!_processDuration.Enabled)
        {
            return;
        }

        var tags = new TagList
        {
            { TagOperationName, OperationNameProcess },
            { TagOperationType, OperationTypeProcess },
            { TagDestinationName, destinationName },
            { TagConsumerGroupName, consumerIdentity ?? "" },
            { TagSubscriber, subscriber },
        };

        if (!string.IsNullOrEmpty(system))
        {
            tags.Add(TagSystem, system);
        }

        if (errorType is not null)
        {
            tags.Add(TagErrorType, errorType);
        }

        _processDuration.Record(_ToSeconds(elapsedMs), tags);
    }

    internal void RecordPersistence(
        string destinationName,
        long elapsedMs,
        bool isPublish,
        MessageLane? lane = null,
        DeliveryMetadataValues delivery = default
    )
    {
        if (!_persistenceDuration.Enabled)
        {
            return;
        }

        var tags = new TagList
        {
            { TagDestinationName, destinationName },
            { TagPersistenceType, isPublish ? PersistenceTypePublish : PersistenceTypeConsume },
        };
        if (lane is { } definedLane)
        {
            tags.Add(MessagingTags.Lane, LaneTagEnricher.ToTagValues(definedLane).Lane);
        }

        _AddDeliveryTags(ref tags, delivery);
        _persistenceDuration.Record(_ToSeconds(elapsedMs), tags);
    }

    internal void RecordMessageBodySize(long sizeBytes, string destinationName, string system)
    {
        if (!_messageBodySize.Enabled)
        {
            return;
        }

        _messageBodySize.Record(
            sizeBytes,
            new TagList { { TagDestinationName, destinationName }, { TagSystem, system } }
        );
    }

    /// <summary>
    /// Records one receive-stage outcome per delivery: <c>accepted</c> when the delivery continued to
    /// admission, <c>skipped</c> on a middleware-declared skip or a request that reached a consumer that does not
    /// respond, <c>expired</c> on a request that arrived after its caller stopped waiting, <c>rejected</c> on
    /// poison-on-arrival (explicit reject, middleware fault, undeclared outcome, or a Stage A deserialization failure),
    /// and <c>cancelled</c> when the receive was aborted by its bound cancellation token.
    /// </summary>
    internal void RecordReceiveOutcome(string outcome)
    {
        if (!_receiveOutcomes.Enabled)
        {
            return;
        }

        _receiveOutcomes.Add(1, new TagList { { TagReceiveOutcome, outcome } });
    }

    /// <summary>
    /// Records one published message dropped because its delivery deadline (<c>MessageOptions.DeliverWithin</c>)
    /// passed before the relay or a <c>Direct</c> send could hand it to the transport. Tagged only with the lane: names and ids are unbounded, so they never
    /// become metric tags.
    /// </summary>
    internal void RecordSendExpired(MessageLane lane)
    {
        if (!_sendExpired.Enabled)
        {
            return;
        }

        _sendExpired.Add(1, new TagList { { MessagingTags.Lane, LaneTagEnricher.ToTagValues(lane).Lane } });
    }

    /// <summary>
    /// Records one every-instance delivery, which has no inbox row to count it: <c>succeeded</c> when the consumer
    /// returned, <c>failed</c> when it threw (with <c>error.type</c>), <c>dropped</c> when the message never reached it or
    /// faulted outside it (no consumer on the subscription, a receive-stage reject, a core or transport fault, or a NATS
    /// channel overflow with <c>error.type</c> = <c>overflow</c>), and <c>skipped</c> when receive middleware skipped it.
    /// Every outcome commits the message, except where the transport itself discarded it.
    /// </summary>
    internal void RecordEveryInstanceDelivery(string consumerIdentity, string outcome, string? errorType = null)
    {
        if (!_everyInstanceDeliveries.Enabled)
        {
            return;
        }

        var tags = new TagList { { TagConsumerGroupName, consumerIdentity }, { TagEveryInstanceOutcome, outcome } };
        if (errorType is not null)
        {
            tags.Add(TagErrorType, errorType);
        }

        _everyInstanceDeliveries.Add(1, tags);
    }

    /// <summary>
    /// Records a reply that was not delivered, tagged only with the drop reason: request and instance identifiers are
    /// unbounded, so they never become metric tags.
    /// </summary>
    internal void RecordDroppedReply(string reason)
    {
        if (!_requestReplyDroppedReplies.Enabled)
        {
            return;
        }

        _requestReplyDroppedReplies.Add(1, new KeyValuePair<string, object?>(TagRequestReplyDropReason, reason));
    }

    /// <summary>
    /// Records how one request call ended and how long it took, tagged only with the outcome: request, correlation, and
    /// instance identifiers are unbounded, so they never become metric tags.
    /// </summary>
    internal void RecordRequest(string outcome, TimeSpan elapsed)
    {
        var tag = new KeyValuePair<string, object?>(TagRequestReplyOutcome, outcome);

        if (_requestReplyRequests.Enabled)
        {
            _requestReplyRequests.Add(1, tag);
        }

        if (_requestReplyDuration.Enabled)
        {
            _requestReplyDuration.Record(elapsed.TotalSeconds, tag);
        }
    }

    /// <summary>
    /// Records one settlement that did not reach the broker, tagged with the transport, the settlement operation, and
    /// why it failed. The transport does not throw for it: the broker redelivers the message and the inbox deduplicates
    /// the redelivery, so this count is how an operator sees that settlement is failing.
    /// </summary>
    internal void RecordSettlementFailure(string system, string operationName, string errorType)
    {
        if (!_settlementFailures.Enabled)
        {
            return;
        }

        _settlementFailures.Add(
            1,
            new TagList
            {
                { TagSystem, system },
                { TagOperationName, operationName },
                { TagErrorType, errorType },
            }
        );
    }

    /// <summary>
    /// Records one stored published message the framework gave up on, once, by the writer whose terminal write landed:
    /// its persisted retries were spent, its failure is not retried, its delivery deadline passed, or no transport
    /// serves its lane. Tagged with the message name, lane, and the failure's <c>error.type</c>; ids never become tags.
    /// </summary>
    internal void RecordOutboxTerminal(string destinationName, MessageLane lane, string errorType)
    {
        if (!_outboxTerminal.Enabled)
        {
            return;
        }

        _outboxTerminal.Add(
            1,
            new TagList
            {
                { TagDestinationName, destinationName },
                { MessagingTags.Lane, LaneTagEnricher.ToTagValues(lane).Lane },
                { TagErrorType, errorType },
            }
        );
    }

    /// <summary>
    /// Records one stored received message the framework gave up on, once, by the delivery or attempt whose terminal
    /// write landed: an inbox row, a poison row stored on arrival, or a runtime subscription's row. Tagged with the
    /// consumer identity, lane, and the failure's <c>error.type</c>; it carries no inbox tags, because a poison or
    /// runtime-subscription row has no inbox admission behind it.
    /// </summary>
    internal void RecordConsumeTerminal(string consumerIdentity, MessageLane lane, string errorType)
    {
        if (!_consumeTerminal.Enabled)
        {
            return;
        }

        _consumeTerminal.Add(
            1,
            new TagList
            {
                { TagConsumerGroupName, consumerIdentity },
                { MessagingTags.Lane, LaneTagEnricher.ToTagValues(lane).Lane },
                { TagErrorType, errorType },
            }
        );
    }

    public void RecordRetentionDeleted(string category, int deletedCount)
    {
        if (deletedCount <= 0 || !_retentionDeleted.Enabled)
        {
            return;
        }

        _retentionDeleted.Add(deletedCount, new KeyValuePair<string, object?>(TagRetentionCategory, category));
    }

    private IEnumerable<Measurement<long>> _ObserveBacklogPending()
    {
        foreach (var sampler in _backlogSamplers.Keys)
        {
            foreach (var measurement in sampler.Measurements)
            {
                yield return new Measurement<long>(measurement.Pending, measurement.Tags);
            }
        }
    }

    private IEnumerable<Measurement<long>> _ObserveParkedKeys(Func<ParkedKeyBacklog, long> value)
    {
        foreach (var sampler in _backlogSamplers.Keys)
        {
            foreach (var parked in sampler.ParkedKeys)
            {
                yield return new Measurement<long>(
                    value(parked),
                    new KeyValuePair<string, object?>(TagConsumerGroupName, parked.ConsumerIdentity)
                );
            }
        }
    }

    private IEnumerable<Measurement<long>> _ObserveSequentialWaiting()
    {
        // Sum by consumer so overlapping dispatchers on this host never duplicate a set of attributes.
        var waiting = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var sequencers in _sequencers.Keys)
        {
            foreach (var (consumerIdentity, count) in sequencers.WaitingByConsumer())
            {
                waiting[consumerIdentity] = waiting.GetValueOrDefault(consumerIdentity) + count;
            }
        }

        foreach (var (consumerIdentity, count) in waiting)
        {
            yield return new Measurement<long>(
                count,
                new KeyValuePair<string, object?>(TagConsumerGroupName, consumerIdentity)
            );
        }
    }

    private IEnumerable<Measurement<double>> _ObserveBacklogOldestAge()
    {
        foreach (var sampler in _backlogSamplers.Keys)
        {
            foreach (var measurement in sampler.Measurements)
            {
                yield return new Measurement<double>(measurement.OldestAgeSeconds, measurement.Tags);
            }
        }
    }

    private static Histogram<double> _CreateDurationHistogram(Meter meter, string name, string description)
    {
        return meter.CreateHistogram(
            name,
            unit: "s",
            description: description,
            tags: null,
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = DurationBucketBoundaries }
        );
    }

    // Emission sites time operations in whole milliseconds; the conventions measure durations in seconds.
    private static double _ToSeconds(long elapsedMs) => elapsedMs / 1000d;

    private static TagList _CreateClientTags(
        string operationName,
        string operationType,
        string destinationName,
        BrokerAddress broker,
        string? consumerIdentity,
        string? errorType
    )
    {
        var tags = new TagList
        {
            { TagOperationName, operationName },
            { TagOperationType, operationType },
            { TagSystem, broker.Name },
            { TagDestinationName, destinationName },
        };

        if (consumerIdentity is not null)
        {
            tags.Add(TagConsumerGroupName, consumerIdentity);
        }

        var server = MessagingServerEndpoint.From(broker);
        if (server.Address is { } address)
        {
            tags.Add(TagServerAddress, address);
        }

        if (server.Port is { } port)
        {
            tags.Add(TagServerPort, port);
        }

        if (errorType is not null)
        {
            tags.Add(TagErrorType, errorType);
        }

        return tags;
    }

    private static void _AddDeliveryTags(ref TagList tags, in DeliveryMetadataValues delivery)
    {
        if (DeliveryModeTagEnricher.ToRequestedTagValue(delivery.RequestedDeliveryMode) is { } requested)
        {
            tags.Add(MessagingTags.RequestedDeliveryMode, requested);
        }

        if (DeliveryModeTagEnricher.ToResolvedTagValue(delivery.ResolvedDeliveryMode) is { } resolved)
        {
            tags.Add(MessagingTags.ResolvedDeliveryMode, resolved);
        }
    }
}

internal enum InboxMetricKind
{
    Duplicate = 0,
    Attempt = 1,
    Recovery = 2,
    Terminal = 3,
    Replay = 4,
    Retention = 5,
    Capability = 6,
}

internal enum InboxMetricOutcome
{
    Winner = 0,
    InFlightDuplicate = 1,
    SucceededDuplicate = 2,
    TerminalFailedDuplicate = 3,
    Reserved = 4,
    Succeeded = 5,
    FailedExhausted = 6,
    Orphaned = 7,
    Routable = 8,
    Held = 9,
    Released = 10,
    Purged = 11,
    Replayed = 12,
    Expired = 13,
    FailedExpired = 14,

    // A delivery stored as a poison row on arrival: no consumer attempt ran, so neither a spent budget nor an expiry
    // describes it, and an operator tells malformed or unroutable input apart from handler failures by it.
    FailedOnArrival = 15,

    // An operator released the key a failed row held, without running the row again.
    Discarded = 16,
}

/// <summary>How inbox measurements treat the tenant dimension, resolved once from the host configuration.</summary>
/// <param name="TenantTagName">The tenant attribute to add to inbox measurements, or <see langword="null"/> to omit it.</param>
internal sealed record InboxMetricPolicy(string? TenantTagName);
