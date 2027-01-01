// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Fixture = Headless.Messaging.GeneratedModuleFixture;

namespace Tests.Registration;

/// <summary>
/// Drives consumers compiled by the real source generator: a module adds the generated module, its
/// consumers register with the identity, lane, and data their attributes declare, and a delivery runs the generated
/// dispatcher through the consume pipeline, which builds the consumer from the delivery's scope.
/// </summary>
public sealed class GeneratedModuleRegistrationTests : TestBase
{
    [Fact]
    public void should_register_each_generated_consumer_with_its_declared_identity_lane_and_data()
    {
        // given
        using var provider = _BuildProvider(services =>
            services.AddHeadlessMessaging(setup => setup.AddModule<Fixture.FixtureModule>())
        );

        // when
        var consumers = _Consumers(provider);

        // then
        consumers.Should().HaveCount(5);
        var projection = consumers.Single(x => x.ConsumerType == typeof(Fixture.InvoiceProjection));
        projection.MessageType.Should().Be<Fixture.InvoiceIssued>();
        projection.Lane.Should().Be(MessageLane.Bus);
        projection.ConsumerIdentity.Should().Be(Fixture.InvoiceProjection.Identity);
        projection.EveryInstance.Should().BeTrue();
        projection.DeclaringModule.Should().Be(typeof(Fixture.FixtureModule).FullName);

        var issue = consumers.Single(x => x.ConsumerType == typeof(Fixture.IssueInvoice));
        issue.MessageType.Should().Be<Fixture.IssueInvoiceCommand>();
        issue.Lane.Should().Be(MessageLane.Queue);
        issue.ConsumerIdentity.Should().Be(Fixture.IssueInvoice.Identity);
        issue.EveryInstance.Should().BeFalse();

        consumers
            .Where(x => x.ConsumerType == typeof(Fixture.LedgerProjection))
            .Select(x => (x.MessageType, x.ConsumerIdentity))
            .Should()
            .BeEquivalentTo([
                (typeof(Fixture.LedgerEntryPosted), Fixture.LedgerProjection.Identity),
                (typeof(Fixture.LedgerEntryReversed), Fixture.LedgerProjection.Identity),
            ]);

        var orders = consumers.Single(x => x.ConsumerType == typeof(Fixture.OrderProjection));
        orders.MessageType.Should().Be<Fixture.OrderPlaced>();
        orders.Lane.Should().Be(MessageLane.Queue);
        orders.ConsumerIdentity.Should().Be(Fixture.OrderProjection.Identity);
        orders.IsBatch.Should().BeTrue();
        orders.Dispatch.Should().BeNull();
        consumers.Where(x => x.ConsumerType != typeof(Fixture.OrderProjection)).Should().OnlyContain(x => !x.IsBatch);
    }

    [Fact]
    public void should_register_a_module_once_when_contributions_and_the_host_add_it_in_any_order()
    {
        // given
        using var provider = _BuildProvider(services =>
        {
            services.ConfigureMessaging(messaging => messaging.AddModule<Fixture.FixtureModule>());
            services.AddHeadlessMessaging(setup => setup.AddModule<Fixture.FixtureModule>());
            services.ConfigureMessaging(messaging =>
                messaging.AddModule<Fixture.FixtureModule>().AddModule<Fixture.FixtureModule>()
            );
        });

        // when
        var consumers = _Consumers(provider);

        // then
        consumers
            .Select(x => x.ConsumerIdentity)
            .Should()
            .BeEquivalentTo(
                Fixture.InvoiceProjection.Identity,
                Fixture.IssueInvoice.Identity,
                Fixture.LedgerProjection.Identity,
                Fixture.LedgerProjection.Identity,
                Fixture.OrderProjection.Identity
            );
    }

    [Fact]
    public void should_register_no_generated_consumer_when_no_module_is_added()
    {
        // given
        using var provider = _BuildProvider(services => services.AddHeadlessMessaging(_ => { }));

        // when
        var consumers = _Consumers(provider);

        // then
        consumers.Should().BeEmpty();
    }

    [Fact]
    public void should_subscribe_every_generated_consumer_under_the_name_of_its_topic()
    {
        // given: the host declares no contract, and this project never states a name
        using var provider = _BuildProvider(services =>
            services.AddHeadlessMessaging(setup => setup.AddModule<Fixture.FixtureModule>())
        );

        // when
        var consumers = _Consumers(provider);

        // then
        consumers
            .Select(x => (x.MessageType, x.MessageName))
            .Should()
            .BeEquivalentTo([
                (typeof(Fixture.InvoiceIssued), "fixture.invoice-issued"),
                (typeof(Fixture.IssueInvoiceCommand), "fixture.issue-invoice-command"),
                (typeof(Fixture.LedgerEntryPosted), "fixture.ledger-entry-posted"),
                (typeof(Fixture.LedgerEntryReversed), "fixture.ledger-entry-reversed"),
                (typeof(Fixture.OrderPlaced), "fixture.order-placed"),
            ]);
    }

