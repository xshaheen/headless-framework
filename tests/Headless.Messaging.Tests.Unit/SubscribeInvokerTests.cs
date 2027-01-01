// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Headless.Context;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tests.ClaimCheck;

namespace Tests;

public sealed class SubscribeInvokerTests : TestBase
{
    private const string _MessageName = "test.messageName";
    private static readonly DateTimeOffset _FixedAdded = new(2026, 3, 24, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task should_invoke_consumer_with_compiled_dispatcher()
    {
        var mediumMessage = _CreateMediumMessage("test-123");

        var result = await _InvokeAsync<InvokerTestConsumer>(mediumMessage);

        result.Should().NotBeNull();
        result.MessageId.Should().Be(mediumMessage.Origin.Id);
    }

    [Fact]
    public async Task should_deserialize_json_message()
    {
        var mediumMessage = _CreateMediumMessage("test-456");

        var result = await _InvokeAsync<InvokerTestConsumer>(mediumMessage);

        result.Should().NotBeNull();
        InvokerTestConsumer.LastConsumed.Should().NotBeNull();
        InvokerTestConsumer.LastConsumed.Message.Id.Should().Be("test-456");
    }

    [Fact]
    public async Task should_build_consume_context_with_correct_metadata()
    {
        var messageId = Guid.NewGuid().ToString();
        var correlationId = Guid.NewGuid();
        var mediumMessage = _CreateMediumMessage(
            "test-789",
            messageId: messageId,
            correlationId: correlationId,
            causationId: "parent-message",
            contractVersion: "2",
            transportAddress: "headless.bus.test.messageName"
        );

        await _InvokeAsync<InvokerTestConsumer>(mediumMessage);

        var consumed = InvokerTestConsumer.LastConsumed;
        consumed.Should().NotBeNull();
        consumed.MessageId.Should().Be(messageId);
        consumed.CorrelationId.Should().Be(correlationId.ToString());
        consumed.CausationId.Should().Be("parent-message");
        consumed.ContractVersion.Should().Be("2");
        consumed.TransportAddress.Should().Be("headless.bus.test.messageName");
        consumed.MessageName.Should().Be(_MessageName);
        consumed.Headers.Should().NotBeNull();
        InvokerTestConsumer
            .LastCausalScope.Should()
            .Be(new CausalContext(correlationId.ToString(), mediumMessage.StorageId.ToString("D")));
        CausalScope.Current.Should().BeNull();
    }

    [Fact]
    public async Task should_deserialize_string_payload_with_configured_json_options()
    {
        // given - a host that speaks camelCase on the wire, and a stored payload in that dialect
        var mediumMessage = _CreateRawMediumMessage("""{"id":"camel-case-payload"}""");

        // when
        await _InvokeAsync<InvokerTestConsumer>(mediumMessage, setup =>
            setup.Options.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        );

        // then
        InvokerTestConsumer.LastConsumed.Should().NotBeNull();
        InvokerTestConsumer.LastConsumed!.Message.Id.Should().Be("camel-case-payload");
    }

    [Theory]
    [InlineData(null, "*Failed to deserialize message*")]
    [InlineData(12345, "*Unsupported message value type*")]
    [InlineData("{ invalid-json-not-parseable }", "*Failed to deserialize message*")]
    public async Task should_throw_message_deserialization_exception_for_invalid_payloads(
        object? payload,
        string expectedMessage
    )
    {
        var mediumMessage = _CreateRawMediumMessage(payload);

        Func<Task> act = async () => _ = await _InvokeAsync<InvokerTestConsumer>(mediumMessage);

        await act.Should().ThrowAsync<MessageDeserializationException>().WithMessage(expectedMessage);
    }

    [Fact]
    public async Task should_throw_when_the_descriptor_declares_no_message_type()
    {
        var mediumMessage = _CreateMediumMessage("test");

        // A descriptor without a message type cannot be deserialized into.
        var badDescriptor = new ConsumerExecutorDescriptor
        {
            Lane = MessageLane.Bus,
            ConsumerType = typeof(InvokerTestConsumer),
            MessageName = _MessageName,
            SubscriptionName = "test",
        };

        Func<Task> act = async () =>
            _ = await _InvokeAsync<InvokerTestConsumer>(mediumMessage, descriptor: badDescriptor);

        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*InvokerTestConsumer*declares no message type*");
    }

    [Fact]
    public async Task should_handle_cancellation_token()
    {
        var mediumMessage = _CreateMediumMessage("test");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        Func<Task> act = async () =>
            _ = await _InvokeAsync<CancellableConsumer>(mediumMessage, cancellationToken: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_wrap_unrelated_operation_canceled_exception_during_claimed_body_deserialization()
    {
        // given: a claimed message whose custom serializer throws an unrelated OperationCanceledException while the
        // caller's token is not cancelled
        var (mediumMessage, claimCheck) = await _CreateClaimedMediumMessageAsync("claim-unrelated-oce");
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging => messaging.Message(InvokerTestMessage.Topic, MessageLanes.Both));
        services.AddHeadlessMessaging(setup => setup.AddConsumer<InvokerTestConsumer>());
        services.AddSingleton<IMessageClaimCheck>(claimCheck);
        services.AddSingleton<IMessageSerializer>(sp => new FaultingDeserializeSerializer(
            new JsonUtf8Serializer(sp.GetRequiredService<IOptions<MessagingOptions>>()),
            static _ => throw new OperationCanceledException("serializer internal timeout")
        ));

        await using var provider = services.BuildServiceProvider();
        var invoker = provider.GetRequiredService<ISubscribeInvoker>();
        var descriptor = _SelectDescriptor(provider);

        // when
        Func<Task> act = async () =>
            _ = await invoker.InvokeAsync(new ConsumerContext(descriptor, mediumMessage), AbortToken);

        // then
        await act.Should().ThrowAsync<MessageDeserializationException>();
    }

    [Fact]
    public async Task should_propagate_operation_canceled_exception_when_token_cancels_during_claimed_body_deserialization()
    {
        // given: a claimed message whose custom serializer observes cancellation via a linked token
        var (mediumMessage, claimCheck) = await _CreateClaimedMediumMessageAsync("claim-cancelled-oce");
        using var cts = new CancellationTokenSource();
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging => messaging.Message(InvokerTestMessage.Topic, MessageLanes.Both));
        services.AddHeadlessMessaging(setup => setup.AddConsumer<InvokerTestConsumer>());
        services.AddSingleton<IMessageClaimCheck>(claimCheck);
        services.AddSingleton<IMessageSerializer>(sp => new FaultingDeserializeSerializer(
            new JsonUtf8Serializer(sp.GetRequiredService<IOptions<MessagingOptions>>()),
            token =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
                cts.Cancel();
                linked.Token.ThrowIfCancellationRequested();
                return ValueTask.FromException<Message>(new InvalidOperationException("unreachable"));
            }
        ));

        await using var provider = services.BuildServiceProvider();
        var invoker = provider.GetRequiredService<ISubscribeInvoker>();
        var descriptor = _SelectDescriptor(provider);

        // when
        Func<Task> act = async () =>
            _ = await invoker.InvokeAsync(new ConsumerContext(descriptor, mediumMessage), cts.Token);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_use_the_message_as_the_cause_when_the_delivery_stores_no_received_row()
    {
        // given an every-instance delivery, which carries no storage id
        var messageId = Guid.NewGuid().ToString();
        var correlationId = Guid.NewGuid();
        var mediumMessage = _CreateMediumMessage("broadcast", messageId: messageId, correlationId: correlationId);
        mediumMessage.StorageId = Guid.Empty;

        // when
        await _InvokeAsync<InvokerTestConsumer>(mediumMessage);

        // then
        InvokerTestConsumer.LastCausalScope.Should().Be(new CausalContext(correlationId.ToString(), messageId));
    }

    [Fact]
    public async Task should_handle_nullable_correlation_id()
    {
        var mediumMessage = _CreateMediumMessage("test", correlationId: null);

        await _InvokeAsync<InvokerTestConsumer>(mediumMessage);

        var consumed = InvokerTestConsumer.LastConsumed;
        consumed.Should().NotBeNull();
        consumed.CorrelationId.Should().BeNull();
        InvokerTestConsumer.LastCausalScope.Should().BeNull();
    }

    [Fact]
    public async Task should_open_a_scope_without_correlation_when_the_consumed_id_holds_a_control_character()
    {
        // given a foreign correlation id that no message the handler causes could carry
        const string correlationId = "order\r\n42";
        var mediumMessage = _CreateMediumMessage("test");
        mediumMessage.Origin.Headers[Headers.CorrelationId] = correlationId;

        // when
        await _InvokeAsync<InvokerTestConsumer>(mediumMessage);

        // then the handler reads the id as it arrived, and the jobs and events it starts take a correlation of their own
        var consumed = InvokerTestConsumer.LastConsumed;
        consumed.Should().NotBeNull();
        consumed.CorrelationId.Should().Be(correlationId);
        InvokerTestConsumer.LastCausalScope.Should().BeNull();
    }

    [Fact]
    public async Task should_propagate_response_headers_and_leave_result_empty_when_consumer_sets_only_headers()
    {
        var mediumMessage = _CreateMediumMessage("callback", callbackName: "callbacks.messageName");

        var result = await _InvokeAsync<ResponseHeaderConsumer>(mediumMessage);

        result.CallbackName.Should().Be("callbacks.messageName");
        result.CallbackHeader.Should().NotBeNull();
        result.CallbackHeader!["response-key"].Should().Be("response-value");
        result.Result.Should().BeNull();
        result.ResultType.Should().BeNull();
    }

    [Fact]
    public async Task should_not_carry_a_failed_attempt_response_headers_into_the_next_attempt()
    {
        // given — a consumer that sets a response header and then fails on its first attempt
        await using var provider = _BuildProvider<FailFirstAttemptHeaderConsumer>();
        var invoker = provider.GetRequiredService<ISubscribeInvoker>();
        var descriptor = _SelectDescriptor(provider);
        var mediumMessage = _CreateMediumMessage(Guid.NewGuid().ToString(), callbackName: "callbacks.messageName");

        // when — two attempts at the same stored message, each with its own consumer context, as the executor runs them
        Func<Task> firstAttempt = async () =>
            _ = await invoker.InvokeAsync(new ConsumerContext(descriptor, mediumMessage), AbortToken);
        await firstAttempt.Should().ThrowAsync<Exception>();
        var result = await invoker.InvokeAsync(new ConsumerContext(descriptor, mediumMessage), AbortToken);

        // then — only the attempt that succeeded speaks for the response
        result.CallbackHeader.Should().NotBeNull();
        result.CallbackHeader!.Keys.Should().Equal("x-attempt-2");
    }

    [Theory]
    [InlineData("callbacks.messageName")]
    [InlineData(null)]
    public async Task should_capture_response_value_and_type_set_by_consumer(string? callbackName)
    {
        var mediumMessage = _CreateMediumMessage("callback", callbackName: callbackName);

        var result = await _InvokeAsync<ResponseBodyConsumer>(mediumMessage);

        result.CallbackName.Should().Be(callbackName);
        result.Result.Should().Be(new InvokerResponse("accepted"));
        result.ResultType.Should().Be<InvokerResponse>();
        result.ResponseCallbackName.Should().BeNull();
    }

    [Fact]
    public async Task should_capture_response_value_with_response_headers()
    {
        var mediumMessage = _CreateMediumMessage("callback", callbackName: "callbacks.messageName");

        var result = await _InvokeAsync<ResponseBodyAndHeaderConsumer>(mediumMessage);

        result.Result.Should().Be(new InvokerResponse("accepted"));
        result.ResultType.Should().Be<InvokerResponse>();
        result.CallbackHeader.Should().NotBeNull();
        result.CallbackHeader!["response-key"].Should().Be("response-value");
    }

    [Fact]
    public async Task should_rewrite_callback_name_from_consumer_headers()
    {
        var mediumMessage = _CreateMediumMessage("callback", callbackName: "callbacks.original");

        var result = await _InvokeAsync<RewriteCallbackConsumer>(mediumMessage);

        result.CallbackName.Should().Be("callbacks.rewritten");
        result.Result.Should().Be(new InvokerResponse("accepted"));
    }

    [Fact]
    public async Task should_remove_callback_name_from_consumer_headers()
    {
        var mediumMessage = _CreateMediumMessage("callback", callbackName: "callbacks.original");

        var result = await _InvokeAsync<RemoveCallbackConsumer>(mediumMessage);

        result.CallbackName.Should().BeNull();
        result.Result.Should().Be(new InvokerResponse("accepted"));
    }

    [Fact]
    public async Task should_capture_next_callback_name_set_by_consumer()
    {
        var mediumMessage = _CreateMediumMessage("callback", callbackName: "callbacks.messageName");

        var result = await _InvokeAsync<NextCallbackConsumer>(mediumMessage);

        result.ResponseCallbackName.Should().Be("chain-final");
    }

    [Fact]
    public async Task should_use_sent_time_header_for_consume_context_timestamp()
    {
        var sentTime = new DateTimeOffset(2026, 3, 24, 10, 11, 12, TimeSpan.Zero);
        var mediumMessage = _CreateMediumMessage("timestamp", sentTime: sentTime);

        await _InvokeAsync<InvokerTestConsumer>(mediumMessage);

        InvokerTestConsumer.LastConsumed.Should().NotBeNull();
        InvokerTestConsumer.LastConsumed!.Timestamp.Should().Be(sentTime);
    }

    public static TheoryData<string, string, string?> TenantIdCases =>
        new()
        {
            { "tenant-happy", "tenant-123", "tenant-123" },
            {
                "tenant-boundary",
                new string('x', MessageOptions.TenantIdMaxLength),
                new string('x', MessageOptions.TenantIdMaxLength)
            },
            { "tenant-oversized", new string('x', MessageOptions.TenantIdMaxLength + 1), null },
        };

    [Theory]
    [MemberData(nameof(TenantIdCases))]
    public async Task should_resolve_tenant_id_from_inbound_header(
        string messageId,
        string inboundTenantId,
        string? expectedTenantId
    )
    {
        var mediumMessage = _CreateMediumMessage(messageId, tenantId: inboundTenantId);

        await _InvokeAsync<InvokerTestConsumer>(mediumMessage);

        InvokerTestConsumer.LastConsumed.Should().NotBeNull();
        InvokerTestConsumer.LastConsumed!.TenantId.Should().Be(expectedTenantId);
    }

    private async Task<ConsumerExecutedResult> _InvokeAsync<TConsumer>(
        MediumMessage mediumMessage,
        Action<MessagingSetupBuilder>? configure = null,
        ConsumerExecutorDescriptor? descriptor = null,
        CancellationToken? cancellationToken = null
    )
        where TConsumer : class, IConsume<InvokerTestMessage>
    {
        await using var provider = _BuildProvider<TConsumer>(configure);
        var invoker = provider.GetRequiredService<ISubscribeInvoker>();
        var selected = descriptor ?? _SelectDescriptor(provider);
        return await invoker.InvokeAsync(new ConsumerContext(selected, mediumMessage), cancellationToken ?? AbortToken);
    }

    private static ServiceProvider _BuildProvider<TConsumer>(Action<MessagingSetupBuilder>? configure = null)
        where TConsumer : class, IConsume<InvokerTestMessage>
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging => messaging.Message(InvokerTestMessage.Topic, MessageLanes.Both));
        services.AddHeadlessMessaging(setup =>
        {
            setup.AddConsumer<TConsumer>();
            configure?.Invoke(setup);
        });

