// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests.IntegrationTests;

/// <summary>
/// Integration tests verifying IBus works with real InMemory transport.
/// These tests verify end-to-end message flow from publishing to consumption.
/// </summary>
/// <remarks>
/// These tests use static state to capture messages because the DI container creates
/// its own consumer instances. This is the standard pattern used across the codebase.
/// </remarks>
public sealed class IBusIntegrationTests : TestBase
{
    public override ValueTask InitializeAsync()
    {
        // Reset static state before each test to ensure isolation
        DirectTestConsumer.Reset();
        DirectAnalyticsConsumer.Reset();
        DirectTestConsumerWithHeaders.Reset();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task should_send_message_directly_to_transport_and_receive_by_consumer()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging(x => x.AddProvider(LoggerProvider));
        services.ConfigureMessaging(messaging =>
            messaging.Message<DirectTestMessage>("direct-test-messageName", MessageLanes.Bus)
        );
        services.AddHeadlessMessaging(messaging =>
        {
            messaging.AddConsumer<DirectTestConsumer>();
            messaging.Options.Version = "v1";
            messaging.UseInMemory();
            messaging.UseProcessLocalInMemoryStorage();
        });

        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IBus>();

        // when
        await bus.PublishAsync(new DirectTestMessage("test-value-123"), cancellationToken: AbortToken);

        // Wait for the message to be consumed
        var received = await DirectTestConsumer.WaitForMessageAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        received.Should().BeTrue("Consumer should receive the message");
        DirectTestConsumer.ReceivedMessages.Should().ContainSingle();
        DirectTestConsumer.ReceivedMessages.First().Value.Should().Be("test-value-123");
    }

    [Fact]
    public async Task should_resolve_topic_from_mapping_correctly()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging(x => x.AddProvider(LoggerProvider));
        services.ConfigureMessaging(messaging =>
            messaging.Message<DirectTestMessage>("custom-messageName-name", MessageLanes.Bus)
        );
        services.AddHeadlessMessaging(messaging =>
        {
            messaging.AddConsumer<DirectTestConsumer>();
            messaging.Options.Version = "v1";
            messaging.UseInMemory();
            messaging.UseProcessLocalInMemoryStorage();
        });

        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IBus>();

        // when - PublishAsync uses the mapped messageName, not the type name
        await bus.PublishAsync(new DirectTestMessage("mapping-test"), cancellationToken: AbortToken);

