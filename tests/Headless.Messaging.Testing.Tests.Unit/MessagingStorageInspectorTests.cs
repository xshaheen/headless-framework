// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class MessagingStorageInspectorTests : TestBase
{
    [Fact]
    public async Task should_seed_pending_rows_without_dispatch_and_only_lease_due_work()
    {
        var clock = new FakeTimeProvider();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddMessagingStorageInspector();
        _Configure(services);
        await using var provider = services.BuildServiceProvider();
        var inspector = provider.GetRequiredService<MessagingStorageInspector>();
        var storage = provider.GetRequiredService<IDataStorage>();
        var now = clock.GetUtcNow();
        var held = await inspector.SeedOutboxAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("held", 12m),
            new OutboxSeedOptions
            {
                MessageId = "A-%_1",
                Hold = true,
                AddedAt = now.AddDays(-2),
            },
            AbortToken
        );
        var due = await inspector.SeedOutboxAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("due", 13m),
            cancellationToken: AbortToken
        );
        var future = await inspector.SeedOutboxAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("future", 14m),
            new OutboxSeedOptions
            {
                MessageId = "a-%_1",
                NextRetryAt = now.AddDays(1),
                Lane = MessageLane.Queue,
            },
            AbortToken
        );

        var row = (await inspector.GetPublishedAsync(held.MessageId, AbortToken)).Single();
        row.Should().Be(held);
        row.Content.Should().Contain("held");
        row.NextRetryAt.Should().BeNull();
        row.Status.Should().Be(StatusName.Scheduled);
        row.MessageName.Should().Be(OrderCreatedEvent.Topic.Name);
        row.IncarnationId.Should().BeNull();
        var backlog = await storage.GetMonitoringApi().GetBacklogAsync(AbortToken);
        backlog.PublishedPending.Should().Be(3);
        backlog.OldestPublishedPendingAge.Should().Be(TimeSpan.FromDays(2));
        var claimed = (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken)).Single();
        claimed.StorageId.Should().Be(due.StorageId);
        claimed.Origin.Id.Should().Be(due.MessageId);
        (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Queue, AbortToken)).Should().BeEmpty();
        clock.Advance(TimeSpan.FromDays(1));
        (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Queue, AbortToken))
            .Single()
            .StorageId.Should()
            .Be(future.StorageId);
    }

    [Fact]
    public async Task should_return_detached_inbox_snapshots_including_the_replay_parent()
    {
        await using var harness = await MessagingTestHarness.CreateAsync(_Configure, AbortToken);
        await harness.Publisher.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("replay", 20m),
            cancellationToken: AbortToken
        );
        var committed = await harness.WaitForInboxCommittedAsync<OrderCreatedEvent>(cancellationToken: AbortToken);
        var parent = (await harness.Storage.GetReceivedAsync(committed.MessageId, AbortToken)).Single();
        parent.StorageId.Should().Be(committed.StorageId);
        parent.Content.Should().Contain("replay");
        parent.ConsumerIdentity.Should().Be(OrderCreatedModule.Identity);
        parent.IncarnationId.Should().NotBeNull();
        var replay = await harness
            .GetRequiredService<IDataStorage>()
            .GetInboxOperationsApi()
            .ForceReprocessAsync(
                new InboxOperationRequest(
                    Guid.NewGuid(),
                    parent.IncarnationId!.Value,
                    StatusName.Succeeded,
                    "replay",
                    new OperatorAuthorizationContext(
                        new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "tester")], "test"))
                    )
                ),
                AbortToken
            );
        replay.Outcome.Should().Be(InboxOperationOutcome.Applied);

        var rows = await harness.Storage.GetReceivedAsync(committed.MessageId, AbortToken);
        rows.Should().HaveCount(2);
        parent.IsCurrentGeneration.Should().BeTrue();
        rows.Single(x => x.StorageId == parent.StorageId).IsCurrentGeneration.Should().BeFalse();
        var child = rows.Single(x => x.StorageId == replay.ChildStorageId);
        child.ReplayParentIncarnationId.Should().Be(parent.IncarnationId);
        child.IncarnationId.Should().Be(replay.ChildIncarnationId);
        child.Generation.Should().Be(1);
        child.IsCurrentGeneration.Should().BeTrue();
    }

    [Fact]
    public async Task should_fail_before_insertion_then_observe_the_successful_publish()
    {
        var failure = new IOException("store rejected");
        var attempts = new List<OutboxStoreContext>();
        var stored = new List<OutboxStoreContext>();
        await using var harness = await MessagingTestHarness.CreateAsync(
            services =>
            {
                services.AddMessagingStorageInterceptor(
                    beforeStore: context =>
                    {
                        attempts.Add(context);
                        if (string.Equals(context.MessageId, "reject", StringComparison.Ordinal))
                        {
                            throw failure;
                        }
                    },
                    afterStore: stored.Add
                );
                _Configure(services);
            },
            AbortToken
        );

        var publish = () =>
            harness.Publisher.PublishAsync(
                OrderCreatedEvent.Topic,
                new OrderCreatedEvent("first", 1m),
                new PublishOptions { MessageId = "reject" },
                AbortToken
            );
        (await publish.Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(failure);
        (await harness.Storage.GetPublishedAsync("reject", AbortToken)).Should().BeEmpty();
        stored.Should().BeEmpty();

        var receipt = await harness.Publisher.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("second", 2m),
            cancellationToken: AbortToken
        );
        var row = (await harness.Storage.GetPublishedAsync(receipt.MessageId!, AbortToken)).Single();
        attempts.Select(x => x.MessageId).Should().Equal("reject", receipt.MessageId);
        var observed = stored.Should().ContainSingle().Subject;
        observed.Transaction.Should().BeNull();
        receipt.StorageId.Should().Be(observed.StorageId);
        observed.MessageName.Should().Be(row.MessageName);
        observed.Content.Should().Be(row.Content);
        observed.Lane.Should().Be(MessageLane.Bus);
    }

    [Fact]
    public async Task should_return_every_row_with_the_same_message_id()
    {
        await using var harness = await MessagingTestHarness.CreateAsync(_Configure, AbortToken);
        var options = new OutboxSeedOptions { MessageId = "shared", Hold = true };
        var first = await harness.Storage.SeedOutboxAsync<OrderCreatedEvent>(
            SignalTopic.FromRuntimeName<OrderCreatedEvent>("orders.override"),
            null,
            options,
            AbortToken
        );
        var second = await harness.Storage.SeedOutboxAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("ORD-SHARED", 1m),
            options,
            AbortToken
        );

        first.MessageName.Should().Be("orders.override");
        first.StorageId.Should().NotBe(second.StorageId);
        var rows = await harness.Storage.GetPublishedAsync("shared", AbortToken);
        rows.Should().BeEquivalentTo([first, second]);
    }

    [Fact]
    public async Task should_keep_the_raw_standalone_row_when_the_after_callback_fails()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        _Configure(services);
        services.AddMessagingStorageInspector();
        services.AddMessagingStorageInterceptor(afterStore: _ => throw new IOException("stored"));
        await using var provider = services.BuildServiceProvider();
        var storage = provider.GetRequiredService<IDataStorage>();
        var inspector = provider.GetRequiredService<MessagingStorageInspector>();
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal) { [Headers.MessageId] = "raw" };
        var message = new MediumMessage
        {
            StorageId = Guid.Empty,
            Origin = new Message(headers, value: null),
            Content = "opaque-envelope",
            Lane = MessageLane.Bus,
        };

        var write = () =>
            storage.StoreMessageAsync(OrderCreatedEvent.Topic.Name, message, cancellationToken: AbortToken).AsTask();
        await write.Should().ThrowAsync<IOException>().WithMessage("stored");
        var row = (await inspector.GetPublishedAsync("raw", AbortToken)).Single();
        row.Content.Should().Be(message.Content);
        row.ToString().Should().NotContain(message.Content);
    }

    [Fact]
    public async Task should_discard_the_buffer_when_an_after_store_fault_aborts_the_unit()
    {
        await using var harness = await MessagingTestHarness.CreateAsync(
            services =>
            {
                _Configure(services);
                services.AddMessagingStorageInterceptor(afterStore: _ => throw new IOException("after store"));
            },
            AbortToken
        );

        var publish = () =>
            harness.RunInUnitOfWorkAsync(
                (_, unit) =>
                    unit.Outbox.PublishAsync(
                        CommittedTopic.FromRuntimeName<OrderCreatedEvent>(OrderCreatedEvent.Topic.Name),
                        new OrderCreatedEvent("rollback", 2m),
                        new OutboxOptions { MessageId = "rollback" },
                        AbortToken
                    )
            );
        await publish.Should().ThrowAsync<IOException>();
        (await harness.Storage.GetPublishedAsync("rollback", AbortToken)).Should().BeEmpty();
        harness.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task should_reject_conflicting_timing_and_honor_cancellation_without_writing()
    {
        await using var harness = await MessagingTestHarness.CreateAsync(_Configure, AbortToken);
        var message = new OrderCreatedEvent("invalid", 15m);
        var options = new OutboxSeedOptions
        {
            MessageId = "invalid",
            Hold = true,
            NextRetryAt = DateTimeOffset.UnixEpoch,
        };
        var invalid = () => harness.Storage.SeedOutboxAsync(OrderCreatedEvent.Topic, message, options, AbortToken);
        await invalid.Should().ThrowAsync<ArgumentException>();
        var cancelled = new CancellationToken(canceled: true);
        var seed = () =>
            harness.Storage.SeedOutboxAsync(OrderCreatedEvent.Topic, message, options with { Hold = false }, cancelled);
        var read = () => harness.Storage.GetReceivedAsync("invalid", cancelled);
        await seed.Should().ThrowAsync<OperationCanceledException>();
        await read.Should().ThrowAsync<OperationCanceledException>();
        (await harness.Storage.GetPublishedAsync("invalid", AbortToken)).Should().BeEmpty();
    }

    private static void _Configure(IServiceCollection services)
    {
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        });
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Both);
            messaging.AddModule<OrderCreatedModule>();
        });
    }
}
