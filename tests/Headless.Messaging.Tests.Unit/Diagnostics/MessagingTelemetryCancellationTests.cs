// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute.Core;

namespace Tests.Diagnostics;

/// <summary>
/// Regression coverage for transport/state ambiguity diagnostics. Cancellation can race broker acceptance,
/// and a successful send followed by a failed durable state write creates the same at-least-once duplicate window.
/// </summary>
public sealed class MessagingTelemetryCancellationTests : TestBase
{
    private static readonly BrokerAddress _Broker = new("Test", "localhost");

    // (a) DirectPublisherCore: the shared send-and-trace kernel behind Bus/Queue. No DI required — it takes
    // every collaborator (serializer, transport delegate, telemetry) as a plain parameter.
    [Fact]
    public async Task should_diagnose_ambiguous_delivery_when_direct_publisher_send_transport_cancels()
    {
        // given
        var message = _CreateMessage("orders.placed");
        var transportMessage = _CreateTransportMessage("orders.placed");
        var serializer = Substitute.For<IMessageSerializer>();
        serializer
            .SerializeToTransportMessageAsync(message, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(transportMessage));

        Activity? published = null;
        using var stopped = new PublishActivityCollector();
        using var callerCts = new CancellationTokenSource();

        Task<OperateResult> SendTransport(TransportMessage sent, CancellationToken ct)
        {
            // message.publish has just been started by _TracingBeforeSend, so it is Activity.Current here.
            published = Activity.Current;
            callerCts.Cancel();
            throw new OperationCanceledException(callerCts.Token);
        }

        // when
        var act = () =>
            DirectPublisherCore.SendAsync(
                message,
                MessageLane.Bus,
                serializer,
                _Broker,
                SendTransport,
                MessagingTelemetry.Default,
                TimeSpan.FromSeconds(10),
                TimeProvider.System,
                backoffClock: TimeProvider.System,
                prepareTransport: null,
                callerCts.Token
            );

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();

        published.Should().NotBeNull();
        published!.OperationName.Should().Be("message.publish");
        stopped.All.Should().Contain(published);
        published.Status.Should().Be(ActivityStatusCode.Error);
        published.GetTagItem(MessagingTags.DeliveryOutcome).Should().Be("ambiguous");
        published.Events.Should().ContainSingle(e => e.Name == "message.publish.ambiguous");
    }

    // (b) IMessageSender: when host shutdown is active while transport.SendAsync cancels, MessageSender diagnoses
    // the ambiguity and rethrows the cancellation so no failure state is written and the row resumes on restart.
    [Fact]
    public async Task should_diagnose_ambiguous_delivery_when_message_sender_transport_cancels()
    {
        // given
        var storage = Substitute.For<IDataStorage>();
        storage
            .LeasePublishAndReserveAttemptAsync(
                Arg.Any<MediumMessage>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult(true));

        var transportMessage = _CreateTransportMessage("test.messageName");
        var serializer = Substitute.For<IMessageSerializer>();
        serializer
            .SerializeToTransportMessageAsync(Arg.Any<Message>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(transportMessage));

        using var stoppingCts = new CancellationTokenSource();
        Activity? published = null;
        var busTransport = Substitute.For<IBusTransport>();
        busTransport.BrokerAddress.Returns(_Broker);
        busTransport
            .SendAsync(transportMessage, Arg.Any<CancellationToken>())
            .Returns(
                (Func<CallInfo, OperateResult>)(
                    _ =>
                    {
                        published = Activity.Current;
                        stoppingCts.Cancel();
                        throw new OperationCanceledException(stoppingCts.Token);
                    }
                )
            );

        using var stopped = new PublishActivityCollector();
        var sender = _CreateSender(storage, serializer, busTransport, new MessagingOptions(), stoppingCts.Token);

        // when
        var act = () => sender.SendAsync(_CreateMediumMessage());

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();

        published.Should().NotBeNull();
        published!.OperationName.Should().Be("message.publish");
        stopped.All.Should().Contain(published);
        published.Status.Should().Be(ActivityStatusCode.Error);
        published.GetTagItem(MessagingTags.DeliveryOutcome).Should().Be("ambiguous");
        published.Events.Should().ContainSingle(e => e.Name == "message.publish.ambiguous");
    }

    // A publish timeout races broker acceptance just like shutdown, so it keeps the ambiguity diagnosis even though
    // the sender now reports it as a failed attempt instead of rethrowing.
    [Fact]
    public async Task should_diagnose_ambiguous_delivery_when_message_sender_transport_publish_times_out()
    {
        // given
        var storage = Substitute.For<IDataStorage>();
        storage
            .LeasePublishAndReserveAttemptAsync(
                Arg.Any<MediumMessage>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult(true));

        var transportMessage = _CreateTransportMessage("test.messageName");
        var serializer = Substitute.For<IMessageSerializer>();
        serializer
            .SerializeToTransportMessageAsync(Arg.Any<Message>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(transportMessage));

        Activity? published = null;
        var busTransport = Substitute.For<IBusTransport>();
        busTransport.BrokerAddress.Returns(_Broker);
        busTransport
            .SendAsync(transportMessage, Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                published = Activity.Current;
                await Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
                return OperateResult.Success;
            });

