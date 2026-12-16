// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Testing;
using Headless.Messaging.Testing.Internal;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Proves which stored rows <see cref="MessagingTestHarness.ResetAsync(MessagingHarnessResetOptions, CancellationToken)"/>
/// waits on. A row written straight through the storage, bypassing this host's publish and consume pipelines, stands in
/// for a row another host sharing the database stored and abandoned before its dispatcher took it.
/// </summary>
public sealed class ResetStorageWaitScopeTests : TestBase
{
    private const string _AbandonedName = "orders.placed";

    private static readonly MessageListQuery _ScheduledReceives = new()
    {
        MessageType = MessageType.Subscribe,
        Status = StatusName.Scheduled,
    };

    private static readonly MessageListQuery _ScheduledPublishes = new()
    {
        MessageType = MessageType.Publish,
        Status = StatusName.Scheduled,
    };

    [Fact]
    public async Task should_not_wait_for_rows_another_host_stored_and_abandoned_when_scoped_to_this_host()
    {
        // given
        await using var harness = await _CreateHarnessAsync();
        await _StoreAbandonedRowsAsync(harness);

        // when
        await harness.ResetAsync(
            new MessagingHarnessResetOptions { StorageWait = StorageWaitScope.ThisHost },
            AbortToken
        );

        // then: the reset returned within its default timeout and cleared the in-memory rows with the rest
        (await _CountAsync(harness, _ScheduledReceives))
            .Should()
            .Be(0);
        (await _CountAsync(harness, _ScheduledPublishes)).Should().Be(0);

        // and: the harness keeps working after it
        await harness.Publisher.PublishAsync(new AlphaEvent("A1"), cancellationToken: AbortToken);
        await harness.WaitForConsumedAsync<AlphaEvent>(cancellationToken: AbortToken);
    }

    [Fact]
    public async Task should_wait_for_rows_another_host_stored_and_abandoned_by_default()
    {
        // given
        await using var harness = await _CreateHarnessAsync();
        await _StoreAbandonedRowsAsync(harness);

        // when
        var act = () => harness.ResetAsync(TimeSpan.FromMilliseconds(200), AbortToken);

        // then
        var thrown = await act.Should().ThrowAsync<TimeoutException>();
        thrown.Which.Message.Should().Contain("never settled").And.Contain($"received '{_AbandonedName}' (Scheduled)");
    }

    [Fact]
    public async Task should_wait_for_rows_another_host_stored_and_abandoned_when_scoped_to_all()
    {
        // given
        await using var harness = await _CreateHarnessAsync();
        await _StoreAbandonedRowsAsync(harness);

        // when
        var act = () =>
            harness.ResetAsync(
                new MessagingHarnessResetOptions
                {
                    Timeout = TimeSpan.FromMilliseconds(200),
                    StorageWait = StorageWaitScope.All,
                },
                AbortToken
            );

        // then
        var thrown = await act.Should().ThrowAsync<TimeoutException>();
        thrown.Which.Message.Should().Contain($"published '{_AbandonedName}' (Scheduled)");
    }

