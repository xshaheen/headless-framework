// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Transport;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Tests.Guarantees;
using Tests.Simulation;

namespace Tests.Consume;

/// <summary>
/// How a delivery is taken in on the real consume pipeline, against the simulated broker and store: the broker hears
/// a commit only once the inbox row is durable, a store that cannot take the row sends the delivery back, and a
/// delivery the inbox has already admitted runs nothing again.
/// </summary>
public sealed class InboxAdmissionTests : TestBase
{
    private const string _OrderId = "order-1";

    [Fact]
    [Guarantee("MSG-SETTLE-01")]
    public async Task should_commit_a_delivery_only_after_its_inbox_admission_is_stored()
    {
        // given: the admission write reaches the store only once the clock moves five seconds on
        var probe = new PipelineProbe();
        await using var host = await PipelineHosts.StartAsync(probe, AbortToken);
        var admissionDelay = TimeSpan.FromSeconds(5);
        host.Faults.DelayStoreCommit(StorageOperation.AdmitReceivedMessage, admissionDelay);
        var mark = host.Clock.WaitMark;

        // when: the delivery arrives and its admission waits on the store; the clock has not moved, so the admission's
        // wait is the one due exactly its delay ahead
        await host.EnqueueAsync(_OrderId, AbortToken);
        await host.WhenWaitArmedAsync(mark, due => due == admissionDelay, AbortToken);

        // then: nothing is committed while the admission is not durable
        host.Broker.Events.Should().Contain(e => e.Kind == BrokerEventKind.Delivered);
        host.Broker.Events.Should().NotContain(e => e.Kind == BrokerEventKind.Committed);
        probe.Attempts(_OrderId).Should().Be(0);

        // and: the commit follows the stored admission, and the handler runs
        host.Advance(admissionDelay);
        await host.WithinBoundAsync(probe.WhenCompletedAsync(_OrderId, 1), AbortToken);
        host.Broker.Events.Should().ContainSingle(e => e.Kind == BrokerEventKind.Committed);
        (await host.ReceivedRowsAsync(AbortToken)).Should().ContainSingle();

        // and: a consumer of single messages never takes the group path
        host.Storage.CallsFinished(StorageOperation.AdmitReceivedMessage).Should().Be(1);
        host.Storage.CallsFinished(StorageOperation.AdmitReceivedMessages).Should().Be(0);
    }

    [Fact]
    [Guarantee("MSG-SETTLE-02")]
    public async Task should_send_a_delivery_back_for_redelivery_when_its_admission_cannot_be_stored()
    {
        // given: the admission write fails on the first delivery and on each of its in-process retries
        var probe = new PipelineProbe();
        await using var host = await PipelineHosts.StartAsync(probe, AbortToken, PipelineHosts.QuietRetryPickup);
        const int failedAdmissions = 4;
        for (var call = 1; call <= failedAdmissions; call++)
        {
            host.Faults.FailStore(StorageOperation.AdmitReceivedMessage, onCall: call);
        }

        // when: the first delivery arrives, then its admission retries and redelivery run on the clock
        await host.EnqueueAsync(_OrderId, AbortToken);
        await host.WithinBoundAsync(
            host.Broker.WaitForEventAsync(e => e.Kind == BrokerEventKind.Delivered, AbortToken),
            AbortToken
        );
        await host.StepShortWaitsUntilAsync(probe.WhenCompletedAsync(_OrderId, 1), AbortToken);

        // then: the first delivery was rejected without a commit, and only its redelivery was admitted and committed
        host.Storage.AppliedFaults.Should().HaveCount(failedAdmissions);
        var settlements = host
            .Broker.Events.Where(e => e.Kind is BrokerEventKind.Committed or BrokerEventKind.Rejected)
            .ToList();
        settlements.Should().HaveCount(2);
        settlements[0].Should().Match<BrokerEvent>(e => e.Kind == BrokerEventKind.Rejected && e.DeliveryCount == 1);
        settlements[1].Should().Match<BrokerEvent>(e => e.Kind == BrokerEventKind.Committed && e.DeliveryCount == 2);
        probe.Attempts(_OrderId).Should().Be(1, "a delivery the store never admitted ran no attempt");
        (await host.ReceivedRowsAsync(AbortToken)).Should().ContainSingle();
    }