        return services.BuildServiceProvider();
    }

    private static MediumMessage _CreateRawMediumMessage(object? value) =>
        new()
        {
            StorageId = Guid.NewGuid(),
            Origin = new Message(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [Headers.MessageId] = Guid.NewGuid().ToString(),
                    [Headers.MessageName] = _MessageName,
                },
                value
            ),
            Content = string.Empty,
            Lane = MessageLane.Bus,
            Added = _FixedAdded,
        };

    private static MediumMessage _CreateMediumMessage(
        string payloadId,
        string? messageId = null,
        Guid? correlationId = null,
        string? callbackName = null,
        DateTimeOffset? sentTime = null,
        string? tenantId = null,
        string? causationId = null,
        string? contractVersion = null,
        string? transportAddress = null
    )
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = messageId ?? Guid.NewGuid().ToString(),
            [Headers.MessageName] = _MessageName,
        };

        void Set(string key, string? value)
        {
            if (value is not null)
            {
                headers[key] = value;
            }
        }

        Set(Headers.CorrelationId, correlationId?.ToString());
        Set(Headers.CausationId, causationId);
        Set(Headers.ContractVersion, contractVersion);
        Set(Headers.TransportAddress, transportAddress);
        Set(Headers.CallbackName, string.IsNullOrWhiteSpace(callbackName) ? null : callbackName);
        Set(Headers.SentTime, sentTime?.UtcDateTime.ToString(CultureInfo.InvariantCulture));
        Set(Headers.TenantId, tenantId);

        var json = JsonSerializer.Serialize(new InvokerTestMessage(payloadId));

        return new MediumMessage
        {
            StorageId = Guid.NewGuid(),
            Origin = new Message(headers, json),
            Content = json,
            Lane = MessageLane.Bus,
            Added = _FixedAdded,
        };
    }

    // The host's own descriptor, so the invoker runs the consumer through the dispatch its declaration registered.
    private static ConsumerExecutorDescriptor _SelectDescriptor(IServiceProvider provider) =>
        provider.GetRequiredService<IConsumerServiceSelector>().SelectCandidates().Single();

    private async Task<(MediumMessage Message, FakeMessageClaimCheck ClaimCheck)> _CreateClaimedMediumMessageAsync(
        string payloadId
    )
    {
        var claimCheck = new FakeMessageClaimCheck();
        var bodyBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new InvokerTestMessage(payloadId)));
        var messageId = Guid.NewGuid().ToString();
        var location = await claimCheck.StoreAsync(
            new MessageClaimStoreContext
            {
                MessageName = _MessageName,
                Lane = MessageLane.Bus,
                MessageId = messageId,
            },
            bodyBytes,
            AbortToken
        );
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bodyBytes));
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = messageId,
            [Headers.MessageName] = _MessageName,
            [Headers.ClaimCheck] = $"v1;length={bodyBytes.Length};sha256={sha256};location={location}",
        };

        var mediumMessage = new MediumMessage
        {
            StorageId = Guid.NewGuid(),
            Origin = new Message(headers, value: null),
            Content = string.Empty,
            Lane = MessageLane.Bus,
            Added = _FixedAdded,
        };

        return (mediumMessage, claimCheck);
    }

    private sealed class FaultingDeserializeSerializer(
        IMessageSerializer inner,
        Func<CancellationToken, ValueTask<Message>> onDeserialize
    ) : IMessageSerializer
    {
        public string Serialize(Message message) => inner.Serialize(message);

        public string Serialize(Message message, ReadOnlyMemory<byte> serializedValue) =>
            inner.Serialize(message, serializedValue);

        public ValueTask<TransportMessage> SerializeToTransportMessageAsync(
            Message message,
            CancellationToken cancellationToken = default
        ) => inner.SerializeToTransportMessageAsync(message, cancellationToken);

        public Message? Deserialize(string json) => inner.Deserialize(json);

        public ValueTask<Message> DeserializeAsync(
            TransportMessage transportMessage,
            Type? valueType,
            CancellationToken cancellationToken = default
        ) => onDeserialize(cancellationToken);

        public object? Deserialize(object value, Type valueType) => inner.Deserialize(value, valueType);

        public bool IsJsonType(object jsonObject) => inner.IsJsonType(jsonObject);
    }
}

