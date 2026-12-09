// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Azure.Messaging.ServiceBus;
using Headless.Messaging;
using Headless.Messaging.AzureServiceBus;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class AzureServiceBusConsumerClientTests : TestBase
{
    private const string _ConnectionString =
        "Endpoint=sb://mynamespace.servicebus.windows.net/;SharedAccessKeyName=myPolicy;SharedAccessKey=myKey";

    private static readonly MethodInfo _ProcessMessageMethod = typeof(AzureServiceBusConsumerClient).GetMethod(
        "_ServiceBusProcessor_ProcessMessageAsync",
        BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
        null,
        [typeof(ProcessMessageEventArgs)],
        null
    )!;

    private static readonly MethodInfo _ProcessSessionMessageMethod = typeof(AzureServiceBusConsumerClient).GetMethod(
        "_ServiceBusProcessor_ProcessSessionMessageAsync",
        BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
        null,
        [typeof(ProcessSessionMessageEventArgs)],
        null
    )!;

    private static readonly MethodInfo _ProcessErrorMethod = typeof(AzureServiceBusConsumerClient).GetMethod(
        "_ServiceBusProcessor_ProcessErrorAsync",
        BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
        null,
        [typeof(ProcessErrorEventArgs)],
        null
    )!;

    private readonly ILogger _logger = Substitute.For<ILogger>();

    private readonly IOptions<AzureServiceBusMessagingOptions> _options = Options.Create(
        new AzureServiceBusMessagingOptions { ConnectionString = _ConnectionString }
    );

    private readonly IServiceProvider _serviceProvider = new ServiceCollection().BuildServiceProvider();
    private readonly IAzureServiceBusClientPool _clientPool = Substitute.For<IAzureServiceBusClientPool>();

    [Fact]
    public void should_throw_when_options_value_is_null()
    {
        var nullOptions = Options.Create<AzureServiceBusMessagingOptions>(null!);

        var act = () => _CreateClient(nullOptions);

        act.Should().ThrowExactly<ArgumentNullException>();
    }

    [Fact]
    public async Task should_have_correct_broker_address_from_connection_string()
    {
        await using var client = _CreateClient();

        client.BrokerAddress.Name.Should().Be("servicebus");
        client.BrokerAddress.Endpoint.Should().Be("sb://mynamespace.servicebus.windows.net/");
    }

    [Fact]
    public async Task should_have_correct_broker_address_from_namespace()
    {
        var options = Options.Create(
            new AzureServiceBusMessagingOptions { Namespace = "sb://custom.servicebus.windows.net/" }
        );
        await using var client = _CreateClient(options);

        client.BrokerAddress.Endpoint.Should().Be("sb://custom.servicebus.windows.net/");
    }

    [Fact]
    public async Task should_initialize_callbacks_as_null_and_allow_setting_them()
    {
        await using var client = _CreateClient();

        client.OnMessageCallback.Should().BeNull();
        client.OnLogCallback.Should().BeNull();

        Func<TransportMessage, object?, Task> onMessage = (_, _) => Task.CompletedTask;
        Action<LogMessageEventArgs> onLog = _ => { };

        client.OnMessageCallback = onMessage;
        client.OnLogCallback = onLog;

        client.OnMessageCallback.Should().BeSameAs(onMessage);
        client.OnLogCallback.Should().BeSameAs(onLog);
    }

    [Fact]
    public async Task should_abandon_for_redelivery_without_a_callback_when_custom_headers_builder_throws()
    {
        var options = _Options(o =>
            o.CustomHeadersBuilder = (_, _) => throw new InvalidOperationException("bad header builder")
        );
        await using var client = _CreateClient(options);
        var callbackInvoked = false;
        client.OnMessageCallback = (_, _) =>
        {
            callbackInvoked = true;
            return Task.CompletedTask;
        };
        var message = _ReceivedMessage();
        var receiver = Substitute.For<ServiceBusReceiver>();

        await _InvokeProcessMessageAsync(client, message, receiver);

        // The broker delivers it again, and its max delivery count dead-letters it if the builder keeps failing.
        callbackInvoked.Should().BeFalse();
        await receiver
            .Received(1)
            .AbandonMessageAsync(message, Arg.Any<IDictionary<string, object>>(), Arg.Any<CancellationToken>());
        await receiver.DidNotReceiveWithAnyArgs().DeadLetterMessageAsync(message, "", "", AbortToken);
        await receiver.DidNotReceiveWithAnyArgs().CompleteMessageAsync(message, AbortToken);
    }

    [Fact]
    public async Task should_dead_letter_as_malformed_when_the_envelope_is_invalid_after_the_custom_headers_builder_ran()
    {
        // A builder that succeeds, on a message that carries no message name.
        var options = _Options(o => o.CustomHeadersBuilder = (_, _) => [new("translated", "value")]);
        await using var client = _CreateClient(options);
        client.OnMessageCallback = (_, _) => Task.CompletedTask;
        var message = _ReceivedMessage(includeName: false);
        var receiver = Substitute.For<ServiceBusReceiver>();

        await _InvokeProcessMessageAsync(client, message, receiver);

        // The envelope check's own failure still settles terminally.
        await receiver
            .Received(1)
            .DeadLetterMessageAsync(
                message,
                "MalformedEnvelope",
                nameof(InvalidDataException),
                Arg.Any<CancellationToken>()
            );
        await receiver.DidNotReceiveWithAnyArgs().AbandonMessageAsync(message, cancellationToken: AbortToken);
    }

    [Fact]
    public async Task should_dead_letter_with_reason_and_description_through_the_received_message_settlement()
    {
        await using var client = _CreateClient();
        var message = _ReceivedMessage(includeName: false, messageId: null);
        var receiver = Substitute.For<ServiceBusReceiver>();
        var commitInput = new AzureServiceBusConsumerCommitInput(
            new ProcessMessageEventArgs(message, receiver, AbortToken)
        );

        await client.DeadLetterAsync(commitInput, "SubscriberNotFound", "no consumer", AbortToken);

        await receiver
            .Received(1)
            .DeadLetterMessageAsync(message, "SubscriberNotFound", "no consumer", Arg.Any<CancellationToken>());
        await receiver.DidNotReceiveWithAnyArgs().CompleteMessageAsync(message, AbortToken);
    }

    [Fact]
    public async Task should_dead_letter_a_malformed_envelope_instead_of_dropping_it()
    {
        // No message name, so the envelope cannot reach the core.
        await using var client = _CreateClient();
        var callbackInvoked = false;
        client.OnMessageCallback = (_, _) =>
        {
            callbackInvoked = true;
            return Task.CompletedTask;
        };
        var message = _ReceivedMessage(includeName: false);
        var receiver = Substitute.For<ServiceBusReceiver>();

        await _InvokeProcessMessageAsync(client, message, receiver);

        callbackInvoked.Should().BeFalse();
        await receiver
            .Received(1)
            .DeadLetterMessageAsync(
                message,
                "MalformedEnvelope",
                nameof(InvalidDataException),
                Arg.Any<CancellationToken>()
            );
        await receiver.DidNotReceiveWithAnyArgs().CompleteMessageAsync(message, AbortToken);
    }

    [Fact]
    public async Task should_dead_letter_a_malformed_envelope_on_a_session_processor()
    {
        // No message name, so the envelope cannot reach the core.
        await using var client = _CreateClient();
        client.OnMessageCallback = (_, _) => Task.CompletedTask;
        var message = _ReceivedMessage(includeName: false, sessionId: "session-1");
        var receiver = Substitute.For<ServiceBusSessionReceiver>();

        await _InvokeProcessSessionMessageAsync(client, message, receiver);

        await receiver
            .Received(1)
            .DeadLetterMessageAsync(
                message,
                "MalformedEnvelope",
                nameof(InvalidDataException),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_stamp_entity_path_as_transport_address_when_wire_and_builder_spoof_it()
    {
        var options = _Options(o =>
            o.CustomHeadersBuilder = (_, _) => [new(Headers.TransportAddress, "builder-spoofed")]
        );
        await using var client = _CreateClient(options, groupConcurrent: 0);

        TransportMessage? receivedMessage = null;
        client.OnMessageCallback = (message, _) =>
        {
            receivedMessage = message;
            return Task.CompletedTask;
        };

        var message = _ReceivedMessage(transportAddress: "wire-spoofed");
        var receiver = Substitute.For<ServiceBusReceiver>();
        receiver.EntityPath.Returns("orders-topic/Subscriptions/test-sub");

        await _InvokeProcessMessageAsync(client, message, receiver);

        receivedMessage.Should().NotBeNull();
        receivedMessage!.Value.Headers[Headers.TransportAddress].Should().Be("orders-topic/Subscriptions/test-sub");
    }

    [Fact]
    public async Task should_throw_when_subscribing_with_null_topics()
    {
        await using var client = _CreateClient();

        var act = async () => await client.SubscribeAsync(null!, AbortToken);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public void should_allow_names_longer_than_subscription_rule_limit_when_check_valid_queue_name()
    {
        var act = () => AzureServiceBusConsumerClient.CheckValidQueueName(new string('a', 80));

        act.Should().NotThrow();
    }

    [Fact]
    public void should_reject_reserved_uri_characters_when_check_valid_queue_name()
    {
        var act = () => AzureServiceBusConsumerClient.CheckValidQueueName("orders#created");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task should_throw_when_connecting_without_connection_info()
    {
        var options = Options.Create(
            new AzureServiceBusMessagingOptions
            {
                // Missing both connection string and namespace.
                ConnectionString = null!,
                Namespace = null!,
            }
        );
        // Real pool: connection validation must come from the actual SDK client creation path.
        await using var pool = new AzureServiceBusClientPool(NullLogger<AzureServiceBusClientPool>.Instance, options);
        await using var client = _CreateClient(options, clientPool: pool);

        var act = async () => await client.ConnectAsync(AbortToken);

        // Azure SDK throws ArgumentNullException for missing connection string.
        await act.Should().ThrowAsync<ArgumentNullException>().WithMessage("*connectionString*");
    }

    [Fact]
    public async Task should_not_dispose_shared_client_on_consumer_dispose()
    {
        // A queue-intent consumer connected through the shared pool.
        var sharedClient = Substitute.For<ServiceBusClient>();
        var pool = Substitute.For<IAzureServiceBusClientPool>();
        pool.GetClient().Returns(sharedClient);

        var client = _CreateClient(clientPool: pool, lane: MessageLane.Queue);
        await client.ConnectAsync(AbortToken);

        await client.DisposeAsync();

        // The pool-owned client stays usable for other consumers and the transports.
        await sharedClient.DidNotReceive().DisposeAsync();
        await pool.DidNotReceive().DisposeAsync();
    }

    [Fact]
    public async Task should_dispose_without_error_when_not_connected()
    {
        await using var client = _CreateClient();

        var act = async () => await client.DisposeAsync();

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_return_within_the_budget_when_shutting_down_while_a_handler_is_running()
    {
        // A processor whose stop waits on a handler that does not return.
        var handlerReturned = _Tcs();
        await using var harness = await _CreateQueueClientWithProcessorAsync(handlerReturned);
        var logs = new List<LogMessageEventArgs>();
        harness.Client.AttachCallbacks((_, _) => Task.CompletedTask, logs.Add);

        var shutdown = ((IConsumerClient)harness.Client).ShutdownAsync(TimeSpan.FromMilliseconds(200), AbortToken);

        // Gives up on the handler once the budget is spent, and says so.
        await shutdown.Bounded(TimeSpan.FromSeconds(5));
        logs.Should().Contain(log => log.LogType == MqLogType.ConsumeError);
        await harness.Processor.ReceivedWithAnyArgs(1).CloseAsync(AbortToken);
    }

    [Fact]
    public async Task should_not_wait_for_the_budget_when_shutting_down_with_no_handler_running()
    {
        await using var harness = await _CreateQueueClientWithProcessorAsync();
        var logs = new List<LogMessageEventArgs>();
        harness.Client.AttachCallbacks((_, _) => Task.CompletedTask, logs.Add);

        var shutdown = ((IConsumerClient)harness.Client).ShutdownAsync(TimeSpan.FromMinutes(5), AbortToken);

        await shutdown.Bounded(TimeSpan.FromSeconds(5));
        await harness.Processor.ReceivedWithAnyArgs(1).CloseAsync(AbortToken);
        logs.Should().BeEmpty();
    }

    // -------------------------------------------------------------------------
    // PauseAsync / ResumeAsync
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("pause")]
    [InlineData("pause,pause")]
    [InlineData("resume")]
    [InlineData("pause,resume")]
    [InlineData("pause,resume,resume")]
    [InlineData("dispose,pause")]
    [InlineData("dispose,resume")]
    public async Task pause_and_resume_sequences_are_safe_noops_without_a_processor(string sequence)
    {
        await using var client = _CreateClient();

        foreach (var step in sequence.Split(','))
        {
            await (
                step switch
                {
                    "pause" => client.PauseAsync(AbortToken),
                    "resume" => client.ResumeAsync(AbortToken),
                    "dispose" => client.DisposeAsync(),
                    _ => throw new ArgumentOutOfRangeException(nameof(sequence), step, null),
                }
            );
        }
    }

    [Fact]
    public async Task should_return_from_pause_async_when_a_delivery_handler_pauses_the_client()
    {
        // A processor whose stop returns only once the delivering handler has returned.
        var handlerReturned = _Tcs();
        await using var harness = await _CreateQueueClientWithProcessorAsync(handlerReturned);
        var pausedInsideHandler = _Tcs();
        harness.Client.AttachCallbacks(
            async (_, _) =>
            {
                // The circuit breaker trips on this delivery's failure and pauses the client from inside the handler.
                await harness.Client.PauseAsync(AbortToken);
                pausedInsideHandler.TrySetResult();
            },
            _ => { }
        );

        var delivery = _DeliverAsync(harness.Client);

        // The pause and the delivery return instead of waiting on the handler they run in.
        await pausedInsideHandler.Task.Bounded(TimeSpan.FromSeconds(5));
        await delivery.Bounded(TimeSpan.FromSeconds(5));
        await harness.Processor.ReceivedWithAnyArgs(1).StopProcessingAsync(AbortToken);
    }

    [Fact]
    public async Task should_return_from_resume_async_without_waiting_for_a_running_handler_of_another_circuit_identity()
    {
        // A client shared by two circuit identities: one identity's handler still runs, and the other identity's
        // circuit paused the client, so the processor's stop waits on that handler.
        var handlerReturned = _Tcs();
        await using var harness = await _CreateQueueClientWithProcessorAsync(handlerReturned);
        harness.Client.AttachCallbacks((_, _) => Task.CompletedTask, _ => { });
        await harness.StartListeningAsync();
        harness.Processor.ClearReceivedCalls();
        var restarted = _Tcs();
        harness.Processor.WhenForAnyArgs(p => p.StartProcessingAsync(AbortToken)).Do(_ => restarted.TrySetResult());
        await harness.Client.PauseAsync(AbortToken).Bounded(TimeSpan.FromSeconds(5));

        // The pausing identity's circuit resumes.
        var resume = harness.Client.ResumeAsync(AbortToken);

        // The resume returns at once, and the restart waits for the stop instead of being skipped while
        // the processor still reports processing.
        resume.IsCompletedSuccessfully.Should().BeTrue();
        await resume;
        await harness.Processor.DidNotReceiveWithAnyArgs().StartProcessingAsync(AbortToken);
        handlerReturned.TrySetResult();
        await restarted.Task.Bounded(TimeSpan.FromSeconds(5));
        await harness.Processor.ReceivedWithAnyArgs(1).StartProcessingAsync(AbortToken);
    }

    [Fact]
    public async Task should_keep_the_processor_stopped_when_pause_async_follows_a_resume_still_waiting_for_the_stop()
    {
        // A paused client whose resume is still waiting for the stop to drain a running handler.
        var handlerReturned = _Tcs();
        await using var harness = await _CreateQueueClientWithProcessorAsync(handlerReturned);
        harness.Client.AttachCallbacks((_, _) => Task.CompletedTask, _ => { });
        await harness.StartListeningAsync();
        harness.Processor.ClearReceivedCalls();
        var secondStop = _Tcs();
        var stops = 0;
        harness
            .Processor.WhenForAnyArgs(p => p.StopProcessingAsync(AbortToken))
            .Do(_ =>
            {
                if (Interlocked.Increment(ref stops) == 2)
                {
                    secondStop.TrySetResult();
                }
            });
        await harness.Client.PauseAsync(AbortToken).Bounded(TimeSpan.FromSeconds(5));
        await harness.Client.ResumeAsync(AbortToken).Bounded(TimeSpan.FromSeconds(5));

        // Another circuit pauses the client again before the first stop finished.
        await harness.Client.PauseAsync(AbortToken).Bounded(TimeSpan.FromSeconds(5));
        handlerReturned.TrySetResult();

        // The second stop runs only after the waiting restart's turn, which the later pause cancelled.
        await secondStop.Task.Bounded(TimeSpan.FromSeconds(5));
        await harness.Processor.DidNotReceiveWithAnyArgs().StartProcessingAsync(AbortToken);
    }

    [Fact]
    public async Task should_log_and_still_resume_when_the_processor_stop_started_by_pause_async_fails()
    {
        // A processor whose stop faults; nothing awaits the stop a pause starts, so the client must observe it.
        await using var harness = await _CreateQueueClientWithProcessorAsync();
        var processor = harness.Processor;
        processor
            .StopProcessingAsync(AbortToken)
            .ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("stop failed")));
        var logs = new List<LogMessageEventArgs>();
        harness.Client.AttachCallbacks((_, _) => Task.CompletedTask, logs.Add);

        await harness.Client.PauseAsync(AbortToken).Bounded(TimeSpan.FromSeconds(5));
        await harness.Client.ResumeAsync(AbortToken).Bounded(TimeSpan.FromSeconds(5));

        // The failure is logged instead of going unobserved, and the resume is not blocked by it.
        logs.Should()
            .Contain(log =>
                log.LogType == MqLogType.ConsumeError && log.Reason!.Contains("stop failed", StringComparison.Ordinal)
            );
        await harness.Processor.ReceivedWithAnyArgs(1).StopProcessingAsync(AbortToken);
    }

    [Fact]
    public async Task should_toggle_the_startup_gate_before_processing_starts_when_pause_async_and_resume_async()
    {
        await using var client = _CreateClient();
        var gateField = typeof(AzureServiceBusConsumerClient).GetField(
            "_pauseGate",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
        )!;
        var gate = gateField.GetValue(client)!;
#pragma warning disable REFL009, REFL017 // REFL009/REFL017: refactor-safe nameof(ConsumerPauseGate.IsPaused) reflected over an object-typed private field; the member exists.
        var isPausedProp = gate.GetType()
            .GetProperty(nameof(ConsumerPauseGate.IsPaused), BindingFlags.Public | BindingFlags.Instance)!;
#pragma warning restore REFL009, REFL017

        ((bool)isPausedProp.GetValue(gate)!).Should().BeFalse();

        await client.PauseAsync(AbortToken);
        ((bool)isPausedProp.GetValue(gate)!).Should().BeTrue();

        await client.ResumeAsync(AbortToken);
        ((bool)isPausedProp.GetValue(gate)!).Should().BeFalse();
    }

    [Fact]
    public async Task should_not_mark_processing_as_started_before_listening_runs_when_resume_async()
    {
        await using var client = _CreateClient();
        var startedField = typeof(AzureServiceBusConsumerClient).GetField(
            "_hasStartedProcessing",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
        )!;

        await client.PauseAsync(AbortToken);
        await client.ResumeAsync(AbortToken);

        // Resume only opens the gate before first ListeningAsync startup.
        ((int)startedField.GetValue(client)!)
            .Should()
            .Be(0);
    }

    [Theory]
    [InlineData(ServiceBusErrorSource.Receive, true)]
    [InlineData(ServiceBusErrorSource.AcceptSession, true)]
    [InlineData(ServiceBusErrorSource.ProcessMessageCallback, false)]
    [InlineData(ServiceBusErrorSource.Complete, false)]
    [InlineData(ServiceBusErrorSource.Abandon, false)]
    public async Task should_report_only_failed_receives_as_broker_unreachable(
        ServiceBusErrorSource errorSource,
        bool reported
    )
    {
        await using var client = _CreateClient();
        var reports = new List<MqLogType>();
        client.AttachCallbacks((_, _) => Task.CompletedTask, log => reports.Add(log.LogType));

        await _RaiseProcessorErrorAsync(
            client,
            new ServiceBusException("The service is unreachable", ServiceBusFailureReason.ServiceCommunicationProblem),
            errorSource
        );

        reports.Contains(MqLogType.BrokerUnreachable).Should().Be(reported);
    }

    [Fact]
    public async Task should_log_processor_error_through_logger_when_no_log_callback_is_attached()
    {
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(default).ReturnsForAnyArgs(true);
        await using var client = _CreateClient(logger: logger);
        var failure = new ServiceBusException("Settlement failed", ServiceBusFailureReason.GeneralError);

        await _RaiseProcessorErrorAsync(client, failure, ServiceBusErrorSource.Complete);

        logger
            .Received(1)
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Any<Arg.AnyType>(),
                failure,
                Arg.Any<Func<Arg.AnyType, Exception?, string>>()
            );
    }

    [Fact]
    public async Task should_report_the_first_delivery_after_a_failed_receive_as_broker_reachable_once()
    {
        await using var client = _CreateClient();
        var reports = new List<MqLogType>();
        client.AttachCallbacks((_, _) => Task.CompletedTask, log => reports.Add(log.LogType));
        var outage = new ServiceBusException(
            "The service is unreachable",
            ServiceBusFailureReason.ServiceCommunicationProblem
        );
        await _RaiseProcessorErrorAsync(client, outage, ServiceBusErrorSource.Receive);
        await _RaiseProcessorErrorAsync(client, outage, ServiceBusErrorSource.Receive);
        reports.Clear();

        await _DeliverAsync(client);
        await _DeliverAsync(client);

        reports.Should().Equal(MqLogType.BrokerReachable);
    }

    [Fact]
    public async Task should_report_an_idle_client_reachable_once_a_probe_peek_reaches_service_bus()
    {
        // An idle queue consumer on a namespace whose peeks succeed again.
        var (client, receiver) = await _CreateConnectedQueueClientAsync();
        await using var _ = client;
        var recovered = _Tcs();
        client.AttachCallbacks(
            (_, _) => Task.CompletedTask,
            log =>
            {
                if (log.LogType == MqLogType.BrokerReachable)
                {
                    recovered.TrySetResult();
                }
            }
        );

        await _RaiseProcessorErrorAsync(
            client,
            new ServiceBusException("The service is unreachable", ServiceBusFailureReason.ServiceCommunicationProblem),
            ServiceBusErrorSource.Receive
        );

        // The probe's first peek, after about a second of back-off, reports the recovery.
        await recovered.Task.Bounded(TimeSpan.FromSeconds(10));
        await receiver.ReceivedWithAnyArgs().PeekMessageAsync(default, AbortToken);
    }

    [Fact]
    public async Task should_not_probe_a_client_that_reported_no_failure()
    {
        var (client, _) = await _CreateConnectedQueueClientAsync();
        await using var _ = client;
        client.AttachCallbacks((_, _) => Task.CompletedTask, _ => { });

        await _DeliverAsync(client);

        // A probe peeks only after a back-off of about a second, so the flag that starts it is what shows a
        // wrongly started probe while the test still runs.
        client.IsProbing.Should().BeFalse();
        _probedClient.DidNotReceiveWithAnyArgs().CreateReceiver("");
    }

    private ServiceBusClient _probedClient = null!;

    private AzureServiceBusConsumerClient _CreateClient(
        IOptions<AzureServiceBusMessagingOptions>? options = null,
        byte groupConcurrent = 1,
        ILogger? logger = null,
        IAzureServiceBusClientPool? clientPool = null,
        MessageLane lane = MessageLane.Bus
    ) =>
        new(
            logger ?? _logger,
            "test-sub",
            groupConcurrent,
            options ?? _options,
            _serviceProvider,
            clientPool ?? _clientPool,
            lane
        );

    private static IOptions<AzureServiceBusMessagingOptions> _Options(Action<AzureServiceBusMessagingOptions> configure)
    {
        var options = new AzureServiceBusMessagingOptions { ConnectionString = _ConnectionString };
        configure(options);
        return Options.Create(options);
    }

    private static ServiceBusReceivedMessage _ReceivedMessage(
        bool includeName = true,
        string? sessionId = null,
        string? messageId = "message-1",
        string? transportAddress = null
    )
    {
        var properties = new Dictionary<string, object>(StringComparer.Ordinal);
        if (messageId is not null)
        {
            properties[Headers.MessageId] = messageId;
        }

        if (includeName)
        {
            properties[Headers.MessageName] = "TestEvent";
        }

        if (transportAddress is not null)
        {
            properties[Headers.TransportAddress] = transportAddress;
        }

        return ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: new BinaryData("test"u8.ToArray()),
            sessionId: sessionId,
            properties: properties
        );
    }

    private static TaskCompletionSource _Tcs() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task<(
        AzureServiceBusConsumerClient Client,
        ServiceBusReceiver Receiver
    )> _CreateConnectedQueueClientAsync()
    {
        _probedClient = Substitute.For<ServiceBusClient>();
        var receiver = Substitute.For<ServiceBusReceiver>();
        _probedClient.CreateReceiver("").ReturnsForAnyArgs(receiver);
        _probedClient
            .CreateProcessor("", new ServiceBusProcessorOptions())
            .ReturnsForAnyArgs(_ => Substitute.For<ServiceBusProcessor>());
        var pool = Substitute.For<IAzureServiceBusClientPool>();
        pool.GetClient().Returns(_probedClient);

        var client = _CreateClient(clientPool: pool, lane: MessageLane.Queue);
        await client.ConnectAsync(AbortToken);
        // A queue client creates its processors, and so its probe target, when it subscribes.
        await client.SubscribeAsync(["test-queue"], AbortToken);

        return (client, receiver);
    }

    // The Azure processor's own stop waits for every handler it dispatched, so a processor that closes only once
    // handlerReturned completes stands in for one with a handler still running. Its DisposeAsync closes through CloseAsync.
    private async Task<QueueHarness> _CreateQueueClientWithProcessorAsync(TaskCompletionSource? handlerReturned = null)
    {
        var completion = handlerReturned?.Task ?? Task.CompletedTask;
        var processor = Substitute.For<ServiceBusProcessor>();
        processor.CloseAsync(AbortToken).ReturnsForAnyArgs(_ => completion);
        processor.StopProcessingAsync(AbortToken).ReturnsForAnyArgs(_ => completion);
        var serviceBusClient = Substitute.For<ServiceBusClient>();
        serviceBusClient.CreateProcessor("", new ServiceBusProcessorOptions()).ReturnsForAnyArgs(processor);
        var pool = Substitute.For<IAzureServiceBusClientPool>();
        pool.GetClient().Returns(serviceBusClient);

        var client = _CreateClient(clientPool: pool, lane: MessageLane.Queue);
        await client.SubscribeAsync(["test-queue"], AbortToken);

        return new QueueHarness(client, processor, handlerReturned);
    }

    private static Task _InvokeProcessMessageAsync(
        AzureServiceBusConsumerClient client,
        ServiceBusReceivedMessage message,
        ServiceBusReceiver receiver,
        CancellationToken? cancellationToken = null
    ) =>
        (Task)
            _ProcessMessageMethod.Invoke(
                client,
                [new ProcessMessageEventArgs(message, receiver, cancellationToken ?? AbortToken)]
            )!;

    private static Task _InvokeProcessSessionMessageAsync(
        AzureServiceBusConsumerClient client,
        ServiceBusReceivedMessage message,
        ServiceBusSessionReceiver receiver,
        CancellationToken? cancellationToken = null
    ) =>
        (Task)
            _ProcessSessionMessageMethod.Invoke(
                client,
                [new ProcessSessionMessageEventArgs(message, receiver, cancellationToken ?? AbortToken)]
            )!;

    private static Task _RaiseProcessorErrorAsync(
        AzureServiceBusConsumerClient client,
        Exception exception,
        ServiceBusErrorSource errorSource,
        CancellationToken? cancellationToken = null
    ) =>
        (Task)
            _ProcessErrorMethod.Invoke(
                client,
                [
                    new ProcessErrorEventArgs(
                        exception,
                        errorSource,
                        "mynamespace.servicebus.windows.net",
                        "test-topic/subscriptions/test-sub",
                        cancellationToken ?? AbortToken
                    ),
                ]
            )!;

    private static Task _DeliverAsync(AzureServiceBusConsumerClient client) =>
        _InvokeProcessMessageAsync(
            client,
            _ReceivedMessage(messageId: Guid.NewGuid().ToString("N")),
            Substitute.For<ServiceBusReceiver>()
        );

    private sealed class QueueHarness(
        AzureServiceBusConsumerClient client,
        ServiceBusProcessor processor,
        TaskCompletionSource? releaseOnDispose
    ) : IAsyncDisposable
    {
        private CancellationTokenSource? _cts;
        private Task? _listenTask;

        public AzureServiceBusConsumerClient Client => client;

        public ServiceBusProcessor Processor => processor;

        public async Task StartListeningAsync(CancellationToken? cancellationToken = null)
        {
            var token = cancellationToken ?? AbortToken;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            _listenTask = client.ListeningAsync(TimeSpan.FromSeconds(5), _cts.Token).AsTask();
            await client.WaitUntilReadyAsync(token);
        }

        public async ValueTask DisposeAsync()
        {
            releaseOnDispose?.TrySetResult();
            if (_cts is not null)
            {
                await _cts.CancelAsync();
                if (_listenTask is not null)
                {
                    await _listenTask;
                }

                _cts.Dispose();
            }

            await client.DisposeAsync();
        }
    }
}