    [Fact]
    [Guarantee("MSG-INBOX-04")]
    public async Task should_run_the_handler_once_and_commit_the_duplicate_when_an_admitted_message_is_delivered_again()
    {
        // given: two direct sends under one message ID reach the broker as two deliveries
        var probe = new PipelineProbe();
        await using var host = await PipelineHosts.StartAsync(probe, AbortToken);
        var options = new QueueOptions { MessageId = "duplicate-1", DeliveryMode = DeliveryMode.Direct };

        // when
        await host.EnqueueAsync(_OrderId, options, AbortToken);
        await host.WithinBoundAsync(probe.WhenCompletedAsync(_OrderId, 1), AbortToken);
        await host.EnqueueAsync(_OrderId, options, AbortToken);
        await host.WithinBoundAsync(
            host.Broker.WaitForEventsAsync(e => e.Kind == BrokerEventKind.Committed, 2, AbortToken),
            AbortToken
        );

        // then: the inbox admits one; the duplicate is committed without a handler run, a poison row, or a dead letter
        probe.Attempts(_OrderId).Should().Be(1);
        host.Storage.CallsFinished(StorageOperation.StoreReceivedExceptionMessage).Should().Be(0);
        host.Broker.Events.Should().NotContain(e => e.Kind == BrokerEventKind.DeadLettered);
        probe.Exhausted.Should().BeEmpty();
        (await host.ReceivedRowsAsync(AbortToken)).Should().ContainSingle();
    }

    [Fact]
    public async Task should_commit_a_runtime_subscription_delivery_before_dispatching_it_to_the_handler()
    {
        // given: a competing runtime subscription where the broker rejects the first commit attempt
        var probe = new PipelineProbe();
        var committedBeforeFirstAttempt = false;
        await using var host = await PipelineHosts.StartAsync(probe, AbortToken);
        await using var subscription = await host.GetRequiredService<IRuntimeSubscriber>()
            .SubscribeAsync<PipelineOrder>(
                PipelineOrder.Topic,
                async (context, _, cancellationToken) =>
                {
                    if (probe.Attempts(context.Message.Id) == 0)
                    {
                        committedBeforeFirstAttempt = host.Broker.Events.Any(e => e.Kind == BrokerEventKind.Committed);
                    }

                    await probe.HandleAsync(context.Message.Id, host.Clock.GetUtcNow(), cancellationToken);

                    return Result.Success;
                },
                new RuntimeSubscriptionOptions
                {
                    Identity = "tests.pipeline.runtime-settle",
                    HandlerId = "tests.pipeline.runtime-settle",
                },
                AbortToken
            );
        host.Faults.FailSettlements(1);

        // when: the first delivery's commit fails and the broker redelivers it
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope
                .ServiceProvider.GetRequiredService<IBus>()
                .PublishAsync(
                    PipelineOrder.Topic,
                    new PipelineOrder(_OrderId),
                    new PublishOptions { MessageId = "runtime-commit-1", DeliveryMode = DeliveryMode.Direct },
                    AbortToken
                );
        }

        await host.WithinBoundAsync(
            host.Broker.WaitForEventAsync(e => e.Kind == BrokerEventKind.Rejected, AbortToken),
            AbortToken
        );
        await host.Broker.WhenQuiescentAsync(AbortToken);

        // then: the failed-commit delivery must not have dispatched the handler before settlement
        probe.Attempts(_OrderId).Should().Be(0, "dispatch must happen only after the broker commit succeeds");

        // and: after redelivery commits and retry pickup runs past initial dispatch grace, the message runs once
        host.Advance(TimeSpan.FromSeconds(5));
        await host.WithinBoundAsync(
            host.Broker.WaitForEventAsync(e => e.Kind == BrokerEventKind.Committed, AbortToken),
            AbortToken
        );
        await host.Broker.WhenQuiescentAsync(AbortToken);
        await host.RunRetryPickupAsync(TimeSpan.FromMinutes(1), AbortToken);
        await host.WithinBoundAsync(probe.WhenCompletedAsync(_OrderId, 1), AbortToken);
        await host.WaitForEveryRowAsync(static row => row.StatusName is StatusName.Succeeded, AbortToken);