    [Fact]
    public void should_take_the_name_and_contract_version_the_message_contract_declares()
    {
        // given
        using var provider = _BuildProvider(services =>
        {
            services.ConfigureMessaging(messaging =>
            {
                messaging.Message(Fixture.FixtureTopics.InvoiceIssued, MessageLanes.Bus, "2");
                messaging.AddModule<Fixture.FixtureModule>();
            });
            services.AddHeadlessMessaging(_ => { });
        });

        // when
        var projection = _Consumers(provider).Single(x => x.ConsumerType == typeof(Fixture.InvoiceProjection));

        // then
        projection.MessageName.Should().Be("fixture.invoice-issued");
        projection.MessageContractVersion.Should().Be("2");
    }

    [Fact]
    public async Task should_dispatch_a_bus_delivery_to_the_generated_consumer_built_from_the_delivery_scope()
    {
        // given
        await using var provider = _BuildProvider(services =>
            services.AddHeadlessMessaging(setup => setup.AddModule<Fixture.FixtureModule>())
        );
        var descriptor = _Descriptor(provider, Fixture.InvoiceProjection.Identity);

        // when
        await provider
            .GetRequiredService<ISubscribeInvoker>()
            .InvokeAsync(_Delivery(descriptor, new Fixture.InvoiceIssued("INV-7")), AbortToken);

        // then
        provider
            .GetRequiredService<Fixture.FixtureProbe>()
            .Calls.Should()
            .Equal("projected INV-7 on Bus", "projection disposed");
    }

    [Fact]
    public async Task should_run_lifecycle_hooks_around_a_queue_delivery_to_the_generated_consumer()
    {
        // given
        await using var provider = _BuildProvider(services =>
            services.AddHeadlessMessaging(setup => setup.AddModule<Fixture.FixtureModule>())
        );
        var descriptor = _Descriptor(provider, Fixture.IssueInvoice.Identity);

        // when
        await provider
            .GetRequiredService<ISubscribeInvoker>()
            .InvokeAsync(_Delivery(descriptor, new Fixture.IssueInvoiceCommand("ORD-3")), AbortToken);

        // then
        provider
            .GetRequiredService<Fixture.FixtureProbe>()
            .Calls.Should()
            .Equal("issue starting", "issued ORD-3 on Queue", "issue stopping");
    }

    [Fact]
    public async Task should_run_lifecycle_hooks_once_around_a_batch_handed_to_the_generated_batch_consumer()
    {
        // given
        await using var provider = _BuildProvider(services =>
            services.AddHeadlessMessaging(setup => setup.AddModule<Fixture.FixtureModule>())
        );
        var descriptor = _Descriptor(provider, Fixture.OrderProjection.Identity);
        var batch = new ConsumeBatchContext<Fixture.OrderPlaced>
        {
            Messages = [_Member(new Fixture.OrderPlaced("ORD-1")), _Member(new Fixture.OrderPlaced("ORD-2"))],
        };

        // when
        descriptor.Dispatch.Should().BeNull();
        (await descriptor.BatchDispatch!(provider, batch, AbortToken)).ThrowIfFailed();

        // then
        provider
            .GetRequiredService<Fixture.FixtureProbe>()
            .Calls.Should()
            .Equal("order batch starting", "projected batch ORD-1,ORD-2", "order batch stopping");
    }

    private static ConsumeContext<Fixture.OrderPlaced> _Member(Fixture.OrderPlaced message) =>
        new()
        {
            Lane = MessageLane.Queue,
            Message = message,
            MessageId = message.OrderId,
            CorrelationId = null,
            Headers = new MessageHeader(new Dictionary<string, string?>(StringComparer.Ordinal)),
            Timestamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            MessageName = "fixture.order-placed",
        };

    private static ServiceProvider _BuildProvider(Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Fixture.FixtureProbe>();
        configure(services);

        return services.BuildServiceProvider();
    }

    // Selecting candidates drains the recorded registrations into the registry, as the bootstrapper does at startup.
    private static IReadOnlyList<ConsumerMetadata> _Consumers(IServiceProvider provider)
    {
        provider.GetRequiredService<IConsumerServiceSelector>().SelectCandidates();
        return provider.GetRequiredService<ConsumerRegistry>().GetAll();
    }

    private static ConsumerExecutorDescriptor _Descriptor(IServiceProvider provider, string identity) =>
        provider
            .GetRequiredService<IConsumerServiceSelector>()
            .SelectCandidates()
            .Single(x => string.Equals(x.ConsumerIdentity, identity, StringComparison.Ordinal));

    private static ConsumerContext _Delivery(ConsumerExecutorDescriptor descriptor, object message)
    {
        var origin = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = "msg-1",
                [Headers.MessageName] = descriptor.MessageName,
            },
            message
        );

        return new ConsumerContext(
            descriptor,
            new MediumMessage
            {
                StorageId = Guid.NewGuid(),
                Origin = origin,
                Content = "{}",
                Lane = descriptor.Lane,
                Added = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            }
        );
    }
}
