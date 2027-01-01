// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Security.Claims;
using Headless.Hosting;
using Headless.Hosting.Schema;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Processor;
using Headless.Primitives;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tests.Guarantees;
using Tests.Helpers;

namespace Tests;

/// <summary>
/// One outbox per database, against a real provider: a unit begun on an additional outbox's database commits its
/// row there and the relay delivers it, a rollback leaves no row anywhere, a unit on an unregistered database is
/// refused, two outboxes on one database fail startup, one database's outage does not stop the others' relay, and
/// an outbox whose database is down at startup does not stop the host and works once its database is back. A row of
/// an outbox whose host died, before the relay or during the send, is relayed by another host. The host's deploy script
/// also creates an outbox's tables on an empty database.
/// </summary>
/// <remarks>Each test creates its own databases, so the primary and the outboxes never share one by accident.</remarks>
public abstract class AdditionalOutboxConformanceTests : TestBase
{
    private static readonly TimeSpan _DeliveryTimeout = TimeSpan.FromSeconds(45);

    private readonly List<string> _databases = [];

    /// <summary>Creates an empty database and returns a connection string to it.</summary>
    protected abstract Task<string> CreateDatabaseAsync(string name);

    /// <summary>
    /// Returns the name of a new database for <paramref name="role"/>. Override it when the fixture owns the names
    /// of its databases, so a database a test creates is one the fixture also drops.
    /// </summary>
    protected virtual string NewDatabaseName(string role) => $"{role}_{Guid.NewGuid():N}"[..24];

    /// <summary>Drops a database created by <see cref="CreateDatabaseAsync"/>, closing its open sessions.</summary>
    protected abstract Task DropDatabaseAsync(string name);

    protected abstract void UseDatabase(DbContextOptionsBuilder options, string connectionString);

    /// <summary>
    /// Returns the connection string the host that starts while a database is down uses for that database. Override
    /// it when the client would hold a connection attempt to a missing database open to try it again, so the deploy
    /// step and the relay see the refusal as soon as the server gives it. The host that loses a database while it
    /// relays keeps the provider's default connection string.
    /// </summary>
    protected virtual string ForDatabaseTakenAway(string connectionString) => connectionString;

    protected abstract void UsePrimaryStorage<TContext>(MessagingSetupBuilder setup)
        where TContext : DbContext;

    protected abstract MessagingSetupBuilder UseOutboxStorage<TContext>(OutboxStorageBuilder outbox)
        where TContext : DbContext;

    protected abstract MessagingSetupBuilder UseOutboxStorage(OutboxStorageBuilder outbox, string connectionString);

    /// <summary>Reads every published row of the messaging schema in the database.</summary>
    protected abstract Task<IReadOnlyList<PublishedRow>> ReadPublishedAsync(string connectionString);

    /// <summary>Whether the messaging schema of the database has a received (inbox) table.</summary>
    protected abstract Task<bool> HasReceivedTableAsync(string connectionString);

    /// <summary>Runs an exported deploy script against the database, batch by batch where the dialect separates them.</summary>
    protected abstract Task ExecuteScriptAsync(string connectionString, string script);

    protected override async ValueTask DisposeAsyncCore()
    {
        // DropDatabaseAsync is idempotent, so a database a test already dropped is skipped.
        foreach (var database in _databases)
        {
            await DropDatabaseAsync(database);
        }

        await base.DisposeAsyncCore();
    }

    [Fact]
    [Guarantee("MSG-PUB-01")]
    [Guarantee("MSG-PUB-03")]
    public async Task should_commit_the_row_in_the_units_database_and_relay_it_after_commit()
    {
        // given
        var (orders, billing) = await _CreateOrdersAndBillingAsync();
        using var host = _BuildHost(orders, billing);
        await _StartAsync(host);
        var marker = $"billing-{Guid.NewGuid():N}";

        // when
        await _PublishAsync<BillingOutboxDbContext>(host.Services, marker);

        // then
        await host.Services.GetRequiredService<ProbeInbox>().WaitAsync(marker, _DeliveryTimeout, AbortToken);
        await _WaitForStatusAsync(billing.ConnectionString, marker, "Succeeded");
        (await ReadPublishedAsync(orders.ConnectionString)).Should().NotContain(row => row.Contains(marker));
        (await HasReceivedTableAsync(billing.ConnectionString)).Should().BeFalse("an additional outbox has no inbox");
        (await HasReceivedTableAsync(orders.ConnectionString)).Should().BeTrue();
        await host.StopAsync(AbortToken);
    }

    [Fact]
    [Guarantee("MSG-PUB-01")]
    public async Task should_leave_no_row_in_any_database_when_the_unit_rolls_back()
    {
        // given
        var (orders, billing) = await _CreateOrdersAndBillingAsync();
        using var host = _BuildHost(orders, billing);
        await _StartAsync(host);
        var marker = $"rollback-{Guid.NewGuid():N}";
        var sentinel = new InvalidOperationException("roll the unit back");

        // when
        var services = host.Services;
        var act = () => _PublishAsync<BillingOutboxDbContext>(services, marker, afterPublish: () => throw sentinel);

        // then
        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(sentinel);
        (await ReadPublishedAsync(billing.ConnectionString)).Should().NotContain(row => row.Contains(marker));
        (await ReadPublishedAsync(orders.ConnectionString)).Should().NotContain(row => row.Contains(marker));
        await host.StopAsync(AbortToken);
    }

