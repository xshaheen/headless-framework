// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Retry;
using Headless.Messaging.Testing;
using Headless.Messaging.Testing.Internal;
using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class StorageSettlementTests : TestBase
{
    private static Task<MessagingTestHarness> _CreateHarnessAsync(
        Action<IServiceCollection, MessagingSetupBuilder> configure
    )
    {
        return MessagingTestHarness.CreateAsync(services =>
        {
            services.AddHeadlessMessaging(setup =>
            {
                setup.UseInMemory();
                setup.UseInMemoryStorage();
                setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
                configure(services, setup);
            });
        });
    }

    // ─── Outbox settlement waits ─────────────────────────────────────────────

    [Fact]
    public async Task wait_for_outbox_status_succeeded_resolves_after_storage_persists_succeeded()
    {
        // given
        await using var harness = await _CreateHarnessAsync(
            (services, _) =>
            {
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
                    messaging.AddModule<OrderCreatedModule>();
                });
            }
        );

        // when
        await harness.Publisher.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("ORD-OUT-1", 42m),
            cancellationToken: AbortToken
        );
        var transition = await harness.WaitForOutboxStatusAsync<OrderCreatedEvent>(
            StatusName.Succeeded,
            cancellationToken: AbortToken
        );

        // then
        transition.Direction.Should().Be(MessageType.Publish);
        transition.Status.Should().Be(StatusName.Succeeded);
        transition.IsTerminal.Should().BeTrue();
        transition.Lane.Should().Be(MessageLane.Bus);
        transition.StorageId.Should().NotBeEmpty();
        transition.MessageId.Should().NotBeNullOrEmpty();
        transition.MessageName.Should().Be("order-created");
        transition.MessageType.Should().Be<OrderCreatedEvent>();
        transition.Message.Should().BeOfType<OrderCreatedEvent>().Which.OrderId.Should().Be("ORD-OUT-1");
        transition.ExceptionInfo.Should().BeNull();
        harness.OutboxTransitions.Should().Contain(transition);

        // The persisted row must already reflect Succeeded when WaitForOutboxStatusAsync returns.
        var monitoring = harness.ServiceProvider.GetRequiredService<IDataStorage>().GetMonitoringApi();
        var row = await monitoring.GetPublishedMessageAsync(transition.StorageId, AbortToken);
        row.Should().NotBeNull();
        row.StatusName.Should().Be(StatusName.Succeeded);
    }

    [Fact]
    public async Task wait_for_outbox_status_supports_predicate_and_lane_filters()
    {
        // given
        await using var harness = await _CreateHarnessAsync(
            (services, _) =>
            {
                services.AddSingleton<LaneRecorder>();
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Both);
                    messaging.AddModule<LaneModule>();
                });
            }
        );

        // when
        await harness.Publisher.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("ORD-BUS", 10m),
            cancellationToken: AbortToken
        );
        await harness.Queue.EnqueueAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("ORD-QUEUE", 20m),
            cancellationToken: AbortToken
        );

        var byPredicate = await harness.WaitForOutboxStatusAsync<OrderCreatedEvent>(
            StatusName.Succeeded,
            m => string.Equals(m.OrderId, "ORD-QUEUE", StringComparison.Ordinal),
            cancellationToken: AbortToken
        );
        var byLane = await harness.WaitForOutboxStatusAsync<OrderCreatedEvent>(
            StatusName.Succeeded,
            MessageLane.Queue,
            cancellationToken: AbortToken
        );

        // then
        byPredicate.Message.Should().BeOfType<OrderCreatedEvent>().Which.OrderId.Should().Be("ORD-QUEUE");
        byLane.Lane.Should().Be(MessageLane.Queue);
        byLane.Message.Should().BeOfType<OrderCreatedEvent>().Which.OrderId.Should().Be("ORD-QUEUE");
    }

    [Fact]
    public async Task wait_for_outbox_status_failed_resolves_when_publish_fails_terminally()
    {
        // given — a clock that makes the publish's delivery deadline already expired at dispatch
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        await using var harness = await _CreateHarnessAsync(
            (services, _) =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
                    messaging.AddModule<OrderCreatedModule>();
                });
            }
        );

        // when — enlist with a 5s deadline, then advance the clock past it before the unit commits and dispatches
        await harness.RunInUnitOfWorkAsync(
            async (_, unit) =>
            {
                await unit.Outbox.PublishAsync(
                    CommittedTopic.FromRuntimeName<OrderCreatedEvent>(OrderCreatedEvent.Topic.Name),
                    new OrderCreatedEvent("ORD-EXPIRED", 1m),
                    new OutboxOptions { DeliverWithin = TimeSpan.FromSeconds(5) },
                    AbortToken
                );
                clock.Advance(TimeSpan.FromSeconds(10));
            }
        );

        var transition = await harness.WaitForOutboxStatusAsync<OrderCreatedEvent>(
            StatusName.Failed,
            cancellationToken: AbortToken
        );

        // then
        transition.Direction.Should().Be(MessageType.Publish);
        transition.Status.Should().Be(StatusName.Failed);
        transition.IsTerminal.Should().BeTrue();
        transition.Message.Should().BeOfType<OrderCreatedEvent>().Which.OrderId.Should().Be("ORD-EXPIRED");
        transition.ExceptionInfo.Should().NotBeNullOrEmpty();

        var monitoring = harness.ServiceProvider.GetRequiredService<IDataStorage>().GetMonitoringApi();
        var row = await monitoring.GetPublishedMessageAsync(transition.StorageId, AbortToken);
        row.Should().NotBeNull();
        row.StatusName.Should().Be(StatusName.Failed);
    }

    // ─── Inbox settlement waits ──────────────────────────────────────────────

    [Fact]
    public async Task wait_for_inbox_committed_resolves_after_storage_persists_succeeded()
    {
        // given
        await using var harness = await _CreateHarnessAsync(
            (services, _) =>
            {
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
                    messaging.AddModule<OrderCreatedModule>();
                });
            }
        );

        // when
        await harness.Publisher.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("ORD-IN-1", 55m),
            cancellationToken: AbortToken
        );
        var transition = await harness.WaitForInboxCommittedAsync<OrderCreatedEvent>(cancellationToken: AbortToken);

        // then
        transition.Direction.Should().Be(MessageType.Subscribe);
        transition.Status.Should().Be(StatusName.Succeeded);
        transition.IsTerminal.Should().BeTrue();
        transition.Lane.Should().Be(MessageLane.Bus);
        transition.StorageId.Should().NotBeEmpty();
        transition.MessageId.Should().NotBeNullOrEmpty();
        transition.MessageType.Should().Be<OrderCreatedEvent>();
        transition.Message.Should().BeOfType<OrderCreatedEvent>().Which.OrderId.Should().Be("ORD-IN-1");
        harness.InboxTransitions.Should().Contain(transition);

        var monitoring = harness.ServiceProvider.GetRequiredService<IDataStorage>().GetMonitoringApi();
        var row = await monitoring.GetReceivedMessageAsync(transition.StorageId, AbortToken);
        row.Should().NotBeNull();
        row.StatusName.Should().Be(StatusName.Succeeded);
    }

    [Fact]
    public async Task wait_for_inbox_committed_supports_predicate_and_lane_filters()
    {
        // given
        await using var harness = await _CreateHarnessAsync(
            (services, _) =>
            {
                services.AddSingleton<LaneRecorder>();
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Both);
                    messaging.AddModule<LaneModule>();
                });
            }
        );

        // when
        await harness.Publisher.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("ORD-IN-BUS", 10m),
            cancellationToken: AbortToken
        );
        await harness.Queue.EnqueueAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("ORD-IN-QUEUE", 20m),
            cancellationToken: AbortToken
        );

        var byPredicate = await harness.WaitForInboxCommittedAsync<OrderCreatedEvent>(
            m => string.Equals(m.OrderId, "ORD-IN-QUEUE", StringComparison.Ordinal),
            cancellationToken: AbortToken
        );
        var byLane = await harness.WaitForInboxCommittedAsync<OrderCreatedEvent>(
            MessageLane.Queue,
            cancellationToken: AbortToken
        );

        // then
        byPredicate.Message.Should().BeOfType<OrderCreatedEvent>().Which.OrderId.Should().Be("ORD-IN-QUEUE");
        byLane.Lane.Should().Be(MessageLane.Queue);
        byLane.Message.Should().BeOfType<OrderCreatedEvent>().Which.OrderId.Should().Be("ORD-IN-QUEUE");
    }

    [Fact]
    public async Task wait_for_inbox_commit_distinguishes_consumers_of_the_same_publish()
    {
        const string orderId = "ORD-TWO-CONSUMERS";
        await using var harness = await _CreateHarnessAsync(
            (services, _) =>
            {
                services.AddSingleton<GatedOrderConsumer>();
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
                    messaging.AddModule<OrderCreatedModule>();
                    messaging.AddModule<GatedOrderModule>();
                });
            }
        );
        var slowConsumer = harness.GetRequiredService<GatedOrderConsumer>();
        var timeout = TimeSpan.FromSeconds(15);
        var slow = harness.WaitForInboxStatusAsync<OrderCreatedEvent>(
            StatusName.Succeeded,
            consumerIdentity: GatedOrderModule.Identity,
            predicate: order => string.Equals(order.OrderId, orderId, StringComparison.Ordinal),
            timeout: timeout,
            cancellationToken: AbortToken
        );

        await harness.Publisher.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent(orderId, 42m),
            cancellationToken: AbortToken
        );

        RecordedStorageTransition fast;
        try
        {
            await slowConsumer.Started.WaitAsync(timeout, AbortToken);
            fast = await harness.WaitForInboxCommittedAsync<OrderCreatedEvent>(
                consumerIdentity: OrderCreatedModule.Identity,
                timeout: timeout,
                cancellationToken: AbortToken
            );
            var unfiltered = await harness.WaitForInboxCommittedAsync<OrderCreatedEvent>(
                order => string.Equals(order.OrderId, orderId, StringComparison.Ordinal),
                cancellationToken: AbortToken
            );
            unfiltered.Should().BeSameAs(fast);
            slow.IsCompleted.Should().BeFalse();
        }
        finally
        {
            slowConsumer.Release();
        }

        var committed = await slow;
        committed.MessageId.Should().Be(fast.MessageId);
        committed.StorageId.Should().NotBe(fast.StorageId);
        fast.Headers[Headers.ConsumerIdentity].Should().Be(OrderCreatedModule.Identity);
        committed.Headers[Headers.ConsumerIdentity].Should().Be(GatedOrderModule.Identity);

        // The same filter also finds an already-recorded transition, even with the faster row first in history.
        var recorded = await harness.WaitForInboxCommittedAsync<OrderCreatedEvent>(
            consumerIdentity: GatedOrderModule.Identity,
            cancellationToken: AbortToken
        );
        recorded.Should().BeSameAs(committed);
    }

    [Fact]
    public async Task wait_for_inbox_committed_completes_for_all_fan_out_consumers_with_default_timeout()
    {
        const string orderId = "ORD-FAN-OUT";
        var allowBilling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var harness = await MessagingTestHarness.CreateAsync(
            services =>
            {
                services.AddHeadlessMessaging(setup =>
                {
                    setup.UseInMemory();
                    setup.UseInMemoryStorage();
                    setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
                });
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
                    messaging.AddModule<AuditOrderModule>();
                    messaging.AddModule<BillingOrderModule>();
                });

                // Gate the second fan-out consumer until the first consumer has already exited
                // WaitForPublishedRecordAsync and committed, deterministically reproducing sequential fan-out.
                var originalInvoker = services.Last(d => d.ServiceType == typeof(ISubscribeInvoker));
                services.Remove(originalInvoker);
                services.AddSingleton<ISubscribeInvoker>(sp =>
                {
                    var inner = (ISubscribeInvoker)
                        ActivatorUtilities.CreateInstance(sp, originalInvoker.ImplementationType!);
                    return new GatedSubscribeInvoker(inner, BillingOrderModule.Identity, allowBilling.Task);
                });
            },
            AbortToken
        );

        var auditTask = harness.WaitForInboxCommittedAsync<OrderCreatedEvent>(
            consumerIdentity: AuditOrderModule.Identity,
            cancellationToken: AbortToken
        );
        var billingTask = harness.WaitForInboxCommittedAsync<OrderCreatedEvent>(
            consumerIdentity: BillingOrderModule.Identity,
            cancellationToken: AbortToken
        );

        await harness.Publisher.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent(orderId, 42m),
            cancellationToken: AbortToken
        );

        RecordedStorageTransition audit;
        try
        {
            audit = await auditTask;
        }
        finally
        {
            allowBilling.TrySetResult();
        }

        var billing = await billingTask;

        audit.MessageId.Should().Be(billing.MessageId);
        audit.StorageId.Should().NotBe(billing.StorageId);
        audit.Headers[Headers.ConsumerIdentity].Should().Be(AuditOrderModule.Identity);
        billing.Headers[Headers.ConsumerIdentity].Should().Be(BillingOrderModule.Identity);
        audit.Message.Should().BeOfType<OrderCreatedEvent>().Which.OrderId.Should().Be(orderId);
        billing.Message.Should().BeOfType<OrderCreatedEvent>().Which.OrderId.Should().Be(orderId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_log_a_throwing_work_observer_and_still_publish_and_consume(bool enlisted)
    {
        var failure = new InvalidOperationException("Observer failed.");
        var observer = Substitute.For<IMessageWorkObserver>();
        observer
            .When(x => x.OnWorkTaken(Arg.Any<MessageType>(), Arg.Any<Guid>(), Arg.Any<IUnitOfWork?>()))
            .Do(_ => throw failure);
        var writerLogger = Substitute.For<ILogger<OutboxMessageWriter>>();
        var consumerLogger = Substitute.For<ILogger<ConsumerRegister>>();
        writerLogger.IsEnabled(LogLevel.Warning).Returns(true);
        consumerLogger.IsEnabled(LogLevel.Warning).Returns(true);
        await using var harness = await MessagingTestHarness.CreateAsync(
            services =>
            {
                services.AddHeadlessMessaging(setup =>
                {
                    setup.UseInMemory();
                    setup.UseInMemoryStorage();
                    setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
                });
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
                    messaging.AddModule<OrderCreatedModule>();
                });
                services.AddMessagingTestHarness();
                services.AddSingleton(observer);
                services.AddSingleton(writerLogger);
                services.AddSingleton(consumerLogger);
            },
            AbortToken
        );

        var message = new OrderCreatedEvent("ORD-OBSERVER-FAULT", 10m);
        if (enlisted)
        {
            await harness.RunInUnitOfWorkAsync(
                (_, unit) =>
                    unit.Outbox.PublishAsync(
                        CommittedTopic.FromRuntimeName<OrderCreatedEvent>(OrderCreatedEvent.Topic.Name),
                        message,
                        cancellationToken: AbortToken
                    )
            );
        }
        else
        {
            await harness.Publisher.PublishAsync(OrderCreatedEvent.Topic, message, cancellationToken: AbortToken);
        }

        var inbox = await harness.WaitForInboxCommittedAsync<OrderCreatedEvent>(cancellationToken: AbortToken);
        inbox.Message.Should().Be(message);
        writerLogger
            .ReceivedCalls()
            .Should()
            .Contain(call =>
                call.GetMethodInfo().Name == nameof(ILogger.Log) && ReferenceEquals(call.GetArguments()[3], failure)
            );
        consumerLogger
            .ReceivedCalls()
            .Should()
            .Contain(call =>
                call.GetMethodInfo().Name == nameof(ILogger.Log) && ReferenceEquals(call.GetArguments()[3], failure)
            );
    }

    [Fact]
    public async Task wait_for_inbox_status_failed_resolves_when_consumer_exhausts_retries()
    {
        // given
        await using var harness = await _CreateHarnessAsync(
            (services, setup) =>
            {
                setup.DefaultFailurePolicy(static _ => { });
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
                    messaging.AddModule<FailingModule>();
                });
            }
        );

        // when
        await harness.Publisher.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("ORD-FAIL", 99m),
            cancellationToken: AbortToken
        );
        var transition = await harness.WaitForInboxStatusAsync<OrderCreatedEvent>(
            StatusName.Failed,
            cancellationToken: AbortToken
        );

        // then
        transition.Direction.Should().Be(MessageType.Subscribe);
        transition.Status.Should().Be(StatusName.Failed);
        transition.IsTerminal.Should().BeTrue();
        transition.Message.Should().BeOfType<OrderCreatedEvent>().Which.OrderId.Should().Be("ORD-FAIL");
        transition.ExceptionInfo.Should().NotBeNullOrEmpty();

        var monitoring = harness.ServiceProvider.GetRequiredService<IDataStorage>().GetMonitoringApi();
        var row = await monitoring.GetReceivedMessageAsync(transition.StorageId, AbortToken);
        row.Should().NotBeNull();
        row.StatusName.Should().Be(StatusName.Failed);
    }

    // ─── Transactional inbox post-commit ordering ────────────────────────────

    [Fact]
    public async Task wait_for_inbox_committed_signals_strictly_after_transactional_commit_not_when_handler_returns()
    {
        // given — a gated transactional inbox runner where the handler returns before the DB transaction commits
        var handlerReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var committedRowVisible = false;

        var runner = new GatedInboxTransactionRunner(
            onHandlerReturned: () => handlerReturned.TrySetResult(),
            waitForCommitGate: () => allowCommit.Task,
            onCommitCompleted: () => Volatile.Write(ref committedRowVisible, true)
        );

        await using var harness = await MessagingTestHarness.CreateAsync(
            services =>
            {
                services.AddHeadlessMessaging(setup =>
                {
                    setup.UseInMemory();
                    setup.UseInMemoryStorage();
                    setup.Options.MinimumInboxGuarantee = InboxGuarantee.Transactional;
                    services.AddSingleton<IInboxTransactionRunner>(runner);
                    services.ConfigureMessaging(messaging =>
                    {
                        messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
                        messaging.AddModule<OrderCreatedModule>();
                    });
                });

                // Upgrade the InMemory storage capability declaration to Transactional so SubscribeExecutor routes
                // through our gated IInboxTransactionRunner while keeping the harness fully in-process.
                var storageCaps = services
                    .Where(d =>
                        d.ImplementationInstance is MessagingProviderCapabilities caps
                        && caps.Role == MessagingProviderRole.Storage
                    )
                    .ToArray();
                foreach (var descriptor in storageCaps)
                {
                    services.Remove(descriptor);
                }

                services.AddMessagingProviderCapabilities(
                    MessagingProviderCapabilities.Storage(
                        "InMemory",
                        [MessageLane.Bus, MessageLane.Queue],
                        supportsDelayedScheduling: true,
                        inboxGuarantee: InboxGuarantee.Transactional
                    )
                );
            },
            AbortToken
        );

        // when — start waiting for both Consumed and InboxCommitted before publishing
        var committedTask = harness.WaitForInboxCommittedAsync<OrderCreatedEvent>(cancellationToken: AbortToken);
        await harness.Publisher.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("ORD-TX-1", 75m),
            cancellationToken: AbortToken
        );

        // WaitForConsumedAsync resolves as soon as the handler returns — BEFORE the transaction commits
        var consumed = await harness.WaitForConsumedAsync<OrderCreatedEvent>(cancellationToken: AbortToken);
        await handlerReturned.Task.WaitAsync(MessagingTestHarness.DefaultTimeout, AbortToken);

        // then — the DB side effect is not committed yet, and WaitForInboxCommittedAsync has NOT signaled yet
        consumed.Message.Should().BeOfType<OrderCreatedEvent>().Which.OrderId.Should().Be("ORD-TX-1");
        Volatile.Read(ref committedRowVisible).Should().BeFalse();
        committedTask.IsCompleted.Should().BeFalse();

        // when — release the transaction commit gate
        allowCommit.SetResult();
        var committed = await committedTask;

        // then — WaitForInboxCommittedAsync signals strictly after commit, so the DB side effect is visible
        Volatile.Read(ref committedRowVisible).Should().BeTrue();
        committed.Direction.Should().Be(MessageType.Subscribe);
        committed.Status.Should().Be(StatusName.Succeeded);
        committed.IsTerminal.Should().BeTrue();
        committed.Message.Should().BeOfType<OrderCreatedEvent>().Which.OrderId.Should().Be("ORD-TX-1");
    }

    // ─── Timeouts & Reset ────────────────────────────────────────────────────

    [Fact]
    public async Task wait_for_storage_status_throws_timeout_exception_with_observed_transitions()
    {
        // given
        await using var harness = await _CreateHarnessAsync(
            (services, _) =>
            {
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
                    messaging.AddModule<OrderCreatedModule>();
                });
            }
        );

        await harness.Publisher.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("ORD-OK", 10m),
            cancellationToken: AbortToken
        );
        await harness.WaitForOutboxStatusAsync<OrderCreatedEvent>(StatusName.Succeeded, cancellationToken: AbortToken);

        // when — wait for Failed when only Succeeded was observed
        var act = () =>
            harness.WaitForOutboxStatusAsync<OrderCreatedEvent>(
                StatusName.Failed,
                timeout: TimeSpan.FromMilliseconds(20),
                cancellationToken: AbortToken
            );

        // then
        var ex = (await act.Should().ThrowAsync<MessageObservationTimeoutException>()).Which;
        ex.ExpectedType.Should().Be<OrderCreatedEvent>();
        ex.ObservationType.Should().Be(MessageObservationType.OutboxStatus);
        ex.ExpectedStatus.Should().Be(StatusName.Failed);
        ex.ObservedMessages.Should().BeEmpty();
        ex.ObservedTransitions.Should().ContainSingle(t => t.Status == StatusName.Succeeded);
        ex.Message.Should().Contain("OutboxStatus (Failed)");
        ex.Message.Should().Contain("status=Succeeded");
    }

    [Fact]
    public async Task wait_for_inbox_status_timeout_reports_no_transitions_and_filter_note()
    {
        // given
        await using var harness = await _CreateHarnessAsync(
            (services, _) =>
            {
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
                    messaging.AddModule<OrderCreatedModule>();
                });
            }
        );

        // when
        var act = () =>
            harness.WaitForInboxCommittedAsync<OrderCreatedEvent>(
                m => string.Equals(m.OrderId, "MISSING", StringComparison.Ordinal),
                timeout: TimeSpan.FromMilliseconds(20),
                cancellationToken: AbortToken
            );

        // then
        var ex = (await act.Should().ThrowAsync<MessageObservationTimeoutException>()).Which;
        ex.ObservationType.Should().Be(MessageObservationType.InboxStatus);
        ex.ExpectedStatus.Should().Be(StatusName.Succeeded);
        ex.HasPredicate.Should().BeTrue();
        ex.ObservedTransitions.Should().BeEmpty();
        ex.Message.Should().Contain("No InboxStatus transitions were recorded");
        ex.Message.Should().Contain("predicate or lane filter was active");
    }

    [Fact]
    public async Task reset_clears_storage_transitions_and_faults_pending_storage_waiters()
    {
        // given
        await using var harness = await _CreateHarnessAsync(
            (services, _) =>
            {
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
                    messaging.AddModule<OrderCreatedModule>();
                });
            }
        );

        await harness.Publisher.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("ORD-RST", 10m),
            cancellationToken: AbortToken
        );
        await harness.WaitForOutboxStatusAsync<OrderCreatedEvent>(StatusName.Succeeded, cancellationToken: AbortToken);
        await harness.WaitForInboxCommittedAsync<OrderCreatedEvent>(cancellationToken: AbortToken);

        harness.OutboxTransitions.Should().NotBeEmpty();
        harness.InboxTransitions.Should().NotBeEmpty();

        var pendingOutboxWait = harness.WaitForOutboxStatusAsync<OrderCreatedEvent>(
            StatusName.Failed,
            cancellationToken: AbortToken
        );

        // when
        await harness.ResetAsync(cancellationToken: AbortToken);

        // then
        harness.OutboxTransitions.Should().BeEmpty();
        harness.InboxTransitions.Should().BeEmpty();
        await FluentActions
            .Awaiting(() => pendingOutboxWait)
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*ResetAsync*");
    }

    // ─── Observer unit edge cases ────────────────────────────────────────────

    [Fact]
    public void recording_message_state_observer_handles_null_status_cleared_round_json_and_fallback()
    {
        // given
        var store = new MessageObservationStore();
        var serializer = new JsonUtf8Serializer(Options.Create(new MessagingOptions()));
        var logger = NullLogger<RecordingMessageStateObserver>.Instance;
        var observer = new RecordingMessageStateObserver(store, serializer, methodMatcherCache: null, logger);

        var messageId = Guid.NewGuid().ToString("N");
        var jsonElement = JsonSerializer.SerializeToElement(new OrderCreatedEvent("ORD-JSON", 12m));
        var jsonMessage = _CreateMediumMessage(
            jsonElement,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = messageId,
                [Headers.MessageName] = "order-created",
                [Headers.Type] = typeof(OrderCreatedEvent).AssemblyQualifiedName,
                [Headers.CorrelationId] = "corr-1",
            }
        );

        // 1. Null status (e.g. rate-limit deferral) is ignored
        observer.OnStateWritten(MessageType.Subscribe, jsonMessage, status: null, isTerminal: false);
        store.InboxTransitions.Should().BeEmpty();

        // 2. Stale reset generation is ignored
        var staleMessage = _CreateMediumMessage(
            jsonElement,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = "stale",
                [Headers.Type] = typeof(OrderCreatedEvent).AssemblyQualifiedName,
                [RecordingHeaders.ResetGeneration] = "999",
            }
        );
        observer.OnStateWritten(MessageType.Subscribe, staleMessage, StatusName.Succeeded, isTerminal: true);
        store.InboxTransitions.Should().BeEmpty();

        // 3. JsonElement payload is deserialized to OrderCreatedEvent
        observer.OnStateWritten(MessageType.Subscribe, jsonMessage, StatusName.Succeeded, isTerminal: true);
        var recorded = store.InboxTransitions.Should().ContainSingle().Subject;
        recorded.MessageType.Should().Be<OrderCreatedEvent>();
        recorded.Message.Should().BeOfType<OrderCreatedEvent>().Which.OrderId.Should().Be("ORD-JSON");
        recorded.CorrelationId.Should().Be("corr-1");

        // 4. Invalid JSON string falls back to MediumMessage without throwing
        var badJsonMessage = _CreateMediumMessage(
            "{not-valid-json",
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = "bad-json",
                [Headers.Type] = typeof(OrderCreatedEvent).AssemblyQualifiedName,
            }
        );
        observer.OnStateWritten(MessageType.Publish, badJsonMessage, StatusName.Failed, isTerminal: true);
        var fallback = store.OutboxTransitions.Should().ContainSingle().Subject;
        fallback.MessageType.Should().Be<MediumMessage>();
        fallback.Message.Should().BeSameAs(badJsonMessage);
    }

    [Fact]
    public void recording_message_state_observer_preserves_string_payload_and_uses_injected_serializer_options()
    {
        // given: a serializer with snake_case naming and case-sensitive matching
        var options = new MessagingOptions();
        options.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
        options.JsonSerializerOptions.PropertyNameCaseInsensitive = false;
        var serializer = new JsonUtf8Serializer(Options.Create(options));
        var store = new MessageObservationStore();
        var observer = new RecordingMessageStateObserver(
            store,
            serializer,
            methodMatcherCache: null,
            NullLogger<RecordingMessageStateObserver>.Instance
        );

        // when: observing a plain string-typed message
        var plainStringMessage = _CreateMediumMessage(
            "hello-plain-string",
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = "str-1",
                [Headers.Type] = typeof(string).AssemblyQualifiedName,
            }
        );
        observer.OnStateWritten(MessageType.Publish, plainStringMessage, StatusName.Succeeded, isTerminal: true);

        // and: observing a JSON string payload formatted with the host's custom naming policy
        var snakeJsonMessage = _CreateMediumMessage(
            """{"order_code":"SN-42"}""",
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = "snake-1",
                [Headers.Type] = typeof(SnakeCasePayload).AssemblyQualifiedName,
            }
        );
        observer.OnStateWritten(MessageType.Subscribe, snakeJsonMessage, StatusName.Succeeded, isTerminal: true);

        // then: the plain string stays typeof(string), and the JSON string uses the injected serializer options
        var outbox = store.OutboxTransitions.Should().ContainSingle().Subject;
        outbox.MessageType.Should().Be<string>();
        outbox.Message.Should().Be("hello-plain-string");

        var inbox = store.InboxTransitions.Should().ContainSingle().Subject;
        inbox.MessageType.Should().Be<SnakeCasePayload>();
        inbox.Message.Should().BeOfType<SnakeCasePayload>().Which.OrderCode.Should().Be("SN-42");
    }

    public sealed record SnakeCasePayload(string OrderCode);

    private static MediumMessage _CreateMediumMessage(object? value, Dictionary<string, string?> headers)
    {
        return new MediumMessage
        {
            StorageId = Guid.NewGuid(),
            Origin = new Message(headers, value),
            Content = string.Empty,
            Lane = MessageLane.Bus,
            Added = DateTimeOffset.UnixEpoch,
        };
    }

    private sealed class GatedOrderConsumer : IConsume<OrderCreatedEvent>
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public void Release() => _gate.TrySetResult();

        public async ValueTask<Result> ConsumeAsync(
            ConsumeContext<OrderCreatedEvent> context,
            CancellationToken cancellationToken
        )
        {
            _started.TrySetResult();
            await _gate.Task.WaitAsync(cancellationToken);

            return Result.Success;
        }
    }

    private sealed class GatedOrderModule : IMessagingModule
    {
        public const string Identity = "tests.messaging-testing.gated-order";

        public static void Register(MessagingCatalogBuilder catalog)
        {
            catalog.AddTopic(OrderCreatedEvent.Topic);

            catalog.AddBusConsumer<GatedOrderConsumer, OrderCreatedEvent>(
                Identity,
                everyInstance: false,
                TestDispatch.FromServices<GatedOrderConsumer, OrderCreatedEvent>()
            );
        }
    }

    private sealed class AuditOrderConsumer : IConsume<OrderCreatedEvent>
    {
        public ValueTask<Result> ConsumeAsync(
            ConsumeContext<OrderCreatedEvent> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    private sealed class AuditOrderModule : IMessagingModule
    {
        public const string Identity = "tests.messaging-testing.orders.audit";

        public static void Register(MessagingCatalogBuilder catalog)
        {
            catalog.AddTopic(OrderCreatedEvent.Topic);

            catalog.AddBusConsumer<AuditOrderConsumer, OrderCreatedEvent>(
                Identity,
                everyInstance: false,
                TestDispatch.FromServices<AuditOrderConsumer, OrderCreatedEvent>()
            );
        }
    }

    private sealed class BillingOrderConsumer : IConsume<OrderCreatedEvent>
    {
        public ValueTask<Result> ConsumeAsync(
            ConsumeContext<OrderCreatedEvent> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    private sealed class BillingOrderModule : IMessagingModule
    {
        public const string Identity = "tests.messaging-testing.orders.billing";

        public static void Register(MessagingCatalogBuilder catalog)
        {
            catalog.AddTopic(OrderCreatedEvent.Topic);

            catalog.AddBusConsumer<BillingOrderConsumer, OrderCreatedEvent>(
                Identity,
                everyInstance: false,
                TestDispatch.FromServices<BillingOrderConsumer, OrderCreatedEvent>()
            );
        }
    }

    private sealed class GatedSubscribeInvoker(ISubscribeInvoker inner, string gatedConsumerIdentity, Task gate)
        : ISubscribeInvoker
    {
        public async Task<ConsumerExecutedResult> InvokeAsync(
            ConsumerContext context,
            CancellationToken cancellationToken = default
        )
        {
            await _WaitIfGatedAsync(context, cancellationToken).ConfigureAwait(false);
            return await inner.InvokeAsync(context, cancellationToken).ConfigureAwait(false);
        }

        public async Task<ConsumerExecutedResult> InvokeInScopeAsync(
            ConsumerContext context,
            IServiceProvider services,
            CancellationToken cancellationToken = default
        )
        {
            await _WaitIfGatedAsync(context, cancellationToken).ConfigureAwait(false);
            return await inner.InvokeInScopeAsync(context, services, cancellationToken).ConfigureAwait(false);
        }

        private async Task _WaitIfGatedAsync(ConsumerContext context, CancellationToken cancellationToken)
        {
            if (
                context.MediumMessage.Origin.Headers.TryGetValue(Headers.ConsumerIdentity, out var identity)
                && string.Equals(identity, gatedConsumerIdentity, StringComparison.Ordinal)
            )
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private sealed class GatedInboxTransactionRunner(
        Action onHandlerReturned,
        Func<Task> waitForCommitGate,
        Action onCommitCompleted
    ) : IInboxTransactionRunner
    {
        public async Task ExecuteAsync(
            MediumMessage message,
            Func<IUnitOfWork, CancellationToken, Task> handler,
            CancellationToken cancellationToken
        )
        {
            var unitOfWork = Substitute.For<IUnitOfWork>();
            await handler(unitOfWork, cancellationToken).ConfigureAwait(false);
            onHandlerReturned();
            await waitForCommitGate().ConfigureAwait(false);
            onCommitCompleted();
        }

        public Task RehearseAsync(
            Guid storageId,
            Func<IUnitOfWork, CancellationToken, Task> handler,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException("These tests run without a host environment, so nothing is rehearsed.");

        public Task ExecuteBatchAsync(
            IReadOnlyList<MediumMessage> messages,
            Func<IUnitOfWork, CancellationToken, Task<InboxBatchSettlement>> handler,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException("These tests run single-message consumers only.");
    }
}
