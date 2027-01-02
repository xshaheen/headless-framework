// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Headless.Checks;
using Headless.Context;
using Headless.Messaging.RequestReply;
using Headless.Messaging.Transport;
using Headless.MultiTenancy;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.Internal;

internal interface IMessagePublishRequestFactory
{
    /// <summary>
    /// Creates a request for an explicitly resolved not-before instant. <paramref name="delayTime"/> is nullable
    /// because an absolute schedule produces a <paramref name="publishAt"/> with no relative delay.
    /// </summary>
    PreparedPublishMessage Create(
        object? contentObj,
        Type declaredMessageType,
        string topicName,
        MessageOptions? options,
        TimeSpan? delayTime,
        DateTimeOffset publishAt,
        MessageLane lane,
        IMessageCapabilityGate? capabilityGate = null
    );

    PreparedPublishMessage Create(
        object? contentObj,
        Type declaredMessageType,
        string topicName,
        MessageOptions? options = null,
        TimeSpan? delayTime = null,
        MessageLane lane = MessageLane.Bus,
        IMessageCapabilityGate? capabilityGate = null
    );

    PreparedPublishMessage Create<T>(
        Topic<T> topic,
        T? contentObj,
        MessageOptions? options = null,
        TimeSpan? delayTime = null,
        MessageLane lane = MessageLane.Bus,
        IMessageCapabilityGate? capabilityGate = null
    )
        where T : class;

    /// <summary>
    /// Creates a Queue request that carries <paramref name="request"/>'s protocol headers. They are stamped after the
    /// custom headers are validated, and the message id is always framework-generated, so neither the caller nor
    /// publish middleware can change the request id, the reply address, the deadline, or the message id.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="options"/> names a callback, or carries a reserved or invalid header.
    /// </exception>
    PreparedPublishMessage CreateRequest(
        object? contentObj,
        Type declaredMessageType,
        string topicName,
        MessageOptions? options,
        RequestStamp request
    );

    /// <summary>
    /// Checks whether this host's lane restriction policy allows sending <paramref name="declaredMessageType"/> under
    /// <paramref name="topicName"/> on <paramref name="lane"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The declared type or the name is excluded on <paramref name="lane"/>.
    /// </exception>
    void EnsureLaneAllowed(Type declaredMessageType, string topicName, MessageLane lane, MessageOptions? options);

    /// <summary>
    /// Returns the name of the committed topic this host knows for <paramref name="messageType"/>, for a caller that knows
    /// its message only as an object.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The host knows no topic for the type, or knows a signal, which cannot join a transaction.
    /// </exception>
    string ResolveCommittedName(Type messageType);

    /// <summary>
    /// Resolves the reply schema name and contract version for <paramref name="responseType"/> independently of
    /// messaging lanes, applying the host's message-name prefix once and preserving fallback lookup for undeclared
    /// schemas.
    /// </summary>
    /// <exception cref="InvalidOperationException">No contract, topic, or convention names the type.</exception>
    (string MessageName, string ContractVersion) ResolveReplyContract(Type responseType);
}

