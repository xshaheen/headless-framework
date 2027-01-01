// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Headless.Messaging;
using Headless.Messaging.AzureServiceBus;
using Headless.Messaging.Persistence;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Tests.Helpers;

namespace Tests;

/// <summary>
/// A non-.NET producer publishes JSON with the Azure client, without the Headless envelope headers, to the queue Headless
/// derives from the message name; a consumer whose contract declares <c>RawPayload()</c> receives it. Each profile
/// supplies its namespace and an empty queue with a five-second lock.
/// </summary>
public abstract class AzureServiceBusRawPayloadTestsBase : TestBase
{
    // The queues lock a message for five seconds and the host renews no lock. A first delivery held past the lock
    // before the core sees it is stored in the inbox, then its completion fails, so Azure redelivers a message the inbox
    // already holds. A hold in the handler forces nothing: the core completes the message once its inbox stores it.
    private static readonly TimeSpan _PastTheLock = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan _Deadline = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task should_run_the_handler_once_when_azure_redelivers_a_headerless_message_it_already_handled()
    {
        // given
        var queueName = await CreateQueueAsync(AbortToken);
        await using var host = await _StartHostAsync(queueName);
        var consumer = host.GetRequiredService<RawRunConsumer>();
        var deliveries = host.GetRequiredService<NativeDeliveries>();
        deliveries.HoldFirstDeliveryFor = _PastTheLock;

        // when
        await _SendAsync(queueName, """{"runId":"r-1","score":7}""");

        // then
        await deliveries.SecondDelivery.Task.WaitAsync(_Deadline, AbortToken);
        // The first delivery's completion failed after its inbox row was stored, so the retry processor runs the handler.
        await consumer.FirstCall.Task.WaitAsync(_Deadline, AbortToken);
        await _WaitUntilQueueIsEmptyAsync(queueName);

        var delivered = deliveries.All.ToArray();
        delivered.Select(d => d.SequenceNumber).Distinct().Should().ContainSingle("both deliveries are one message");

        var (nativeMessageId, sequenceNumber, enqueuedTime) = delivered[0];
        var expectedId = string.IsNullOrWhiteSpace(nativeMessageId)
            ? string.Create(CultureInfo.InvariantCulture, $"asb:{queueName}:{sequenceNumber}:{enqueuedTime.UtcTicks}")
            : nativeMessageId;

        consumer.Calls.Should().ContainSingle("the inbox recognizes the redelivery by its derived message id");
        var call = consumer.Calls.Single();
        call.MessageId.Should().Be(expectedId);
        call.Message.Should().Be(new RawRun("r-1", 7));
    }

    [Fact]
    public async Task should_dead_letter_a_headerless_message_whose_json_body_is_malformed_without_redelivery()
    {
        // given
        var queueName = await CreateQueueAsync(AbortToken);
        await using var host = await _StartHostAsync(queueName);
        var consumer = host.GetRequiredService<RawRunConsumer>();
        var deliveries = host.GetRequiredService<NativeDeliveries>();

        // when
        await _SendAsync(queueName, "{not json");

        // then
        var deadLettered = await _ReceiveDeadLetterAsync(queueName);
        deadLettered.DeadLetterReason.Should().Be("DeserializationFailed");
        (await host.GetRequiredService<IDataStorage>().GetMonitoringApi().GetReceivedFailedCountAsync(AbortToken))
            .Should()
            .Be(1, "the message is kept as poison");
        consumer.Calls.Should().BeEmpty();
        deliveries.All.Should().ContainSingle("a poisoned message is not redelivered");
    }

    /// <summary>The connection string the producer, the host, and the queue checks use.</summary>
    protected abstract string ConnectionString { get; }

    /// <summary>
    /// Returns an empty queue no other test uses, with a five-second lock and a max delivery count of 10. Its name is the
    /// message name the consumer subscribes to.
    /// </summary>
    protected abstract Task<string> CreateQueueAsync(CancellationToken cancellationToken);

    /// <summary>The client that reads a queue's runtime properties.</summary>
    protected abstract ServiceBusAdministrationClient CreateAdministrationClient();

    /// <summary>Points the host at the profile's entities, beyond the connection string.</summary>
    protected virtual void ConfigureTransport(AzureServiceBusMessagingOptions options) { }