    [Fact]
    public async Task should_wait_for_its_own_running_consumer_when_scoped_to_this_host()
    {
        // given: this host's consumer is mid-execution beside rows another host abandoned
        await using var harness = await _CreateHarnessAsync();
        var consumer = harness.GetRequiredService<GatedConsumer>();
        await _StoreAbandonedRowsAsync(harness);

        await harness.Publisher.PublishAsync(new GammaEvent("G1"), cancellationToken: AbortToken);
        await consumer.Started.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // when
        var reset = harness.ResetAsync(
            new MessagingHarnessResetOptions { StorageWait = StorageWaitScope.ThisHost },
            AbortToken
        );
        consumer.Release();
        await reset;

        // then: the consumer's Consumed observation landed before the clear, not after it
        harness.Consumed.Should().BeEmpty();
        harness.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task should_time_out_naming_only_its_own_row_when_scoped_to_this_host_and_its_consumer_never_settles()
    {
        // given
        await using var harness = await _CreateHarnessAsync();
        var consumer = harness.GetRequiredService<DeltaGatedConsumer>();
        await _StoreAbandonedRowsAsync(harness);

        await harness.Publisher.PublishAsync(new DeltaEvent("D1"), cancellationToken: AbortToken);
        await consumer.Started.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        try
        {
            // when
            var act = () =>
                harness.ResetAsync(
                    new MessagingHarnessResetOptions
                    {
                        Timeout = TimeSpan.FromMilliseconds(200),
                        StorageWait = StorageWaitScope.ThisHost,
                    },
                    AbortToken
                );

            // then: the running consumer's row holds the reset, and the abandoned rows are not named
            var thrown = await act.Should().ThrowAsync<TimeoutException>();
            thrown
                .Which.Message.Should()
                .Contain("never settled")
                .And.Contain("received 'delta-messageName' (Scheduled)")
                .And.NotContain(_AbandonedName);
        }
        finally
        {
            consumer.Release();
        }
    }

    [Fact]
    public async Task should_reject_null_options()
    {
        // given
        await using var harness = await _CreateHarnessAsync();

        // when
        var act = () => harness.ResetAsync(options: null!, AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task should_forget_an_enlisted_publish_as_soon_as_its_unit_rolls_back()
    {
        await using var harness = await _CreateHarnessAsync();
        var tracker = harness.GetRequiredService<HostStorageWork>();
        var factory = harness.GetRequiredService<IUnitOfWorkFactory>();
        await using var unit = await factory.BeginAsync(AbortToken);

        var receipt = await unit.Outbox.PublishAsync(new AlphaEvent("rollback"), cancellationToken: AbortToken);
        receipt.StorageId.HasValue.Should().BeTrue();
        var id = receipt.StorageId.GetValueOrDefault();
        tracker.Holds(MessageType.Publish, id).Should().BeTrue();

        await unit.RollbackAsync();

        tracker.Holds(MessageType.Publish, id).Should().BeFalse();
    }

    [Fact]
    public async Task should_forget_rows_settled_elsewhere_or_deleted_during_a_scoped_reset()
    {
        await using var harness = await _CreateHarnessAsync();
        var tracker = harness.GetRequiredService<HostStorageWork>();
        var storage = harness.GetRequiredService<IDataStorage>();
        var monitoring = storage.GetMonitoringApi();
        var options = new PublishOptions { Delay = TimeSpan.FromHours(1) };
        var settledReceipt = await harness.Publisher.PublishAsync(new AlphaEvent("settled"), options, AbortToken);
        var deletedReceipt = await harness.Publisher.PublishAsync(new AlphaEvent("deleted"), options, AbortToken);
        var pendingReceipt = await harness.Publisher.PublishAsync(new AlphaEvent("pending"), options, AbortToken);
        var settledId = settledReceipt.StorageId.GetValueOrDefault();
        var deletedId = deletedReceipt.StorageId.GetValueOrDefault();
        var pendingId = pendingReceipt.StorageId.GetValueOrDefault();
        var settled = await monitoring.GetPublishedMessageAsync(settledId, AbortToken);
        settled.Should().NotBeNull();

        // Write directly as another host would, so this host's observer hears neither change.
        (await storage.ChangePublishStateAsync(settled, StatusName.Succeeded, cancellationToken: AbortToken))
            .Should()
            .BeTrue();
        (await storage.DeletePublishedMessageAsync(deletedId, AbortToken)).Should().Be(1);

        await harness.ResetAsync(
            new MessagingHarnessResetOptions { StorageWait = StorageWaitScope.ThisHost },
            AbortToken
        );

        tracker.Holds(MessageType.Publish, settledId).Should().BeFalse();
        tracker.Holds(MessageType.Publish, deletedId).Should().BeFalse();
        tracker.Holds(MessageType.Publish, pendingId).Should().BeTrue();
    }

    [Fact]
    public async Task should_reject_an_undefined_storage_wait_scope()
    {
        // given
        await using var harness = await _CreateHarnessAsync();

        // when
        var act = () =>
            harness.ResetAsync(new MessagingHarnessResetOptions { StorageWait = (StorageWaitScope)42 }, AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidEnumArgumentException>();
    }

    private static Task<MessagingTestHarness> _CreateHarnessAsync()
    {
        return MessagingTestHarness.CreateAsync(services =>
        {
            services.AddSingleton<GatedConsumer>();
            services.AddSingleton<DeltaGatedConsumer>();
            services.AddHeadlessMessaging(setup =>
            {
                setup.UseInMemory();
                setup.UseInMemoryStorage();
                setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
            });
            services.ConfigureMessaging(messaging =>
            {
                messaging.Message<AlphaEvent>("alpha-messageName", MessageLanes.Bus);
                messaging.Message<BetaEvent>("beta-messageName", MessageLanes.Bus);
                messaging.Message<GammaEvent>("gamma-messageName", MessageLanes.Bus);
                messaging.Message<DeltaEvent>("delta-messageName", MessageLanes.Bus);
                messaging.AddModule<SharedHostModule>();
            });
        });
    }

    /// <summary>
    /// Stores a published and a received row as another host's pipeline does before it hands them to its dispatcher,
    /// and never hands them over, as a host that stopped right after storing them leaves them.
    /// </summary>
    private async Task _StoreAbandonedRowsAsync(MessagingTestHarness harness)
    {
        var storage = harness.ServiceProvider.GetRequiredService<IDataStorage>();

        await storage.StoreMessageAsync(_AbandonedName, _Message(), cancellationToken: AbortToken);
        await storage.StoreReceivedMessageAsync(_AbandonedName, "another-host.orders", _Message(), AbortToken);

        (await _CountAsync(harness, _ScheduledPublishes)).Should().Be(1);
        (await _CountAsync(harness, _ScheduledReceives)).Should().Be(1);
    }

    private async Task<long> _CountAsync(MessagingTestHarness harness, MessageListQuery query)
    {
        var monitoring = harness.ServiceProvider.GetRequiredService<IDataStorage>().GetMonitoringApi();
        var count = await monitoring.CountMessagesAsync(query, cancellationToken: AbortToken);

        return count.Count;
    }

    private static Message _Message()
    {
        return new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = Guid.NewGuid().ToString("N"),
                [Headers.MessageName] = _AbandonedName,
            },
            value: null
        );
    }
}
