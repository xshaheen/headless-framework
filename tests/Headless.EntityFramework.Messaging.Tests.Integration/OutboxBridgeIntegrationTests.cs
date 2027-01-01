// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Diagnostics;
using Headless.Domain;
using Headless.EntityFramework;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Tests;

/// <summary>
/// Proves the outbox bridge writes integration-event rows into the messaging outbox enlisted in the EF save
/// transaction: rows are atomic with the business data, rolled back together, isolated until commit, identical
/// across the sync/async save paths, and each concrete event type is routed through its own publish overload.
/// </summary>
[Collection<OutboxBridgeTestFixture>]
public sealed partial class OutboxBridgeIntegrationTests(OutboxBridgeTestFixture fixture) : TestBase
{
    protected override async ValueTask DisposeAsyncCore()
    {
        try
        {
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync(AbortToken);

            await using var command = connection.CreateCommand();
            command.CommandText = """
                TRUNCATE TABLE headless."messaging_published" CASCADE;
                TRUNCATE TABLE headless."messaging_received" CASCADE;
                TRUNCATE TABLE "Orders" CASCADE;
                TRUNCATE TABLE "TenantOrders" CASCADE;
                TRUNCATE TABLE "DeadlineReceipts" CASCADE;
                """;
            await command.ExecuteNonQueryAsync(AbortToken);
        }
        catch (PostgresException)
        {
            // Schema/table might not exist yet
        }

        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_write_one_outbox_row_when_save_emitting_an_integration_event()
    {
        // given
        const string marker = "evt-single";
        await using var provider = await _BuildProviderAsync();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BridgeTestDbContext>();
        var order = new OrderEntity { Name = "ship" };
        using (EventEmissionScope.Begin(new EventEmissionContext("business-root", "domain-parent", "tenant-a")))
        {
            order.EmitIntegrationEvent(new OrderShipped($"{marker}-1"));
        }

        var occurrence = order.GetIntegrationEvents().Single();
        db.Orders.Add(order);

        // when — no ambient transaction: the pipeline opens one, writes business + outbox rows, commits.
        await db.SaveChangesAsync(AbortToken);

        // then
        (await _CountPublishedContainingAsync(marker)).Should().Be(1);
        var row = (await _ReadPublishedAsync(provider, marker)).Single();
        row.Id.Should().Be(occurrence.EventId);
        var message = row.Message;
        message.Should().NotBeNull();
        message.Headers[Headers.MessageId].Should().Be(occurrence.EventId);
        message.Headers[Headers.CorrelationId].Should().Be(occurrence.CorrelationId);
        message.Headers[Headers.CausationId].Should().Be(occurrence.CausationId);
        message.Headers[Headers.TenantId].Should().Be(occurrence.TenantId);
    }

    [Fact]
    public async Task should_route_each_to_its_own_overload_when_save_emitting_multiple_concrete_event_types()
    {
        // given
        const string marker = "evt-multi";
        await using var provider = await _BuildProviderAsync();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BridgeTestDbContext>();
        var order = new OrderEntity { Name = "multi" };
        order.EmitIntegrationEvent(new OrderShipped($"{marker}-shipped"));
        order.EmitIntegrationEvent(new OrderInvoiced($"{marker}-invoiced"));
        db.Orders.Add(order);

        // when
        await db.SaveChangesAsync(AbortToken);

        // then — both concrete types persisted (compiled invoker resolved each closed generic correctly)
        (await _CountPublishedContainingAsync($"{marker}-shipped")).Should().Be(1);
        (await _CountPublishedContainingAsync($"{marker}-invoiced")).Should().Be(1);
    }

    [Fact]
    public async Task should_write_every_event_of_one_save_when_no_publish_middleware_wraps_its_events()
    {
        // given — no publish middleware, so the save's events are held and written together before the commit
        const string marker = "evt-batched";
        await using var provider = await _BuildProviderAsync(tenantPropagation: false);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BridgeTestDbContext>();
        var order = new OrderEntity { Name = "batched" };
        for (var i = 0; i < 40; i++)
        {
            order.EmitIntegrationEvent(new OrderShipped($"{marker}-{i:D2}"));
        }

        var occurrences = order.GetIntegrationEvents().Select(e => e.EventId).ToList();
        db.Orders.Add(order);

        // when
        await db.SaveChangesAsync(AbortToken);

        // then — every event has its row, under the identity the occurrence carried
        var rows = await _ReadPublishedAsync(provider, marker);
        rows.Select(row => row.Id).Should().BeEquivalentTo(occurrences);
        (await _CountOrdersAsync()).Should().Be(1);
    }

    [Fact]
    public async Task should_roll_back_the_order_and_batch_when_an_after_store_interceptor_throws()
    {
        var interceptor = new BatchFault();
        await using var provider = await _BuildProviderAsync(
            services => services.AddSingleton<IOutboxStoreInterceptor>(interceptor),
            tenantPropagation: false
        );
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BridgeTestDbContext>();
        var order = new OrderEntity { Name = "abort-batch" };
        order.EmitIntegrationEvent(new OrderShipped("abort-batch-1"));
        order.EmitIntegrationEvent(new OrderShipped("abort-batch-2"));
        db.Orders.Add(order);

        var save = () => db.SaveChangesAsync(AbortToken);
        await save.Should().ThrowAsync<IOException>().WithMessage("abort batch");

        interceptor.Calls.Should().Equal("before", "before", "after", "after");
        (await _CountPublishedContainingAsync("abort-batch")).Should().Be(0);
        (await _CountOrdersAsync()).Should().Be(0);
    }

    private sealed class BatchFault : IOutboxStoreInterceptor
    {
        public List<string> Calls { get; } = [];

        public void BeforeStore(string name, MediumMessage message, DbTransaction? transaction) => Calls.Add("before");

        public void AfterStore(string name, MediumMessage message, DbTransaction? transaction)
        {
            (transaction?.Connection).Should().NotBeNull();
            Calls.Add("after");
            if (Calls.Count == 4)
            {
                throw new IOException("abort batch");
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_roll_back_the_save_with_the_driver_error_when_an_event_row_fails_to_store(
        bool tenantPropagation
    )
    {
        // given — the second event's row cannot be inserted. Without middleware the rows are held and fail at the
        // dispatcher's flush; with tenant propagation each row is stored on its own and fails at its own publish.
        const string marker = "evt-store-failure";
        await using var provider = await _BuildProviderAsync(
            services => services.AddSingleton<IOutboxStoreInterceptor>(new UnstorableRow("orders.invoiced")),
            tenantPropagation: tenantPropagation
        );
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BridgeTestDbContext>();
        var order = new OrderEntity { Name = "store-failure" };
        order.EmitIntegrationEvent(new OrderShipped($"{marker}-1"));
        order.EmitIntegrationEvent(new OrderInvoiced($"{marker}-2"));
        db.Orders.Add(order);

        // when
        var act = async () => await db.SaveChangesAsync(AbortToken);

        // then — the same driver error either way, raised by the save before it commits, and nothing is kept
        await act.Should()
            .ThrowAsync<PostgresException>()
            .Where(exception => exception.SqlState == PostgresErrorCodes.CharacterNotInRepertoire);
        (await _CountPublishedContainingAsync(marker)).Should().Be(0);
        (await _CountOrdersAsync()).Should().Be(0);
    }

    private sealed class UnstorableRow(string messageName) : IOutboxStoreInterceptor
    {
        public void BeforeStore(string name, MediumMessage message, DbTransaction? transaction)
        {
            if (string.Equals(name, messageName, StringComparison.Ordinal))
            {
                // PostgreSQL's text type holds no NUL character, so the database itself refuses this row.
                message.Content = "\0";
            }
        }

        public void AfterStore(string name, MediumMessage message, DbTransaction? transaction) { }
    }

    [Fact]
    public async Task should_write_outbox_rows_identically_to_async_when_sync_save()
    {
        // given
        const string marker = "evt-sync";
        await using var provider = await _BuildProviderAsync();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BridgeTestDbContext>();
        var order = new OrderEntity { Name = "sync" };
        order.EmitIntegrationEvent(new OrderShipped($"{marker}-1"));
        db.Orders.Add(order);

        // when — sync save path drives the sync Dispatch (sync-over-async) bridge.
        // ReSharper disable once MethodHasAsyncOverload
        db.SaveChanges();

        // then
        (await _CountPublishedContainingAsync(marker)).Should().Be(1);
    }

    [Fact]
    public async Task should_fail_loud_when_save_emitting_events_under_a_consumer_opened_plain_transaction()
    {
        // given — a CONSUMER opens its own PLAIN EF transaction (BeginTransactionAsync) WITHOUT enlisting it in a
        // unit of work, then saves with integration events. The pipeline reuses the consumer's transaction via the
        // current-transaction branch, but no unit of work owns it — dispatching the outbox here would be non-atomic
        // with the consumer's transaction. The pipeline FAILS LOUD before any dispatch rather than silently writing
        // the row on an autonomous connection. Atomic enlistment requires either the pipeline-owned save (no
        // consumer transaction) or a RunAsync(db, …) block / Enlist(db, tx) (see the enlisted_publish_* tests).
        const string marker = "evt-consumer-plain";
        await using var provider = await _BuildProviderAsync();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BridgeTestDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(AbortToken);
        var order = new OrderEntity { Name = "consumer-plain" };
        order.EmitIntegrationEvent(new OrderShipped($"{marker}-1"));
        db.Orders.Add(order);

        // when — save under the un-enlisted consumer transaction.
        var act = async () => await db.SaveChangesAsync(AbortToken);

        // then — fails loud with an actionable wiring error and writes no outbox row.
        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage(
            "*IUnitOfWorkFactory.RunAsync(db, …)*"
        );
        await transaction.RollbackAsync(AbortToken);
        (await _CountPublishedContainingAsync(marker)).Should().Be(0);
    }

    [Fact]
    public async Task should_dispatch_the_event_atomically_when_coordinated_transaction_wrapping_a_save()
    {
        // given — RunAsync begins the unit of work on the context (owned mode). The inner SaveChanges runs WITHIN
        // that transaction (current-transaction branch) and emits an integration event. This pins that the
        // caller-owned guard recognizes the unit that owns the transaction and PASSES — the event enlists on that
        // unit and drains atomically on commit.
        const string marker = "evt-coordinated-nested";
        await using var provider = await _BuildProviderAsync();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BridgeTestDbContext>();
        var unitOfWorkFactory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();

        // when
        await unitOfWorkFactory.RunAsync(
            db,
            async (_, ct) =>
            {
                var order = new OrderEntity { Name = "coordinated-nested" };
                order.EmitIntegrationEvent(new OrderShipped($"{marker}-1"));
                db.Orders.Add(order);
                await db.SaveChangesAsync(ct);
            },
            cancellationToken: AbortToken
        );

        // then — the event dispatched atomically with the business row (guard did not mis-fire).
        (await _CountPublishedContainingAsync(marker)).Should().Be(1);
        (await _CountOrdersAsync()).Should().Be(1);
    }

    [Fact]
    public async Task pipeline_owned_save_writes_business_and_outbox_rows_atomically_on_commit()
    {
        // given — no ambient transaction: the pipeline opens its OWN transaction and enlists it in the scope's unit
        // of work. The outbox row is enlisted in it and drains post-commit. This asserts the atomic-COMMIT half of
        // the contract: a successful save persists exactly one business row AND one outbox row together. The
        // rollback-DISCARD half is covered by should_rollback_business_and_outbox_when_bridge_fails_after_persisting.
        const string marker = "evt-pipeline-atomic";
        await using var provider = await _BuildProviderAsync();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BridgeTestDbContext>();
        var order = new OrderEntity { Name = "pipeline-atomic" };
        order.EmitIntegrationEvent(new OrderShipped($"{marker}-1"));
        db.Orders.Add(order);

        // when — pipeline opens the transaction, writes business + outbox rows, commits atomically.
        await db.SaveChangesAsync(AbortToken);

        // then — the outbox row is durable post-commit, alongside the committed business row.
        (await _CountPublishedContainingAsync(marker)).Should().Be(1);
        (await _CountOrdersAsync()).Should().Be(1);
    }

    [Fact]
    public async Task should_discard_the_outbox_row_when_enlisted_publish_rolled_back()
    {
        // given — observed mode: the consumer enlists its own transaction with Enlist(db, tx) and publishes
        // through that unit's outbox, so the writer stores the row INSIDE the transaction (not on an autonomous
        // connection). This is the decisive proof that the write enlisted: the autonomous IBus would leave the
        // row behind after the rollback. It must instead be discarded with the transaction.
        const string marker = "evt-enlist-rollback";
        await using var provider = await _BuildProviderAsync();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BridgeTestDbContext>();
        var unitOfWorkFactory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();

        await using var transaction = await db.Database.BeginTransactionAsync(AbortToken);
        await using var unitOfWork = unitOfWorkFactory.Enlist(db, transaction);

        // when — publish enlists the row inside the transaction, then the consumer rolls back.
        await unitOfWork.Outbox.PublishAsync(OrderShipped.Topic, new OrderShipped($"{marker}-1"), AbortToken);

        await transaction.RollbackAsync(AbortToken);
        await unitOfWork.RollbackAsync();

        // then — the enlisted row rolled back with the transaction.
        (await _CountPublishedContainingAsync(marker)).Should().Be(0);
    }

    [Fact]
    public async Task should_persist_the_outbox_row_atomically_when_enlisted_publish_committed()
    {
        // given — same observed-mode enlistment, but commit. Proves the in-tx write path (not an autonomous
        // one): the row is only visible after commit and survives. Paired with the rollback test, this pins
        // atomic enlistment.
        const string marker = "evt-enlist-commit";
        await using var provider = await _BuildProviderAsync();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BridgeTestDbContext>();
        var unitOfWorkFactory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();

        await using var transaction = await db.Database.BeginTransactionAsync(AbortToken);
        await using var unitOfWork = unitOfWorkFactory.Enlist(db, transaction);

        await unitOfWork.Outbox.PublishAsync(OrderShipped.Topic, new OrderShipped($"{marker}-1"), AbortToken);

        // when — commit the enlisting transaction, then complete the unit so after-commit work drains.
        await transaction.CommitAsync(AbortToken);
        await unitOfWork.CompleteAsync(AbortToken);

        // then — the enlisted row committed atomically with the transaction.
        (await _CountPublishedContainingAsync(marker)).Should().Be(1);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task should_map_each_successful_save_once_and_recover_after_known_outer_rollback(
        bool synchronous,
        bool commit
    )
    {
        await using var provider = await _BuildProviderAsync();
        var saved = new List<EventContext<object>>();
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BridgeTestDbContext>();
            var unitOfWorkFactory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
            await using var transaction = await db.Database.BeginTransactionAsync(AbortToken);
            await using var unitOfWork = unitOfWorkFactory.Enlist(db, transaction);
            var order = new OrderEntity { Name = "two-saves" };
            db.Orders.Add(order);
            for (var i = 0; i < 2; i++)
            {
                if (i == 1)
                {
                    db.Orders.Add(new OrderEntity { Name = "second-business-batch" });
                }

                order.EmitIntegrationEvent(new OrderShipped($"evt-two-saves-{i}"));
                saved.Add(order.GetIntegrationEvents().Single());
                await _SaveAsync(db, synchronous);
                order.GetIntegrationEvents().Should().BeEmpty();
            }

            (await _ReadPublishedAsync(provider, "evt-two-saves")).Should().BeEmpty();
            (await _CountOrdersAsync()).Should().Be(0);
            if (commit)
            {
                await transaction.CommitAsync(AbortToken);
                await unitOfWork.CompleteAsync(AbortToken);
            }
            else
            {
                await transaction.RollbackAsync(AbortToken);
                await unitOfWork.RollbackAsync();
            }
        }

        var rows = await _ReadPublishedAsync(provider, "evt-two-saves");
        rows.Select(row => row.Id).Should().BeEquivalentTo(commit ? saved.Select(item => item.EventId) : []);
        (await _CountOrdersAsync()).Should().Be(commit ? 2 : 0);
        if (!commit)
        {
            await using var recovery = provider.CreateAsyncScope();
            var db = recovery.ServiceProvider.GetRequiredService<BridgeTestDbContext>();
            var fresh = new OrderEntity { Name = "two-saves" };
            fresh.EmitIntegrationEvent(new OrderShipped("evt-two-saves-recovery"));
            var replay = fresh.GetIntegrationEvents().Single();
            saved.Select(item => item.EventId).Should().NotContain(replay.EventId);
            db.Orders.Add(fresh);
            await _SaveAsync(db, synchronous);
            rows = await _ReadPublishedAsync(provider, "evt-two-saves");
            rows.Should().ContainSingle();
            _AssertOccurrence(rows.Single(), replay);
            (await _CountOrdersAsync()).Should().Be(1);
        }
        else
        {
            foreach (var occurrence in saved)
            {
                _AssertOccurrence(
                    rows.Single(row => string.Equals(row.Id, occurrence.EventId, StringComparison.Ordinal)),
                    occurrence
                );
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_reuse_captured_message_identity_after_real_outbox_write_is_rolled_back_for_retry(
        bool synchronous
    )
    {
        // No domain-event handler runs, so the replay loses nothing and re-publishes the captured occurrences.
        var fault = new OutboxFault { FailuresRemaining = 1 };
        await using var provider = await _BuildProviderAsync(
            services => _AddFaultingDispatcher(services, fault),
            options => options.ReplaceService<IExecutionStrategyFactory, RetryOnceStrategyFactory>()
        );
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BridgeTestDbContext>();
        var order = new OrderEntity { Name = "retry" };
        order.EmitIntegrationEvent(new OrderShipped("evt-derived-shipped"));
        order.EmitIntegrationEvent(new OrderInvoiced("evt-derived-invoiced"));
        var captured = order.GetIntegrationEvents().ToArray();
        db.Orders.Add(order);

        await _SaveAsync(db, synchronous);

        fault.Attempts.Should().HaveCount(2);
        fault.Attempts[0].Should().Equal(fault.Attempts[1]);
        var rows = await _ReadPublishedAsync(provider, "evt-derived");
        rows.Should().HaveCount(2);
        foreach (var occurrence in captured)
        {
            _AssertOccurrence(
                rows.Single(row => string.Equals(row.Id, occurrence.EventId, StringComparison.Ordinal)),
                occurrence
            );
        }

        (await _CountOrdersAsync()).Should().Be(1);
        order.GetIntegrationEvents().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_surface_a_transient_outbox_fault_without_replay_after_a_domain_handler_ran(
        bool synchronous
    )
    {
        // The handler derived the integration events; a replay would resume after it without running it again, so
        // the pipeline ends replay once it returned and the fault surfaces with nothing committed.
        var fault = new OutboxFault { FailuresRemaining = 1 };
        await using var provider = await _BuildProviderAsync(
            services => _AddFaultingDispatcher(services, fault),
            options => options.ReplaceService<IExecutionStrategyFactory, RetryOnceStrategyFactory>()
        );
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BridgeTestDbContext>();
        var order = new OrderEntity { Name = "no-replay" };
        order.EmitShipping();
        db.Orders.Add(order);

        var act = async () => await _SaveAsync(db, synchronous);

        await act.Should().ThrowAsync<TransientOutboxException>();
        var evidence = provider.GetRequiredService<EmissionEvidence>();
        evidence.LocalHandlerCalls.Should().Be(1);
        fault.Attempts.Should().ContainSingle();
        (await _ReadPublishedAsync(provider, "evt-derived")).Should().BeEmpty();
        (await _CountOrdersAsync()).Should().Be(0);
    }

    [Fact]
    public async Task should_rollback_business_and_outbox_when_bridge_fails_after_persisting()
    {
        var fault = new OutboxFault { FailuresRemaining = 1 };
        await using var provider = await _BuildProviderAsync(services => _AddFaultingDispatcher(services, fault));
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BridgeTestDbContext>();
        var order = new OrderEntity { Name = "rollback" };
        order.EmitIntegrationEvent(new OrderShipped("evt-failed-save"));
        db.Orders.Add(order);

        var act = async () => await db.SaveChangesAsync(AbortToken);
        await act.Should().ThrowAsync<TransientOutboxException>();

        fault.Attempts.Should().ContainSingle();
        (await _ReadPublishedAsync(provider, "evt-failed-save")).Should().BeEmpty();
        (await _CountOrdersAsync()).Should().Be(0);
    }

    [Fact]
    public async Task should_reject_captured_system_scope_before_outbox_effects_when_tenancy_is_required()
    {
        var tenant = Substitute.For<ICurrentTenant>();
        tenant.Id.Returns("unrelated-tenant");
        await using var provider = await _BuildProviderAsync(
            services => services.AddSingleton(tenant),
            requireTenant: true
        );
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BridgeTestDbContext>();
        var order = new OrderEntity { Name = "system" };
        order.EmitIntegrationEvent(new OrderShipped("evt-system"));
        db.Orders.Add(order);

        var act = async () => await db.SaveChangesAsync(AbortToken);
        await act.Should().ThrowAsync<MissingTenantContextException>();

        (await _ReadPublishedAsync(provider, "evt-system")).Should().BeEmpty();
        (await _CountOrdersAsync()).Should().Be(0);
    }

    [Fact]
    public async Task should_preserve_consumed_root_direct_domain_causation_and_captured_system_occurrence_across_traces()
    {
        await using var provider = await _BuildProviderAsync();
        var evidence = provider.GetRequiredService<EmissionEvidence>();
        evidence.Forwarded = EventContext.Capture<object>(new OrderShipped("evt-forwarded-root"));
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = "incoming-message",
            [Headers.MessageName] = "orders.ship",
            [Headers.ContractVersion] = "2",
            [Headers.CorrelationId] = "business-root",
            [Headers.TenantId] = "tenant-source",
        };
        var payload = new ShipOrder("consume");
        var message = new Message(headers, payload);
        var medium = new MediumMessage
        {
            StorageId = Guid.NewGuid(),
            Origin = message,
            Lane = MessageLane.Bus,
            Content = provider.GetRequiredService<IMessageSerializer>().Serialize(message),
        };
        var descriptor = _GetDescriptor<ShipOrderConsumer>(provider);

        using var trace = new Activity("incoming-trace");
        trace.Start();
        await provider
            .GetRequiredService<ISubscribeInvoker>()
            .InvokeAsync(new ConsumerContext(descriptor, medium), AbortToken);

        evidence.Parent.Should().NotBeNull();
        evidence.Parent.CorrelationId.Should().Be("business-root");
        evidence.Parent.CausationId.Should().Be("incoming-message");
        evidence.Parent.TenantId.Should().Be("tenant-source");
        evidence.SaveTrace.Should().NotBe(trace.TraceId);
        var rows = await _ReadPublishedAsync(provider, "evt-derived");
        rows.Should().HaveCount(2);
        evidence.Children.Should().OnlyHaveUniqueItems(child => child.EventId);
        foreach (var child in evidence.Children)
        {
            child.EventId.Should().NotBe(evidence.Parent.EventId);
            child.CorrelationId.Should().Be("business-root");
            child.CausationId.Should().Be(evidence.Parent.EventId);
            child.TenantId.Should().Be("tenant-source");
            _AssertOccurrence(
                rows.Single(row => string.Equals(row.Id, child.EventId, StringComparison.Ordinal)),
                child
            );
        }

        var forwarded = (await _ReadPublishedAsync(provider, "evt-forwarded-root")).Single();
        _AssertOccurrence(forwarded, evidence.Forwarded);
        (await _CountOrdersAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_propagate_tenant_from_add_integration_event_to_outbox_and_consumer(bool requireTenant)
    {
        // given — standard PropagateTenant() + EF GuardTenantWrites() (and optionally RequireTenantOnPublish()) with
        // no EventEmissionScope; covers both an IMultiTenant aggregate and an ambient-only non-IMultiTenant aggregate.
        var marker = $"evt-tenant-prop-{requireTenant}";
        var ambientMarker = $"evt-ambient-only-{requireTenant}";
        await using var provider = await _BuildProviderAsync(
            requireTenant: requireTenant,
            useTenancySeamPropagation: true
        );
        var currentTenant = provider.GetRequiredService<ICurrentTenant>();
        var orderId = Guid.NewGuid();

        using (currentTenant.Change("tenant-a"))
        {
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<BridgeTestDbContext>();
            var tenantOrder = new TenantOrderEntity
            {
                Id = orderId,
                TenantId = "tenant-a",
                Name = "tenant-a-order",
            };
            tenantOrder.Complete(marker);
            db.TenantOrders.Add(tenantOrder);

            var ambientOnlyOrder = new OrderEntity { Name = "ambient-only-order" };
            ambientOnlyOrder.EmitIntegrationEvent(new OrderShipped(ambientMarker));
            db.Orders.Add(ambientOnlyOrder);

            // when
            await db.SaveChangesAsync(AbortToken);
        }

        // then — persisted business row and both outbox rows carry "tenant-a"
        (await _ReadTenantOrderTenantIdAsync(orderId)).Should().Be("tenant-a");

        var row = (await _ReadPublishedAsync(provider, marker)).Single();
        row.Message.Headers.Should().ContainKey(Headers.TenantId).WhoseValue.Should().Be("tenant-a");

        var ambientRow = (await _ReadPublishedAsync(provider, ambientMarker)).Single();
        ambientRow.Message.Headers.Should().ContainKey(Headers.TenantId).WhoseValue.Should().Be("tenant-a");

        // and — consuming that persisted outbox message restores ICurrentTenant.Id == "tenant-a"
        currentTenant.Id.Should().BeNull();
        var medium = new MediumMessage
        {
            StorageId = Guid.NewGuid(),
            Origin = row.Message,
            Lane = MessageLane.Bus,
            Content = provider.GetRequiredService<IMessageSerializer>().Serialize(row.Message),
        };
        var descriptor = _GetDescriptor<TenantOrderCompletedConsumer>(provider);
        await provider
            .GetRequiredService<ISubscribeInvoker>()
            .InvokeAsync(new ConsumerContext(descriptor, medium), AbortToken);

        var consumeEvidence = provider.GetRequiredService<TenantConsumeEvidence>();
        consumeEvidence.Observed.Should().ContainSingle();
        consumeEvidence.Observed[0].UniqueId.Should().Be(marker);
        consumeEvidence.Observed[0].EnvelopeTenantId.Should().Be("tenant-a");
        consumeEvidence.Observed[0].AmbientTenantId.Should().Be("tenant-a");
    }

    [Fact]
    public async Task should_preserve_explicit_system_scope_occurrences_as_tenantless_when_ambient_tenant_is_active()
    {
        // given — forwarded pre-captured occurrence, explicit TenantId: null EventContext, and explicit
        // EventEmissionScope(TenantId: null) saved inside an active tenant scope
        const string marker = "evt-explicit-system";
        await using var provider = await _BuildProviderAsync(useTenancySeamPropagation: true);
        var currentTenant = provider.GetRequiredService<ICurrentTenant>();
        var orderId = Guid.NewGuid();
        var preCaptured = EventContext.Capture(new TenantOrderCompleted(orderId, $"{marker}-precaptured"));
        var explicitNull = new EventContext<TenantOrderCompleted>(
            new TenantOrderCompleted(orderId, $"{marker}-explicit-null"),
            Guid.CreateVersion7().ToString(),
            "explicit-root",
            TenantId: null
        );

        using (currentTenant.Change("tenant-a"))
        {
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<BridgeTestDbContext>();
            var order = new TenantOrderEntity
            {
                Id = orderId,
                TenantId = "tenant-a",
                Name = "system-events",
            };
            using (EventEmissionScope.Begin(new EventEmissionContext("scope-root", "scope-cause", TenantId: null)))
            {
                order.Complete($"{marker}-scope-null");
            }

            order.ForwardEvent(preCaptured);
            order.ForwardEvent(explicitNull);
            db.TenantOrders.Add(order);

            // when
            await db.SaveChangesAsync(AbortToken);
        }

        // then — every explicitly tenantless occurrence stayed tenantless on the outbox
        var rows = await _ReadPublishedAsync(provider, marker);
        rows.Should().HaveCount(3);
        rows.Should().OnlyContain(row => !row.Message.Headers.ContainsKey(Headers.TenantId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_reject_explicit_system_scope_occurrence_under_ambient_tenant_when_tenancy_is_required(
        bool viaEmissionScope
    )
    {
        // given — TenantContextRequired = true and an active ambient tenant; an occurrence explicitly captured
        // with TenantId = null must still be rejected rather than stamped with the ambient tenant.
        var marker = $"evt-explicit-system-required-{viaEmissionScope}";
        await using var provider = await _BuildProviderAsync(requireTenant: true, useTenancySeamPropagation: true);
        var currentTenant = provider.GetRequiredService<ICurrentTenant>();
        var orderId = Guid.NewGuid();

        using (currentTenant.Change("tenant-a"))
        {
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<BridgeTestDbContext>();
            var order = new TenantOrderEntity
            {
                Id = orderId,
                TenantId = "tenant-a",
                Name = "system-required",
            };

            if (viaEmissionScope)
            {
                using (EventEmissionScope.Begin(new EventEmissionContext("scope-root", "scope-cause", TenantId: null)))
                {
                    order.Complete(marker);
                }
            }
            else
            {
                order.ForwardEvent(
                    new EventContext<TenantOrderCompleted>(
                        new TenantOrderCompleted(orderId, marker),
                        Guid.CreateVersion7().ToString(),
                        "explicit-root",
                        TenantId: null
                    )
                );
            }

            db.TenantOrders.Add(order);

            // when
            var act = async () => await db.SaveChangesAsync(AbortToken);

            // then
            await act.Should().ThrowAsync<MissingTenantContextException>();
        }

        (await _ReadPublishedAsync(provider, marker)).Should().BeEmpty();
        (await _CountTenantOrdersAsync()).Should().Be(0);
    }

    #region Setup

    // The project's generated module declares the consumers, so a test drives one through the same descriptor
    // the subscribe executor would receive, and the delivery runs the generated dispatch.
    private static ConsumerExecutorDescriptor _GetDescriptor<TConsumer>(IServiceProvider provider) =>
        provider
            .GetRequiredService<MethodMatcherCache>()
            .GetCandidatesBySubscriptionName()
            .Values.SelectMany(static descriptors => descriptors)
            .Single(static descriptor => descriptor.ConsumerType == typeof(TConsumer));

    private async Task<ServiceProvider> _BuildProviderAsync(
        Action<IServiceCollection>? configureServices = null,
        Action<DbContextOptionsBuilder>? configureDbContext = null,
        bool requireTenant = false,
        bool includeJobs = false,
        bool tenantPropagation = true,
        bool useTenancySeamPropagation = false
    )
    {
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        var services = builder.Services;
        services.AddLogging();
        if (useTenancySeamPropagation)
        {
            // Non-HTTP host: register a consumer-supplied ICurrentTenant before tenancy setup so
            // TenantPropagationStartupValidator recognizes a real ambient tenant source rather than the framework
            // CurrentTenant fallback whose AsyncLocal nothing populates on its own.
            services.AddSingleton<ICurrentTenant, AmbientTestCurrentTenant>();
            builder.AddHeadlessTenancy(tenancy =>
                tenancy
                    .EntityFramework(ef => ef.GuardTenantWrites())
                    .Messaging(messaging =>
                    {
                        messaging.PropagateTenant();
                        if (requireTenant)
                        {
                            messaging.RequireTenantOnPublish();
                        }
                    })
            );
        }
        else if (requireTenant)
        {
            builder.AddHeadlessTenancy(tenancy => tenancy.Messaging(messaging => messaging.RequireTenantOnPublish()));
        }

        services.AddHeadlessDbContextServices().AddDomainEvents().AddIntegrationEventOutbox();

        services.AddHeadlessMessaging(setup =>
        {
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.Durable;
            setup.UseInMemory();
            setup.UsePostgreSql(fixture.ConnectionString);
        });
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(OrderShipped.Topic, MessageLanes.Bus, "2");
            messaging.Message(OrderInvoiced.Topic, MessageLanes.Bus, "3");
            messaging.Message(ShipOrder.Topic, MessageLanes.Bus, "2");
            messaging.Message(TenantOrderCompleted.Topic, MessageLanes.Bus, "1");
            messaging.AddModule<TestAssemblyModule>();
        });

        services.AddSingleton<EmissionEvidence>();
        services.AddSingleton<TenantConsumeEvidence>();
        if (tenantPropagation && !useTenancySeamPropagation)
        {
            // Registers publish middleware on both lanes, so every integration event is stored on its own.
            new MessagingBuilder(services).AddTenantPropagationServices();
        }

        services.AddDomainEventHandler<OrderShipping, DeriveShippingFacts>();
        services.AddDbContext<BridgeTestDbContext>(options =>
        {
            options.UseNpgsql(fixture.ConnectionString);
            configureDbContext?.Invoke(options);
        });
        if (includeJobs)
        {
            _RegisterJobs(services);
        }

        configureServices?.Invoke(services);

        var provider = services.BuildServiceProvider();

        // Initialize messaging outbox tables and EF business tables in the shared database BEFORE running startup
        // validators (which verify that the Messaging schema steps have been applied). The messaging host is
        // intentionally not started, so the relay never drains rows — outbox-row assertions stay deterministic.
        await provider.GetRequiredService<SchemaRunner>().ApplyAsync(AbortToken);

        if (useTenancySeamPropagation)
        {
            foreach (var validator in provider.GetServices<IHeadlessStartupValidator>())
            {
                await validator.ValidateAsync(AbortToken);
            }
        }

        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BridgeTestDbContext>();

        // Every test builds its own provider over the collection's database. Recreate only this test's business tables
        // so the previous test's copies cannot fail the create or roll back the collection's cleanup batch.
        await db.Database.ExecuteSqlRawAsync(
            """
            DROP TABLE IF EXISTS "DeadlineReceipts";
            DROP TABLE IF EXISTS "TenantOrders";
            DROP TABLE IF EXISTS "Orders";
            TRUNCATE TABLE headless."messaging_published" CASCADE;
            TRUNCATE TABLE headless."messaging_received" CASCADE;
            """,
            AbortToken
        );
        await db.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(AbortToken);

        return provider;
    }

    private async Task<int> _CountPublishedContainingAsync(string marker)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        await using var command = connection.CreateCommand();
        command.CommandText = """SELECT COUNT(*) FROM headless."messaging_published" WHERE "content" LIKE @marker""";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "marker";
        parameter.Value = $"%{marker}%";
        command.Parameters.Add(parameter);

        var result = await command.ExecuteScalarAsync(AbortToken);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    private async Task<List<(string Id, Message Message)>> _ReadPublishedAsync(IServiceProvider provider, string marker)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """SELECT "message_id", "content" FROM headless."messaging_published" WHERE "content" LIKE @marker""";
        command.Parameters.AddWithValue(nameof(marker), $"%{marker}%");
        await using var reader = await command.ExecuteReaderAsync(AbortToken);
        var serializer = provider.GetRequiredService<IMessageSerializer>();
        var rows = new List<(string, Message)>();
        while (await reader.ReadAsync(AbortToken))
        {
            rows.Add((reader.GetString(0), serializer.Deserialize(reader.GetString(1))!));
        }

        return rows;
    }

    private static void _AssertOccurrence((string Id, Message Message) row, EventContext<object> occurrence)
    {
        row.Id.Should().Be(occurrence.EventId);
        var headers = row.Message.Headers;
        headers[Headers.MessageId].Should().Be(occurrence.EventId);
        headers[Headers.CorrelationId].Should().Be(occurrence.CorrelationId);
        headers.TryGetValue(Headers.CausationId, out var causation).Should().Be(occurrence.CausationId is not null);
        causation.Should().Be(occurrence.CausationId);
        headers.TryGetValue(Headers.TenantId, out var tenant).Should().Be(occurrence.TenantId is not null);
        tenant.Should().Be(occurrence.TenantId);
        headers[Headers.MessageName]
            .Should()
            .Be(occurrence.Payload is OrderShipped ? "orders.shipped" : "orders.invoiced");
        headers[Headers.ContractVersion].Should().Be(occurrence.Payload is OrderShipped ? "2" : "3");
    }

    private static Task _SaveAsync(BridgeTestDbContext db, bool synchronous)
    {
        if (!synchronous)
        {
            return db.SaveChangesAsync(AbortToken);
        }

        // ReSharper disable once MethodHasAsyncOverload
        db.SaveChanges();
        return Task.CompletedTask;
    }

    private static void _AddFaultingDispatcher(IServiceCollection services, OutboxFault fault)
    {
        services.AddScoped<IHeadlessOutboxDispatcher>(provider => new FaultingDispatcher(
            new OutboxIntegrationEventDispatcher(new IntegrationEventPublishInvokerCache()),
            fault
        ));
    }

    private async Task<int> _CountOrdersAsync()
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        await using var command = connection.CreateCommand();
        command.CommandText = """SELECT COUNT(*) FROM "Orders" """;

        var result = await command.ExecuteScalarAsync(AbortToken);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    private async Task<int> _CountTenantOrdersAsync()
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        await using var command = connection.CreateCommand();
        command.CommandText = """SELECT COUNT(*) FROM "TenantOrders" """;

        var result = await command.ExecuteScalarAsync(AbortToken);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    private async Task<string?> _ReadTenantOrderTenantIdAsync(Guid id)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        await using var command = connection.CreateCommand();
        command.CommandText = """SELECT "TenantId" FROM "TenantOrders" WHERE "Id" = @id""";
        command.Parameters.AddWithValue(nameof(id), id);

        return (string?)await command.ExecuteScalarAsync(AbortToken);
    }

    #endregion

    #region Test model

    private sealed class OutboxFault
    {
        public int FailuresRemaining { get; set; }
        public List<string[]> Attempts { get; } = [];
    }

    private sealed class FaultingDispatcher(IHeadlessOutboxDispatcher inner, OutboxFault fault)
        : IHeadlessOutboxDispatcher
    {
        public async Task DispatchAsync(
            IUnitOfWork unitOfWork,
            IReadOnlyList<EventContext<object>> integrationEvents,
            CancellationToken cancellationToken = default
        )
        {
            await inner.DispatchAsync(unitOfWork, integrationEvents, cancellationToken);
            _FailAfterWrite(integrationEvents);
        }

        public void Dispatch(IUnitOfWork unitOfWork, IReadOnlyList<EventContext<object>> integrationEvents)
        {
            inner.Dispatch(unitOfWork, integrationEvents);
            _FailAfterWrite(integrationEvents);
        }

        private void _FailAfterWrite(IReadOnlyList<EventContext<object>> occurrences)
        {
            fault.Attempts.Add([.. occurrences.Select(occurrence => occurrence.EventId)]);
            if (fault.FailuresRemaining-- > 0)
            {
                throw new TransientOutboxException();
            }
        }
    }

    private sealed class TransientOutboxException : Exception;

    private sealed class RetryOnceStrategy(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, maxRetryCount: 1, maxRetryDelay: TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is TransientOutboxException;
    }

    private sealed class RetryOnceStrategyFactory(ExecutionStrategyDependencies dependencies)
        : IExecutionStrategyFactory
    {
        public IExecutionStrategy Create() => new RetryOnceStrategy(dependencies);
    }

    internal sealed record ShipOrder(string Name)
    {
        public static readonly SignalTopic<ShipOrder> Topic = new("orders.ship");
    }

    internal sealed record OrderShipping(OrderEntity Order);

    internal sealed class EmissionEvidence
    {
        public EventContext<OrderShipping>? Parent { get; set; }
        public List<EventContext<object>> Children { get; } = [];
        public EventContext<object>? Forwarded { get; set; }
        public ActivityTraceId SaveTrace { get; set; }
        public int LocalHandlerCalls { get; set; }
    }

    [BusConsumer("tests.bridge.ship")]
    internal sealed class ShipOrderConsumer(BridgeTestDbContext db, EmissionEvidence evidence) : IConsume<ShipOrder>
    {
        public async ValueTask<Result> ConsumeAsync(
            ConsumeContext<ShipOrder> context,
            CancellationToken cancellationToken
        )
        {
            using var emission = EventEmissionScope.Begin(
                new EventEmissionContext(
                    context.CorrelationId ?? context.MessageId,
                    context.MessageId,
                    context.TenantId
                )
            );
            var order = new OrderEntity { Name = context.Message.Name };
            order.EmitShipping();
            if (evidence.Forwarded is { } forwarded)
            {
                ((IIntegrationEventEmitter)order).AddIntegrationEvent(forwarded);
            }

            db.Orders.Add(order);
            using var saveTrace = new Activity("independent-save-trace");
            saveTrace.SetParentId(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom()).Start();
            evidence.SaveTrace = saveTrace.TraceId;
            await db.SaveChangesAsync(cancellationToken);

            return Result.Success;
        }
    }

#pragma warning disable HA015 // Registered by hand, in the one host builder that every test here uses.
    private sealed class DeriveShippingFacts(EmissionEvidence evidence) : IDomainEventHandler<OrderShipping>
#pragma warning restore HA015
    {
        public ValueTask HandleAsync(EventContext<OrderShipping> context, CancellationToken cancellationToken = default)
        {
            evidence.LocalHandlerCalls++;
            evidence.Parent = context;
            context.Payload.Order.EmitIntegrationEvent(new OrderShipped("evt-derived-shipped"));
            context.Payload.Order.EmitIntegrationEvent(new OrderInvoiced("evt-derived-invoiced"));
            evidence.Children.AddRange(
                context
                    .Payload.Order.GetIntegrationEvents()
                    .Where(occurrence => !ReferenceEquals(occurrence, evidence.Forwarded))
            );
            return ValueTask.CompletedTask;
        }
    }

    internal sealed record OrderShipped(string UniqueId)
    {
        public static readonly CommittedTopic<OrderShipped> Topic = new("orders.shipped");
    }

    internal sealed record OrderInvoiced(string UniqueId)
    {
        public static readonly CommittedTopic<OrderInvoiced> Topic = new("orders.invoiced");
    }

    internal sealed record TenantOrderCompleted(Guid OrderId, string UniqueId)
    {
        public static readonly CommittedTopic<TenantOrderCompleted> Topic = new("orders.tenant-completed");
    }

    internal sealed class TenantConsumeEvidence
    {
        public List<(string UniqueId, string? EnvelopeTenantId, string? AmbientTenantId)> Observed { get; } = [];
    }

    [BusConsumer("tests.bridge.tenant-order-completed")]
    internal sealed class TenantOrderCompletedConsumer(ICurrentTenant currentTenant, TenantConsumeEvidence evidence)
        : IConsume<TenantOrderCompleted>
    {
        public ValueTask<Result> ConsumeAsync(
            ConsumeContext<TenantOrderCompleted> context,
            CancellationToken cancellationToken
        )
        {
            evidence.Observed.Add((context.Message.UniqueId, context.TenantId, currentTenant.Id));
            return ValueTask.FromResult(Result.Success);
        }
    }

    internal sealed class TenantOrderEntity : AggregateRoot<Guid>, IMultiTenant
    {
        public required string TenantId { get; init; }

        public required string Name { get; init; }

        public void Complete(string uniqueId) => AddIntegrationEvent(new TenantOrderCompleted(Id, uniqueId));

        public void ForwardEvent(EventContext<TenantOrderCompleted> occurrence) => AddIntegrationEvent(occurrence);
    }

    internal sealed class OrderEntity : AggregateRoot, IEntity<Guid>
    {
        public Guid Id { get; private init; } = Guid.NewGuid();

        public required string Name { get; init; }

        // Domain behavior that raises events through the encapsulated (protected) aggregate mutator.
        public void EmitIntegrationEvent(object integrationEvent)
        {
            AddIntegrationEvent(integrationEvent);
        }

        public void EmitShipping() => AddDomainEvent(new OrderShipping(this));

        public override IReadOnlyList<object> GetKeys()
        {
            return [Id];
        }
    }

    internal sealed class BridgeTestDbContext(DbContextOptions<BridgeTestDbContext> options)
        : HeadlessDbContext(options)
    {
        public DbSet<OrderEntity> Orders => Set<OrderEntity>();

        public DbSet<TenantOrderEntity> TenantOrders => Set<TenantOrderEntity>();

        public DbSet<DeadlineReceipt> DeadlineReceipts => Set<DeadlineReceipt>();

        public override string DefaultSchema => "";

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<OrderEntity>().Property(e => e.Id).ValueGeneratedNever();
            modelBuilder.Entity<TenantOrderEntity>().Property(e => e.Id).ValueGeneratedNever();
            modelBuilder.Entity<DeadlineReceipt>().Property(e => e.Id).ValueGeneratedNever();
        }
    }

    private sealed class AmbientTestCurrentTenant(ICurrentTenantAccessor accessor) : ICurrentTenant
    {
        private readonly CurrentTenant _inner = new(accessor);

        public bool IsAvailable => _inner.IsAvailable;

        public string? Id => _inner.Id;

        public string? Name => _inner.Name;

        public IDisposable Change(string? id, string? name = null) => _inner.Change(id, name);
    }

    #endregion
}
