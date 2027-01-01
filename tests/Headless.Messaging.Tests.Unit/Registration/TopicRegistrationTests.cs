// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Transactions;
using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Registration;

/// <summary>
/// A host knows one topic per message type. A consumer takes its name from there and never from the type, so a host
/// whose consumer has no topic, or whose modules disagree about one, is refused at start.
/// </summary>
public sealed class TopicRegistrationTests : TestBase
{
    [Fact]
    public void should_refuse_a_consumer_whose_message_has_no_topic_and_say_which_line_to_add()
    {
        // given
        using var provider = _BuildProvider(setup => setup.AddModule<ShipmentConsumerModule>());

        // when
        var act = () => provider.GetRequiredService<IConsumerServiceSelector>().SelectCandidates();

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                $"*'{ShipmentConsumerModule.Identity}'*{typeof(ShipmentProjection).FullName}*"
                    + $"{typeof(ShipmentConsumerModule).FullName}*{typeof(ShipmentSent).FullName}*"
                    + "public static readonly CommittedTopic<ShipmentSent> ShipmentSent = new(*"
            );
    }

    [Fact]
    public void should_name_the_module_to_add_when_the_project_of_the_message_has_one()
    {
        // given a message of a framework package, whose module only the package can name, and one with a public module
        MissingTopic
            .DescribeFix(typeof(ShipmentSent))
            .Should()
            .Be(
                "If a project already declares one, add that project's module. If none does, declare it in the project that "
                    + "owns the type, or beside the consumer when another service publishes it under that name: "
                    + "public static readonly CommittedTopic<ShipmentSent> ShipmentSent = new(\"the.name\");"
            );
        MissingTopic
            .DescribeFix(typeof(Headless.Messaging.GeneratedModuleFixture.OrderPlaced))
            .Should()
            .StartWith(
                "If a project already declares one, add that project's module, with "
                    + $"services.AddModule<{typeof(Headless.Messaging.GeneratedModuleFixture.OrderPlaced).Assembly.GetName().Name}.FixtureModule>(). If none"
            );
    }

    [Theory]
    [InlineData(typeof(ShipmentSent[]), "CommittedTopic<ShipmentSent[]> ShipmentSent")]
    [InlineData(typeof(List<ShipmentSent>), "CommittedTopic<List<ShipmentSent>> List")]
    public void should_write_the_line_as_csharp_for_a_message_with_other_types_in_it(Type message, string expected)
    {
        MissingTopic.DescribeFix(message).Should().EndWith($"public static readonly {expected} = new(\"the.name\");");
    }

    [Fact]
    public void should_name_every_consumer_without_a_topic_in_one_failure()
    {
        // given
        using var provider = _BuildProvider(setup =>
            setup.AddModule<ShipmentConsumerModule>().AddModule<ReturnConsumerModule>()
        );

        // when
        var act = () => provider.GetRequiredService<IConsumerServiceSelector>().SelectCandidates();

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage($"*{ShipmentConsumerModule.Identity}*")
            .WithMessage($"*{ReturnConsumerModule.Identity}*");
    }

    [Fact]
    public void should_subscribe_under_the_name_a_topic_from_another_module_states()
    {
        // given: the consumer's module declares no topic; the module of the project that owns the message does
        using var provider = _BuildProvider(setup =>
            setup.AddModule<ShipmentConsumerModule>().AddModule<ShipmentContractsModule>()
        );

        // when
        var descriptor = provider.GetRequiredService<IConsumerServiceSelector>().SelectCandidates().Single();

        // then
        descriptor.MessageName.Should().Be("shipping.sent");
        descriptor.MessageContractVersion.Should().Be("1");
    }

    [Fact]
    public void should_put_the_host_prefix_before_the_topic_name()
    {
        // given
        using var provider = _BuildProvider(setup =>
        {
            setup.Options.MessageNamePrefix = "acme";
            setup.AddModule<ShipmentConsumerModule>().AddModule<ShipmentContractsModule>();
        });

        // when
        var descriptor = provider.GetRequiredService<IConsumerServiceSelector>().SelectCandidates().Single();

        // then
        descriptor.MessageName.Should().Be("acme.shipping.sent");
    }

    [Fact]
    public void should_accept_the_same_topic_from_two_modules()
    {
        // given
        using var provider = _BuildProvider(setup =>
            setup
                .AddModule<ShipmentConsumerModule>()
                .AddModule<ShipmentContractsModule>()
                .AddModule<SameShipmentContractsModule>()
        );

        // when
        var descriptor = provider.GetRequiredService<IConsumerServiceSelector>().SelectCandidates().Single();

        // then
        descriptor.MessageName.Should().Be("shipping.sent");
    }

    [Fact]
    public void should_refuse_two_names_for_one_message_type_and_show_both_fields()
    {
        // given
        using var provider = _BuildProvider(setup =>
            setup.AddModule<ShipmentContractsModule>().AddModule<RenamedShipmentContractsModule>()
        );

        // when
        var act = () => provider.GetRequiredService<IConsumerServiceSelector>().SelectCandidates();

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "*has two topics: CommittedTopic<ShipmentSent>(\"shipping.sent\") in ShipmentTopics.Sent and "
                    + "CommittedTopic<ShipmentSent>(\"shipping.sent-v2\") in ShipmentTopics.Renamed*"
            );
    }

    [Fact]
    public void should_refuse_a_committed_and_a_signal_topic_for_one_message_type_under_one_name()
    {
        // given: one publisher would save the message with its data while the other could lose it
        using var provider = _BuildProvider(setup =>
            setup.AddModule<ShipmentContractsModule>().AddModule<SignalShipmentContractsModule>()
        );

        // when
        var act = () => provider.GetRequiredService<IConsumerServiceSelector>().SelectCandidates();

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "*CommittedTopic<ShipmentSent>(\"shipping.sent\")*SignalTopic<ShipmentSent>(\"shipping.sent\")*"
            );
    }

    [Fact]
    public void should_refuse_a_contract_that_disagrees_with_the_topic_of_a_module()
    {
        // given
        using var provider = _BuildProvider(
            setup => setup.AddModule<ShipmentContractsModule>(),
            services =>
                services.ConfigureMessaging(messaging => messaging.Message(ShipmentTopics.Renamed, MessageLanes.Bus))
        );

        // when
        var act = () => provider.GetRequiredService<IConsumerServiceSelector>().SelectCandidates();

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage("*has two topics*");
    }

    [Fact]
    public async Task should_refuse_two_message_types_whose_topics_have_one_name()
    {
        // given: no contract and no consumer of the second type, so only the topics state the clash
        await using var provider = _BuildProvider(setup =>
            setup
                .AddModule<ShipmentConsumerModule>()
                .AddModule<ShipmentContractsModule>()
                .AddModule<ReturnUnderShipmentNameModule>()
        );

        // when
        var act = () => provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // then
        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage(
                $"*'shipping.sent'*multiple message types*{typeof(ReturnAsked).FullName}*{typeof(ShipmentSent).FullName}*"
            );
    }

    [Fact]
    public async Task should_refuse_a_topic_inside_the_reply_namespace_on_a_host_that_only_publishes_it()
    {
        // given: the host prefix is what moves the name into the reserved namespace
        await using var provider = _BuildProvider(setup =>
        {
            setup.Options.MessageNamePrefix = "headless.reply";
            setup.AddModule<ShipmentContractsModule>();
        });

        // when
        var act = () => provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // then
        await act.Should()
            .ThrowAsync<MessagingConfigurationException>()
            .WithMessage("*'headless.reply.shipping.sent'*reserved reply namespace*");
    }

    [Fact]
    public async Task should_refuse_an_integration_event_whose_type_has_no_topic()
    {
        // given
        await using var provider = _BuildProvider(_ => { });

        // when
        var act = () => _PublishByTypeAsync(provider, new ShipmentSent("S-1"));

        // then
        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{typeof(ShipmentSent).FullName}*knows no topic*CommittedTopic<ShipmentSent>*");
    }

    [Fact]
    public async Task should_refuse_an_integration_event_whose_topic_is_a_signal()
    {
        // given
        await using var provider = _BuildProvider(setup => setup.AddModule<SignalShipmentContractsModule>());

        // when
        var act = () => _PublishByTypeAsync(provider, new ShipmentSent("S-1"));

        // then
        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*SignalTopic<ShipmentSent>(\"shipping.sent\")*Declare it as a CommittedTopic*");
    }

    [Fact]
    public async Task should_store_an_integration_event_under_the_name_of_its_committed_topic()
    {
        // given
        await using var provider = _BuildProvider(setup => setup.AddModule<ShipmentContractsModule>());

        // when
        await _PublishByTypeAsync(provider, new ShipmentSent("S-1"));

        // then
        (await _PublishedRowsAsync(provider)).Should().ContainSingle().Which.Name.Should().Be("shipping.sent");
    }

    [Fact]
    public async Task should_store_a_committed_message_enqueued_without_a_unit_on_a_host_that_sends_directly()
    {
        // given: the host's default mode would skip storage and break what a committed topic states
        await using var provider = _BuildProvider(setup =>
        {
            setup.Options.DefaultDeliveryMode = DeliveryMode.Direct;
            setup.AddModule<ShipmentContractsModule>();
        });

        // when
        await provider
            .GetRequiredService<ICommittedQueue>()
            .EnqueueAsync(ShipmentTopics.Sent, new ShipmentSent("S-1"), new QueueOptions(), AbortToken);

        // then
        (await _PublishedRowsAsync(provider)).Should().ContainSingle().Which.Name.Should().Be("shipping.sent");
    }

    [Fact]
    public async Task should_refuse_a_message_of_a_derived_type_before_it_is_stored()
    {
        // given
        await using var provider = _BuildProvider(_ => { });
        var topic = SignalTopic.FromRuntimeName<ReturnAsked>("shipping.return-asked");

        // when
        var act = () =>
            provider.GetRequiredService<IBus>().PublishAsync(topic, new UrgentReturnAsked("R-1", 2), AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentException>().WithMessage($"*{typeof(UrgentReturnAsked).FullName}*");
        (await _PublishedRowsAsync(provider)).Should().BeEmpty();
    }

    private static Task _PublishByTypeAsync(IServiceProvider provider, ShipmentSent message) =>
        provider
            .GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync(
                async (unit, cancellationToken) =>
                {
                    await using var batch = new OutboxStoreBatch(provider.GetRequiredService<MessagePublisher>(), unit);
                    await batch.PublishAsync(message, options: null, cancellationToken);
                    await batch.FlushAsync(cancellationToken);
                },
                AbortToken
            );

    private static ServiceProvider _BuildProvider(
        Action<MessagingSetupBuilder> configure,
        Action<IServiceCollection>? configureServices = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
            configure(setup);
        });
        configureServices?.Invoke(services);

        return services.BuildServiceProvider();
    }

    private static async Task<IReadOnlyList<MessageView>> _PublishedRowsAsync(IServiceProvider provider)
    {
        var page = await provider
            .GetRequiredService<IDataStorage>()
            .GetMonitoringApi()
            .GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Publish,
                    CurrentPage = 0,
                    PageSize = 20,
                },
                AbortToken
            );

        return page.Items;
    }
}