        using var stopped = new PublishActivityCollector();
        var sender = _CreateSender(
            storage,
            serializer,
            busTransport,
            new MessagingOptions { TransportPublishTimeout = TimeSpan.FromMilliseconds(50) },
            AbortToken
        );

        // when
        var result = await sender.SendAsync(_CreateMediumMessage());

        // then
        result.Succeeded.Should().BeFalse();
        published.Should().NotBeNull();
        stopped.All.Should().Contain(published);
        published!.GetTagItem(MessagingTags.DeliveryOutcome).Should().Be("ambiguous");
        published.Events.Should().ContainSingle(e => e.Name == "message.publish.ambiguous");
    }

    [Fact]
    public async Task should_diagnose_duplicate_risk_when_transport_accepts_before_success_state_write_fails()
    {
        // given
        var storage = Substitute.For<IDataStorage>();
        storage
            .LeasePublishAndReserveAttemptAsync(
                Arg.Any<MediumMessage>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult(true));
        storage
            .ChangePublishRetryStateAsync(
                Arg.Any<MediumMessage>(),
                Arg.Any<StatusName>(),
                Arg.Any<MessageContentWrite>(),
                Arg.Any<RetryDelay?>(),
                Arg.Any<bool>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<ValueTask<bool>>(_ => throw new InvalidOperationException("state store unavailable"));

        var transportMessage = _CreateTransportMessage("test.messageName");
        var serializer = Substitute.For<IMessageSerializer>();
        serializer
            .SerializeToTransportMessageAsync(Arg.Any<Message>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(transportMessage));

        Activity? published = null;
        var busTransport = Substitute.For<IBusTransport>();
        busTransport.BrokerAddress.Returns(_Broker);
        busTransport
            .SendAsync(transportMessage, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                published = Activity.Current;
                return OperateResult.Success;
            });

        using var stopped = new PublishActivityCollector();
        var sender = _CreateSender(storage, serializer, busTransport, new MessagingOptions(), AbortToken);

        // when
        var act = () => sender.SendAsync(_CreateMediumMessage());

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("state store unavailable");
        published.Should().NotBeNull();
        stopped.All.Should().Contain(published);
        published!.Status.Should().Be(ActivityStatusCode.Error);
        published.GetTagItem(MessagingTags.DeliveryOutcome).Should().Be("ambiguous");
        published.GetTagItem("error.type").Should().Be("ambiguous_delivery");
        published.Events.Should().ContainSingle(e => e.Name == "message.publish.ambiguous");
    }

    // (b, companion) The sibling guard: a non-cancellation throw from transport.SendAsync must record the failed
    // send on messaging.client.sent.messages with error.type and mark the span Error (unlike the cancellation branch above) before
    // rethrowing — pinning that the two new catches in the fix are not accidentally symmetric.
    [Fact]
    public async Task should_record_publish_error_and_mark_span_error_when_message_sender_transport_throws()
    {
        // given
        var storage = Substitute.For<IDataStorage>();
        storage
            .LeasePublishAndReserveAttemptAsync(
                Arg.Any<MediumMessage>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult(true));

        var transportMessage = _CreateTransportMessage("test.messageName");
        var serializer = Substitute.For<IMessageSerializer>();
        serializer
            .SerializeToTransportMessageAsync(Arg.Any<Message>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(transportMessage));

        Activity? published = null;
        var busTransport = Substitute.For<IBusTransport>();
        busTransport.BrokerAddress.Returns(_Broker);
        busTransport
            .SendAsync(transportMessage, Arg.Any<CancellationToken>())
            .Returns(
                (Func<CallInfo, OperateResult>)(
                    _ =>
                    {
                        published = Activity.Current;
                        throw new InvalidOperationException("transport blew up");
                    }
                )
            );

        using var stopped = new PublishActivityCollector();
        var metrics = new ConcurrentBag<(string Name, string? ErrorType)>();
        using var meters = _StartMeterListener(metrics);
        var sender = _CreateSender(storage, serializer, busTransport, new MessagingOptions(), AbortToken);

        // when
        var act = () => sender.SendAsync(_CreateMediumMessage());

        // then
        await act.Should().ThrowAsync<InvalidOperationException>();

        published.Should().NotBeNull();
        stopped.All.Should().Contain(published);
        published!.Status.Should().Be(ActivityStatusCode.Error);
        published.GetTagItem("error.type").Should().Be(typeof(InvalidOperationException).FullName);
        metrics
            .Should()
            .Contain(m =>
                m.Name == MessagingMetrics.ClientSentMessagesName
                && m.ErrorType == typeof(InvalidOperationException).FullName
            );
    }

    // (b, companion) The non-throwing failure shape: transport.SendAsync RETURNING a failed OperateResult (no
    // exception) routes through _TracingError at the bottom of the send path — the span must still be stopped
    // with Error status and the failed send recorded with error.type, exactly like the throwing-transport case above.
    [Fact]
    public async Task should_record_publish_error_and_mark_span_error_when_transport_returns_failed_result()
    {
        // given
        var storage = Substitute.For<IDataStorage>();
        storage
            .LeasePublishAndReserveAttemptAsync(
                Arg.Any<MediumMessage>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult(true));

        var transportMessage = _CreateTransportMessage("test.messageName");
        var serializer = Substitute.For<IMessageSerializer>();
        serializer
            .SerializeToTransportMessageAsync(Arg.Any<Message>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(transportMessage));

        Activity? published = null;
        var busTransport = Substitute.For<IBusTransport>();
        busTransport.BrokerAddress.Returns(_Broker);
        busTransport
            .SendAsync(transportMessage, Arg.Any<CancellationToken>())
            .Returns(
                (Func<CallInfo, Task<OperateResult>>)(
                    _ =>
                    {
                        published = Activity.Current;
                        return Task.FromResult(OperateResult.Failed(new TimeoutException("broker unavailable")));
                    }
                )
            );

        using var stopped = new PublishActivityCollector();
        var metrics = new ConcurrentBag<(string Name, string? ErrorType)>();
        using var meters = _StartMeterListener(metrics);
        var sender = _CreateSender(
            storage,
            serializer,
            busTransport,
            new MessagingOptions
            {
                RetryPolicy = { RetryStrategy = TestRetryStrategies.ZeroDelay(1), MaxPersistedRetries = 0 },
            },
            AbortToken
        );

        // when — the failed result is classified through the retry pipeline, not thrown to the caller.
        await sender.SendAsync(_CreateMediumMessage());

        // then
        published.Should().NotBeNull();
        stopped.All.Should().Contain(published);
        published!.Status.Should().Be(ActivityStatusCode.Error);
        metrics
            .Should()
            .Contain(m =>
                m.Name == MessagingMetrics.ClientSentMessagesName && m.ErrorType == typeof(TimeoutException).FullName
            );
    }

    // --- Helpers --------------------------------------------------------------------------------------------

    private static MessageSender _CreateSender(
        IDataStorage storage,
        IMessageSerializer serializer,
        IBusTransport busTransport,
        MessagingOptions options,
        CancellationToken stoppingToken = default
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(storage);
        services.AddSingleton(serializer);
        services.AddSingleton(busTransport);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Options.Create(options));
        services.AddSingleton(new TransportConnectivity());
        if (stoppingToken.CanBeCanceled)
        {
            services.AddSingleton<IHostApplicationLifetime>(new FakeHostApplicationLifetime(stoppingToken));
        }

        var provider = services.BuildServiceProvider();
        return new MessageSender(provider.GetRequiredService<ILogger<MessageSender>>(), provider);
    }

    private sealed class FakeHostApplicationLifetime(CancellationToken stoppingToken) : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => stoppingToken;
        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() { }
    }

    private static MediumMessage _CreateMediumMessage()
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = Guid.NewGuid().ToString(),
            [Headers.MessageName] = "test.messageName",
        };

        return new MediumMessage
        {
            StorageId = Guid.NewGuid(),
            Origin = new Message(headers, "{}"),
            Content = "{}",
            Lane = MessageLane.Bus,
            Added = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        };
    }

    private static Message _CreateMessage(string name)
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = Guid.NewGuid().ToString(),
            [Headers.MessageName] = name,
            [Headers.ConsumerIdentity] = "workers",
        };

        return new Message(headers, value: null);
    }

    private static TransportMessage _CreateTransportMessage(string name)
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = Guid.NewGuid().ToString(),
            [Headers.MessageName] = name,
            [Headers.ConsumerIdentity] = "workers",
        };

        return new TransportMessage(headers, new byte[] { 1, 2, 3 });
    }

    private static MeterListener _StartMeterListener(ConcurrentBag<(string Name, string? ErrorType)> captured)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (string.Equals(instrument.Meter.Name, MessagingDiagnostics.SourceName, StringComparison.Ordinal))
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };

        listener.SetMeasurementEventCallback<long>(
            (instrument, _, tags, _) =>
            {
                string? errorType = null;
                foreach (var tag in tags)
                {
                    if (string.Equals(tag.Key, "error.type", StringComparison.Ordinal))
                    {
                        errorType = tag.Value as string;
                    }
                }

                captured.Add((instrument.Name, errorType));
            }
        );

        listener.Start();

        return listener;
    }

    // Collects ActivityStopped events for the Headless.Messaging source.
    private sealed class PublishActivityCollector : IDisposable
    {
        private readonly ConcurrentBag<Activity> _stopped = [];
        private readonly ActivityListener _listener;

        public PublishActivityCollector()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source =>
                    string.Equals(source.Name, MessagingDiagnostics.SourceName, StringComparison.Ordinal),
                Sample = static (ref _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = _stopped.Add,
            };

            ActivitySource.AddActivityListener(_listener);
        }

        public IReadOnlyCollection<Activity> All => _stopped;

        public void Dispose()
        {
            _listener.Dispose();
        }
    }
}