internal sealed class MessagePublishRequestFactory(
    IGuidGenerator idGenerator,
    TimeProvider timeProvider,
    IOptions<MessagingOptions> optionsAccessor,
    IConsumerRegistry consumerRegistry,
    ICurrentTenant currentTenant,
    IMessageMetadataRegistry? metadataRegistry = null,
    IConsumeContextAccessor? consumeContextAccessor = null,
    IMessageCapabilityGate? capabilityGate = null,
    ConsumerRegistry? hostRegistry = null
) : IMessagePublishRequestFactory
{
    // Every publish writes at least eight framework headers (id, version, correlation, sequence, name, type, sent time,
    // intent) and often a few more; reserving room up front avoids growing the dictionary while they are added.
    private const int _FrameworkHeaderCapacity = 16;

    // Built once: a validation message is read only when the check fails, and these run on every publish.
    private static readonly string _MessageIdTooLongMessage = string.Create(
        CultureInfo.InvariantCulture,
        $"Options.MessageId must be {MessageOptions.MessageIdMaxLength} characters or fewer before durable storage."
    );

    private static readonly string _CorrelationIdTooLongMessage = string.Create(
        CultureInfo.InvariantCulture,
        $"A correlation id must be {CausalScope.IdMaxLength} characters or fewer before durable storage."
    );

    private static readonly string _CausationIdTooLongMessage = string.Create(
        CultureInfo.InvariantCulture,
        $"Options.CausationId must be {CausalScope.IdMaxLength} characters or fewer before durable storage."
    );

    private static readonly string _TenantIdTooLongMessage = string.Create(
        CultureInfo.InvariantCulture,
        $"Options.TenantId must be {MessageOptions.TenantIdMaxLength} characters or fewer before durable storage."
    );

    private static readonly HashSet<string> _ReservedHeaders =
    [
        with(StringComparer.Ordinal),
        Headers.MessageId,
        Headers.ContractVersion,
        Headers.RoutingAffinityKey,
        Headers.CorrelationId,
        Headers.CausationId,
        Headers.CorrelationSequence,
        Headers.CallbackName,
        Headers.MessageName,
        Headers.Type,
        Headers.SentTime,
        Headers.DelayTime,
        Headers.DeliverBy,
        Headers.Intent,
        Headers.RequestedDeliveryMode,
        Headers.ResolvedDeliveryMode,
        Headers.DeliveryEnlisted,
        Headers.RequestId,
        Headers.ReplyTo,
        Headers.RequestDeadline,
        Headers.InReplyTo,
        Headers.ReplyStatus,
        Headers.TransportAddress,
        Headers.ClaimCheck,
        Headers.Culture,
        Headers.UICulture,
    ];

    private static readonly HashSet<string> _ProviderReservedHeaders = new(_ReservedHeaders, StringComparer.Ordinal)
    {
        Headers.TenantId,
        Headers.TraceParent,
    };

    // Joining the host's prefix and a topic's name allocates, so the first name of each message type is kept joined.
    private readonly ConditionalWeakTable<Type, PrefixedName> _prefixedNames = [];
    private readonly MessagingOptions _options = optionsAccessor.Value;
    private readonly IMessageCapabilityGate? _capabilityGate = capabilityGate;

    // A host can replace IConsumerRegistry for name lookup. Its declarations still govern sends and reply schemas.
    private readonly MessageLanePolicy _lanePolicy = hostRegistry?.LanePolicy ?? MessageLanePolicy.Empty;

    private readonly FrozenDictionary<Type, MessageContract> _contracts = hostRegistry?.Contracts.ToFrozenDictionary(
        static contract => contract.MessageType
    ) ?? [];

    private readonly ConsumerRegistry? _hostRegistry = hostRegistry;

    public void EnsureLaneAllowed(Type declaredMessageType, string topicName, MessageLane lane, MessageOptions? options)
    {
        Argument.IsNotNull(declaredMessageType);

        if (_lanePolicy.IsEmpty || !Enum.IsDefined(lane))
        {
            return;
        }

        var verb = _VerbFor(lane);
        _lanePolicy.EnsureTypeAllowed(declaredMessageType, lane, verb);

        if (options?.MessageType?.Type is { } optionMessageType && optionMessageType != declaredMessageType)
        {
            _lanePolicy.EnsureTypeAllowed(optionMessageType, lane, verb);
        }

        _lanePolicy.EnsureMessageNameAllowed(_ApplyPrefix(declaredMessageType, topicName), lane, verb);
    }

    public string ResolveCommittedName(Type messageType)
    {
        Argument.IsNotNull(messageType);

        if (_hostRegistry?.TryGetTopic(messageType, out var topic) != true)
        {
            throw new InvalidOperationException(
                $"{messageType.FullName ?? messageType.Name} was raised as an integration event, but this host knows no "
                    + "topic for it, so it has no name. "
                    + MissingTopic.DescribeFix(messageType)
            );
        }

        if (topic!.Capture is not TopicCapture.Committed)
        {
            throw new InvalidOperationException(
                $"{messageType.FullName ?? messageType.Name} was raised as an integration event, which is saved with the "
                    + $"entity, but its topic is a signal: {topic.Describe()}. Declare it as a CommittedTopic, or send it "
                    + "with IBus instead of raising it."
            );
        }

        return topic.Name;
    }

    public PreparedPublishMessage Create<T>(
        Topic<T> topic,
        T? contentObj,
        MessageOptions? options = null,
        TimeSpan? delayTime = null,
        MessageLane lane = MessageLane.Bus,
        IMessageCapabilityGate? capabilityGate = null
    )
        where T : class
    {
        Argument.IsNotNull(topic);

        return Create(
            contentObj,
            options?.MessageType?.Type ?? typeof(T),
            topic.Name,
            options,
            delayTime,
            lane,
            capabilityGate
        );
    }

    public PreparedPublishMessage Create(
        object? contentObj,
        Type declaredMessageType,
        string topicName,
        MessageOptions? options = null,
        TimeSpan? delayTime = null,
        MessageLane lane = MessageLane.Bus,
        IMessageCapabilityGate? capabilityGate = null
    )
    {
        var publishAt = _ResolvePublishAt(delayTime);
        return _Create(
            contentObj,
            declaredMessageType,
            topicName,
            options,
            delayTime,
            publishAt,
            lane,
            capabilityGate: capabilityGate
        );
    }

    public PreparedPublishMessage Create(
        object? contentObj,
        Type declaredMessageType,
        string topicName,
        MessageOptions? options,
        TimeSpan? delayTime,
        DateTimeOffset publishAt,
        MessageLane lane,
        IMessageCapabilityGate? capabilityGate = null
    )
    {
        return _Create(
            contentObj,
            declaredMessageType,
            topicName,
            options,
            delayTime,
            publishAt,
            lane,
            capabilityGate: capabilityGate
        );
    }

    public PreparedPublishMessage CreateRequest(
        object? contentObj,
        Type declaredMessageType,
        string topicName,
        MessageOptions? options,
        RequestStamp request
    )
    {
        Argument.IsNotNull(request);

        return _Create(
            contentObj,
            declaredMessageType,
            topicName,
            options,
            delayTime: null,
            timeProvider.GetUtcNow(),
            MessageLane.Queue,
            request
        );
    }

    public (string MessageName, string ContractVersion) ResolveReplyContract(Type responseType)
    {
        Argument.IsNotNull(responseType);

        if (_contracts.TryGetValue(responseType, out var contract))
        {
            return (_options.ApplyMessageNamePrefix(contract.Name), contract.Version);
        }

        // Both ends of a response are in one call, so a response type needs no topic: the convention names it.
        var messageName = _options.ApplyMessageNamePrefix(
            consumerRegistry.TryGetRawMessageName(responseType, out var topicName)
                ? topicName
                : _options.Conventions.GetMessageName(responseType)
        );
        MessageMetadata? metadata = null;
        metadataRegistry?.TryGet(new MessageRouteKey(responseType, messageName, MessageLane.Queue), out metadata);
        return (messageName, metadata?.ContractVersion ?? MessageOptions.InitialContractVersion);
    }

    private PreparedPublishMessage _Create(
        object? contentObj,
        Type declaredMessageType,
        string topicName,
        MessageOptions? options,
        TimeSpan? delayTime,
        DateTimeOffset publishAt,
        MessageLane lane,
        RequestStamp? request = null,
        IMessageCapabilityGate? capabilityGate = null
    )
    {
        Argument.IsNotNull(declaredMessageType);
        _ = MessageLaneCompatibility.ToPersistedValue(lane);

        if (delayTime is { } requestedDelay)
        {
            Argument.IsPositive(requestedDelay);
        }

        if (!_lanePolicy.IsEmpty)
        {
            var verb = _VerbFor(lane);
            _lanePolicy.EnsureTypeAllowed(declaredMessageType, lane, verb);

            if (options?.MessageType?.Type is { } optionMessageType && optionMessageType != declaredMessageType)
            {
                _lanePolicy.EnsureTypeAllowed(optionMessageType, lane, verb);
            }
        }

        var messageName = _ApplyPrefix(declaredMessageType, topicName);
        if (!_lanePolicy.IsEmpty)
        {
            _lanePolicy.EnsureMessageNameAllowed(messageName, lane, _VerbFor(lane));
        }

        MessageMetadata? metadata = null;
        metadataRegistry?.TryGet(new MessageRouteKey(declaredMessageType, messageName, lane), out metadata);

        // The delivery deadline is measured from the publish call, not the schedule's due time, so the same
        // DeliverWithin bounds immediate, delayed, and absolutely scheduled publishes alike. A request already carries
        // its own deadline, and dropping it anywhere would leave its caller waiting out the timeout for a reply that
        // cannot come, so neither a contract default nor a DeliverWithin that publish middleware set applies to one.
        var deliverBy = request is null ? _ResolveDeliverBy(options, metadata, publishAt, delayTime) : null;

        var headers = _CreateHeaders(
            declaredMessageType,
            messageName,
            options,
            delayTime,
            options?.ContractVersion ?? metadata?.ContractVersion ?? MessageOptions.InitialContractVersion,
            _ResolveCorrelationFromSelector(metadata, contentObj, declaredMessageType),
            options?.SuppressAmbientBusinessContext == true ? default : _ResolveAmbientLineage(),
            request
        );
        if (deliverBy is { } deadline)
        {
            headers[Headers.DeliverBy] = deadline.ToString("O", CultureInfo.InvariantCulture);
        }

        var affinityKey = options?.RoutingAffinityKey
            ?? _ResolveRoutingAffinityKeyFromSelector(metadata, contentObj, declaredMessageType);
        var effectiveCapabilityGate = capabilityGate ?? _capabilityGate;

        if (affinityKey is not null)
        {
            if (metadata is null || effectiveCapabilityGate is null)
            {
                throw new MessagingConfigurationException(
                    $"Routing affinity requires a registered, verified destination: '{messageName}' ({lane})."
                );
            }

            effectiveCapabilityGate.ValidateRoutingAffinityKey(messageName, lane, affinityKey, headers);
            headers[Headers.RoutingAffinityKey] = affinityKey;
        }

        _ApplyProviderHeaderContributions(headers, metadata, contentObj, declaredMessageType, messageName, lane);
        if (affinityKey is not null)
        {
            effectiveCapabilityGate!.ValidateRoutingAffinityKey(messageName, lane, affinityKey, headers);
        }

        headers[Headers.SentTime] = publishAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        headers[Headers.Intent] = MessageLaneCompatibility.ToWireValue(lane);

        if (delayTime.HasValue)
        {
            headers[Headers.DelayTime] = delayTime.Value.ToString();
        }

        _ValidateHeaderValues(headers);

        return new PreparedPublishMessage
        {
            MessageName = messageName,
            PublishAt = publishAt,
            Message = new Message(headers, contentObj),
            Lane = lane,
            DeclaredMessageType = declaredMessageType,
            ConcreteMessageType = contentObj?.GetType() ?? declaredMessageType,
            ClaimCheckThreshold = _ResolveClaimCheckThreshold(metadata),
        };
    }

    private Dictionary<string, string?> _CreateHeaders(
        Type messageType,
        string messageName,
        MessageOptions? options,
        TimeSpan? delayTime,
        string contractVersion,
        string? selectorCorrelationId,
        (string? CorrelationId, string? CausationId) ambient,
        RequestStamp? request
    )
    {
        var headers = new Dictionary<string, string?>(
            (options?.Headers?.Count ?? 0) + _FrameworkHeaderCapacity,
            StringComparer.Ordinal
        );

        if (options?.Headers is { } customHeaders)
        {
            foreach (var (name, value) in customHeaders)
            {
                headers.Add(name, value);
            }
        }

        _ValidateCustomHeaderNames(headers);
        _ApplyTenantId(headers, options);
        _ApplyCulture(headers, options);

        // A request's message id is never caller- or middleware-chosen: each request gets a fresh one, so inbox
        // duplicate detection cannot swallow a retried call, and correlation never depends on it.
        var messageId =
            request is not null || string.IsNullOrWhiteSpace(options?.MessageId)
                ? idGenerator.Create().ToString("D")
                : _ValidateMessageId(options.MessageId);

        headers[Headers.MessageId] = messageId;
        headers[Headers.ContractVersion] = _ValidateContractVersion(contractVersion);
        var correlationId = _ResolveCorrelationId(
            options?.CorrelationId,
            selectorCorrelationId,
            ambient.CorrelationId,
            messageId
        );

        headers[Headers.CorrelationId] = correlationId;
        var causationId = !string.IsNullOrWhiteSpace(options?.CausationId)
            ? _ValidateLineageId(options.CausationId, _CausationIdTooLongMessage)
            : ambient.CausationId;
        if (!string.IsNullOrWhiteSpace(causationId))
        {
            headers[Headers.CausationId] = causationId;
        }

        headers[Headers.CorrelationSequence] = (options?.CorrelationSequence ?? 0).ToString(
            CultureInfo.InvariantCulture
        );
        headers[Headers.MessageName] = messageName;
        headers[Headers.Type] = messageType.Name;

        if (!string.IsNullOrWhiteSpace(options?.CallbackName))
        {
            if (request is not null)
            {
                // A responder would publish the response as a callback and also reply, answering the call twice.
                throw new InvalidOperationException(
                    "A request cannot name a callback. Its response returns to the caller as the reply."
                );
            }

            headers[Headers.CallbackName] = options.CallbackName;
        }

        if (request is not null)
        {
            headers[Headers.RequestId] = request.RequestId;
            headers[Headers.ReplyTo] = request.ReplyTo;
            headers[Headers.RequestDeadline] = request
                .Deadline.ToUniversalTime()
                .ToString("O", CultureInfo.InvariantCulture);
        }

        if (delayTime == null)
        {
            headers.Remove(Headers.DelayTime);
        }

        return headers;
    }

    private static string _ValidateContractVersion(string contractVersion)
    {
        MessagingOptions.ValidateContractVersion(contractVersion);
        _ValidateHeaderValue(Headers.ContractVersion, contractVersion);
        return contractVersion;
    }

    private static string _ResolveCorrelationId(
        string? explicitCorrelationId,
        string? selectorCorrelationId,
        string? ambientCorrelationId,
        string messageId
    )
    {
        if (!string.IsNullOrWhiteSpace(explicitCorrelationId))
        {
            return _ValidateLineageId(explicitCorrelationId, _CorrelationIdTooLongMessage);
        }

        if (!string.IsNullOrWhiteSpace(selectorCorrelationId))
        {
            return _ValidateLineageId(selectorCorrelationId, _CorrelationIdTooLongMessage);
        }

        if (!string.IsNullOrWhiteSpace(ambientCorrelationId))
        {
            return ambientCorrelationId;
        }

        return messageId;
    }

    // A publish inside a consumer continues the consumed message: same correlation, the message as its cause. Outside
    // a consumer it continues the work of the open causal scope, such as a running job.
    private (string? CorrelationId, string? CausationId) _ResolveAmbientLineage()
    {
        if (consumeContextAccessor?.Current is { } consume)
        {
            return (InheritedCorrelation.Resolve(consume.CorrelationId), consume.MessageId);
        }

        return CausalScope.Current is { } scope
            ? (InheritedCorrelation.Resolve(scope.CorrelationId), scope.CausationId)
            : default;
    }

    private static string _ValidateLineageId(string value, string message)
    {
        Argument.IsLessThanOrEqualTo(value.Length, CausalScope.IdMaxLength, message, paramName: nameof(value));
        return value;
    }

    private static string? _ResolveCorrelationFromSelector<T>(
        MessageMetadata? metadata,
        T? contentObj,
        Type messageType
    )
    {
        if (metadata?.CorrelationSelector is null || contentObj is null)
        {
            return null;
        }

        try
        {
            var value = metadata.CorrelationSelector(contentObj);
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"CorrelationFrom selector failed for message type '{messageType.FullName ?? messageType.Name}'.",
                ex
            );
        }
    }

    private static string? _ResolveRoutingAffinityKeyFromSelector<T>(
        MessageMetadata? metadata,
        T? contentObj,
        Type messageType
    )
    {
        if (metadata?.RoutingAffinityKeySelector is null || contentObj is null)
        {
            return null;
        }

        try
        {
            var value = metadata.RoutingAffinityKeySelector(contentObj);
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"RouteBy selector failed for message type '{messageType.FullName ?? messageType.Name}'.",
                ex
            );
        }
    }

    private static int? _ResolveClaimCheckThreshold(MessageMetadata? metadata)
    {
        if (metadata is null)
        {
            return null;
        }

        foreach (var config in metadata.ProviderConfigs.Values)
        {
            if (config is IMessageClaimCheckContract claimCheck)
            {
                return claimCheck.ThresholdBytes;
            }
        }

        return null;
    }

    private static void _ApplyProviderHeaderContributions<T>(
        Dictionary<string, string?> headers,
        MessageMetadata? metadata,
        T? contentObj,
        Type messageType,
        string messageName,
        MessageLane lane
    )
    {
        if (metadata is null || metadata.ProviderConfigs.Count == 0)
        {
            return;
        }

        if (contentObj is null)
        {
            // Contributions are computed from the payload, so none run; a provider that cannot send without its
            // contributed value refuses here, before the message is stored and retried with no way to deliver it.
            foreach (var config in metadata.ProviderConfigs.Values)
            {
                if (config is IProviderMissingPayloadValidation validation)
                {
                    validation.ValidateMissingPayload(messageName, lane);
                }
            }

            return;
        }

        foreach (var config in metadata.ProviderConfigs.Values)
        {
            if (config is not IProviderHeaderContributions providerContributions)
            {
                continue;
            }

            foreach (var contribution in providerContributions.HeaderContributions)
            {
                _ValidateProviderHeaderName(contribution.HeaderName, config);

                string? value;
                try
                {
                    value = contribution.Selector(contentObj);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(
                        $"Provider header contribution '{contribution.HeaderName}' failed for message type "
                            + $"'{messageType.FullName ?? messageType.Name}' from provider config "
                            + $"'{config.GetType().FullName ?? config.GetType().Name}'.",
                        ex
                    );
                }

                if (string.IsNullOrWhiteSpace(value))
                {
                    continue;
                }

                _ValidateProviderHeaderValue(contribution.HeaderName, value, config);
                headers[contribution.HeaderName] = value;
            }
        }
    }

    private static void _ValidateProviderHeaderName(string headerName, object providerConfig)
    {
        _ValidateHeaderName(headerName);

        if (_ProviderReservedHeaders.Contains(headerName))
        {
            throw new InvalidOperationException(
                $"Provider config '{providerConfig.GetType().FullName ?? providerConfig.GetType().Name}' tried to write "
                    + $"reserved header '{headerName}'."
            );
        }
    }

    private static void _ValidateProviderHeaderValue(string headerName, string value, object providerConfig)
    {
        if (Headers.HasControlCharacter(value))
        {
            throw new InvalidOperationException(
                $"Provider config '{providerConfig.GetType().FullName ?? providerConfig.GetType().Name}' returned an invalid "
                    + $"value for header '{headerName}'. Header values cannot contain control characters."
            );
        }
    }

    private static void _ValidateHeaderName(string headerName)
    {
        Argument.IsNotNullOrWhiteSpace(headerName);

        if (!Headers.IsValidHeaderName(headerName))
        {
            var safeHeaderName = LogSanitizer.Sanitize(headerName, 200);
            throw new InvalidOperationException(
                $"Header '{safeHeaderName}' is invalid. Header names must be 1 to {Headers.MaxHeaderNameLength} "
                    + "printable ASCII characters and must not contain ':' or whitespace."
            );
        }
    }

    private static void _ValidateHeaderValue(string headerName, string value)
    {
        if (Headers.HasControlCharacter(value))
        {
            throw new InvalidOperationException(
                $"Header '{headerName}' contains an invalid value. Header values cannot contain control characters."
            );
        }
    }

    private static void _ValidateHeaderValues(Dictionary<string, string?> headers)
    {
        foreach (var (headerName, value) in headers)
        {
            if (value is null)
            {
                continue;
            }

            _ValidateHeaderValue(headerName, value);
        }
    }

    private static string _ValidateMessageId(string messageId)
    {
        Argument.IsLessThanOrEqualTo(
            messageId.Length,
            MessageOptions.MessageIdMaxLength,
            _MessageIdTooLongMessage,
            paramName: nameof(messageId)
        );

        _ValidateHeaderValue(Headers.MessageId, messageId);

        return messageId;
    }

    // Strict publish-time tenant integrity policy.
    //
    // 4-case header check (shipped in #228): MessageOptions.TenantId is the source of truth;
    // writing the wire header directly is reserved for transport-internal use. Whitespace raw
    // headers are treated as unset to mirror the lenient consume-side mapping in
    // TenantContextScope.ResolveTenantId.
    //
    // Ambient fallback (#238): when MessagingOptions.TenantContextRequired = true and the
    // typed property is unset, resolve from the ambient ICurrentTenant. If both are null, throw
    // MissingTenantContextException, unless the publish is marked MessageOptions.IsSystemMessage.
    // Sibling of the EF (#234) and Mediator (#236) tenancy guards.
    //
    private void _ApplyTenantId(Dictionary<string, string?> headers, MessageOptions? options)
    {
        var typed = options?.TenantId;
        var rawPresent = headers.TryGetValue(Headers.TenantId, out var raw);
        var rawSet = rawPresent && !string.IsNullOrWhiteSpace(raw);

        // Typed unset, raw set → reject regardless of TenantContextRequired so injection
        // attempts cannot bypass by enabling strict tenancy.
        if (typed is null && rawSet)
        {
            var safeRawForReservedMessage = LogSanitizer.Sanitize(raw, MessageOptions.TenantIdMaxLength);

            var ex = new InvalidOperationException(
                $"Header '{Headers.TenantId}' is reserved. "
                    + "Use the typed TenantId property on your publish options to set the tenant identifier."
            )
            {
                Data = { ["Headers.TenantId.Raw"] = safeRawForReservedMessage },
            };

            throw ex;
        }

        // Typed unset (and raw unset since the path above rejected) — fall back to ambient
        // tenant when strict tenancy is required.
        if (typed is null && _options.TenantContextRequired)
        {
            typed = options?.SuppressAmbientBusinessContext == true ? null : currentTenant.Id;

            if (string.IsNullOrWhiteSpace(typed))
            {
                typed = null;

                if (!_IsHostScopeSystemMessage(options))
                {
                    var ex = new MissingTenantContextException(
                        options?.SuppressAmbientBusinessContext == true
                            ? "Publish requires an explicit TenantId when SuppressAmbientBusinessContext is enabled. "
                                + "Set TenantId on your publish options; a captured system scope cannot satisfy required tenancy."
                            : "Publish requires an ambient tenant context but none was set. "
                                + "Set TenantId on your publish options explicitly, or wrap the publish in "
                                + "ICurrentTenant.Change(tenantId) to scope the AsyncLocal accessor "
                                + "(common pattern for background workers and IHostedService callers)."
                    );
                    throw ex;
                }
            }
        }

        if (typed is null)
        {
            // Strip any whitespace-only key so transports do not see it.
            if (rawPresent)
            {
                headers.Remove(Headers.TenantId);
            }

            return;
        }

        _ValidateTenantId(typed);

        if (rawSet && !string.Equals(raw, typed, StringComparison.Ordinal))
        {
            // Sanitize wire-side raw value before interpolating into the exception message.
            // Charset validation is delegated to consumers, so a malicious caller could otherwise
            // smuggle CR/LF/control chars into Exception.Message and downstream log sinks.
            var safeRaw = LogSanitizer.Sanitize(raw, MessageOptions.TenantIdMaxLength);

            var ex = new InvalidOperationException(
                $"Options.TenantId='{typed}' disagrees with header '{Headers.TenantId}'='{safeRaw}'. "
                    + "Set the typed property only."
            )
            {
                Data =
                {
                    [$"{nameof(PublishOptions)}.{nameof(PublishOptions.TenantId)}"] = typed,
                    ["Headers.TenantId.Raw"] = safeRaw,
                },
            };

            throw ex;
        }

        headers[Headers.TenantId] = typed;
    }

    // A system message (cache invalidation, change announcement) is host-level traffic the framework sends from host
    // scope, so a missing tenant is expected there. The waiver holds only while no ambient tenant exists: code running
    // for a tenant keeps that tenant stamped, and cannot pair the flag with SuppressAmbientBusinessContext to publish
    // into host scope.
    private bool _IsHostScopeSystemMessage(MessageOptions? options) =>
        options?.IsSystemMessage == true && string.IsNullOrWhiteSpace(currentTenant.Id);

    private static void _ValidateTenantId(string tenantId)
    {
        Argument.IsNotNullOrWhiteSpace(tenantId);

        Argument.IsLessThanOrEqualTo(
            tenantId.Length,
            MessageOptions.TenantIdMaxLength,
            _TenantIdTooLongMessage,
            paramName: nameof(tenantId)
        );

        _ValidateHeaderValue(Headers.TenantId, tenantId);
    }

    private void _ApplyCulture(Dictionary<string, string?> headers, MessageOptions? options)
    {
        var captureAmbient =
            _options.PropagateCulture
            && options?.SuppressAmbientBusinessContext != true
            && (options?.IsSystemMessage != true || options.KeepsAmbientCulture);

        if (
            !CultureHelper.TryResolveTags(
                options?.Culture,
                options?.UICulture,
                captureAmbient,
                MessageOptions.CultureMaxLength,
                out var resolvedCulture,
                out var resolvedUICulture,
                out var invalidTag,
                out var invalidIsUICulture
            )
        )
        {
            var paramName = invalidIsUICulture ? nameof(MessageOptions.UICulture) : nameof(MessageOptions.Culture);
            var safeTag = LogSanitizer.Sanitize(invalidTag!, MessageOptions.CultureMaxLength);
            throw new ArgumentException(
                $"Options.{paramName} '{safeTag}' is not a valid culture name (must be a recognized BCP-47 culture tag of at most {MessageOptions.CultureMaxLength} characters).",
                paramName
            );
        }

        if (resolvedCulture is not null)
        {
            headers[Headers.Culture] = resolvedCulture;
        }

        if (resolvedUICulture is not null)
        {
            headers[Headers.UICulture] = resolvedUICulture;
        }
    }

    private static void _ValidateCustomHeaderNames(Dictionary<string, string?> headers)
    {
        foreach (var headerName in headers.Keys)
        {
            _ValidateHeaderName(headerName);

            if (_ReservedHeaders.Contains(headerName))
            {
                throw new InvalidOperationException(
                    $"Header '{headerName}' is reserved. Use the typed publish options properties for messaging metadata overrides."
                );
            }
        }
    }

    private DateTimeOffset _ResolvePublishAt(TimeSpan? delayTime)
    {
        var publishAt = timeProvider.GetUtcNow();
        if (delayTime is { } delay)
        {
            publishAt += delay;
        }

        return publishAt;
    }

    /// <summary>
    /// The absolute delivery deadline for a publish, or <see langword="null"/> when neither the caller's
    /// <see cref="MessageOptions.DeliverWithin"/> nor the contract's default sets one. Rejects a non-positive per-call
    /// period before any side effect (the contract builder already rejected a non-positive default), and a
    /// schedule whose due time (<paramref name="publishAt"/>) lands at or after the deadline: such a message could
    /// never be delivered, so accepting it would only move the drop into the relay.
    /// </summary>
    private DateTimeOffset? _ResolveDeliverBy(
        MessageOptions? options,
        MessageMetadata? metadata,
        DateTimeOffset publishAt,
        TimeSpan? delayTime
    )
    {
        // A per-call value wins over the contract default, shorter or longer.
        string source;
        TimeSpan deliverWithin;
        if (options?.DeliverWithin is { } perCall)
        {
            Argument.IsPositive(
                perCall,
                "Options.DeliverWithin must be a positive period; the message is dropped once it passes."
            );
            (source, deliverWithin) = ("Options.DeliverWithin", perCall);
        }
        else if (metadata?.DeliverWithin is { } contractDefault)
        {
            (source, deliverWithin) = ("The contract's DeliverWithin", contractDefault);
        }
        else
        {
            return null;
        }

        var deliverBy = timeProvider.GetUtcNow().Add(deliverWithin);
        if (publishAt >= deliverBy)
        {
            var dueIn = delayTime is { } delay ? $"delayed by {delay}" : $"scheduled at {publishAt:O}";
            throw new ArgumentException(
                $"{source} ({deliverWithin}) ends at or after the message becomes deliverable ({dueIn}), "
                    + "so it could never be delivered. Pass a longer Options.DeliverWithin or shorten the delay or schedule.",
                nameof(options)
            );
        }

        return deliverBy;
    }

    private string _ApplyPrefix(Type messageType, string topicName)
    {
        if (string.IsNullOrWhiteSpace(_options.MessageNamePrefix))
        {
            return topicName;
        }

        if (_prefixedNames.TryGetValue(messageType, out var known))
        {
            // A type has one topic. Only a name made at run time can differ, and it is joined on every call.
            return string.Equals(known.TopicName, topicName, StringComparison.Ordinal)
                ? known.Name
                : _options.ApplyMessageNamePrefix(topicName);
        }

        var name = _options.ApplyMessageNamePrefix(topicName);
        _prefixedNames.TryAdd(messageType, new PrefixedName(topicName, name));

        return name;
    }

    private static string _VerbFor(MessageLane lane) => lane == MessageLane.Queue ? "enqueue" : "publish";

    private sealed record PrefixedName(string TopicName, string Name);
}

internal sealed class PreparedPublishMessage
{
    public required string MessageName { get; init; }

    public required DateTimeOffset PublishAt { get; init; }

    public required Message Message { get; init; }

    public required MessageLane Lane { get; init; }

    public required Type DeclaredMessageType { get; init; }

    public required Type ConcreteMessageType { get; init; }

    /// <summary>
    /// The longest body the lane sends inline when its contract opted into the claim check; <see langword="null"/>
    /// when it did not.
    /// </summary>
    public int? ClaimCheckThreshold { get; init; }
}