    [Fact]
    [Guarantee("MSG-PUB-01")]
    public async Task should_leave_and_deliver_one_message_when_the_block_is_rehearsed()
    {
        // given a host that rehearses, as an application does in Test, and a message that names the pass it came from
        var (orders, billing) = await _CreateOrdersAndBillingAsync();
        using var host = _BuildHost(
            orders,
            billing,
            // The consumer runs on the primary storage's inbox, so it would be rehearsed too and count each delivery twice.
            setup => setup.Tune("tests.additional-outbox.consumer", consumer => consumer.Rehearse(false)),
            rehearses: true
        );
        await _StartAsync(host);
        var marker = $"rehearsed-{Guid.NewGuid():N}";
        var passes = 0;
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BillingOutboxDbContext>();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();

        // when
        await factory.RunAsync(
            db,
            async (unit, ct) =>
            {
                passes++;
                await unit.Outbox.PublishAsync(
                    OutboxProbe.Topic,
                    new OutboxProbe($"{marker}-pass-{passes}"),
                    cancellationToken: ct
                );
            },
            cancellationToken: AbortToken
        );

        // then only the pass that committed left a row, and the relay delivered that row once
        passes.Should().Be(2);
        var inbox = host.Services.GetRequiredService<ProbeInbox>();
        await inbox.WaitAsync($"{marker}-pass-2", _DeliveryTimeout, AbortToken);
        await _WaitForStatusAsync(billing.ConnectionString, marker, "Succeeded");
        (await ReadPublishedAsync(billing.ConnectionString))
            .Where(row => row.Contains(marker))
            .Should()
            .ContainSingle()
            .Which.Contains($"{marker}-pass-2")
            .Should()
            .BeTrue();
        (await ReadPublishedAsync(orders.ConnectionString)).Should().NotContain(row => row.Contains(marker));
        inbox.Count($"{marker}-pass-1").Should().Be(0);
        inbox.Count($"{marker}-pass-2").Should().Be(1);
        await host.StopAsync(AbortToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Guarantee("MSG-PUB-01")]
    public async Task should_leave_no_row_in_any_database_when_a_block_returns_an_error(bool joined)
    {
        // given
        var (orders, billing) = await _CreateOrdersAndBillingAsync();
        using var host = _BuildHost(orders, billing);
        await _StartAsync(host);
        var marker = $"refused-{Guid.NewGuid():N}";
        Error refused = new ConflictError("test:refused", "The block refused.");
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BillingOutboxDbContext>();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();

        // when: the block that published returns the error, or the block it joined does
        var result = await factory.RunAsync<Result>(
            db,
            async (unit, ct) =>
            {
                await unit.Outbox.PublishAsync(OutboxProbe.Topic, new OutboxProbe(marker), cancellationToken: ct);

                return joined
                    ? await factory.RunAsync<Result>(db, (_, _) => Task.FromResult<Result>(refused), ct)
                    : refused;
            },
            AbortToken
        );

        // then
        result.TryGetError(out var error).Should().BeTrue();
        error.Should().BeSameAs(refused);
        (await ReadPublishedAsync(billing.ConnectionString)).Should().NotContain(row => row.Contains(marker));
        (await ReadPublishedAsync(orders.ConnectionString)).Should().NotContain(row => row.Contains(marker));
        await host.StopAsync(AbortToken);
    }

    [Fact]
    [Guarantee("MSG-PUB-05")]
    public async Task should_refuse_a_unit_on_a_database_without_an_outbox()
    {
        // given
        var (orders, billing) = await _CreateOrdersAndBillingAsync();
        var shipping = await _CreateDatabaseAsync("shipping");
        using var host = _BuildHost(orders, billing, shippingConnectionString: shipping.ConnectionString);
        await _StartAsync(host);

        // when
        var services = host.Services;
        var act = () => _PublishAsync<ShippingOutboxDbContext>(services, "shipping");

        // then
        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*cannot join the active unit of work (Database)*");
        await host.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_fail_startup_when_two_outboxes_resolve_to_the_same_database()
    {
        // given
        var (orders, billing) = await _CreateOrdersAndBillingAsync();
        using var host = _BuildHost(orders, billing, setup =>
            UseOutboxStorage(setup.AddOutbox("billing-direct"), billing.ConnectionString)
        );

        // when
        var act = () => host.StartAsync(AbortToken);

        // then
        await act.Should()
            .ThrowAsync<MessagingConfigurationException>()
            .WithMessage("*'billing' and 'billing-direct' both resolve to database*");
    }

    [Fact]
    [Guarantee("MSG-PUB-06")]
    public async Task should_keep_relaying_the_other_outboxes_while_one_database_is_down()
    {
        // given — rows committed while the dispatcher is stopped, so only the relay can deliver them
        var (orders, billing) = await _CreateOrdersAndBillingAsync();
        var shipping = await _CreateDatabaseAsync("shipping");
        using var host = _BuildHost(
            orders,
            billing,
            setup =>
            {
                UseOutboxStorage<ShippingOutboxDbContext>(setup.AddOutbox("shipping"));
                setup.Options.RetryPolicy.InitialDispatchGrace = TimeSpan.FromSeconds(3);
                setup.Options.RetryProcessor.BaseInterval = TimeSpan.FromMilliseconds(500);
                setup.Options.RetryProcessor.AdaptivePolling = false;
            },
            shippingConnectionString: shipping.ConnectionString
        );
        await _InitializeAllOutboxesAsync(host);
        var billingMarker = $"billing-{Guid.NewGuid():N}";
        var ordersMarker = $"orders-{Guid.NewGuid():N}";
        await _PublishAsync<BillingOutboxDbContext>(host.Services, billingMarker);
        await _PublishAsync<OrdersOutboxDbContext>(host.Services, ordersMarker);

        // when — the shipping database goes away once the relay is running
        await _StartAsync(host);
        await DropDatabaseAsync(shipping.Name);

        // then
        var inbox = host.Services.GetRequiredService<ProbeInbox>();
        await inbox.WaitAsync(billingMarker, _DeliveryTimeout, AbortToken);
        await inbox.WaitAsync(ordersMarker, _DeliveryTimeout, AbortToken);
        await _WaitForStatusAsync(billing.ConnectionString, billingMarker, "Succeeded");

        // Proof the shipping relay really polled the missing database meanwhile. A client can still be retrying
        // its login when the others deliver (SqlClient treats a missing database as transient), so wait for it.
        var retryProcessor = host.Services.GetRequiredService<MessageNeedToRetryProcessor>();
        await Eventually.UntilAsync(
            () => retryProcessor.GetPickupFailureCountForTest(MessageType.Publish, MessageLane.Bus, outbox: 2) > 0,
            timeout: _DeliveryTimeout,
            interval: TimeSpan.FromMilliseconds(200),
            cancellationToken: AbortToken
        );

        await host.StopAsync(AbortToken);
    }

    [Fact]
    [Guarantee("MSG-PUB-06")]
    public async Task should_start_while_an_outbox_database_is_down_and_publish_to_it_once_it_is_back()
    {
        // given — the shipping database does not exist when the host starts
        var (orders, billing) = await _CreateOrdersAndBillingAsync();
        var shipping = await _CreateDatabaseAsync("shipping");
        await DropDatabaseAsync(shipping.Name);
        using var host = _BuildHost(
            orders,
            billing,
            setup => UseOutboxStorage<ShippingOutboxDbContext>(setup.AddOutbox("shipping")),
            shippingConnectionString: ForDatabaseTakenAway(shipping.ConnectionString),
            setupResources: false
        );

        // The deploy step reaches every database it can and names the one it cannot.
        await FluentActions
            .Awaiting(() => host.Services.ProvisionResourcesAsync(AbortToken))
            .Should()
            .ThrowAsync<ResourceProvisioningException>();

        // when
        await _StartAsync(host);

        // then — the host runs, and the other outboxes publish and relay
        var shippingOutbox = host.Services.GetRequiredService<MessagingOutboxes>().Secondaries[1];
        shippingOutbox.IsInitialized.Should().BeFalse();
        var inbox = host.Services.GetRequiredService<ProbeInbox>();
        var billingMarker = $"billing-{Guid.NewGuid():N}";
        await _PublishAsync<BillingOutboxDbContext>(host.Services, billingMarker);
        await inbox.WaitAsync(billingMarker, _DeliveryTimeout, AbortToken);

        // and when — the shipping database comes back, the deployment sets it up, and a unit on it publishes
        await CreateDatabaseAsync(shipping.Name);
        await host.Services.ProvisionResourcesAsync(AbortToken);
        var shippingMarker = $"shipping-{Guid.NewGuid():N}";
        await _PublishAsync<ShippingOutboxDbContext>(host.Services, shippingMarker);

        // then — the outbox is initialized (by the unit's write, or by the background retry if it ran first), and
        // the row is relayed from the shipping database
        shippingOutbox.IsInitialized.Should().BeTrue();
        await inbox.WaitAsync(shippingMarker, _DeliveryTimeout, AbortToken);
        await _WaitForStatusAsync(shipping.ConnectionString, shippingMarker, "Succeeded");
        (await HasReceivedTableAsync(shipping.ConnectionString)).Should().BeFalse("an additional outbox has no inbox");
        await host.StopAsync(AbortToken);
    }

    [Fact]
    [Guarantee("MSG-PUB-13")]
    public async Task should_relay_a_named_outbox_row_from_another_host_when_its_host_died_before_the_relay()
    {
        // given — a host that commits a message to the billing outbox and never dispatches or relays anything, which
        // is what a host leaves that dies right after the commit; the default outbox holds a message due tomorrow
        var (orders, billing) = await _CreateOrdersAndBillingAsync();
        using var dead = _BuildHost(orders, billing, _RelaySoon, setupResources: false);
        await _InitializeAllOutboxesAsync(dead);
        await _PublishAsync<OrdersOutboxDbContext>(dead.Services, "orders-later", delay: TimeSpan.FromDays(1));
        var marker = $"billing-{Guid.NewGuid():N}";
        await _PublishAsync<BillingOutboxDbContext>(dead.Services, marker);
        using var host = _BuildHost(orders, billing, _RelaySoon, setupResources: false);
        var defaultOutbox = host.Services.GetRequiredService<MessagingOutboxes>().Primary!;
        var ordersBefore = await _ReadPublishedViewsAsync(defaultOutbox);
        (await ReadPublishedAsync(billing.ConnectionString))
            .Should()
            .ContainSingle(row => row.Contains(marker))
            .Which.StatusName.Should()
            .NotBe("Succeeded");

        // when
        await _StartAsync(host);

        // then — the other host sends it once, from the outbox it was committed to
        var inbox = host.Services.GetRequiredService<ProbeInbox>();
        await inbox.WaitAsync(marker, _DeliveryTimeout, AbortToken);
        await _WaitForStatusAsync(billing.ConnectionString, marker, "Succeeded");
        inbox.Count(marker).Should().Be(1);
        dead.Services.GetRequiredService<ProbeInbox>().Count(marker).Should().Be(0);
        (await ReadPublishedAsync(billing.ConnectionString)).Should().ContainSingle();
        ordersBefore.Should().ContainSingle();
        (await _ReadPublishedViewsAsync(defaultOutbox)).Should().BeEquivalentTo(ordersBefore);
        await host.StopAsync(AbortToken);
    }

    [Fact]
    [Guarantee("MSG-PUB-13")]
    public async Task should_relay_a_named_outbox_row_from_another_host_when_its_host_died_while_sending()
    {
        // given — a host whose billing relay claimed two messages and reserved a send for each. It dies during the
        // first send, so that lease is renewed no more; the second stands for a send a live host still renews
        var (orders, billing) = await _CreateOrdersAndBillingAsync();
        using var first = _BuildHost(orders, billing, _RelaySoon, setupResources: false);
        await _InitializeAllOutboxesAsync(first);
        await _PublishAsync<OrdersOutboxDbContext>(first.Services, "orders-later", delay: TimeSpan.FromDays(1));
        var orphaned = $"orphaned-{Guid.NewGuid():N}";
        var inFlight = $"in-flight-{Guid.NewGuid():N}";
        await _PublishAsync<BillingOutboxDbContext>(first.Services, orphaned);
        await _PublishAsync<BillingOutboxDbContext>(first.Services, inFlight);
        var billingOutbox = first.Services.GetRequiredService<MessagingOutboxes>().Secondaries.Single().Storage;
        await _StartSendingAsync(billingOutbox, orphaned, inFlight);
        using var host = _BuildHost(orders, billing, _RelaySoon, setupResources: false);
        var defaultOutbox = host.Services.GetRequiredService<MessagingOutboxes>().Primary!;
        var ordersBefore = await _ReadPublishedViewsAsync(defaultOutbox);

        // when
        await _StartAsync(host);

        // then — the other host sends the orphaned message once, from the outbox it was committed to
        var inbox = host.Services.GetRequiredService<ProbeInbox>();
        await inbox.WaitAsync(orphaned, _DeliveryTimeout, AbortToken);
        await _WaitForStatusAsync(billing.ConnectionString, orphaned, "Succeeded");
        inbox.Count(orphaned).Should().Be(1);

        // and — it leaves the message whose lease still lasts, although that one fell due at the same time
        inbox.Count(inFlight).Should().Be(0, "its host still holds the lease");
        var billingRows = await ReadPublishedAsync(billing.ConnectionString);
        billingRows.Should().HaveCount(2);
        billingRows.Single(row => row.Contains(inFlight)).StatusName.Should().NotBe("Succeeded");
        ordersBefore.Should().ContainSingle();
        (await _ReadPublishedViewsAsync(defaultOutbox)).Should().BeEquivalentTo(ordersBefore);
        await host.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_export_an_outbox_schema_that_creates_its_tables_on_an_empty_database()
    {
        // given — a host with an additional outbox whose database is still empty
        var (orders, billing) = await _CreateOrdersAndBillingAsync();
        using var host = _BuildHost(orders, billing, setupResources: false);
        var runner = host.Services.GetRequiredService<SchemaRunner>();
        var outboxContribution = runner.Contributions.Single(c => c.ExportOnly);

        // when
        var script = runner.ExportScript(outboxContribution.Dialect);
        await ExecuteScriptAsync(billing.ConnectionString, script);

        // then — the script carries the outbox's steps, and the outbox's own runner finds them all applied
        script.Should().Contain($"-- {outboxContribution.Feature}/");
        (await ReadPublishedAsync(billing.ConnectionString)).Should().BeEmpty();
        var outbox = host.Services.GetRequiredService<MessagingOutboxes>().Secondaries.Single();
        await outbox.Initializer.InitializeAsync(AbortToken);
    }

    [Fact]
    public async Task should_sample_the_backlog_of_each_outbox_tagged_with_its_database()
    {
        // given — rows committed while the host is stopped, so none is relayed: one on the primary, two on billing
        var (orders, billing) = await _CreateOrdersAndBillingAsync();
        using var host = _BuildHost(orders, billing, setup =>
            setup.Options.BacklogSamplingInterval = TimeSpan.FromMinutes(5)
        );
        await _InitializeAllOutboxesAsync(host);
        await _PublishAsync<OrdersOutboxDbContext>(host.Services, $"orders-{Guid.NewGuid():N}");
        await _PublishAsync<BillingOutboxDbContext>(host.Services, $"billing-{Guid.NewGuid():N}");
        await _PublishAsync<BillingOutboxDbContext>(host.Services, $"billing-{Guid.NewGuid():N}");
        var sampler = host.Services.GetRequiredService<BacklogSamplingProcessor>();

        // when
        await sampler.SampleAsync(AbortToken);

        // then — the primary reports both of its tables, the additional outbox only its published one
        sampler
            .Measurements.Select(measurement =>
                (
                    Direction: tagValue(measurement, MessagingMetrics.TagPersistenceType),
                    Database: tagValue(measurement, MessagingMetrics.TagDbNamespace),
                    measurement.Pending
                )
            )
            .Should()
            .BeEquivalentTo([
                (MessagingMetrics.PersistenceTypePublish, orders.Name, 1L),
                (MessagingMetrics.PersistenceTypeConsume, orders.Name, 0L),
                (MessagingMetrics.PersistenceTypePublish, billing.Name, 2L),
            ]);

        static string? tagValue(BacklogMeasurement measurement, string key) =>
            measurement.Tags.SingleOrDefault(tag => string.Equals(tag.Key, key, StringComparison.Ordinal)).Value
            as string;
    }

    [Fact]
    public async Task should_stamp_and_read_changes_of_a_row_through_its_outboxs_storage()
    {
        // given
        var (orders, billing) = await _CreateOrdersAndBillingAsync();
        using var host = _BuildHost(orders, billing);
        await _StartAsync(host);
        var outboxes = host.Services.GetRequiredService<MessagingOutboxes>();
        var billingStorage = outboxes.Secondaries.Single().Storage;
        var primaryStorage = outboxes.Primary!;
        var billingStart = await billingStorage.GetMessageChangeStartCursorAsync(AbortToken);
        var primaryStart = await primaryStorage.GetMessageChangeStartCursorAsync(AbortToken);
        var marker = $"changes-{Guid.NewGuid():N}";

        // when: a row is committed in the outbox's database and relayed to Succeeded
        await _PublishAsync<BillingOutboxDbContext>(host.Services, marker);
        await _WaitForStatusAsync(billing.ConnectionString, marker, "Succeeded");
        var billingChanges = await _ReadAllChangesAsync(billingStorage, billingStart);
        var primaryChanges = await _ReadAllChangesAsync(primaryStorage, primaryStart);

        // then: the outbox's storage returns the row's changes, ending with its terminal state; the primary does not
        var monitoring = billingStorage.GetMonitoringApi();
        Guid? rowId = null;
        foreach (var change in billingChanges.Where(c => c.Kind == MessageChangeKind.Published))
        {
            var row = await monitoring.GetPublishedMessageAsync(change.Id, AbortToken);
            if (row?.Content.Contains(marker, StringComparison.Ordinal) is true)
            {
                rowId = change.Id;
            }
        }

        rowId.Should().NotBeNull("the outbox's change read returns the row committed in its database");
        billingChanges.Should().NotContain(c => c.Kind == MessageChangeKind.Received, "an outbox has no inbox");
        billingChanges.Last(c => c.Id == rowId).Status.Should().Be(StatusName.Succeeded);
        primaryChanges.Should().NotContain(c => c.Id == rowId);
        await host.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_answer_empty_for_received_reads_and_refuse_operator_writes_on_an_additional_outbox()
    {
        // given — rows committed while the host is stopped, so none is relayed: one pending, one delayed
        var (orders, billing) = await _CreateOrdersAndBillingAsync();
        using var host = _BuildHost(orders, billing);
        await _InitializeAllOutboxesAsync(host);
        await _PublishAsync<BillingOutboxDbContext>(host.Services, $"billing-pending-{Guid.NewGuid():N}");
        await _PublishAsync<BillingOutboxDbContext>(
            host.Services,
            $"billing-delayed-{Guid.NewGuid():N}",
            delay: TimeSpan.FromDays(1)
        );

        var billingStorage = host.Services.GetRequiredService<MessagingOutboxes>().Secondaries.Single().Storage;
        var monitoring = billingStorage.GetMonitoringApi();
        var inboxOperations = billingStorage.GetInboxOperationsApi();
        var scheduledOperations = billingStorage.GetScheduledDeliveryOperationsApi();
        var authorization = new OperatorAuthorizationContext(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "outbox-operator")], "test"))
        );

        // when / then — backlog and statistics read published rows and report zeros for received
        var backlog = await monitoring.GetBacklogAsync(AbortToken);
        backlog.PublishedPending.Should().Be(1);
        backlog.OldestPublishedPendingAge.Should().NotBeNull();
        backlog.ReceivedPending.Should().Be(0);
        backlog.OldestReceivedPendingAge.Should().BeNull();

        var statistics = await monitoring.GetStatisticsAsync(AbortToken);
        statistics.PublishedDelayed.Should().Be(1);
        statistics.ReceivedSucceeded.Should().Be(0);
        statistics.ReceivedFailed.Should().Be(0);
        statistics.ReceivedPendingRetry.Should().Be(0);

        // received-table monitoring reads answer empty without querying a missing table
        (await monitoring.GetReceivedMessageAsync(Guid.NewGuid(), AbortToken)).Should().BeNull();
        (await monitoring.GetReceivedMessagesAsync([Guid.NewGuid()], AbortToken)).Should().BeEmpty();

        var receivedMessages = await monitoring.GetMessagesAsync(
            new MessageQuery
            {
                MessageType = MessageType.Subscribe,
                CurrentPage = 2,
                PageSize = 15,
            },
            AbortToken
        );
        receivedMessages.Items.Should().BeEmpty();
        receivedMessages.Index.Should().Be(2);
        receivedMessages.Size.Should().Be(15);
        receivedMessages.TotalItems.Should().Be(0);

        var unknownLane = await monitoring.GetUnknownLaneMessagesAsync(
            new UnknownLaneMessageQuery
            {
                MessageType = MessageType.Subscribe,
                CurrentPage = 2,
                PageSize = 15,
            },
            AbortToken
        );
        unknownLane.Items.Should().BeEmpty();
        unknownLane.Index.Should().Be(1);
        unknownLane.Size.Should().Be(15);
        unknownLane.TotalItems.Should().Be(0);

        var listed = await monitoring.ListMessagesAsync(
            new MessageListQuery { MessageType = MessageType.Subscribe },
            after: null,
            pageSize: 10,
            AbortToken
        );
        listed.Items.Should().BeEmpty();
        listed.Next.Should().BeNull();

        (
            await monitoring.CountMessagesAsync(
                new MessageListQuery { MessageType = MessageType.Subscribe },
                cap: 100,
                AbortToken
            )
        )
            .Should()
            .Be(new MessageCount(0, Capped: false));

        (await monitoring.GetFailureGroupsAsync(MessageType.Subscribe, cancellationToken: AbortToken))
            .Should()
            .BeEmpty();
        (await monitoring.GetReceivedFailedCountAsync(AbortToken)).Should().Be(0);
        (await monitoring.GetReceivedSucceededCountAsync(AbortToken)).Should().Be(0);

        var hourlySucceeded = await monitoring.GetHourlySucceededJobsAsync(MessageType.Subscribe, AbortToken);
        hourlySucceeded.Should().HaveCount(24);
        hourlySucceeded.Values.Should().AllSatisfy(count => count.Should().Be(0));

        var hourlyFailed = await monitoring.GetHourlyFailedJobsAsync(MessageType.Subscribe, AbortToken);
        hourlyFailed.Should().HaveCount(24);
        hourlyFailed.Values.Should().AllSatisfy(count => count.Should().Be(0));

        (
            await ((IStorageIdMonitoringApi)monitoring).GetMessageViewsAsync(
                MessageType.Subscribe,
                [Guid.NewGuid()],
                AbortToken
            )
        )
            .Should()
            .BeEmpty();
        (
            await monitoring.GetCorrelatedMessagesAsync(
                new MessageTraceQuery { CorrelationId = "corr-1", Limit = 10 },
                AbortToken
            )
        )
            .Received.Should()
            .BeEmpty();

        // inbox generation reads answer empty
        var inboxPage = await inboxOperations.QueryAsync(
            new InboxGenerationQuery { CurrentPage = 1, PageSize = 15 },
            authorization,
            AbortToken
        );
        inboxPage.Items.Should().BeEmpty();
        inboxPage.Index.Should().Be(1);
        inboxPage.Size.Should().Be(15);
        inboxPage.TotalItems.Should().Be(0);

        // operator writes that require the operator ledger are refused with NotSupportedException
        var inboxRequest = new InboxOperationRequest(
            Guid.NewGuid(),
            Guid.NewGuid(),
            StatusName.Succeeded,
            "additional outbox check",
            authorization
        );
        await FluentActions
            .Awaiting(() => inboxOperations.HoldAsync(inboxRequest, AbortToken).AsTask())
            .Should()
            .ThrowAsync<NotSupportedException>();
        await FluentActions
            .Awaiting(() => inboxOperations.ReleaseHoldAsync(inboxRequest, AbortToken).AsTask())
            .Should()
            .ThrowAsync<NotSupportedException>();
        await FluentActions
            .Awaiting(() => inboxOperations.ForceReprocessAsync(inboxRequest, AbortToken).AsTask())
            .Should()
            .ThrowAsync<NotSupportedException>();
        await FluentActions
            .Awaiting(() => inboxOperations.PurgeAsync(inboxRequest, AbortToken).AsTask())
            .Should()
            .ThrowAsync<NotSupportedException>();

        var scheduledRequest = new ScheduledDeliveryOperationRequest(
            Guid.NewGuid(),
            Guid.NewGuid(),
            new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
            "additional outbox check",
            authorization
        );
        await FluentActions
            .Awaiting(() => scheduledOperations.RevokeAsync(scheduledRequest, AbortToken).AsTask())
            .Should()
            .ThrowAsync<NotSupportedException>();
        await FluentActions
            .Awaiting(() => scheduledOperations.DispatchNowAsync(scheduledRequest, AbortToken).AsTask())
            .Should()
            .ThrowAsync<NotSupportedException>();
    }