public sealed record ShipmentSent(string Id);

public record ReturnAsked(string Id);

public sealed record UrgentReturnAsked(string Id, int Hours) : ReturnAsked(Id);

// Built at run time: a second constant topic for one type in one project is a build error, which is what these modules
// stand for across projects.
internal static class ShipmentTopics
{
    public static readonly CommittedTopic<ShipmentSent> Sent = CommittedTopic.FromRuntimeName<ShipmentSent>(
        "shipping.sent"
    );

    public static readonly CommittedTopic<ShipmentSent> Renamed = CommittedTopic.FromRuntimeName<ShipmentSent>(
        "shipping.sent-v2"
    );

    public static readonly SignalTopic<ShipmentSent> Signal = SignalTopic.FromRuntimeName<ShipmentSent>(
        "shipping.sent"
    );
}

public sealed class ShipmentProjection : IConsume<ShipmentSent>
{
    public ValueTask<Result> ConsumeAsync(ConsumeContext<ShipmentSent> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}

public sealed class ReturnProjection : IConsume<ReturnAsked>
{
    public ValueTask<Result> ConsumeAsync(ConsumeContext<ReturnAsked> context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}

public sealed class ShipmentConsumerModule : IMessagingModule
{
    public const string Identity = "shipments.projection";

    public static void Register(MessagingCatalogBuilder catalog) =>
        catalog.AddQueueConsumer<ShipmentProjection, ShipmentSent>(Identity, static (_, _, _) => default);
}

public sealed class ReturnConsumerModule : IMessagingModule
{
    public const string Identity = "returns.projection";

    public static void Register(MessagingCatalogBuilder catalog) =>
        catalog.AddQueueConsumer<ReturnProjection, ReturnAsked>(Identity, static (_, _, _) => default);
}

public sealed class ShipmentContractsModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog) => catalog.AddTopic(ShipmentTopics.Sent);
}

public sealed class SameShipmentContractsModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog) => catalog.AddTopic(ShipmentTopics.Sent);
}

public sealed class RenamedShipmentContractsModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog) => catalog.AddTopic(ShipmentTopics.Renamed);
}

public sealed class ReturnUnderShipmentNameModule : IMessagingModule
{
    private static readonly SignalTopic<ReturnAsked> _Topic = SignalTopic.FromRuntimeName<ReturnAsked>("shipping.sent");

    public static void Register(MessagingCatalogBuilder catalog) => catalog.AddTopic(_Topic);
}

public sealed class SignalShipmentContractsModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog) => catalog.AddTopic(ShipmentTopics.Signal);
}