        var received = await DirectTestConsumer.WaitForMessageAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        received.Should().BeTrue("Message should be delivered via messageName mapping");
        DirectTestConsumer.ReceivedMessages.Should().ContainSingle();
        DirectTestConsumer.ReceivedMessages.First().Value.Should().Be("mapping-test");
    }

    [Fact]
    public async Task should_deliver_message_to_each_group_for_same_message_type()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging(x => x.AddProvider(LoggerProvider));
        services.ConfigureMessaging(messaging =>
            messaging.Message<DirectTestMessage>("multi-group-test", MessageLanes.Bus)
        );
        services.AddHeadlessMessaging(messaging =>
        {
            messaging.AddConsumer<DirectTestConsumer>();
            messaging.AddConsumer<DirectAnalyticsConsumer>();
            messaging.Options.Version = "v1";
            messaging.UseInMemory();
            messaging.UseProcessLocalInMemoryStorage();
        });

        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IBus>();

        // when
        await bus.PublishAsync(new DirectTestMessage("fanout"), cancellationToken: AbortToken);

        var primaryReceived = await DirectTestConsumer.WaitForMessageAsync(TimeSpan.FromSeconds(5), AbortToken);
        var analyticsReceived = await DirectAnalyticsConsumer.WaitForMessageAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        primaryReceived.Should().BeTrue("primary consumer group should receive the message");
        analyticsReceived.Should().BeTrue("analytics consumer group should receive the message");
        DirectTestConsumer.ReceivedMessages.Should().ContainSingle(m => m.Value == "fanout");
        DirectAnalyticsConsumer.ReceivedMessages.Should().ContainSingle(m => m.Value == "fanout");
    }

    [Fact]
    public async Task should_deliver_message_when_topic_prefix_is_configured()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging(x => x.AddProvider(LoggerProvider));
        services.ConfigureMessaging(messaging =>
            messaging.Message<DirectTestMessage>("prefixed-test", MessageLanes.Bus)
        );
        services.AddHeadlessMessaging(messaging =>
        {
            messaging.AddConsumer<DirectTestConsumer>();
            messaging.Options.Version = "v1";
            messaging.Options.MessageNamePrefix = "myapp";
            messaging.UseInMemory();
            messaging.UseProcessLocalInMemoryStorage();
        });

        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IBus>();

        // when
        await bus.PublishAsync(new DirectTestMessage("prefixed-value"), cancellationToken: AbortToken);

        var received = await DirectTestConsumer.WaitForMessageAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        received.Should().BeTrue("prefixed messageName should round-trip between publish and subscribe");
        DirectTestConsumer.ReceivedMessages.Should().ContainSingle(m => m.Value == "prefixed-value");
    }

    [Theory]
    [InlineData(false, "prod.DirectTestMessage")]
    [InlineData(true, "prod.direct-test-message.v1")]
    public async Task should_prefix_the_name_built_from_the_message_type(bool useConventions, string expectedName)
    {
        // given - no declared or mapped name, so the name comes from the type
        var services = new ServiceCollection();
        services.AddLogging(x => x.AddProvider(LoggerProvider));
        services.AddHeadlessMessaging(messaging =>
        {
            messaging.AddConsumer<DirectTestConsumerWithHeaders>();
            messaging.Options.MessageNamePrefix = "prod";
            if (useConventions)
            {
                messaging.UseConventions(static conventions =>
                    conventions.UseKebabCaseMessageNames().WithMessageNameSuffix(".v1")
                );
            }

            messaging.UseInMemory();
            messaging.UseProcessLocalInMemoryStorage();
        });

        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // when
        await provider
            .GetRequiredService<IBus>()
            .PublishAsync(new DirectTestMessage("type-named"), cancellationToken: AbortToken);
        var received = await DirectTestConsumerWithHeaders.WaitForContextAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        received.Should().BeTrue("the publisher and the consumer must build the same name");
        DirectTestConsumerWithHeaders
            .ReceivedContexts.Should()
            .ContainSingle()
            .Which.MessageName.Should()
            .Be(expectedName);
    }

    [Fact]
    public async Task should_include_custom_headers_in_message()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging(x => x.AddProvider(LoggerProvider));
        services.ConfigureMessaging(messaging =>
            messaging.Message<DirectTestMessage>("header-test-messageName", MessageLanes.Bus)
        );
        services.AddHeadlessMessaging(messaging =>
        {
            messaging.AddConsumer<DirectTestConsumerWithHeaders>();
            messaging.Options.Version = "v1";
            messaging.UseInMemory();
            messaging.UseProcessLocalInMemoryStorage();
        });

        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IBus>();

        var customHeaders = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["custom-header"] = "custom-value",
        };

        // when
        await bus.PublishAsync(
            new DirectTestMessage("header-test"),
            new PublishOptions { Headers = customHeaders, CorrelationId = "correlation-123" },
            AbortToken
        );

        var received = await DirectTestConsumerWithHeaders.WaitForContextAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        received.Should().BeTrue("Message should be delivered with custom headers");
        DirectTestConsumerWithHeaders.ReceivedContexts.Should().ContainSingle();

        var ctx = DirectTestConsumerWithHeaders.ReceivedContexts.First();
        ctx.MessageName.Should().Be("header-test-messageName");
        ctx.Headers["custom-header"].Should().Be("custom-value");
        ctx.Headers[Headers.CorrelationId].Should().Be("correlation-123");
    }

    [Fact]
    public async Task should_round_trip_tenant_id_when_set_via_publish_options()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging(x => x.AddProvider(LoggerProvider));
        services.ConfigureMessaging(messaging =>
            messaging.Message<DirectTestMessage>("tenant-test-messageName", MessageLanes.Bus)
        );
        services.AddHeadlessMessaging(messaging =>
        {
            messaging.AddConsumer<DirectTestConsumerWithHeaders>();
            messaging.Options.Version = "v1";
            messaging.UseInMemory();
            messaging.UseProcessLocalInMemoryStorage();
        });

        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IBus>();

        // when
        await bus.PublishAsync(
            new DirectTestMessage("tenant-set-value"),
            new PublishOptions { TenantId = "acme" },
            AbortToken
        );

        var received = await DirectTestConsumerWithHeaders.WaitForContextAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        received.Should().BeTrue("Message should be delivered");
        DirectTestConsumerWithHeaders.ReceivedContexts.Should().ContainSingle();

        var ctx = DirectTestConsumerWithHeaders.ReceivedContexts.First();
        ctx.TenantId.Should().Be("acme");
        ctx.Headers[Headers.TenantId].Should().Be("acme");
    }

    [Fact]
    public async Task should_observe_null_tenant_id_when_publish_options_tenant_id_is_unset()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging(x => x.AddProvider(LoggerProvider));
        services.ConfigureMessaging(messaging =>
            messaging.Message<DirectTestMessage>("tenant-unset-messageName", MessageLanes.Bus)
        );
        services.AddHeadlessMessaging(messaging =>
        {
            messaging.AddConsumer<DirectTestConsumerWithHeaders>();
            messaging.Options.Version = "v1";
            messaging.UseInMemory();
            messaging.UseProcessLocalInMemoryStorage();
        });

        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IBus>();

        // when
        await bus.PublishAsync(new DirectTestMessage("no-tenant-value"), cancellationToken: AbortToken);

        var received = await DirectTestConsumerWithHeaders.WaitForContextAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        received.Should().BeTrue("Message should be delivered");
        DirectTestConsumerWithHeaders.ReceivedContexts.Should().ContainSingle();

        var ctx = DirectTestConsumerWithHeaders.ReceivedContexts.First();
        ctx.TenantId.Should().BeNull();
        ctx.Headers.Should().NotContainKey(Headers.TenantId);
    }

    [Fact]
    public async Task should_send_multiple_messages_in_sequence()
    {
        // given
        const int messageCount = 5;

        var services = new ServiceCollection();
        services.AddLogging(x => x.AddProvider(LoggerProvider));
        services.ConfigureMessaging(messaging =>
            messaging.Message<DirectTestMessage>("sequential-test", MessageLanes.Bus)
        );
        services.AddHeadlessMessaging(messaging =>
        {
            messaging.AddConsumer<DirectTestConsumer>();
            messaging.Options.Version = "v1";
            messaging.UseInMemory();
            messaging.UseProcessLocalInMemoryStorage();
        });

        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IBus>();

        // when - send multiple messages
        for (var i = 0; i < messageCount; i++)
        {
            await bus.PublishAsync(new DirectTestMessage($"message-{i}"), cancellationToken: AbortToken);
        }

        // Wait for all messages
        var received = await DirectTestConsumer.WaitForCountAsync(messageCount, TimeSpan.FromSeconds(10), AbortToken);

        // then
        received.Should().BeTrue("All messages should be received");
        DirectTestConsumer.ReceivedMessages.Should().HaveCount(messageCount);
        for (var i = 0; i < messageCount; i++)
        {
            var expectedValue = $"message-{i}";
            DirectTestConsumer.ReceivedMessages.Should().Contain(m => m.Value == expectedValue);
        }
    }
}

