// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Messaging;
using Headless.Testing.Tests;
using Tests.Capabilities;
using MessagingHeaders = Headless.Messaging.Headers;

namespace Tests;

/// <summary>Base class for transport implementation tests.</summary>
[PublicAPI]
public abstract class TransportTestsBase : TestBase
{
    /// <summary>Gets the transport instance for testing.</summary>
    protected virtual ITransport? GetTransport()
    {
        return null;
    }

    /// <summary>Gets the bus transport instance for testing.</summary>
    protected virtual IBusTransport GetBusTransport()
    {
        var legacyTransport = GetTransport();

        return legacyTransport is not null
            ? new BusTransportAdapter(legacyTransport)
            : throw new InvalidOperationException("No bus transport was configured for this test.");
    }

    /// <summary>Gets the queue transport instance for testing.</summary>
    protected virtual IQueueTransport GetQueueTransport()
    {
        var legacyTransport = GetTransport();

        return legacyTransport is not null
            ? new QueueTransportAdapter(legacyTransport)
            : throw new InvalidOperationException("No queue transport was configured for this test.");
    }

    /// <summary>Gets the transport capabilities for conditional test execution.</summary>
    protected virtual TransportCapabilities Capabilities => TransportCapabilities.Default;

    /// <summary>Creates a valid transport message with required headers.</summary>
    protected static TransportMessage CreateMessage(
        string? messageId = null,
        string? messageName = null,
        ReadOnlyMemory<byte>? body = null,
        IDictionary<string, string?>? additionalHeaders = null
    )
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            { MessagingHeaders.MessageId, messageId ?? Guid.NewGuid().ToString() },
            { MessagingHeaders.MessageName, messageName ?? "TestMessage" },
        };

        if (additionalHeaders is not null)
        {
            foreach (var header in additionalHeaders)
            {
                headers[header.Key] = header.Value;
            }
        }

        return new TransportMessage(headers, body ?? "test-body"u8.ToArray());
    }

    [Fact]
    public virtual async Task should_send_message_successfully()
    {
        // given
        await using var transport = _GetPrimaryTransport();
        var message = CreateMessage();

        // when
        var result = await transport.SendAsync(message);

        // then
        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_send_bus_message_successfully()
    {
        if (!Capabilities.SupportsBusTransport)
        {
            Assert.Skip("Transport does not support bus intent");
        }

        // given
        await using var transport = GetBusTransport();
        var message = CreateMessage();

        // when
        var result = await transport.SendAsync(message);

        // then
        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_send_queue_message_successfully()
    {
        if (!Capabilities.SupportsQueueTransport)
        {
            Assert.Skip("Transport does not support queue intent");
        }

        // given
        await using var transport = GetQueueTransport();
        var message = CreateMessage();

        // when
        var result = await transport.SendAsync(message);

        // then
        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_have_valid_broker_address()
    {
        // given, when
        await using var transport = _GetPrimaryTransport();

        // then
        transport.BrokerAddress.Name.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public virtual async Task should_accept_message_with_application_headers()
    {
        // Skip if transport doesn't support headers
        if (!Capabilities.SupportsHeaders)
        {
            Assert.Skip("Transport does not support headers");
        }

        // given
        await using var transport = _GetPrimaryTransport();
        var customHeaders = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            { "CustomHeader1", "Value1" },
            { "CustomHeader2", "Value2" },
        };
        var message = CreateMessage(additionalHeaders: customHeaders);

        // when
        var result = await transport.SendAsync(message);

        // then
        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_send_multiple_messages_individually()
    {
        // given
        await using var transport = _GetPrimaryTransport();
        var messages = Enumerable.Range(0, 10).Select(i => CreateMessage(messageId: $"multi-msg-{i}")).ToList();

        // when
        var results = new List<OperateResult>();
        foreach (var message in messages)
        {
            results.Add(await transport.SendAsync(message));
        }

        // then
        results.Should().AllSatisfy(r => r.Succeeded.Should().BeTrue());
    }

    [Fact]
    public virtual async Task should_return_failed_result_when_sending_after_dispose()
    {
        // given
        var transport = _GetPrimaryTransport();
        await transport.DisposeAsync();

        var message = CreateMessage();

        // when
        var result = await transport.SendAsync(message, AbortToken);

        // then - the contract is a failed result, never an exception, so publishers handle it like any send failure
        result.Succeeded.Should().BeFalse();
        result.Exception.Should().BeOfType<ObjectDisposedException>();
    }

    [Fact]
    public virtual async Task should_handle_empty_message_body()
    {
        // given
        await using var transport = _GetPrimaryTransport();
        var message = CreateMessage(body: ReadOnlyMemory<byte>.Empty);

        // when
        var result = await transport.SendAsync(message);

        // then
        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_handle_large_message_body()
    {
        // given
        await using var transport = _GetPrimaryTransport();
        var largeBody = new byte[64 * 1024]; // 64KB
        Random.Shared.NextBytes(largeBody);
        var message = CreateMessage(body: largeBody);

        // when
        var result = await transport.SendAsync(message);

        // then
        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_dispose_async_without_exception()
    {
        // given
        var transport = _GetPrimaryTransport();

        // when & then - dispose should complete without exception
        var act = () => transport.DisposeAsync().AsTask();
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public virtual async Task should_handle_concurrent_sends()
    {
        // given
        await using var transport = _GetPrimaryTransport();
        var results = new ConcurrentBag<OperateResult>();
        var tasks = Enumerable
            .Range(0, 50)
            .Select(async i =>
            {
                var message = CreateMessage(messageId: $"concurrent-msg-{i}");
                var result = await transport.SendAsync(message);
                results.Add(result);
            });

        // when
        await Task.WhenAll(tasks);

        // then: a failed send names its error, so an intermittent failure shows why it failed and not only that it did
        results.Should().HaveCount(50);
        results
            .Where(r => !r.Succeeded)
            .Select(r => r.Exception?.ToString() ?? "failed without an exception")
            .Should()
            .BeEmpty();
    }

    [Fact]
    public virtual async Task should_accept_message_with_id()
    {
        // given
        await using var transport = _GetPrimaryTransport();
        var expectedId = Guid.NewGuid().ToString();
        var message = CreateMessage(messageId: expectedId);

        // when
        var result = await transport.SendAsync(message);

        // then
        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_accept_message_with_name()
    {
        // given
        await using var transport = _GetPrimaryTransport();
        const string expectedName = "TestMessageName";
        var message = CreateMessage(messageName: expectedName);

        // when
        var result = await transport.SendAsync(message);

        // then
        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_handle_special_characters_in_message_body()
    {
        // given
        await using var transport = _GetPrimaryTransport();
        const string specialContent = "{\"text\": \"Hello \\\"World\\\" with émojis 🎉 and unicode: 日本語\"}";
        var message = CreateMessage(body: Encoding.UTF8.GetBytes(specialContent));

        // when
        var result = await transport.SendAsync(message);

        // then
        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_handle_null_header_values()
    {
        // given
        await using var transport = _GetPrimaryTransport();
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal) { { "NullableHeader", null } };
        var message = CreateMessage(additionalHeaders: headers);

        // when
        var result = await transport.SendAsync(message);

        // then
        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public virtual async Task should_handle_correlation_id_header()
    {
        // given
        await using var transport = _GetPrimaryTransport();
        var correlationId = Guid.NewGuid().ToString();
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            { MessagingHeaders.CorrelationId, correlationId },
        };
        var message = CreateMessage(additionalHeaders: headers);

        // when
        var result = await transport.SendAsync(message);

        // then
        result.Succeeded.Should().BeTrue();
        message.GetCorrelationId().Should().Be(correlationId);
    }

    private sealed class BusTransportAdapter(ITransport transport) : IBusTransport
    {
        public BrokerAddress BrokerAddress => transport.BrokerAddress;

        public Task<OperateResult> SendAsync(TransportMessage message, CancellationToken cancellationToken = default)
        {
            return transport.SendAsync(message, cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            return transport.DisposeAsync();
        }
    }

    private sealed class QueueTransportAdapter(ITransport transport) : IQueueTransport
    {
        public BrokerAddress BrokerAddress => transport.BrokerAddress;

        public Task<OperateResult> SendAsync(TransportMessage message, CancellationToken cancellationToken = default)
        {
            return transport.SendAsync(message, cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            return transport.DisposeAsync();
        }
    }

    private ProbeTransport _GetPrimaryTransport()
    {
        if (Capabilities.SupportsBusTransport)
        {
            var busTransport = GetBusTransport();
            return new ProbeTransport(busTransport.BrokerAddress, busTransport.SendAsync, busTransport.DisposeAsync);
        }

        if (Capabilities.SupportsQueueTransport)
        {
            var queueTransport = GetQueueTransport();
            return new ProbeTransport(
                queueTransport.BrokerAddress,
                queueTransport.SendAsync,
                queueTransport.DisposeAsync
            );
        }

        var legacyTransport = GetTransport();

        return legacyTransport is not null
            ? new ProbeTransport(legacyTransport.BrokerAddress, legacyTransport.SendAsync, legacyTransport.DisposeAsync)
            : throw new InvalidOperationException("No transport was configured for this test.");
    }

    private sealed class ProbeTransport(
        BrokerAddress brokerAddress,
        Func<TransportMessage, CancellationToken, Task<OperateResult>> sendAsync,
        Func<ValueTask> disposeAsync
    ) : IAsyncDisposable
    {
        public BrokerAddress BrokerAddress { get; } = brokerAddress;

        public Task<OperateResult> SendAsync(TransportMessage message, CancellationToken cancellationToken = default)
        {
            return sendAsync(message, cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            return disposeAsync();
        }
    }
}
