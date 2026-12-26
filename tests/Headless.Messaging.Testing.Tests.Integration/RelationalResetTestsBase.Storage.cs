// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Testing;
using Headless.UnitOfWork;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests;

public abstract partial class RelationalResetTestsBase
{
    [Fact]
    public async Task should_seed_a_held_backlog_and_a_recoverable_outbox_row()
    {
        // Leave the relay stopped so the test owns the first retry pickup.
        var services = _CreateServices(await CreateDatabaseAsync("seed"));
        services.AddMessagingStorageInspector();
        services.Configure<MessagingStorageOptions>(options => options.Schema = "custom_messaging");
        await using var provider = services.BuildServiceProvider();
        await provider.ProvisionResourcesAsync(AbortToken);
        var inspector = provider.GetRequiredService<MessagingStorageInspector>();
        var storage = provider.GetRequiredService<IDataStorage>();
        var added = DateTimeOffset.UnixEpoch.AddHours(3).ToOffset(TimeSpan.FromHours(3));
        var held = await inspector.SeedOutboxAsync(
            GatedEvent.Topic,
            new GatedEvent("held"),
            new OutboxSeedOptions
            {
                MessageId = "Seed_%'1",
                AddedAt = added.AddTicks(1),
                Hold = true,
            },
            AbortToken
        );
        var due = await inspector.SeedOutboxAsync(
            GatedEvent.Topic,
            new GatedEvent("recover"),
            new OutboxSeedOptions
            {
                MessageId = "seed_%'1",
                AddedAt = added.AddHours(1),
                NextRetryAt = added.AddHours(2),
            },
            AbortToken
        );

        var stored = (await inspector.GetPublishedAsync(held.MessageId, AbortToken)).Single();
        stored.Should().Be(held);
        stored.Status.Should().Be(StatusName.Scheduled);
        stored.AddedAt.Should().Be(added);
        stored.NextRetryAt.Should().BeNull();
        stored.Content.Should().Contain("held");
        var backlog = await storage.GetMonitoringApi().GetBacklogAsync(AbortToken);
        backlog.PublishedPending.Should().Be(2);
        backlog.OldestPublishedPendingAge.Should().BeGreaterThan(TimeSpan.FromDays(1));
        var recovered = (await storage.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, AbortToken)).Single();
        recovered.StorageId.Should().Be(due.StorageId);
        recovered.NextRetryAt.Should().Be(added.AddHours(2));
        recovered.Origin.Id.Should().Be(due.MessageId);
        recovered.Origin.Name.Should().Be(_MessageName);
        recovered.Content.Should().Be(due.Content);
    }

    [Fact]
    public async Task should_read_the_original_and_replayed_inbox_contents_and_lineage()
    {
        await using var host = await _StartHostAsync("lineage");
        host.Provider.GetRequiredService<GatedConsumer>().Release();
        var harness = host.Provider.GetRequiredService<MessagingTestHarness>();
        await harness.Publisher.PublishAsync(
            GatedEvent.Topic,
            new GatedEvent("original"),
            cancellationToken: AbortToken
        );
        var committed = await harness.WaitForInboxCommittedAsync<GatedEvent>(
            timeout: _LoadedDatabaseBound,
            cancellationToken: AbortToken
        );
        var original = (await harness.Storage.GetReceivedAsync(committed.MessageId, AbortToken)).Single();
        original.StorageId.Should().Be(committed.StorageId);
        original.ConsumerIdentity.Should().Be(committed.Headers[Headers.ConsumerIdentity]);
        original.Content.Should().Contain("original");
        original.Status.Should().Be(StatusName.Succeeded);
        original.NextRetryAt.Should().BeNull();
        original.IncarnationId.Should().NotBeNull();
        var actor = new ClaimsIdentity([new Claim(ClaimTypes.Name, "tester")], "test");
        var replay = await harness
            .GetRequiredService<IDataStorage>()
            .GetInboxOperationsApi()
            .ForceReprocessAsync(
                new InboxOperationRequest(
                    Guid.NewGuid(),
                    original.IncarnationId!.Value,
                    original.Status,
                    "replay",
                    new OperatorAuthorizationContext(new ClaimsPrincipal(actor))
                ),
                AbortToken
            );
        replay.Outcome.Should().Be(InboxOperationOutcome.Applied);

        var rows = await harness.Storage.GetReceivedAsync(committed.MessageId, AbortToken);
        rows.Should().HaveCount(2);
        var parent = rows.Single(x => x.Generation == 0);
        parent.IsCurrentGeneration.Should().BeFalse();
        parent.ReplayParentIncarnationId.Should().BeNull();
        var child = rows.Single(x => x.Generation == 1);
        replay.ChildStorageId.Should().Be(child.StorageId);
        child.IsCurrentGeneration.Should().BeTrue();
        child.IncarnationId.Should().Be(replay.ChildIncarnationId);
        child.ReplayParentIncarnationId.Should().Be(parent.IncarnationId);
        child.Content.Should().Be(parent.Content);
    }

    [Fact]
    public async Task should_fail_after_the_enlisted_write_and_roll_back_both_rows()
    {
        var connectionString = await CreateDatabaseAsync("store_fault");
        await using var connection = CreateConnection(connectionString);
        var services = _CreateServices(connectionString);
        var observed = new List<string>();
        var failure = new IOException("fail the second write");
        services
            .AddMessagingStorageInspector()
            .AddMessagingStorageInterceptor(afterStore: context =>
            {
                context.Transaction.Should().NotBeNull();
                context.Transaction.Connection.Should().BeSameAs(connection);
                observed.Add(context.MessageId);
                if (string.Equals(context.MessageId, "second", StringComparison.Ordinal))
                {
                    context.Content.Should().Contain("rollback");
                    throw failure;
                }
            });
        await using var provider = services.BuildServiceProvider();
        await provider.ProvisionResourcesAsync(AbortToken);
        var factory = provider.GetRequiredService<IUnitOfWorkFactory>();
        Func<IUnitOfWork, CancellationToken, Task> publishBoth = async (unit, _) =>
        {
            await unit.Outbox.PublishAsync(
                CommittedTopic.FromRuntimeName<GatedEvent>(GatedEvent.Topic.Name),
                new GatedEvent("first"),
                new OutboxOptions { MessageId = "first" },
                AbortToken
            );
            var write = () =>
                unit.Outbox.PublishAsync(
                    CommittedTopic.FromRuntimeName<GatedEvent>(GatedEvent.Topic.Name),
                    new GatedEvent("rollback"),
                    new OutboxOptions { MessageId = "second" },
                    AbortToken
                );
            (await write.Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(failure);
            observed.Should().Equal("first", "second");

            // The second row never reached the store, so the block must not commit the first one.
            await unit.RollbackAsync();
        };
        await (
            connection switch
            {
                NpgsqlConnection pg => factory.RunAsync(pg, publishBoth, AbortToken),
                SqlConnection sql => factory.RunAsync(sql, publishBoth, AbortToken),
                _ => throw new NotSupportedException(),
            }
        );

        var inspector = provider.GetRequiredService<MessagingStorageInspector>();
        (await inspector.GetPublishedAsync("first", AbortToken)).Should().BeEmpty();
        (await inspector.GetPublishedAsync("second", AbortToken)).Should().BeEmpty();
    }
}