public sealed record DirectTestMessage(string Value);

/// <summary>
/// Test consumer that collects received messages using static state for assertions.
/// Static state is required because DI creates its own instances of consumers.
/// </summary>
[BusConsumer("tests.bus-integration.primary")]
public sealed class DirectTestConsumer : IConsume<DirectTestMessage>
{
    private static readonly ConcurrentQueue<DirectTestMessage> _ReceivedMessages = new();
    private static readonly Lock _Lock = new();
    private static TaskCompletionSource<bool> _messageReceivedTcs = _NewSignal();
    private static int _expectedCount = 1;
    private static int _currentCount;

    public static IReadOnlyCollection<DirectTestMessage> ReceivedMessages => [.. _ReceivedMessages];

    public static void Reset()
    {
        while (_ReceivedMessages.TryDequeue(out _)) { }

        lock (_Lock)
        {
            _messageReceivedTcs = _NewSignal();
            _expectedCount = 1;
            _currentCount = 0;
        }
    }

    public ValueTask ConsumeAsync(ConsumeContext<DirectTestMessage> context, CancellationToken cancellationToken)
    {
        _ReceivedMessages.Enqueue(context.Message);

        // Counted and signalled under the lock WaitForCountAsync reads the count under: outside it, the message that
        // reaches the count can signal the waiter's previous completion source just before the waiter replaces it, and
        // the wait then times out with every message received.
        lock (_Lock)
        {
            if (++_currentCount >= _expectedCount)
            {
                _messageReceivedTcs.TrySetResult(true);
            }
        }

        return ValueTask.CompletedTask;
    }