    private async Task<ServiceProvider> _StartHostAsync(string queueName)
    {
        var connectionString = ConnectionString;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<RawRunConsumer>();
        services.AddSingleton<NativeDeliveries>();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseAzureServiceBus(options =>
            {
                options.ConnectionString = connectionString;
                options.MaxAutoLockRenewalDuration = TimeSpan.Zero;
                ConfigureTransport(options);

                // Runs once per broker delivery, so it records redeliveries the handler never sees.
                options.CustomHeadersBuilder = static (message, provider) =>
                {
                    provider.GetRequiredService<NativeDeliveries>().Add(message);
                    return [];
                };
            });
            setup.UseInMemoryStorage();

            // In-memory storage deduplicates within the process, which is all one host in a test needs.
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;

            // A delivery whose completion fails after its inbox row is stored is dispatched by the retry processor once
            // the dispatch grace passes, not inline, so both are short enough to fall inside the test's deadline.
            setup.Options.RetryPolicy.InitialDispatchGrace = TimeSpan.FromSeconds(3);
            setup.Options.RetryProcessor.BaseInterval = TimeSpan.FromMilliseconds(500);
            setup.Options.RetryProcessor.AdaptivePolling = false;
        });
        services.ConfigureMessaging(messaging =>
        {
            messaging
                .Message(SignalTopic.FromRuntimeName<RawRun>(queueName), MessageLanes.Queue)
                .OnQueue(queue => queue.RawPayload());
            messaging.AddModule<RawRunModule>();
        });

        var provider = services.BuildServiceProvider();

        try
        {
            await provider.ApplyMessagingSchemaAsync(AbortToken);
            await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
            return provider;
        }
        catch
        {
            await provider.DisposeAsync();
            throw;
        }
    }

    private async Task _SendAsync(string queueName, string json)
    {
        await using var client = new ServiceBusClient(ConnectionString);
        await using var sender = client.CreateSender(queueName);
        await sender.SendMessageAsync(
            new ServiceBusMessage(BinaryData.FromString(json)) { ContentType = "application/json" },
            AbortToken
        );
    }

    private async Task<ServiceBusReceivedMessage> _ReceiveDeadLetterAsync(string queueName)
    {
        await using var client = new ServiceBusClient(ConnectionString);
        await using var receiver = client.CreateReceiver(
            queueName,
            new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter }
        );

        var message = await receiver.ReceiveMessageAsync(_Deadline, AbortToken);
        message.Should().NotBeNull("the malformed message is dead-lettered");
        await receiver.CompleteMessageAsync(message!, AbortToken);
        return message!;
    }

    private async Task _WaitUntilQueueIsEmptyAsync(string queueName)
    {
        var administration = CreateAdministrationClient();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        deadline.CancelAfter(_Deadline);

        while (true)
        {
            QueueRuntimeProperties properties = await administration.GetQueueRuntimePropertiesAsync(
                queueName,
                deadline.Token
            );

            if (properties.TotalMessageCount == 0)
            {
                return;
            }

            // real-wait: the broker's queue counts change on its own clock and the administration API has no signal to await
            await Task.Delay(TimeSpan.FromMilliseconds(500), deadline.Token);
        }
    }

    public sealed record RawRun(
        [property: JsonPropertyName("runId")] string RunId,
        [property: JsonPropertyName("score")] int Score
    );

    public sealed class RawRunConsumer : IConsume<RawRun>
    {
        public ConcurrentQueue<(string MessageId, RawRun Message)> Calls { get; } = new();

        public TaskCompletionSource FirstCall { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<Result> ConsumeAsync(ConsumeContext<RawRun> context, CancellationToken cancellationToken)
        {
            Calls.Enqueue((context.MessageId, context.Message));
            FirstCall.TrySetResult();
            return ValueTask.FromResult(Result.Success);
        }
    }

    public sealed class NativeDeliveries
    {
        public ConcurrentQueue<(string? MessageId, long SequenceNumber, DateTimeOffset EnqueuedTime)> All { get; } =
            new();

        public TaskCompletionSource SecondDelivery { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TimeSpan HoldFirstDeliveryFor { get; set; }

        public void Add(ServiceBusReceivedMessage message)
        {
            All.Enqueue((message.MessageId, message.SequenceNumber, message.EnqueuedTime));

            if (All.Count == 1 && HoldFirstDeliveryFor > TimeSpan.Zero)
            {
                // The header builder is synchronous and runs before the core takes the delivery, so blocking here holds
                // the lock without the core seeing the message.
                // real-wait: the lock clock is the broker's, so no fake clock can expire it
                Thread.Sleep(HoldFirstDeliveryFor);
            }

            if (All.Count >= 2)
            {
                SecondDelivery.TrySetResult();
            }
        }
    }

    public sealed class RawRunModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog) =>
            catalog.AddQueueConsumer<RawRunConsumer, RawRun>(
                "tests.asb.raw-run",
                TestConsumerDispatch.FromServices<RawRunConsumer, RawRun>()
            );
    }
}