// Test message and consumers
public sealed record InvokerTestMessage(string Id)
{
    public static readonly SignalTopic<InvokerTestMessage> Topic = new("test.messageName");
}

public sealed record InvokerResponse(string Status);

[BusConsumer("tests.subscribe-invoker.primary")]
public sealed class InvokerTestConsumer : IConsume<InvokerTestMessage>
{
    public static ConsumeContext<InvokerTestMessage>? LastConsumed { get; private set; }

    public static CausalContext? LastCausalScope { get; private set; }

    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<InvokerTestMessage> context,
        CancellationToken cancellationToken
    )
    {
        LastConsumed = context;
        LastCausalScope = CausalScope.Current;
        return ValueTask.FromResult(Result.Success);
    }
}

[BusConsumer("tests.subscribe-invoker.cancellable")]
public sealed class CancellableConsumer : IConsume<InvokerTestMessage>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<InvokerTestMessage> context,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Result.Success);
    }
}

[BusConsumer("tests.subscribe-invoker.response-header")]
public sealed class ResponseHeaderConsumer : IConsume<InvokerTestMessage>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<InvokerTestMessage> context,
        CancellationToken cancellationToken
    )
    {
        context.SetResponseHeader("response-key", "response-value");
        return ValueTask.FromResult(Result.Success);
    }
}