        committedBeforeFirstAttempt.Should().BeTrue();
        probe.Attempts(_OrderId).Should().Be(1);
        (await host.ReceivedRowsAsync(AbortToken)).Should().ContainSingle();
    }

    [Fact]
    public async Task should_retry_and_deduplicate_a_case_variant_wire_message_name_under_the_consumers_canonical_name()
    {
        // given: a consumer registered under lowercase PipelineOrder.Name whose first attempt fails transiently
        var probe = new PipelineProbe
        {
            Behavior = static (_, attempt, _) =>
                attempt == 1 ? throw new TimeoutException("dependency down") : ValueTask.CompletedTask,
        };
        var retryDelay = TimeSpan.FromMinutes(1);
        var wireCasing = new WireNameCasing { Uppercase = true };

        await using var host = await PipelineHosts.StartAsync(probe, AbortToken, setup =>
        {
            setup.DefaultFailurePolicy(policy => policy.Delayed(1, retryDelay, retryDelay));
            setup.RegisterExtension(new WireNameCasingExtension(wireCasing));
        });
        var options = new QueueOptions { MessageId = "case-variant-1", DeliveryMode = DeliveryMode.Direct };

        // when: the message arrives with an uppercase wire message name and fails transiently
        await host.EnqueueAsync(_OrderId, options, AbortToken);
        await host.WithinBoundAsync(probe.WhenAttemptsAsync(_OrderId, 1), AbortToken);
        await host.WaitForEveryRowAsync(
            static row => row.StatusName is StatusName.Failed && row.NextRetryAt is not null && row.LockedUntil is null,
            AbortToken
        );

        // then: retry pickup resolves the inbox row under the consumer's canonical name and completes it
        await host.RunRetryPickupAsync(retryDelay + PipelineHosts.PollInterval, AbortToken);
        probe.Completions(_OrderId).Should().Be(1);
        await host.WaitForEveryRowAsync(static row => row.StatusName is StatusName.Succeeded, AbortToken);
        probe.Attempts(_OrderId).Should().Be(2);

        // and: a redelivery carrying the canonical lowercase name deduplicates against the same inbox row
        wireCasing.Uppercase = false;
        await host.EnqueueAsync(_OrderId, options, AbortToken);
        await host.WithinBoundAsync(
            host.Broker.WaitForEventsAsync(e => e.Kind == BrokerEventKind.Committed, 2, AbortToken),
            AbortToken
        );
        await host.Broker.WhenQuiescentAsync(AbortToken);

        probe.Attempts(_OrderId).Should().Be(2);
        (await host.ReceivedRowsAsync(AbortToken)).Should().ContainSingle();
    }

    [Fact]
    public async Task should_recognize_an_admitted_redelivery_when_a_case_variant_copy_fails_on_arrival()
    {
        // given: a message already handled under canonical casing
        var probe = new PipelineProbe();
        var wireCasing = new WireNameCasing { Uppercase = false };
        var arrivalFault = new ArrivalFaultSwitch();

        await using var host = await PipelineHosts.StartAsync(
            probe,
            AbortToken,
            setup =>
            {
                PipelineHosts.QuietRetryPickup(setup);
                setup.RegisterExtension(new WireNameCasingExtension(wireCasing));
            },
            configureServices: services =>
            {
                services.AddSingleton(arrivalFault);
                new MessagingBuilder(services).AddReceiveMiddleware<SwitchableArrivalFaultMiddleware>();
            }
        );
        var options = new QueueOptions { MessageId = "case-variant-arrival-1", DeliveryMode = DeliveryMode.Direct };

        await host.EnqueueAsync(_OrderId, options, AbortToken);
        await host.WithinBoundAsync(probe.WhenCompletedAsync(_OrderId, 1), AbortToken);
        await host.WaitForEveryRowAsync(static row => row.StatusName is StatusName.Succeeded, AbortToken);

        // when: a redelivery with uppercase wire name fails on arrival
        wireCasing.Uppercase = true;
        arrivalFault.Active = true;
        await host.EnqueueAsync(_OrderId, options, AbortToken);
        await host.WithinBoundAsync(
            host.Broker.WaitForEventsAsync(
                static e => e.Kind is BrokerEventKind.Committed or BrokerEventKind.DeadLettered,
                2,
                AbortToken
            ),
            AbortToken
        );
        await host.Broker.WhenQuiescentAsync(AbortToken);

        // then: the duplicate is committed rather than stored as poison and dead-lettered
        var finalSettlements = host
            .Broker.Events.Select(static e => e.Kind)
            .Where(static kind => kind is BrokerEventKind.Committed or BrokerEventKind.DeadLettered)
            .ToList();
        finalSettlements.Should().Equal(BrokerEventKind.Committed, BrokerEventKind.Committed);
        host.Storage.CallsFinished(StorageOperation.StoreReceivedExceptionMessage).Should().Be(0);
        probe.Exhausted.Should().BeEmpty();
        (await host.ReceivedRowsAsync(AbortToken))
            .Should()
            .ContainSingle()
            .Which.StatusName.Should()
            .Be(StatusName.Succeeded);
    }

    private sealed class WireNameCasingExtension(WireNameCasing casing) : IMessagesOptionsExtension
    {
        public void AddServices(IServiceCollection services)
        {
            services.AddSingleton<IConsumerClientFactory>(sp => new WireNameCasingClientFactory(
                sp.GetRequiredService<SimulatedBroker>(),
                casing
            ));
        }
    }

    private sealed class WireNameCasing
    {
        public volatile bool Uppercase;
    }

    private sealed class ArrivalFaultSwitch
    {
        public volatile bool Active;
    }

    private sealed class SwitchableArrivalFaultMiddleware(ArrivalFaultSwitch fault) : IReceiveMiddleware
    {
        public ValueTask InvokeAsync(ReceiveContext context, ReceiveNext next, CancellationToken cancellationToken)
        {
            if (fault.Active)
            {
                throw new InvalidOperationException("Arrival verification failed.");
            }

            return next(cancellationToken);
        }
    }

    private sealed class WireNameCasingClientFactory(SimulatedBroker broker, WireNameCasing casing)
        : IConsumerClientFactory
    {
        public Task<IConsumerClient> CreateAsync(
            ConsumerClientRequest request,
            CancellationToken cancellationToken = default
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IConsumerClient>(
                new WireNameCasingClient(broker.CreateConsumerClient(request), casing)
            );
        }
    }

    private sealed class WireNameCasingClient(IConsumerClient inner, WireNameCasing casing) : IConsumerClient
    {
        public BrokerAddress BrokerAddress => inner.BrokerAddress;

        public Func<TransportMessage, object?, Task>? OnMessageCallback => inner.OnMessageCallback;

        public Action<LogMessageEventArgs>? OnLogCallback => inner.OnLogCallback;

        public void AttachCallbacks(
            Func<TransportMessage, object?, Task>? onMessage,
            Action<LogMessageEventArgs>? onLog
        )
        {
            inner.AttachCallbacks(
                onMessage is null
                    ? null
                    : (message, sender) =>
                    {
                        if (!casing.Uppercase || string.IsNullOrEmpty(message.Name))
                        {
                            return onMessage(message, sender);
                        }

                        var rewritten = new Dictionary<string, string?>(message.Headers, StringComparer.Ordinal)
                        {
                            [Headers.MessageName] = message.Name.ToUpperInvariant(),
                        };
                        return onMessage(new TransportMessage(rewritten, message.Body), sender);
                    },
                onLog
            );
        }

        public void AttachReestablishedCallback(Func<CancellationToken, Task>? onReestablished) =>
            inner.AttachReestablishedCallback(onReestablished);

        public ValueTask<ICollection<string>> FetchMessageNamesAsync(
            IEnumerable<string> messageNames,
            CancellationToken cancellationToken = default
        ) => inner.FetchMessageNamesAsync(messageNames, cancellationToken);

        public ValueTask SubscribeAsync(
            IEnumerable<string> messageNames,
            CancellationToken cancellationToken = default
        ) => inner.SubscribeAsync(messageNames, cancellationToken);

        public ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
            inner.ListeningAsync(timeout, cancellationToken);

        public ValueTask WaitUntilReadyAsync(CancellationToken cancellationToken = default) =>
            inner.WaitUntilReadyAsync(cancellationToken);

        public ValueTask CommitAsync(object? sender, CancellationToken cancellationToken = default) =>
            inner.CommitAsync(sender, cancellationToken);

        public ValueTask RejectAsync(object? sender, CancellationToken cancellationToken = default) =>
            inner.RejectAsync(sender, cancellationToken);

        public ValueTask RejectAsync(object? sender, TimeSpan redeliveryDelay, CancellationToken cancellationToken) =>
            inner.RejectAsync(sender, redeliveryDelay, cancellationToken);

        public ValueTask DeadLetterAsync(
            object? sender,
            string reason,
            string? description,
            CancellationToken cancellationToken = default
        ) => inner.DeadLetterAsync(sender, reason, description, cancellationToken);

        public ValueTask PauseAsync(CancellationToken cancellationToken = default) =>
            inner.PauseAsync(cancellationToken);

        public ValueTask ResumeAsync(CancellationToken cancellationToken = default) =>
            inner.ResumeAsync(cancellationToken);

        public ValueTask ShutdownAsync(TimeSpan timeout, CancellationToken cancellationToken = default) =>
            inner.ShutdownAsync(timeout, cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