    public static async Task<bool> WaitForMessageAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Task signal;
        lock (_Lock)
        {
            signal = _messageReceivedTcs.Task;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        try
        {
            await signal.WaitAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public static async Task<bool> WaitForCountAsync(
        int count,
        TimeSpan timeout,
        CancellationToken cancellationToken = default
    )
    {
        Task signal;
        lock (_Lock)
        {
            _expectedCount = count;
            if (_currentCount >= count)
            {
                return true;
            }

            _messageReceivedTcs = _NewSignal();
            signal = _messageReceivedTcs.Task;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        try
        {
            await signal.WaitAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    // Continues asynchronously, so a waiter never resumes on the consuming thread while it holds the lock.
    private static TaskCompletionSource<bool> _NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

[BusConsumer("tests.bus-integration.analytics")]
public sealed class DirectAnalyticsConsumer : IConsume<DirectTestMessage>
{
    private static readonly ConcurrentQueue<DirectTestMessage> _ReceivedMessages = new();
    private static readonly Lock _Lock = new();
    private static TaskCompletionSource<bool> _messageReceivedTcs = new();

    public static IReadOnlyCollection<DirectTestMessage> ReceivedMessages => [.. _ReceivedMessages];

    public static void Reset()
    {
        while (_ReceivedMessages.TryDequeue(out _)) { }

        _messageReceivedTcs = new TaskCompletionSource<bool>();
    }

    public ValueTask ConsumeAsync(ConsumeContext<DirectTestMessage> context, CancellationToken cancellationToken)
    {
        lock (_Lock)
        {
            _ReceivedMessages.Enqueue(context.Message);
            _messageReceivedTcs.TrySetResult(true);
        }

        return ValueTask.CompletedTask;
    }

    public static async Task<bool> WaitForMessageAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            await _messageReceivedTcs.Task.WaitAsync(cts.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}

/// <summary>
/// Test consumer that captures headers using static state for assertions.
/// Static state is required because DI creates its own instances of consumers.
/// </summary>
[BusConsumer("tests.bus-integration.headers")]
public sealed class DirectTestConsumerWithHeaders : IConsume<DirectTestMessage>
{
    private static readonly ConcurrentQueue<ConsumeContext<DirectTestMessage>> _ReceivedContexts = new();
    private static TaskCompletionSource<bool> _contextReceivedTcs = new();

    public static IReadOnlyCollection<ConsumeContext<DirectTestMessage>> ReceivedContexts => [.. _ReceivedContexts];

    public static void Reset()
    {
        while (_ReceivedContexts.TryDequeue(out _)) { }

        _contextReceivedTcs = new TaskCompletionSource<bool>();
    }

    public ValueTask ConsumeAsync(ConsumeContext<DirectTestMessage> context, CancellationToken cancellationToken)
    {
        _ReceivedContexts.Enqueue(context);
        _contextReceivedTcs.TrySetResult(true);
        return ValueTask.CompletedTask;
    }

    public static async Task<bool> WaitForContextAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        try
        {
            await _contextReceivedTcs.Task.WaitAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