    private IHost _BuildHost(
        TestDatabase primary,
        TestDatabase billing,
        Action<MessagingSetupBuilder>? configureAdditional = null,
        string? shippingConnectionString = null,
        bool setupResources = true,
        bool rehearses = false
    )
    {
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        var services = builder.Services;
        services.AddLogging();

        if (setupResources)
        {
            services.AddDeployStepsOnStartup(o => o.Seed = false);
        }

        if (rehearses)
        {
            // The test projects turn the rehearsal off for the whole process.
            services.Configure<UnitOfWorkRehearsalOptions>(options => options.Enabled = true);
        }

        services.AddSingleton<ProbeInbox>();
        services.AddDbContext<OrdersOutboxDbContext>(options => UseDatabase(options, primary.ConnectionString));
        services.AddDbContext<BillingOutboxDbContext>(options => UseDatabase(options, billing.ConnectionString));
        if (shippingConnectionString is not null)
        {
            services.AddDbContext<ShippingOutboxDbContext>(options => UseDatabase(options, shippingConnectionString));
        }

        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            UsePrimaryStorage<OrdersOutboxDbContext>(setup);
            UseOutboxStorage<BillingOutboxDbContext>(setup.AddOutbox("billing"));
            configureAdditional?.Invoke(setup);
            setup.AddModule<AdditionalOutboxTestsModule>();
        });
        services.ConfigureMessaging(messaging => messaging.Message(OutboxProbe.Topic, MessageLanes.Bus));

        return builder.Build();
    }

    private async Task<(TestDatabase Orders, TestDatabase Billing)> _CreateOrdersAndBillingAsync() =>
        (await _CreateDatabaseAsync("orders"), await _CreateDatabaseAsync("billing"));

    // Reads changes until two reads in a row return a short page, so every row committed before them is seen.
    private static async Task<List<MessageChange>> _ReadAllChangesAsync(
        IDataStorage storage,
        MessageChangeCursor cursor
    )
    {
        List<MessageChange> changes = [];
        var shortReads = 0;
        for (var read = 0; read < 100 && shortReads < 2; read++)
        {
            var page = await storage.GetMessageChangesAsync(
                cursor,
                MessageChangeCursor.DefaultOverlapWindow,
                500,
                AbortToken
            );
            changes.AddRange(page.Changes);
            cursor = page.Cursor;
            shortReads = page.Changes.Count < 500 ? shortReads + 1 : 0;
        }

        return changes;
    }

    // The bootstrapper is a background service, so the host's start returns before schema initialization ends;
    // joining its bootstrap waits for the primary and for one initialization attempt of every additional outbox.
    private async Task _StartAsync(IHost host)
    {
        await host.StartAsync(AbortToken);
        await host.Services.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
    }

    private async Task _InitializeAllOutboxesAsync(IHost host)
    {
        // The deploy step: creates the primary's and every additional outbox's tables, which the initializers verify.
        await host.Services.ProvisionResourcesAsync(AbortToken);
        foreach (var outbox in host.Services.GetRequiredService<MessagingOutboxes>().Secondaries)
        {
            await outbox.Initializer.InitializeAsync(AbortToken);
        }
    }

    private async Task _PublishAsync<TContext>(
        IServiceProvider services,
        string marker,
        Action? afterPublish = null,
        TimeSpan? delay = null
    )
        where TContext : DbContext
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TContext>();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();
        await factory.RunAsync(
            db,
            async (unit, ct) =>
            {
                await unit.Outbox.PublishAsync(
                    OutboxProbe.Topic,
                    new OutboxProbe(marker),
                    new OutboxOptions { Delay = delay },
                    ct
                );
                afterPublish?.Invoke();
            },
            cancellationToken: AbortToken
        );
    }

    // A committed row falls due for the relay after a second, and the relay polls twice a second.
    private static void _RelaySoon(MessagingSetupBuilder setup)
    {
        setup.Options.RetryPolicy.InitialDispatchGrace = TimeSpan.FromSeconds(1);
        setup.Options.RetryProcessor.BaseInterval = TimeSpan.FromMilliseconds(500);
        setup.Options.RetryProcessor.AdaptivePolling = false;
    }

    /// <summary>
    /// Claims both rows the way the relay does and reserves a send for each. The orphaned row's last renewal leaves it
    /// a few seconds of lease, so the test does not wait out the send timeout; the other row's lease outlasts the test.
    /// </summary>
    private static async Task _StartSendingAsync(IDataStorage outbox, string orphaned, string inFlight)
    {
        var claimed = new List<MediumMessage>();
        await Eventually.UntilAsync(
            async token =>
            {
                claimed.AddRange(await outbox.GetPublishedMessagesOfNeedRetryAsync(MessageLane.Bus, token));
                return claimed.Count == 2;
            },
            timeout: _DeliveryTimeout,
            interval: TimeSpan.FromMilliseconds(200),
            cancellationToken: AbortToken
        );

        foreach (var marker in new[] { inFlight, orphaned })
        {
            var row = claimed.Single(message => message.Content.Contains(marker, StringComparison.Ordinal));
            row.InlineAttempts++;
            (await outbox.ReservePublishAttemptAsync(row, originalInlineAttempts: 0, AbortToken)).Should().BeTrue();
            var lease = string.Equals(marker, inFlight, StringComparison.Ordinal)
                ? TimeSpan.FromMinutes(10)
                : TimeSpan.FromSeconds(5);
            (await outbox.RenewPublishLeaseAsync(row, lease, AbortToken)).Should().BeTrue();
        }
    }

    private static async Task<IReadOnlyList<MessageView>> _ReadPublishedViewsAsync(IDataStorage outbox)
    {
        var page = await outbox
            .GetMonitoringApi()
            .GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Publish,
                    CurrentPage = 0,
                    PageSize = 100,
                },
                AbortToken
            );

        return page.Items;
    }

    private Task _WaitForStatusAsync(string connectionString, string marker, string status) =>
        Eventually.UntilAsync(
            async _ =>
            {
                var rows = await ReadPublishedAsync(connectionString);
                return rows.Any(row =>
                    row.Contains(marker) && string.Equals(row.StatusName, status, StringComparison.Ordinal)
                );
            },
            timeout: _DeliveryTimeout,
            interval: TimeSpan.FromMilliseconds(200),
            cancellationToken: AbortToken
        );

    private async Task<TestDatabase> _CreateDatabaseAsync(string role)
    {
        var name = NewDatabaseName(role);
        var connectionString = await CreateDatabaseAsync(name);
        _databases.Add(name);

        return new TestDatabase(name, connectionString);
    }

    private sealed record TestDatabase(string Name, string ConnectionString);

    /// <summary>A published row as the conformance tests read it back.</summary>
    public sealed record PublishedRow(string? Content, string StatusName)
    {
        public bool Contains(string marker) => Content?.Contains(marker, StringComparison.Ordinal) is true;
    }

    public sealed record OutboxProbe(string Marker)
    {
        public static readonly CommittedTopic<OutboxProbe> Topic = new("tests.additional-outbox.probe");
    }

    public sealed class OutboxProbeConsumer(ProbeInbox inbox) : IConsume<OutboxProbe>
    {
        public ValueTask<Result> ConsumeAsync(ConsumeContext<OutboxProbe> context, CancellationToken cancellationToken)
        {
            inbox.Record(context.Message.Marker);

            return ValueTask.FromResult(Result.Success);
        }
    }

    public sealed class ProbeInbox
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _received = new(StringComparer.Ordinal);

        private readonly ConcurrentDictionary<string, int> _counts = new(StringComparer.Ordinal);

        public void Record(string marker)
        {
            _counts.AddOrUpdate(marker, 1, static (_, count) => count + 1);
            _Get(marker).TrySetResult();
        }

        /// <summary>How many times the handler ran for <paramref name="marker"/>.</summary>
        public int Count(string marker) => _counts.GetValueOrDefault(marker);

        public Task WaitAsync(string marker, TimeSpan timeout, CancellationToken cancellationToken) =>
            _Get(marker).Task.WaitAsync(timeout, cancellationToken);

        private TaskCompletionSource _Get(string marker) =>
            _received.GetOrAdd(marker, static _ => new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            ));
    }

    /// <summary>The primary storage's database.</summary>
    public sealed class OrdersOutboxDbContext(DbContextOptions<OrdersOutboxDbContext> options) : DbContext(options);

    /// <summary>A database with an additional outbox.</summary>
    public sealed class BillingOutboxDbContext(DbContextOptions<BillingOutboxDbContext> options) : DbContext(options);

    /// <summary>A database with or without an additional outbox, depending on the test.</summary>
    public sealed class ShippingOutboxDbContext(DbContextOptions<ShippingOutboxDbContext> options) : DbContext(options);
}

/// <summary>The consumer every <see cref="AdditionalOutboxConformanceTests"/> host registers.</summary>
public sealed class AdditionalOutboxTestsModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddTopic(AdditionalOutboxConformanceTests.OutboxProbe.Topic);

        catalog.AddBusConsumer<
            AdditionalOutboxConformanceTests.OutboxProbeConsumer,
            AdditionalOutboxConformanceTests.OutboxProbe
        >(
            "tests.additional-outbox.consumer",
            everyInstance: false,
            TestConsumerDispatch.FromServices<
                AdditionalOutboxConformanceTests.OutboxProbeConsumer,
                AdditionalOutboxConformanceTests.OutboxProbe
            >()
        );
    }
}