[BusConsumer("tests.subscribe-invoker.fail-first-attempt-header")]
public sealed class FailFirstAttemptHeaderConsumer : IConsume<InvokerTestMessage>
{
    private static readonly ConcurrentDictionary<string, int> _Attempts = new(StringComparer.Ordinal);

    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<InvokerTestMessage> context,
        CancellationToken cancellationToken
    )
    {
        var attempt = _Attempts.AddOrUpdate(context.Message.Id, 1, static (_, previous) => previous + 1);
        context.SetResponseHeader("x-attempt-" + attempt.ToString(CultureInfo.InvariantCulture), "set");

        return attempt == 1
            ? throw new InvalidOperationException("The first attempt fails after setting its header.")
            : ValueTask.FromResult(Result.Success);
    }
}

[BusConsumer("tests.subscribe-invoker.response-body")]
public sealed class ResponseBodyConsumer : IConsume<InvokerTestMessage>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<InvokerTestMessage> context,
        CancellationToken cancellationToken
    )
    {
        context.SetResponse(new InvokerResponse("accepted"));
        return ValueTask.FromResult(Result.Success);
    }
}

[BusConsumer("tests.subscribe-invoker.response-body-header")]
public sealed class ResponseBodyAndHeaderConsumer : IConsume<InvokerTestMessage>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<InvokerTestMessage> context,
        CancellationToken cancellationToken
    )
    {
        context.SetResponse(new InvokerResponse("accepted"));
        context.SetResponseHeader("response-key", "response-value");
        return ValueTask.FromResult(Result.Success);
    }
}

[BusConsumer("tests.subscribe-invoker.rewrite-callback")]
public sealed class RewriteCallbackConsumer : IConsume<InvokerTestMessage>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<InvokerTestMessage> context,
        CancellationToken cancellationToken
    )
    {
        context.SetResponseDestination("callbacks.rewritten");
        context.SetResponse(new InvokerResponse("accepted"));
        return ValueTask.FromResult(Result.Success);
    }
}

[BusConsumer("tests.subscribe-invoker.remove-callback")]
public sealed class RemoveCallbackConsumer : IConsume<InvokerTestMessage>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<InvokerTestMessage> context,
        CancellationToken cancellationToken
    )
    {
        context.SuppressResponse();
        context.SetResponse(new InvokerResponse("accepted"));
        return ValueTask.FromResult(Result.Success);
    }
}

[BusConsumer("tests.subscribe-invoker.next-callback")]
public sealed class NextCallbackConsumer : IConsume<InvokerTestMessage>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<InvokerTestMessage> context,
        CancellationToken cancellationToken
    )
    {
        context.SetResponseCallbackName("chain-final");
        return ValueTask.FromResult(Result.Success);
    }
}
