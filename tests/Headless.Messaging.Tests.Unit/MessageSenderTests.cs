// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Headless.Fencing;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Retry;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute.Core;
using Polly.Retry;
using Tests.Guarantees;

#pragma warning disable MA0015 // Specify the parameter name in ArgumentException
namespace Tests;

public sealed class MessageSenderTests : TestBase
{
    private static readonly IServiceProvider _EmptyScope = new ServiceCollection().BuildServiceProvider();
    private static readonly DateTimeOffset _ReferenceNow = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly List<SenderTestHarness> _harnesses = [];

    protected override async ValueTask DisposeAsyncCore()
    {
        foreach (var harness in _harnesses)
        {
            await harness.DisposeAsync();
        }

        await base.DisposeAsyncCore();
    }

    private SenderTestHarness _Harness(
        ITransport? transport = null,
        bool useCustomLaneTransports = false,
        IBusTransport? busTransport = null,
        IQueueTransport? queueTransport = null,
        RetryStrategyOptions? retryStrategy = null,
        int? maxPersistedRetries = null,
        TimeSpan? publishTimeout = null,
        TimeSpan? dispatchTimeout = null,
        TimeSpan? leaseRenewalInterval = null,
        TimeSpan? onTerminalTimeout = null,
        bool recordTerminals = false,
        bool captureLogs = false,
        TimeProvider? timeProvider = null,
        TimeProvider? backoffClock = null,
        CancellationToken? stoppingToken = null,
        IMessageStateObserver? stateObserver = null
    )
    {
        var harness = new SenderTestHarness(
            transport,
            useCustomLaneTransports,
            busTransport,
            queueTransport,
            retryStrategy,
            maxPersistedRetries,
            publishTimeout,
            dispatchTimeout,
            leaseRenewalInterval,
            onTerminalTimeout,
            recordTerminals,
            captureLogs,
            timeProvider,
            backoffClock,
            stoppingToken,
            stateObserver
        );
        _harnesses.Add(harness);
        return harness;
    }

    // -------------------------------------------------------------------------
    // Helpers & harness
    // -------------------------------------------------------------------------

    private static MediumMessage _CreateMediumMessage(
        MessageLane lane = MessageLane.Bus,
        string name = "test.messageName",
        string? tenantId = null,
        TimeSpan? deliverByOffset = null,
        bool activeLease = false,
        int retries = 0,
        int inlineAttempts = 0
    )
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = Guid.NewGuid().ToString(),
            [Headers.MessageName] = name,
        };
        if (tenantId is not null)
        {
            headers[Headers.TenantId] = tenantId;
        }

        if (deliverByOffset.HasValue)
        {
            headers[Headers.DeliverBy] = _ReferenceNow
                .Add(deliverByOffset.Value)
                .ToString("O", CultureInfo.InvariantCulture);
        }

        return new MediumMessage
        {
            StorageId = Guid.NewGuid(),
            Origin = new Message(headers, "{}"),
            Content = "{}",
            Lane = lane,
            Added = _ReferenceNow,
            Retries = retries,
            InlineAttempts = inlineAttempts,
            Lease = activeLease
                ? new RowLeaseSnapshot(
                    1,
                    RowLeaseState.Active,
                    DateTimeOffset.UnixEpoch.AddMinutes(1),
                    "store-owner",
                    0
                )
                : default,
        };
    }

    private static TransportMessage _CreateTransportMessage() =>
        new(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = Guid.NewGuid().ToString(),
                [Headers.MessageName] = "test.messageName",
            },
            ReadOnlyMemory<byte>.Empty
        );

    private static int _CountSendCalls(ITransport transport) =>
        transport
            .ReceivedCalls()
            .Count(c => string.Equals(c.GetMethodInfo().Name, nameof(ITransport.SendAsync), StringComparison.Ordinal));

    private static MeterListener _ListenToMetric(
        string instrumentName,
        Action<ReadOnlySpan<KeyValuePair<string, object?>>> onTags
    )
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, ml) =>
            {
                if (string.Equals(instrument.Name, instrumentName, StringComparison.Ordinal))
                {
                    ml.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) => onTags(tags));
        listener.Start();
        return listener;
    }

    // The counter is process-wide and other tests publish too, so only measurements of this test's message count.
    private static MeterListener _ListenToOutboxTerminal(
        string destinationName,
        List<(string? ErrorType, string? Lane)> terminal
    ) => _ListenToMetric(MessagingMetrics.OutboxTerminalName, tags =>
        {
            string? destination = null;
            string? errorType = null;
            string? lane = null;
            foreach (var tag in tags)
            {
                if (string.Equals(tag.Key, MessagingMetrics.TagDestinationName, StringComparison.Ordinal))
                {
                    destination = tag.Value?.ToString();
                }
                else if (string.Equals(tag.Key, MessagingMetrics.TagErrorType, StringComparison.Ordinal))
                {
                    errorType = tag.Value?.ToString();
                }
                else if (string.Equals(tag.Key, MessagingTags.Lane, StringComparison.Ordinal))
                {
                    lane = tag.Value?.ToString();
                }
            }

            if (string.Equals(destination, destinationName, StringComparison.Ordinal))
            {
                lock (terminal)
                {
                    terminal.Add((errorType, lane));
                }
            }
        });

    private static MeterListener _ListenToSendExpired(List<string?> lanes) =>
        _ListenToMetric(MessagingMetrics.SendExpiredName, tags =>
        {
            foreach (var tag in tags)
            {
                if (string.Equals(tag.Key, MessagingTags.Lane, StringComparison.Ordinal))
                {
                    lock (lanes)
                    {
                        lanes.Add(tag.Value?.ToString());
                    }
                }
            }
        });

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Exception _CatchBrokerTimeout()
    {
        try
        {
            throw new TimeoutException("The broker did not acknowledge the publish within 30 s.");
        }
        catch (TimeoutException ex)
        {
#pragma warning disable ERP022 // False positive: caught exception is returned for fingerprint assertion.
            return ex;
#pragma warning restore ERP022
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Exception _CatchBrokerRefusal(string topic)
    {
        try
        {
            throw new InvalidOperationException($"The broker refused the publish to {topic}.");
        }
        catch (InvalidOperationException ex)
        {
#pragma warning disable ERP022 // False positive: caught exception is returned for fingerprint assertion.
            return ex;
#pragma warning restore ERP022
        }
    }

    private sealed class SenderTestHarness : IAsyncDisposable
    {
        private readonly bool _useCustomLaneTransports;
        private readonly IBusTransport? _busTransport;
        private readonly IQueueTransport? _queueTransport;
        private readonly RecordingLoggerProvider? _logs;
        private readonly bool _ownsTransport;
        private ServiceProvider? _provider;

        public SenderTestHarness(
            ITransport? transport = null,
            bool useCustomLaneTransports = false,
            IBusTransport? busTransport = null,
            IQueueTransport? queueTransport = null,
            RetryStrategyOptions? retryStrategy = null,
            int? maxPersistedRetries = null,
            TimeSpan? publishTimeout = null,
            TimeSpan? dispatchTimeout = null,
            TimeSpan? leaseRenewalInterval = null,
            TimeSpan? onTerminalTimeout = null,
            bool recordTerminals = false,
            bool captureLogs = false,
            TimeProvider? timeProvider = null,
            TimeProvider? backoffClock = null,
            CancellationToken? stoppingToken = null,
            IMessageStateObserver? stateObserver = null
        )
        {
            _useCustomLaneTransports = useCustomLaneTransports;
            _busTransport = busTransport;
            _queueTransport = queueTransport;
            TimeProvider = timeProvider ?? TimeProvider.System;
            BackoffClock = backoffClock;
            StoppingToken = stoppingToken;
            StateObserver = stateObserver;
            _logs = captureLogs ? new RecordingLoggerProvider() : null;

            Storage = Substitute.For<IDataStorage>();
            Storage
                .LeasePublishAsync(default!, default, CancellationToken.None)
                .ReturnsForAnyArgs(ValueTask.FromResult(true));
            Storage
                .LeasePublishAndReserveAttemptAsync(default!, default, default, CancellationToken.None)
                .ReturnsForAnyArgs(ValueTask.FromResult(true));
            Storage
                .ReservePublishAttemptAsync(default!, default, CancellationToken.None)
                .ReturnsForAnyArgs(ValueTask.FromResult(true));
            SetPublishStateResult(true);

            TransportMessage = _CreateTransportMessage();
            Serializer = Substitute.For<IMessageSerializer>();
            Serializer
                .SerializeToTransportMessageAsync(default!, CancellationToken.None)
                .ReturnsForAnyArgs(ValueTask.FromResult(TransportMessage));

            if (transport is not null)
            {
                Transport = transport;
            }
            else
            {
                _ownsTransport = true;
                Transport = Substitute.For<ITransport>();
                Transport.BrokerAddress.Returns(new BrokerAddress("Test", "localhost"));
                Transport.SendAsync(TransportMessage, Arg.Any<CancellationToken>()).Returns(OperateResult.Success);
            }

            Options = new MessagingOptions();
            if (retryStrategy is not null)
            {
                Options.RetryPolicy.RetryStrategy = retryStrategy;
            }

            if (maxPersistedRetries.HasValue)
            {
                Options.RetryPolicy.MaxPersistedRetries = maxPersistedRetries.Value;
            }

            if (publishTimeout.HasValue)
            {
                Options.TransportPublishTimeout = publishTimeout.Value;
            }

            if (dispatchTimeout.HasValue)
            {
                Options.RetryPolicy.DispatchTimeout = dispatchTimeout.Value;
            }

            if (leaseRenewalInterval.HasValue)
            {
                Options.RetryPolicy.LeaseRenewalInterval = leaseRenewalInterval.Value;
            }

            if (onTerminalTimeout.HasValue)
            {
                Options.RetryPolicy.OnTerminalTimeout = onTerminalTimeout.Value;
            }

            if (recordTerminals)
            {
                Options.RetryPolicy.OnTerminal = (info, _) =>
                {
                    TerminalCalls.Enqueue(info);
                    return Task.CompletedTask;
                };
            }
        }

        public IDataStorage Storage { get; }

        public TransportMessage TransportMessage { get; }

        public IMessageSerializer Serializer { get; }

        public ITransport Transport { get; }

        public MessagingOptions Options { get; }

        public TransportConnectivity Connectivity { get; } = new();

        public TimeProvider TimeProvider { get; }

        public TimeProvider? BackoffClock { get; }

        public CancellationToken? StoppingToken { get; }

        public IMessageStateObserver? StateObserver { get; }

        public ConcurrentQueue<TerminalMessageInfo> TerminalCalls { get; } = new();

        public RecordingLoggerProvider Logs =>
            _logs ?? throw new InvalidOperationException("Enable captureLogs on the harness first.");

        public MessageSender Sender => field ??= _BuildSender();

        public Task<OperateResult> SendAsync(MediumMessage message, IServiceProvider? scope = null) =>
            scope is null ? Sender.SendAsync(message) : Sender.SendAsync(message, scope, CancellationToken.None);

        public Task<OperateResult> SendRetryAsync(MediumMessage message, RetryExecutionState state) =>
            Sender.SendRetryAsync(message, _EmptyScope, state, CancellationToken.None);

        public void OnSend(OperateResult result) =>
            Transport.SendAsync(TransportMessage, Arg.Any<CancellationToken>()).Returns(result);

        public void OnSend(Func<OperateResult> factory) =>
            Transport
                .SendAsync(TransportMessage, Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(factory()));

        public void OnSend(Func<CallInfo, Task<OperateResult>> handler) =>
            Transport.SendAsync(TransportMessage, Arg.Any<CancellationToken>()).Returns(handler);

        public void OnSendHang(TaskCompletionSource? started = null) =>
            OnSend(async call =>
            {
                started?.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
                return OperateResult.Success;
            });

        public void SetPublishStateResult(bool result)
        {
            Storage
                .ChangePublishStateAsync(
                    default!,
                    default,
                    default,
                    default,
                    default,
                    default,
                    default,
                    CancellationToken.None
                )
                .ReturnsForAnyArgs(ValueTask.FromResult(result));
            Storage
                .ChangePublishRetryStateAsync(
                    default!,
                    default,
                    default,
                    default,
                    default,
                    default,
                    default,
                    CancellationToken.None
                )
                .ReturnsForAnyArgs(ValueTask.FromResult(result));
        }

        public void RejectSuccessStateWrite() =>
            Storage
                .ChangePublishRetryStateAsync(
                    Arg.Any<MediumMessage>(),
                    StatusName.Succeeded,
                    Arg.Any<MessageContentWrite>(),
                    Arg.Any<RetryDelay?>(),
                    Arg.Any<bool>(),
                    Arg.Any<int>(),
                    Arg.Any<int>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(ValueTask.FromResult(false));

        public Task VerifyRetryStateChangeAsync(
            StatusName status,
            int count = 1,
            MediumMessage? message = null,
            MessageContentWrite? contentWrite = null,
            bool? hasRetryDelay = null,
            bool? keepLease = null,
            int? expectedRetries = null,
            int? expectedInlineAttempts = null
        ) =>
            Storage
                .Received(count)
                .ChangePublishRetryStateAsync(
                    message is not null ? Arg.Is(message) : Arg.Any<MediumMessage>(),
                    status,
                    contentWrite.HasValue ? Arg.Is(contentWrite.Value) : Arg.Any<MessageContentWrite>(),
                    hasRetryDelay.HasValue
                        ? Arg.Is<RetryDelay?>(d => d.HasValue == hasRetryDelay.Value)
                        : Arg.Any<RetryDelay?>(),
                    keepLease.HasValue ? Arg.Is(keepLease.Value) : Arg.Any<bool>(),
                    expectedRetries.HasValue ? Arg.Is(expectedRetries.Value) : Arg.Any<int>(),
                    expectedInlineAttempts.HasValue ? Arg.Is(expectedInlineAttempts.Value) : Arg.Any<int>(),
                    Arg.Any<CancellationToken>()
                )
                .AsTask();

        public List<(StatusName Status, string? ExceptionInfo, string? FailureFingerprint)> CaptureRetryStateWrites()
        {
            var written = new List<(StatusName, string?, string?)>();
            Storage
                .WhenForAnyArgs(x =>
                    x.ChangePublishRetryStateAsync(
                        default!,
                        default,
                        default,
                        default,
                        default,
                        default,
                        default,
                        CancellationToken.None
                    )
                )
                .Do(call =>
                {
                    var msg = call.ArgAt<MediumMessage>(0);
                    written.Add((call.ArgAt<StatusName>(1), msg.ExceptionInfo, msg.FailureFingerprint));
                });
            return written;
        }

        public void ShouldNotHaveWrittenState() =>
            Storage
                .ReceivedCalls()
                .Select(c => c.GetMethodInfo().Name)
                .Should()
                .NotContain(name => name.StartsWith("Change", StringComparison.Ordinal));

        public async ValueTask DisposeAsync()
        {
            if (_provider is not null)
            {
                await _provider.DisposeAsync();
            }

            _logs?.Dispose();
            if (_ownsTransport)
            {
                await Transport.DisposeAsync();
            }
        }

        private MessageSender _BuildSender()
        {
            var services = new ServiceCollection();
            services.AddLogging(logging =>
            {
                if (_logs is not null)
                {
                    logging.AddProvider(_logs);
                }
            });
            services.AddSingleton(Storage);
            services.AddSingleton(Serializer);

            if (_useCustomLaneTransports)
            {
                if (_busTransport is not null)
                {
                    services.AddSingleton(_busTransport);
                }

                if (_queueTransport is not null)
                {
                    services.AddSingleton(_queueTransport);
                }
            }
            else
            {
                services.AddSingleton(Transport);
                services.AddSingleton<TestLaneTransportAdapter>();
                services.AddSingleton<IBusTransport>(sp => sp.GetRequiredService<TestLaneTransportAdapter>());
                services.AddSingleton<IQueueTransport>(sp => sp.GetRequiredService<TestLaneTransportAdapter>());
            }

            services.AddSingleton(TimeProvider);
            if (BackoffClock is not null)
            {
                services.AddKeyedSingleton(MessagingOptions.BackoffClockServiceKey, BackoffClock);
            }

            services.AddSingleton(Microsoft.Extensions.Options.Options.Create(Options));
            if (StoppingToken.HasValue)
            {
                services.AddSingleton<IHostApplicationLifetime>(new FakeHostApplicationLifetime(StoppingToken.Value));
            }

            services.AddSingleton(Connectivity);
            if (StateObserver is not null)
            {
                services.AddSingleton(StateObserver);
            }

            _provider = services.BuildServiceProvider();
            return new MessageSender(_provider.GetRequiredService<ILogger<MessageSender>>(), _provider);
        }
    }

    private sealed class CapturingTransport : ITransport
    {
        public List<TransportMessage> Sent { get; } = [];

        public BrokerAddress BrokerAddress { get; } = new("Test", "localhost");

        public Task<OperateResult> SendAsync(TransportMessage message, CancellationToken cancellationToken = default)
        {
            Sent.Add(message);
            return Task.FromResult(OperateResult.Success);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeHostApplicationLifetime(CancellationToken stoppingToken) : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => stoppingToken;
        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() { }
    }

    private sealed class TestLaneTransportAdapter(ITransport transport) : IBusTransport, IQueueTransport
    {
        public BrokerAddress BrokerAddress => transport.BrokerAddress;

        public Task<OperateResult> SendAsync(TransportMessage message, CancellationToken cancellationToken = default) =>
            transport.SendAsync(message, cancellationToken);

        public ValueTask DisposeAsync() => transport.DisposeAsync();
    }

    private sealed class ScopedMarker;

    // -------------------------------------------------------------------------
    // Affinity validation, prepared transport, and state observers
    // -------------------------------------------------------------------------

    [Fact]
    public async Task should_reject_a_stored_affinity_key_no_route_accepts_before_resolving_transport()
    {
        var transportFactoryCalls = 0;
        var storage = Substitute.For<IDataStorage>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(storage);
        services.AddSingleton<IMessageSerializer>(new JsonUtf8Serializer(Options.Create(new MessagingOptions())));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Options.Create(new MessagingOptions()));
        services.AddSingleton(new TransportConnectivity());
        services.AddSingleton<IMessageCapabilityGate>(
            MessagingCapabilityModel.Compose([
                MessagingProviderCapabilities.Transport("Kafka", [MessageLane.Queue], false),
            ])
        );
        services.AddSingleton<IQueueTransport>(_ =>
        {
            transportFactoryCalls++;
            return Substitute.For<IQueueTransport>();
        });
        await using var provider = services.BuildServiceProvider();
        var stored = _CreateMediumMessage(MessageLane.Queue);
        stored.Origin.Headers[Headers.RoutingAffinityKey] = "order\u000042";

        var act = async () =>
        {
            var sender = new MessageSender(provider.GetRequiredService<ILogger<MessageSender>>(), provider);
            await sender.SendAsync(stored);
        };

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*control characters*");
        transportFactoryCalls.Should().Be(0);
        storage
            .ReceivedCalls()
            .Should()
            .BeEmpty("the invalid stored key must reject before lease or attempt reservation");
    }

    [Fact]
    public async Task should_mark_keyed_row_for_unregistered_named_transport_as_no_transport_instead_of_validating_against_default_gate()
    {
        var terminalCalls = new ConcurrentQueue<TerminalMessageInfo>();
        var storage = Substitute.For<IDataStorage>();
        storage
            .LeasePublishAndReserveAttemptAsync(default!, default, default, CancellationToken.None)
            .ReturnsForAnyArgs(ValueTask.FromResult(true));
        storage
            .ChangePublishRetryStateAsync(
                default!,
                default,
                default,
                default,
                default,
                default,
                default,
                CancellationToken.None
            )
            .ReturnsForAnyArgs(ValueTask.FromResult(true));

        var options = new MessagingOptions();
        options.RetryPolicy.OnTerminal = (info, _) =>
        {
            terminalCalls.Enqueue(info);
            return Task.CompletedTask;
        };

        var strictDefaultMapping = new MessagingRoutingAffinityMapping(
            "x-default-group",
            maximumKeyLength: 5,
            printableAsciiOnly: true
        );
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(storage);
        services.AddSingleton<IMessageSerializer>(new JsonUtf8Serializer(Options.Create(options)));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Options.Create(options));
        services.AddSingleton(new TransportConnectivity());
        services.AddSingleton(MessagingTransports.Create);
        services.AddSingleton<IMessageCapabilityGate>(
            MessagingCapabilityModel.Compose([
                MessagingProviderCapabilities.Transport(
                    "DefaultStrict",
                    [MessageLane.Queue],
                    false,
                    routingAffinityRoutes:
                    [
                        new MessagingRoutingAffinityRoute(MessageLane.Queue, "test.messageName", strictDefaultMapping),
                    ]
                ),
            ])
        );
        await using var provider = services.BuildServiceProvider();

        var stored = _CreateMediumMessage(MessageLane.Queue);
        stored.TransportName = "partner";
        stored.Origin.Headers[Headers.RoutingAffinityKey] = "order-longer-than-five";

        var sender = new MessageSender(provider.GetRequiredService<ILogger<MessageSender>>(), provider);
        var result = await sender.SendAsync(stored);

        result.Succeeded.Should().BeFalse();
        terminalCalls.Should().ContainSingle().Which.Reason.Should().Be(MessageTerminalReason.NoTransport);
        await storage
            .Received(1)
            .ChangePublishRetryStateAsync(
                stored,
                StatusName.Failed,
                MessageContentWrite.Preserve,
                Arg.Is<RetryDelay?>(d => !d.HasValue),
                false,
                stored.Retries,
                stored.InlineAttempts,
                Arg.Any<CancellationToken>()
            );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_strip_internal_exception_header_from_wire_message_on_retried_publish(
        bool reusePreparedTransport
    )
    {
        var attempts = 0;
        var sentHeaders = new List<Dictionary<string, string?>>();
        var transport = Substitute.For<ITransport>();
        transport.BrokerAddress.Returns(new BrokerAddress("Test", "localhost"));
        transport
            .SendAsync(Arg.Any<TransportMessage>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var wire = call.Arg<TransportMessage>();
                sentHeaders.Add(new Dictionary<string, string?>(wire.Headers, StringComparer.Ordinal));
                return ++attempts == 1
                    ? Task.FromResult(OperateResult.Failed(new TimeoutException("broker blip")))
                    : Task.FromResult(OperateResult.Success);
            });

        var options = new MessagingOptions();
        options.RetryPolicy.RetryStrategy = TestRetryStrategies.ZeroDelay(1);
        options.RetryPolicy.MaxPersistedRetries = 0;

        var storage = Substitute.For<IDataStorage>();
        storage
            .LeasePublishAndReserveAttemptAsync(default!, default, default, CancellationToken.None)
            .ReturnsForAnyArgs(ValueTask.FromResult(true));
        storage
            .ReservePublishAttemptAsync(default!, default, CancellationToken.None)
            .ReturnsForAnyArgs(ValueTask.FromResult(true));
        storage
            .ChangePublishRetryStateAsync(
                default!,
                default,
                default,
                default,
                default,
                default,
                default,
                CancellationToken.None
            )
            .ReturnsForAnyArgs(ValueTask.FromResult(true));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(storage);
        services.AddSingleton<IMessageSerializer>(new JsonUtf8Serializer(Options.Create(options)));
        services.AddSingleton(transport);
        services.AddSingleton<TestLaneTransportAdapter>();
        services.AddSingleton<IBusTransport>(sp => sp.GetRequiredService<TestLaneTransportAdapter>());
        services.AddSingleton<IQueueTransport>(sp => sp.GetRequiredService<TestLaneTransportAdapter>());
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Options.Create(options));
        services.AddSingleton(new TransportConnectivity());
        await using var provider = services.BuildServiceProvider();

        var message = _CreateMediumMessage();
        message.Origin.Headers["custom-header"] = "kept";
        if (reusePreparedTransport)
        {
            message.PreparedTransport = (
                message.Origin,
                new TransportMessage(message.Origin.Headers, "{}"u8.ToArray())
            );
        }

        var sender = new MessageSender(provider.GetRequiredService<ILogger<MessageSender>>(), provider);
        var result = await sender.SendAsync(message);

        result.Succeeded.Should().BeTrue();
        sentHeaders.Should().HaveCount(2);
        sentHeaders[1].Should().NotContainKey(Headers.Exception);
        sentHeaders[1]["custom-header"].Should().Be("kept");
        message.Origin.Headers[Headers.Exception].Should().Be(nameof(TimeoutException));
    }

    [Fact]
    public async Task should_send_the_transport_prepared_at_publish_without_serializing_again()
    {
        await using var transport = new CapturingTransport();
        var h = _Harness(transport: transport);
        var message = _CreateMediumMessage();
        var body = """{"prepared":true}"""u8.ToArray();
        message.PreparedTransport = (message.Origin, new TransportMessage(message.Origin.Headers, body));
        message.Origin.Headers["late-header"] = "after-store";

        var result = await h.SendAsync(message);

        result.Succeeded.Should().BeTrue();
        await h.Serializer.DidNotReceiveWithAnyArgs().SerializeToTransportMessageAsync(default!, AbortToken);
        var delivered = transport.Sent.Should().ContainSingle().Subject;
        delivered.Body.ToArray().Should().Equal(body);
        delivered.Headers["late-header"].Should().Be("after-store");
    }

    [Fact]
    public async Task should_tell_state_observers_about_a_sent_row_once_its_success_write_landed()
    {
        await using var transport = new CapturingTransport();
        var observer = Substitute.For<IMessageStateObserver>();
        var h = _Harness(transport: transport, stateObserver: observer);
        var message = _CreateMediumMessage();
        message.PreparedTransport = (message.Origin, new TransportMessage(message.Origin.Headers, "{}"u8.ToArray()));

        var result = await h.SendAsync(message);

        result.Succeeded.Should().BeTrue();
        observer.Received(1).OnStateWritten(MessageType.Publish, message, StatusName.Succeeded, true);
    }

    [Fact]
    public async Task should_signal_the_brokers_acceptance_before_the_row_is_marked_as_sent()
    {
        var h = _Harness();
        var message = _CreateMediumMessage();
        message.BrokerAccepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acceptedAtMark = false;
        h.Storage.ChangePublishRetryStateAsync(
                default!,
                default,
                default,
                default,
                default,
                default,
                default,
                CancellationToken.None
            )
            .ReturnsForAnyArgs(_ =>
            {
                acceptedAtMark = message.BrokerAccepted.Task.IsCompletedSuccessfully;
                return ValueTask.FromResult(true);
            });

        var result = await h.SendAsync(message);

        result.Succeeded.Should().BeTrue();
        acceptedAtMark.Should().BeTrue("the dispatcher starts the next send while this row is being marked");
    }

    [Fact]
    public async Task should_not_signal_acceptance_when_the_broker_refuses_every_attempt()
    {
        var h = _Harness(retryStrategy: TestRetryStrategies.ZeroDelay(2), maxPersistedRetries: 0);
        h.OnSend(OperateResult.Failed(new MessageSendFailedException("topic not found")));
        var message = _CreateMediumMessage();
        message.BrokerAccepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var result = await h.SendAsync(message);

        result.Succeeded.Should().BeFalse();
        message.BrokerAccepted.Task.IsCompleted.Should().BeFalse("the dispatcher waits for the whole send instead");
    }

    [Fact]
    public async Task should_serialize_again_when_the_prepared_transport_no_longer_matches_the_origin()
    {
        await using var transport = new CapturingTransport();
        var h = _Harness(transport: transport);
        var message = _CreateMediumMessage();
        var stale = new Message(
            new Dictionary<string, string?>(message.Origin.Headers, StringComparer.Ordinal),
            "stale"
        );
        message.PreparedTransport = (stale, new TransportMessage(stale.Headers, "\"stale\""u8.ToArray()));

        var result = await h.SendAsync(message);

        result.Succeeded.Should().BeTrue();
        await h.Serializer.Received(1).SerializeToTransportMessageAsync(message.Origin, Arg.Any<CancellationToken>());
        transport.Sent.Should().ContainSingle().Which.Should().Be(h.TransportMessage);
    }

    // -------------------------------------------------------------------------
    // Broker connectivity tracking
    // -------------------------------------------------------------------------

    [Fact]
    public async Task should_report_the_broker_unreachable_after_consecutive_send_failures_and_reachable_after_the_next_success()
    {
        var h = _Harness(retryStrategy: TestRetryStrategies.ZeroDelay(3), maxPersistedRetries: 0);
        var reachableAtEachSend = new List<bool>();
        h.OnSend(() =>
        {
            reachableAtEachSend.Add(h.Connectivity.IsReachable);
            return reachableAtEachSend.Count <= 3
                ? OperateResult.BrokerUnreachable(new MessageSendFailedException("connection refused"))
                : OperateResult.Success;
        });

        var result = await h.SendAsync(_CreateMediumMessage());

        result.Succeeded.Should().BeTrue();
        reachableAtEachSend.Should().Equal(true, true, true, false);
        h.Connectivity.IsReachable.Should().BeTrue("the fourth send reached the broker");
    }

    [Fact]
    public async Task should_stay_reachable_when_the_broker_refuses_every_send()
    {
        var h = _Harness(retryStrategy: TestRetryStrategies.ZeroDelay(3), maxPersistedRetries: 0);
        h.OnSend(OperateResult.Failed(new MessageSendFailedException("topic not found")));

        var result = await h.SendAsync(_CreateMediumMessage());

        result.Succeeded.Should().BeFalse();
        h.Connectivity.IsReachable.Should().BeTrue("a refused message says nothing about whether the broker is up");
    }

    [Fact]
    public async Task should_count_a_thrown_socket_failure_toward_the_broker_being_unreachable()
    {
        var h = _Harness(retryStrategy: TestRetryStrategies.ZeroDelay(3), maxPersistedRetries: 0);
        h.OnSend(() => throw new SocketException((int)SocketError.ConnectionRefused));

        for (var i = 0; i < TransportConnectivity.FailureThreshold; i++)
        {
            var send = () => h.SendAsync(_CreateMediumMessage());
            await send.Should().ThrowAsync<SocketException>();
        }

        h.Connectivity.IsReachable.Should().BeFalse();
    }

    [Fact]
    public async Task should_report_the_broker_unreachable_when_consecutive_sends_time_out()
    {
        var h = _Harness(
            retryStrategy: TestRetryStrategies.ZeroDelay(0),
            maxPersistedRetries: 0,
            publishTimeout: TimeSpan.FromMilliseconds(20)
        );
        h.OnSendHang();

        for (var i = 0; i < 3; i++)
        {
            var result = await h.SendAsync(_CreateMediumMessage());
            result.Exception.Should().BeOfType<TimeoutException>();
        }

        h.Connectivity.IsReachable.Should().BeFalse();
    }

    [Fact]
    public async Task should_not_count_serialization_failures_as_broker_failures()
    {
        var h = _Harness(retryStrategy: TestRetryStrategies.ZeroDelay(0), maxPersistedRetries: 0);
        h.Serializer.SerializeToTransportMessageAsync(default!, AbortToken)
            .ReturnsForAnyArgs<ValueTask<TransportMessage>>(_ => throw new JsonException("not serializable"));

        for (var i = 0; i < 3; i++)
        {
            var send = () => h.SendAsync(_CreateMediumMessage());
            await send.Should().ThrowAsync<JsonException>();
        }

        h.Connectivity.IsReachable.Should().BeTrue("the broker was never contacted");
    }

    // -------------------------------------------------------------------------
    // Inline retries, backoff, persisted retry scheduling, and failures
    // -------------------------------------------------------------------------

    [Fact]
    public async Task should_honor_failed_retry_count_above_three()
    {
        var h = _Harness(retryStrategy: TestRetryStrategies.ZeroDelay(4), maxPersistedRetries: 0);
        var attempts = 0;
        h.OnSend(() => ++attempts <= 4 ? OperateResult.Failed(new TimeoutException("boom")) : OperateResult.Success);

        var executionState = new RetryExecutionState();
        var result = await h.SendRetryAsync(_CreateMediumMessage(), executionState);

        result.Succeeded.Should().BeTrue();
        executionState.LeaseClearedByTransition.Should().BeTrue();
        attempts.Should().Be(5);
    }

    [Fact]
    public async Task should_apply_backoff_delay_before_retrying()
    {
        var clock = new TimerSignalingFakeTimeProvider(_ReferenceNow);
        var h = _Harness(
            retryStrategy: TestRetryStrategies.FixedDelay(1, TimeSpan.FromMilliseconds(40)),
            maxPersistedRetries: 0,
            timeProvider: clock
        );
        var attempts = 0;
        h.OnSend(() => ++attempts == 1 ? OperateResult.Failed(new TimeoutException("boom")) : OperateResult.Success);

        var sending = h.SendAsync(_CreateMediumMessage());
        await clock.WhenTimerCreated(TimeSpan.FromMilliseconds(40)).Bounded();
        clock.Advance(TimeSpan.FromMilliseconds(39));
        var attemptsBeforeTheDelayEnds = attempts;
        var waitingBeforeTheDelayEnds = !sending.IsCompleted;
        clock.Advance(TimeSpan.FromMilliseconds(1));
        var result = await sending.Bounded();

        attemptsBeforeTheDelayEnds.Should().Be(1);
        waitingBeforeTheDelayEnds.Should().BeTrue();
        result.Succeeded.Should().BeTrue();
        attempts.Should().Be(2);
    }

    [Fact]
    public async Task should_persist_delayed_retry_in_single_failed_state_update_when_inline_budget_exhausts()
    {
        var h = _Harness(
            retryStrategy: TestRetryStrategies.FixedDelay(0, TimeSpan.FromSeconds(5)),
            maxPersistedRetries: 1
        );
        h.OnSend(OperateResult.Failed(new TimeoutException("boom")));

        var executionState = new RetryExecutionState();
        var result = await h.SendRetryAsync(_CreateMediumMessage(), executionState);

        result.Succeeded.Should().BeFalse();
        executionState.LeaseClearedByTransition.Should().BeTrue();
        await h.VerifyRetryStateChangeAsync(StatusName.Failed, hasRetryDelay: true, expectedRetries: 0);
    }

    [Fact]
    public async Task should_persist_failed_and_report_permanent_failure_when_exception_is_permanent()
    {
        // Stop classification: persisted as Failed with null nextRetryAt, reported as permanent.
        var h = _Harness(
            retryStrategy: TestRetryStrategies.PermanentArgument(0),
            maxPersistedRetries: 0,
            recordTerminals: true
        );
        // ReSharper disable once NotResolvedInText
        h.OnSend(OperateResult.Failed(new ArgumentNullException("param")));

        var result = await h.SendAsync(_CreateMediumMessage());

        result.Succeeded.Should().BeFalse();
        h.TerminalCalls.Should().ContainSingle().Which.Reason.Should().Be(MessageTerminalReason.PermanentFailure);
        await h.VerifyRetryStateChangeAsync(StatusName.Failed, hasRetryDelay: false);
    }

    [Fact]
    public async Task should_store_the_exception_text_and_a_fingerprint_with_a_terminal_publish_failure()
    {
        var failures = new Queue<Exception>([_CatchBrokerRefusal("orders-7731"), _CatchBrokerTimeout()]);
        var h = _Harness(retryStrategy: TestRetryStrategies.ZeroDelay(0), maxPersistedRetries: 0);
        h.OnSend(() => OperateResult.Failed(failures.Dequeue()));
        var written = h.CaptureRetryStateWrites();

        var refused = await h.SendAsync(_CreateMediumMessage());
        var timedOut = await h.SendAsync(_CreateMediumMessage());

        refused.Succeeded.Should().BeFalse();
        timedOut.Succeeded.Should().BeFalse();
        written.Should().HaveCount(2).And.OnlyContain(write => write.Status == StatusName.Failed);
        written[0].ExceptionInfo.Should().Contain("orders-7731");
        written[0].FailureFingerprint.Should().MatchRegex("^v1:[0-9a-f]{16}$");
        written[1].FailureFingerprint.Should().MatchRegex("^v1:[0-9a-f]{16}$");
        written[1].FailureFingerprint.Should().NotBe(written[0].FailureFingerprint);
    }

    [Fact]
    public async Task should_keep_a_terminal_publish_failure_for_the_failed_retention_from_now_when_it_was_scheduled_far_ahead()
    {
        // Expiry must count from the failure, not from Added, so scheduled publishes aren't purged immediately.
        var clock = new FakeTimeProvider(_ReferenceNow);
        var h = _Harness(
            retryStrategy: TestRetryStrategies.PermanentArgument(0),
            maxPersistedRetries: 0,
            timeProvider: clock
        );
        // ReSharper disable once NotResolvedInText
        h.OnSend(OperateResult.Failed(new ArgumentNullException("param")));
        var message = _CreateMediumMessage();
        message.Added = clock.GetUtcNow().Add(-2 * h.Options.FailedMessageRetention);

        var result = await h.SendAsync(message);

        result.Succeeded.Should().BeFalse();
        message.ExpiresAt.Should().Be(clock.GetUtcNow().AddDays(15));
    }

    // -------------------------------------------------------------------------
    // Timeouts, shutdown, and lease renewal
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_schedule_a_retry_when_the_transport_publish_times_out(bool useFakeBackoffClock)
    {
        var backoffClock = useFakeBackoffClock ? new FakeTimeProvider() : null;
        var sendStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var h = _Harness(
            retryStrategy: TestRetryStrategies.FixedDelay(0, TimeSpan.FromSeconds(5)),
            maxPersistedRetries: 1,
            publishTimeout: useFakeBackoffClock ? null : TimeSpan.FromMilliseconds(20),
            backoffClock: backoffClock,
            stoppingToken: AbortToken
        );
        h.OnSendHang(sendStarted);

        OperateResult result;
        if (backoffClock is not null)
        {
            var send = h.SendAsync(_CreateMediumMessage());
            await sendStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
            send.IsCompleted.Should().BeFalse();
            backoffClock.Advance(h.Options.TransportPublishTimeout);
            result = await send.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        }
        else
        {
            result = await h.SendAsync(_CreateMediumMessage()).WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        }

        result.Succeeded.Should().BeFalse();
        result.Exception.Should().BeOfType<TimeoutException>();
        await h.VerifyRetryStateChangeAsync(StatusName.Failed, hasRetryDelay: true, expectedRetries: 0);
    }

    [Fact]
    public async Task should_record_failure_and_schedule_retry_when_transport_cancels_publish_on_its_own()
    {
        var transportCancellation = new TaskCanceledException("SDK internal request timeout");
        var h = _Harness(
            retryStrategy: TestRetryStrategies.FixedDelay(0, TimeSpan.FromSeconds(5)),
            maxPersistedRetries: 1,
            publishTimeout: TimeSpan.FromMinutes(1),
            backoffClock: new FakeTimeProvider(),
            stoppingToken: AbortToken
        );
        h.OnSend(_ => Task.FromException<OperateResult>(transportCancellation));
        var written = h.CaptureRetryStateWrites();

        var result = await h.SendAsync(_CreateMediumMessage());

        result.Succeeded.Should().BeFalse();
        result
            .Exception.Should()
            .BeOfType<MessageSendFailedException>()
            .Which.Message.Should()
            .Be("The transport cancelled the publish on its own.");
        result.Exception!.InnerException.Should().BeSameAs(transportCancellation);
        await h.VerifyRetryStateChangeAsync(StatusName.Failed, hasRetryDelay: true, expectedRetries: 0);
        written.Should().ContainSingle();
        written[0].ExceptionInfo.Should().Contain("The transport cancelled the publish on its own.");
        written[0].FailureFingerprint.Should().MatchRegex("^v1:[0-9a-f]{16}$");
    }

    [Fact]
    public async Task should_not_hand_the_send_to_the_transport_when_the_host_is_already_stopping()
    {
        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();
        var h = _Harness(
            retryStrategy: TestRetryStrategies.FixedDelay(0, TimeSpan.Zero),
            maxPersistedRetries: 1,
            stoppingToken: stopping.Token
        );
        h.OnSendHang();

        var act = () => h.SendAsync(_CreateMediumMessage());

        await act.Should().ThrowAsync<OperationCanceledException>();
        await h.Transport.DidNotReceiveWithAnyArgs().SendAsync(default!, AbortToken);
        await h
            .Storage.DidNotReceiveWithAnyArgs()
            .ChangePublishRetryStateAsync(default!, default, default, default, default, default, default, AbortToken);
    }

    [Fact]
    public async Task should_record_the_row_sent_when_the_confirm_arrives_after_shutdown_starts()
    {
        var sendStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirm = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stopping = new CancellationTokenSource();
        var h = _Harness(maxPersistedRetries: 1, backoffClock: new FakeTimeProvider(), stoppingToken: stopping.Token);
        h.OnSend(async call =>
        {
            sendStarted.TrySetResult();
            await confirm.Task.WaitAsync(call.Arg<CancellationToken>());
            return OperateResult.Success;
        });

        var send = h.SendAsync(_CreateMediumMessage());
        await sendStarted.Task.Bounded();
        await stopping.CancelAsync();
        confirm.TrySetResult();
        var result = await send.Bounded();

        result.Succeeded.Should().BeTrue();
        await h.VerifyRetryStateChangeAsync(StatusName.Succeeded);
    }

    [Fact]
    public async Task should_keep_renewing_until_the_publish_timeout_when_the_confirm_never_arrives_after_shutdown_starts()
    {
        var renewals = 0;
        var renewedAfterStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stopping = new CancellationTokenSource();
        var renewalInterval = TimeSpan.FromMilliseconds(20);
        var clock = new TimerSignalingFakeTimeProvider(DateTimeOffset.UnixEpoch);
        var backoffClock = new FakeTimeProvider();
        var h = _Harness(
            maxPersistedRetries: 1,
            leaseRenewalInterval: renewalInterval,
            timeProvider: clock,
            backoffClock: backoffClock,
            stoppingToken: stopping.Token
        );
        h.Storage.RenewPublishLeaseAsync(default!, default, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                Interlocked.Increment(ref renewals);
                if (stopping.IsCancellationRequested)
                {
                    renewedAfterStop.TrySetResult();
                }

                return ValueTask.FromResult(true);
            });
        h.OnSendHang(sendStarted);

        var send = h.SendAsync(_CreateMediumMessage());
        await sendStarted.Task.Bounded();
        await stopping.CancelAsync();
        while (!renewedAfterStop.Task.IsCompleted)
        {
            _ = await Task.WhenAny(renewedAfterStop.Task, send, clock.WaitForTimerAsync(AbortToken));
            send.IsCompleted.Should().BeFalse("shutdown alone must not end a send the transport already holds");
            clock.Advance(renewalInterval);
        }

        backoffClock.Advance(h.Options.TransportPublishTimeout);
        Exception? thrown = null;
        try
        {
            await send.Bounded();
        }
        catch (OperationCanceledException ex)
        {
            thrown = ex;
        }

        thrown.Should().NotBeNull();
        var renewalsAtTimeout = Volatile.Read(ref renewals);
        clock.Advance(renewalInterval * 3);
        Volatile.Read(ref renewals).Should().Be(renewalsAtTimeout);
        h.ShouldNotHaveWrittenState();
    }

    [Fact]
    public async Task should_treat_shutdown_oce_as_cancellation_without_writing_state()
    {
        using var cts = new CancellationTokenSource();
        var h = _Harness(
            retryStrategy: TestRetryStrategies.FixedDelay(0, TimeSpan.Zero),
            maxPersistedRetries: 4,
            recordTerminals: true,
            stoppingToken: cts.Token
        );
        h.OnSend(async _ =>
        {
            await cts.CancelAsync();
            return OperateResult.Failed(new OperationCanceledException("App stopping", cts.Token));
        });

        var result = await h.SendAsync(_CreateMediumMessage());

        result.Succeeded.Should().BeFalse();
        h.TerminalCalls.Should().BeEmpty();
        h.ShouldNotHaveWrittenState();
    }

    [Fact]
    public async Task should_skip_on_terminal_when_publish_state_change_reports_already_terminal()
    {
        var h = _Harness(
            retryStrategy: TestRetryStrategies.FixedDelay(0, TimeSpan.Zero),
            maxPersistedRetries: 0,
            recordTerminals: true
        );
        h.OnSend(OperateResult.Failed(new TimeoutException("transient")));
        h.SetPublishStateResult(false);

        var result = await h.SendAsync(_CreateMediumMessage());

        result.Succeeded.Should().BeFalse();
        h.TerminalCalls.Should().BeEmpty();
        await h.VerifyRetryStateChangeAsync(StatusName.Failed, hasRetryDelay: false);
    }

    [Fact]
    public async Task should_resolve_same_scoped_service_as_dispatch_scope_when_on_terminal_callback()
    {
        var rootServices = new ServiceCollection();
        rootServices.AddScoped<ScopedMarker>();
        await using var rootProvider = rootServices.BuildServiceProvider();
        using var dispatchScope = rootProvider.CreateScope();
        var expected = dispatchScope.ServiceProvider.GetRequiredService<ScopedMarker>();

        ScopedMarker? observed = null;
        var h = _Harness(retryStrategy: TestRetryStrategies.ZeroDelay(0), maxPersistedRetries: 0);
        h.OnSend(OperateResult.Failed(new TimeoutException("boom")));
        h.Options.RetryPolicy.OnTerminal = (info, _) =>
        {
            observed = info.ServiceProvider.GetRequiredService<ScopedMarker>();
            return Task.CompletedTask;
        };

        await h.SendAsync(_CreateMediumMessage(), dispatchScope.ServiceProvider);

        observed.Should().NotBeNull();
        observed.Should().BeSameAs(expected);
    }

    [Fact]
    public async Task should_stop_without_publishing_when_lease_rejects_terminal_row()
    {
        var h = _Harness(retryStrategy: TestRetryStrategies.ZeroDelay(0), maxPersistedRetries: 0);
        h.Storage.LeasePublishAndReserveAttemptAsync(default!, default, default, AbortToken)
            .ReturnsForAnyArgs(ValueTask.FromResult(false));

        var result = await h.SendAsync(_CreateMediumMessage());

        result.Succeeded.Should().BeTrue();
        h.Transport.ReceivedCalls().Should().BeEmpty();
        h.Serializer.ReceivedCalls().Should().BeEmpty();
        h.ShouldNotHaveWrittenState();
    }

    // -------------------------------------------------------------------------
    // Lane routing and missing/invalid transport handling
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_dispatch_message_through_matching_lane_transport_only(MessageLane lane)
    {
        var busTransport = Substitute.For<IBusTransport>();
        busTransport.BrokerAddress.Returns(new BrokerAddress("bus", "localhost"));
        var queueTransport = Substitute.For<IQueueTransport>();
        queueTransport.BrokerAddress.Returns(new BrokerAddress("queue", "localhost"));

        var h = _Harness(useCustomLaneTransports: true, busTransport: busTransport, queueTransport: queueTransport);
        busTransport.SendAsync(h.TransportMessage, Arg.Any<CancellationToken>()).Returns(OperateResult.Success);
        queueTransport.SendAsync(h.TransportMessage, Arg.Any<CancellationToken>()).Returns(OperateResult.Success);

        var result = await h.SendAsync(_CreateMediumMessage(lane));

        result.Succeeded.Should().BeTrue();
        _CountSendCalls(busTransport).Should().Be(lane == MessageLane.Bus ? 1 : 0);
        _CountSendCalls(queueTransport).Should().Be(lane == MessageLane.Queue ? 1 : 0);
    }

    [Theory]
    [InlineData((MessageLane)42, false, false)]
    [InlineData(MessageLane.Bus, false, true)]
    [InlineData(MessageLane.Queue, true, false)]
    public async Task should_mark_row_terminal_failed_when_lane_transport_cannot_be_resolved(
        MessageLane lane,
        bool hasBus,
        bool hasQueue
    )
    {
        var busTransport = hasBus ? Substitute.For<IBusTransport>() : null;
        busTransport?.BrokerAddress.Returns(new BrokerAddress("bus", "localhost"));
        var queueTransport = hasQueue ? Substitute.For<IQueueTransport>() : null;
        queueTransport?.BrokerAddress.Returns(new BrokerAddress("queue", "localhost"));

        var h = _Harness(useCustomLaneTransports: true, busTransport: busTransport, queueTransport: queueTransport);
        var message = _CreateMediumMessage(lane, activeLease: true);

        var result = await h.SendAsync(message);

        result.Succeeded.Should().BeFalse();
        await h.VerifyRetryStateChangeAsync(
            StatusName.Failed,
            message: message,
            hasRetryDelay: false,
            keepLease: false,
            expectedRetries: message.Retries,
            expectedInlineAttempts: message.InlineAttempts
        );
        if (busTransport is not null)
        {
            _CountSendCalls(busTransport).Should().Be(0);
        }

        if (queueTransport is not null)
        {
            _CountSendCalls(queueTransport).Should().Be(0);
        }
    }

    // -------------------------------------------------------------------------
    // Crash recovery, lease fencing, and over-cap rows
    // -------------------------------------------------------------------------

    [Fact]
    public async Task should_not_invoke_transport_when_crash_recovery_finds_reserved_inline_budget_consumed()
    {
        var dispatchTimeout = TimeSpan.FromSeconds(17);
        var h = _Harness(
            retryStrategy: TestRetryStrategies.ZeroDelay(2),
            maxPersistedRetries: 1,
            dispatchTimeout: dispatchTimeout
        );
        var message = _CreateMediumMessage(inlineAttempts: 3);

        await h.SendAsync(message);

        await h.Transport.DidNotReceiveWithAnyArgs().SendAsync(default!, AbortToken);
        message.Retries.Should().Be(1);
        message.InlineAttempts.Should().Be(0);
        await h.VerifyRetryStateChangeAsync(
            StatusName.Failed,
            message: message,
            hasRetryDelay: true,
            keepLease: false,
            expectedRetries: 0,
            expectedInlineAttempts: 3
        );
        await h.Storage.Received(1).LeasePublishAsync(message, dispatchTimeout, Arg.Any<CancellationToken>());
        await h
            .Storage.DidNotReceiveWithAnyArgs()
            .LeasePublishAndReserveAttemptAsync(default!, default, default, AbortToken);
        await h.Storage.DidNotReceiveWithAnyArgs().ReservePublishAttemptAsync(default!, default, AbortToken);
    }

    [Fact]
    public async Task should_not_invoke_transport_or_write_state_when_attempt_reservation_is_lost()
    {
        var h = _Harness();
        h.Storage.ReservePublishAttemptAsync(default!, default, AbortToken)
            .ReturnsForAnyArgs(ValueTask.FromResult(false));
        var message = _CreateMediumMessage(activeLease: true);

        var result = await h.SendAsync(message);

        result.Succeeded.Should().BeTrue();
        message.InlineAttempts.Should().Be(0);
        await h.Serializer.DidNotReceiveWithAnyArgs().SerializeToTransportMessageAsync(default!, AbortToken);
        await h.Transport.DidNotReceiveWithAnyArgs().SendAsync(default!, AbortToken);
        await h
            .Storage.DidNotReceiveWithAnyArgs()
            .ChangePublishRetryStateAsync(default!, default, default, default, default, default, default, AbortToken);
        await h.Storage.DidNotReceiveWithAnyArgs().LeasePublishAsync(default!, default, AbortToken);
        await h
            .Storage.DidNotReceiveWithAnyArgs()
            .LeasePublishAndReserveAttemptAsync(default!, default, default, AbortToken);
    }

    [Fact]
    public async Task should_renew_the_lease_while_a_slow_send_runs()
    {
        var renewals = 0;
        var twoRenewals = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new TimerSignalingFakeTimeProvider(DateTimeOffset.UnixEpoch);
        var h = _Harness(leaseRenewalInterval: TimeSpan.FromMilliseconds(20), timeProvider: clock);
        h.Storage.RenewPublishLeaseAsync(default!, default, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                if (Interlocked.Increment(ref renewals) >= 2)
                {
                    twoRenewals.TrySetResult();
                }

                return ValueTask.FromResult(true);
            });
        h.OnSend(async _ =>
        {
            await twoRenewals.Task.Bounded();
            return OperateResult.Success;
        });

        var sending = h.SendAsync(_CreateMediumMessage());
        while (!sending.IsCompleted)
        {
            _ = await Task.WhenAny(sending, clock.WaitForTimerAsync(AbortToken));
            if (sending.IsCompleted)
            {
                break;
            }

            clock.Advance(TimeSpan.FromMilliseconds(20));
        }

        var result = await sending;

        result.Succeeded.Should().BeTrue();
        await h.VerifyRetryStateChangeAsync(StatusName.Succeeded);
    }

    [Fact]
    public async Task should_cancel_the_send_and_write_no_state_when_the_lease_is_lost()
    {
        var h = _Harness(leaseRenewalInterval: TimeSpan.FromMilliseconds(20), stoppingToken: AbortToken);
        h.Storage.RenewPublishLeaseAsync(default!, default, AbortToken).ReturnsForAnyArgs(ValueTask.FromResult(false));
        h.OnSendHang();

        var result = await h.SendAsync(_CreateMediumMessage());

        result.Succeeded.Should().BeFalse();
        h.ShouldNotHaveWrittenState();
    }

    [Fact]
    public async Task should_issue_single_combined_storage_write_before_fresh_dispatch()
    {
        var dispatchTimeout = TimeSpan.FromSeconds(17);
        var h = _Harness(dispatchTimeout: dispatchTimeout);

        var result = await h.SendAsync(_CreateMediumMessage());

        result.Succeeded.Should().BeTrue();
        await h
            .Storage.Received(1)
            .LeasePublishAndReserveAttemptAsync(
                Arg.Any<MediumMessage>(),
                dispatchTimeout,
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            );
        await h.Storage.DidNotReceiveWithAnyArgs().LeasePublishAsync(default!, default, AbortToken);
        await h.Storage.DidNotReceiveWithAnyArgs().ReservePublishAttemptAsync(default!, default, AbortToken);
    }

    [Fact]
    public async Task should_send_without_a_lease_write_when_the_insert_took_the_lease()
    {
        // given
        var clock = new FakeTimeProvider(_ReferenceNow);
        var h = _Harness(retryStrategy: TestRetryStrategies.ZeroDelay(2), timeProvider: clock);
        var message = _CreateFirstLeasedMessage(clock);

        // when
        var result = await h.SendAsync(message);

        // then: the outcome is the only write, fenced on the attempt the insert reserved
        result.Succeeded.Should().BeTrue();
        _LeaseCalls(h).Should().BeEmpty();
        await h.VerifyRetryStateChangeAsync(StatusName.Succeeded, message: message, expectedInlineAttempts: 1);
    }

    [Fact]
    public async Task should_extend_the_inserts_lease_before_the_send_when_the_row_waited_for_its_turn()
    {
        // given: a third of the short lease has passed
        var clock = new FakeTimeProvider(_ReferenceNow);
        var h = _Harness(retryStrategy: TestRetryStrategies.ZeroDelay(2), timeProvider: clock);
        h.Storage.RenewPublishLeaseAsync(default!, default, AbortToken).ReturnsForAnyArgs(ValueTask.FromResult(true));
        var message = _CreateFirstLeasedMessage(clock);
        clock.Advance(TimeSpan.FromSeconds(10));

        // when
        var result = await h.SendAsync(message);

        // then
        result.Succeeded.Should().BeTrue();
        _LeaseCalls(h).Should().Equal(nameof(IDataStorage.RenewPublishLeaseAsync));
        await h
            .Storage.Received(1)
            .RenewPublishLeaseAsync(message, h.Options.RetryPolicy.DispatchTimeout, Arg.Any<CancellationToken>());
        message.InlineAttempts.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_send_only_when_it_can_take_the_row_again_after_the_inserts_lease_lapsed(bool taken)
    {
        // given: the renewal finds the lease lapsed, and another node may have taken the row since
        var clock = new FakeTimeProvider(_ReferenceNow);
        var h = _Harness(retryStrategy: TestRetryStrategies.ZeroDelay(2), timeProvider: clock);
        h.Storage.RenewPublishLeaseAsync(default!, default, AbortToken).ReturnsForAnyArgs(ValueTask.FromResult(false));
        h.Storage.LeasePublishAndReserveAttemptAsync(default!, default, default, AbortToken)
            .ReturnsForAnyArgs(ValueTask.FromResult(taken));
        var message = _CreateFirstLeasedMessage(clock);
        clock.Advance(TimeSpan.FromSeconds(31));

        // when
        await h.SendAsync(message);

        // then: the attempt the insert reserved is not counted twice, and a row lost to another node is left alone
        await h
            .Storage.Received(1)
            .LeasePublishAndReserveAttemptAsync(
                message,
                h.Options.RetryPolicy.DispatchTimeout,
                1,
                Arg.Any<CancellationToken>()
            );
        message.InlineAttempts.Should().Be(1);
        _CountSendCalls(h.Transport).Should().Be(taken ? 1 : 0);
        if (!taken)
        {
            h.ShouldNotHaveWrittenState();
        }
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(15, true)]
    public async Task should_extend_the_inserts_lease_before_an_inline_delay_that_would_outlast_it(
        int delaySeconds,
        bool renews
    )
    {
        // given
        var delay = TimeSpan.FromSeconds(delaySeconds);
        var clock = new TimerSignalingFakeTimeProvider(_ReferenceNow);
        var h = _Harness(retryStrategy: TestRetryStrategies.FixedDelay(1, delay), timeProvider: clock);
        h.Storage.RenewPublishLeaseAsync(default!, default, AbortToken).ReturnsForAnyArgs(ValueTask.FromResult(true));
        var attempts = 0;
        h.OnSend(() => ++attempts == 1 ? OperateResult.Failed(new TimeoutException("boom")) : OperateResult.Success);

        // when
        var sending = h.SendAsync(_CreateFirstLeasedMessage(clock));
        await clock.WhenTimerCreated(delay).Bounded();
        var callsBeforeTheDelay = _LeaseCalls(h);
        clock.Advance(delay);
        var result = await sending.Bounded();

        // then: the second attempt reserves its own attempt number, which needs a live lease
        string[] expectedBeforeTheDelay = renews ? [nameof(IDataStorage.RenewPublishLeaseAsync)] : [];
        result.Succeeded.Should().BeTrue();
        attempts.Should().Be(2);
        callsBeforeTheDelay.Should().Equal(expectedBeforeTheDelay);
        _LeaseCalls(h).Skip(callsBeforeTheDelay.Count).Should().Equal(nameof(IDataStorage.ReservePublishAttemptAsync));
    }

    [Fact]
    public async Task should_renew_early_when_a_slow_send_runs_under_the_inserts_lease()
    {
        // given: a send that lasts until its lease is renewed, on a policy that renews a full lease every 100 seconds
        var clock = new TimerSignalingFakeTimeProvider(_ReferenceNow);
        var h = _Harness(
            retryStrategy: TestRetryStrategies.ZeroDelay(2),
            dispatchTimeout: TimeSpan.FromMinutes(5),
            leaseRenewalInterval: TimeSpan.FromSeconds(100),
            timeProvider: clock
        );
        var renewed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Storage.RenewPublishLeaseAsync(default!, default, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                renewed.TrySetResult();
                return ValueTask.FromResult(true);
            });
        h.OnSend(async _ =>
        {
            await renewed.Task.Bounded();
            return OperateResult.Success;
        });

        // when: ten seconds pass, a third of the insert's lease
        var sending = h.SendAsync(_CreateFirstLeasedMessage(clock));
        await clock.WhenTimerCreated(TimeSpan.FromSeconds(10)).Bounded();
        clock.Advance(TimeSpan.FromSeconds(10));
        var result = await sending.Bounded();

        // then
        result.Succeeded.Should().BeTrue();
        _LeaseCalls(h).Should().Equal(nameof(IDataStorage.RenewPublishLeaseAsync));
    }

    /// <summary>A row as its insert leaves it when it took the lease of the first send.</summary>
    private static MediumMessage _CreateFirstLeasedMessage(TimeProvider clock)
    {
        var message = _CreateMediumMessage(activeLease: true, inlineAttempts: 1);
        message.FirstAttemptLease = new FirstAttemptLease(clock.GetTimestamp(), TimeSpan.FromSeconds(30));

        return message;
    }

    private static List<string> _LeaseCalls(SenderTestHarness harness)
    {
        return
        [
            .. harness
                .Storage.ReceivedCalls()
                .Select(call => call.GetMethodInfo().Name)
                .Where(name =>
                    name.StartsWith("Lease", StringComparison.Ordinal)
                    || name.StartsWith("Renew", StringComparison.Ordinal)
                    || name.StartsWith("Reserve", StringComparison.Ordinal)
                ),
        ];
    }

    [Fact]
    public async Task should_end_over_cap_row_as_exhausted_without_sending_when_retries_exceed_max_persisted_retries()
    {
        var h = _Harness(
            retryStrategy: TestRetryStrategies.ZeroDelay(2),
            maxPersistedRetries: 1,
            recordTerminals: true
        );
        var message = _CreateMediumMessage(retries: 3);

        var result = await h.SendAsync(message);

        result.Succeeded.Should().BeFalse();
        h.TerminalCalls.Should().ContainSingle();
        message.Retries.Should().Be(3, "an exhausted row does not consume another persisted retry");
        await h.Transport.DidNotReceiveWithAnyArgs().SendAsync(default!, AbortToken);
        await h.Serializer.DidNotReceiveWithAnyArgs().SerializeToTransportMessageAsync(default!, AbortToken);
        await h.VerifyRetryStateChangeAsync(
            StatusName.Failed,
            message: message,
            hasRetryDelay: false,
            keepLease: false,
            expectedRetries: 3
        );
        await h
            .Storage.DidNotReceiveWithAnyArgs()
            .LeasePublishAndReserveAttemptAsync(default!, default, default, AbortToken);
        await h.Storage.DidNotReceiveWithAnyArgs().ReservePublishAttemptAsync(default!, default, AbortToken);
    }

    [Fact]
    public async Task should_cut_off_a_hung_on_terminal_callback_on_the_backoff_clock_while_the_app_clock_is_frozen()
    {
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hung = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var h = _Harness(
            retryStrategy: TestRetryStrategies.ZeroDelay(2),
            maxPersistedRetries: 1,
            onTerminalTimeout: TimeSpan.FromMilliseconds(50),
            timeProvider: new FakeTimeProvider()
        );
        h.Options.RetryPolicy.OnTerminal = (_, _) =>
        {
            callbackEntered.TrySetResult();
            return hung.Task;
        };

        try
        {
            var send = h.SendAsync(_CreateMediumMessage(retries: 3));
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

            var result = await send.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
            result.Succeeded.Should().BeFalse();
        }
        finally
        {
            hung.TrySetResult();
        }
    }

    [Fact]
    public async Task should_write_terminal_state_without_inline_backoff_when_over_cap_row_has_inline_budget_left()
    {
        var h = _Harness(
            retryStrategy: TestRetryStrategies.FixedDelay(2, TimeSpan.FromHours(1)),
            maxPersistedRetries: 1,
            dispatchTimeout: TimeSpan.FromHours(3),
            timeProvider: new FakeTimeProvider()
        );
        h.OnSend(OperateResult.Failed(new TimeoutException("transient")));
        var message = _CreateMediumMessage(retries: 2, inlineAttempts: 0);

        var result = await h.SendAsync(message).WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        result.Succeeded.Should().BeFalse();
        await h.Transport.DidNotReceiveWithAnyArgs().SendAsync(default!, AbortToken);
        await h
            .Storage.ReceivedWithAnyArgs(1)
            .ChangePublishRetryStateAsync(default!, default, default, default, default, default, default, AbortToken);
        await h.VerifyRetryStateChangeAsync(
            StatusName.Failed,
            message: message,
            hasRetryDelay: false,
            expectedRetries: 2,
            expectedInlineAttempts: 0
        );
    }

    [Fact]
    public async Task should_still_attempt_the_send_when_retries_equal_max_persisted_retries()
    {
        var h = _Harness(retryStrategy: TestRetryStrategies.ZeroDelay(2), maxPersistedRetries: 1);
        var message = _CreateMediumMessage(retries: 1);

        var result = await h.SendAsync(message);

        result.Succeeded.Should().BeTrue();
        await h.Transport.Received(1).SendAsync(h.TransportMessage, Arg.Any<CancellationToken>());
        await h.VerifyRetryStateChangeAsync(
            StatusName.Succeeded,
            message: message,
            expectedRetries: 1,
            expectedInlineAttempts: 1
        );
    }

    [Fact]
    public async Task should_not_invoke_on_terminal_when_another_sender_already_ended_the_over_cap_row()
    {
        var h = _Harness(
            retryStrategy: TestRetryStrategies.ZeroDelay(2),
            maxPersistedRetries: 1,
            recordTerminals: true
        );
        h.SetPublishStateResult(false);

        var result = await h.SendAsync(_CreateMediumMessage(retries: 3));

        result.Succeeded.Should().BeFalse();
        h.TerminalCalls.Should().BeEmpty();
        await h.Transport.DidNotReceiveWithAnyArgs().SendAsync(default!, AbortToken);
    }

    // -------------------------------------------------------------------------
    // Success-write miss diagnostics
    // -------------------------------------------------------------------------

    public static TheoryData<string, int> SuccessWriteMissCases =>
        new()
        {
            { "terminal", 69 },
            { "lease-lost", 4121 },
            { "queued-lease-lost", 4121 },
            { "missing", 4122 },
        };

    [Theory]
    [MemberData(nameof(SuccessWriteMissCases))]
    public async Task should_log_success_write_miss_by_cause_when_the_fenced_success_write_misses(
        string rowState,
        int expectedEventId
    )
    {
        var h = _Harness(captureLogs: true);
        h.RejectSuccessStateWrite();
        var message = _CreateMediumMessage();
        var monitoring = Substitute.For<IMonitoringApi>();
        h.Storage.GetMonitoringApi().Returns(monitoring);
        monitoring
            .GetPublishedMessageAsync(message.StorageId, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(_RowFor(message, rowState)));

        var result = await h.SendAsync(message);

        result.Succeeded.Should().BeTrue();
        await h.Transport.Received(1).SendAsync(h.TransportMessage, Arg.Any<CancellationToken>());
        h.Logs.Entries.Select(e => e.EventId.Id).Where(id => id is 69 or 4121 or 4122).Should().Equal(expectedEventId);
    }

    [Fact]
    public async Task should_complete_publish_and_log_lease_lost_or_unknown_when_the_diagnostic_read_throws()
    {
        var h = _Harness(captureLogs: true);
        h.RejectSuccessStateWrite();
        var message = _CreateMediumMessage();
        var monitoring = Substitute.For<IMonitoringApi>();
        h.Storage.GetMonitoringApi().Returns(monitoring);
        var readFailure = new InvalidOperationException("database unavailable");
        monitoring
            .GetPublishedMessageAsync(message.StorageId, Arg.Any<CancellationToken>())
            .Returns<ValueTask<MediumMessage?>>(_ => throw readFailure);

        var result = await h.SendAsync(message);

        result.Succeeded.Should().BeTrue();
        h.Logs.Entries.Should().ContainSingle(e => e.EventId.Id == 4121).Which.Exception.Should().BeSameAs(readFailure);
        h.Logs.Entries.Should().NotContain(e => e.EventId.Id == 69 || e.EventId.Id == 4122);
    }

    private static MediumMessage? _RowFor(MediumMessage message, string rowState)
    {
        if (string.Equals(rowState, "missing", StringComparison.Ordinal))
        {
            return null;
        }

        var activeLease = new RowLeaseSnapshot(1, RowLeaseState.Active, _ReferenceNow.AddMinutes(5), null, 0);
        var row = _CreateMediumMessage();
        row.StorageId = message.StorageId;
        (row.StatusName, row.NextRetryAt, row.Lease) = rowState switch
        {
            "terminal" => (StatusName.Failed, (DateTimeOffset?)null, default(RowLeaseSnapshot)),
            "lease-lost" => (StatusName.Scheduled, _ReferenceNow.AddMinutes(1), activeLease),
            "queued-lease-lost" => (StatusName.Queued, null, activeLease),
            _ => throw new ArgumentOutOfRangeException(nameof(rowState), rowState, null),
        };
        return row;
    }

    // -------------------------------------------------------------------------
    // Delivery deadlines (DeliverBy)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task should_mark_row_failed_without_sending_when_delivery_deadline_passed()
    {
        var h = _Harness(
            retryStrategy: TestRetryStrategies.ZeroDelay(3),
            maxPersistedRetries: 2,
            recordTerminals: true,
            timeProvider: new FakeTimeProvider(_ReferenceNow)
        );
        var message = _CreateMediumMessage(MessageLane.Queue, deliverByOffset: TimeSpan.FromSeconds(-1));
        var expired = new List<string?>();
        using var listener = _ListenToSendExpired(expired);

        var result = await h.SendAsync(message);

        result.Succeeded.Should().BeFalse();
        result.Exception.Should().BeOfType<MessageDeliverByExceededException>();
        await h.Serializer.DidNotReceiveWithAnyArgs().SerializeToTransportMessageAsync(default!, AbortToken);
        await h.Transport.DidNotReceiveWithAnyArgs().SendAsync(default!, AbortToken);
        await h.VerifyRetryStateChangeAsync(
            StatusName.Failed,
            message: message,
            contentWrite: MessageContentWrite.Refresh,
            hasRetryDelay: false,
            keepLease: false
        );
        message.Origin.Headers[Headers.Exception].Should().Be(nameof(MessageDeliverByExceededException));
        message.ExceptionInfo.Should().Contain("deliver_by_exceeded");
        message.FailureFingerprint.Should().Be("v1:expired");
        message.ExpiresAt.Should().BeAfter(_ReferenceNow);
        h.TerminalCalls.Should()
            .ContainSingle()
            .Which.Reason.Should()
            .Be(MessageTerminalReason.DeliveryDeadlineExpired);
        expired.Should().Contain("queue");
    }

    [Fact]
    public async Task should_not_count_or_log_the_drop_when_another_worker_already_settled_the_expired_row()
    {
        var h = _Harness(
            retryStrategy: TestRetryStrategies.ZeroDelay(3),
            captureLogs: true,
            timeProvider: new FakeTimeProvider(_ReferenceNow)
        );
        h.SetPublishStateResult(false);
        var message = _CreateMediumMessage(MessageLane.Queue, deliverByOffset: TimeSpan.FromSeconds(-1));
        var expired = new List<string?>();
        using var listener = _ListenToSendExpired(expired);

        var result = await h.SendAsync(message);

        result.Exception.Should().BeOfType<MessageDeliverByExceededException>();
        await h.Transport.DidNotReceiveWithAnyArgs().SendAsync(default!, AbortToken);
        expired.Should().BeEmpty();
        h.Logs.Entries.Should().NotContain(e => e.EventId.Id == 4125);
    }

    [Fact]
    public async Task should_end_as_expired_without_exhausting_when_crash_recovery_finds_deadline_passed()
    {
        var h = _Harness(
            retryStrategy: TestRetryStrategies.ZeroDelay(0),
            maxPersistedRetries: 0,
            recordTerminals: true,
            timeProvider: new FakeTimeProvider(_ReferenceNow)
        );
        var message = _CreateMediumMessage(
            deliverByOffset: TimeSpan.FromSeconds(-1),
            activeLease: true,
            inlineAttempts: 1
        );

        var result = await h.SendAsync(message);

        result.Exception.Should().BeOfType<MessageDeliverByExceededException>();
        h.TerminalCalls.Should()
            .ContainSingle()
            .Which.Reason.Should()
            .Be(MessageTerminalReason.DeliveryDeadlineExpired);
        await h.Transport.DidNotReceiveWithAnyArgs().SendAsync(default!, AbortToken);
        await h.VerifyRetryStateChangeAsync(
            StatusName.Failed,
            message: message,
            contentWrite: MessageContentWrite.Refresh,
            hasRetryDelay: false,
            keepLease: false
        );
    }

    [Fact]
    public async Task should_send_normally_when_delivery_deadline_is_still_ahead()
    {
        var h = _Harness(timeProvider: new FakeTimeProvider(_ReferenceNow));
        var message = _CreateMediumMessage(deliverByOffset: TimeSpan.FromMinutes(5));

        var result = await h.SendAsync(message);

        result.Succeeded.Should().BeTrue();
        await h.Transport.Received(1).SendAsync(h.TransportMessage, Arg.Any<CancellationToken>());
    }

    // -------------------------------------------------------------------------
    // Terminal metrics and MSG-OBS-02 terminal reporting
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("permanent", MessageLane.Bus, 0, true, "System.ArgumentNullException")]
    [InlineData("exhausted", MessageLane.Queue, 0, true, "System.TimeoutException")]
    [InlineData("retried", MessageLane.Bus, 1, true, null)]
    [InlineData("lost-write", MessageLane.Bus, 0, false, null)]
    public async Task should_record_outbox_terminal_metric_only_when_this_sender_wins_a_terminal_write(
        string scenario,
        MessageLane lane,
        int maxPersistedRetries,
        bool writeWins,
        string? expectedErrorType
    )
    {
        var name = $"terminal.{scenario}.{Guid.NewGuid():N}";
        var isPermanent = string.Equals(scenario, "permanent", StringComparison.Ordinal);
        var retryStrategy = isPermanent
            ? TestRetryStrategies.PermanentArgument(0)
            : TestRetryStrategies.FixedDelay(0, maxPersistedRetries > 0 ? TimeSpan.FromSeconds(5) : TimeSpan.Zero);
        var h = _Harness(retryStrategy: retryStrategy, maxPersistedRetries: maxPersistedRetries);
        h.OnSend(
            // ReSharper disable once NotResolvedInText
            OperateResult.Failed(isPermanent ? new ArgumentNullException("param") : new TimeoutException("transient"))
        );
        if (!writeWins)
        {
            h.SetPublishStateResult(false);
        }

        var terminal = new List<(string? ErrorType, string? Lane)>();
        using var listener = _ListenToOutboxTerminal(name, terminal);

        var result = await h.SendAsync(_CreateMediumMessage(lane, name));

        result.Succeeded.Should().BeFalse();
        if (expectedErrorType is not null)
        {
            terminal.Should().Equal((expectedErrorType, LaneTagEnricher.ToTagValues(lane).Lane));
        }
        else
        {
            terminal.Should().BeEmpty();
        }
    }

    [Fact]
    [Guarantee("MSG-OBS-02")]
    public async Task should_report_retries_exhausted_with_the_envelope_tenant_when_the_publish_budget_is_spent()
    {
        var h = _Harness(
            retryStrategy: TestRetryStrategies.FixedDelay(0, TimeSpan.Zero),
            maxPersistedRetries: 0,
            recordTerminals: true
        );
        h.OnSend(OperateResult.Failed(new TimeoutException("transient")));
        var message = _CreateMediumMessage(tenantId: "tenant-a");

        await h.SendAsync(message);

        var info = h.TerminalCalls.Should().ContainSingle().Subject;
        info.Reason.Should().Be(MessageTerminalReason.RetriesExhausted);
        info.TenantId.Should().Be("tenant-a");
        info.MessageType.Should().Be(MessageType.Publish);
        info.StorageId.Should().Be(message.StorageId);
        info.Exception.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    [Guarantee("MSG-OBS-02")]
    public async Task should_report_permanent_failure_when_the_retry_classification_ends_the_publish_at_once()
    {
        var h = _Harness(
            retryStrategy: TestRetryStrategies.PermanentArgument(3),
            maxPersistedRetries: 5,
            recordTerminals: true
        );
        // ReSharper disable once NotResolvedInText
        h.OnSend(OperateResult.Failed(new ArgumentNullException("param")));

        await h.SendAsync(_CreateMediumMessage(tenantId: "tenant-a"));

        var info = h.TerminalCalls.Should().ContainSingle().Subject;
        info.Reason.Should().Be(MessageTerminalReason.PermanentFailure);
        info.TenantId.Should().Be("tenant-a");
        info.Exception.Should().BeOfType<ArgumentNullException>();
    }

    [Fact]
    [Guarantee("MSG-OBS-02")]
    public async Task should_report_delivery_deadline_expired_when_a_stored_publish_outlives_its_deadline()
    {
        var h = _Harness(
            retryStrategy: TestRetryStrategies.ZeroDelay(3),
            maxPersistedRetries: 0,
            recordTerminals: true,
            timeProvider: new FakeTimeProvider(_ReferenceNow)
        );

        await h.SendAsync(_CreateMediumMessage(tenantId: "tenant-a", deliverByOffset: TimeSpan.FromSeconds(-1)));

        var info = h.TerminalCalls.Should().ContainSingle().Subject;
        info.Reason.Should().Be(MessageTerminalReason.DeliveryDeadlineExpired);
        info.TenantId.Should().Be("tenant-a");
        info.Exception.Should().BeOfType<MessageDeliverByExceededException>();
    }

    [Fact]
    [Guarantee("MSG-OBS-02")]
    public async Task should_report_no_transport_when_no_registered_transport_serves_the_stored_lane()
    {
        var h = _Harness(
            useCustomLaneTransports: true,
            queueTransport: Substitute.For<IQueueTransport>(),
            recordTerminals: true
        );

        await h.SendAsync(_CreateMediumMessage(tenantId: "tenant-a"));

        var info = h.TerminalCalls.Should().ContainSingle().Subject;
        info.Reason.Should().Be(MessageTerminalReason.NoTransport);
        info.TenantId.Should().Be("tenant-a");
        info.Lane.Should().Be(MessageLane.Bus);
    }

    [Fact]
    [Guarantee("MSG-OBS-02")]
    public async Task should_not_report_a_terminal_publish_when_another_writer_already_ended_the_row()
    {
        var h = _Harness(
            retryStrategy: TestRetryStrategies.ZeroDelay(3),
            maxPersistedRetries: 0,
            recordTerminals: true,
            timeProvider: new FakeTimeProvider(_ReferenceNow)
        );
        h.SetPublishStateResult(false);

        await h.SendAsync(_CreateMediumMessage(tenantId: "tenant-a", deliverByOffset: TimeSpan.FromSeconds(-1)));

        h.TerminalCalls.Should().BeEmpty();
    }
}
