// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tests.Helpers;

namespace Tests.Registration;

public sealed class ContributionOrderTests : TestBase
{
    private const string _BeforeIdentity = "tests.contributions.before";
    private const string _AfterIdentity = "tests.contributions.after";

    [Fact]
    public void should_apply_contributions_added_before_and_after_add_headless_messaging()
    {
        // given
        var services = new ServiceCollection();

        // when
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(ContributedBusMessage.Topic, MessageLanes.Bus);
            messaging.AddConsumer<ContributedBusHandler>();
        });
        _AddMessagingHost(services);
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(ContributedQueueMessage.Topic, MessageLanes.Queue);
            messaging.AddConsumer<ContributedQueueHandler>();
        });
        using var provider = services.BuildServiceProvider();

        // then
        var consumers = provider.GetRequiredService<ConsumerRegistry>().GetAll();
        consumers
            .Select(consumer => (consumer.ConsumerType, consumer.Lane, consumer.MessageName, consumer.ConsumerIdentity))
            .Should()
            .BeEquivalentTo([
                (typeof(ContributedBusHandler), MessageLane.Bus, "tests.contributions.bus", _BeforeIdentity),
                (typeof(ContributedQueueHandler), MessageLane.Queue, "tests.contributions.queue", _AfterIdentity),
            ]);
    }

    [Fact]
    public void should_drain_contributions_in_registration_order()
    {
        // given
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(ContributedQueueMessage.Topic, MessageLanes.Queue);
            messaging.AddConsumer<ContributedQueueHandler>();
        });
        _AddMessagingHost(services);
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(ContributedBusMessage.Topic, MessageLanes.Bus);
            messaging.AddConsumer<ContributedBusHandler>();
        });
        using var provider = services.BuildServiceProvider();

        // when
        var consumers = provider.GetRequiredService<ConsumerRegistry>().GetAll();

        // then
        consumers
            .Select(consumer => consumer.ConsumerType)
            .Should()
            .Equal(typeof(ContributedQueueHandler), typeof(ContributedBusHandler));
    }

    [Fact]
    public void should_merge_identical_contributions_for_one_handler()
    {
        // given
        var services = new ServiceCollection();

        // when
        services.ConfigureMessaging(messaging => _ContributeBusHandler(messaging, concurrency: 2));
        _AddMessagingHost(services);
        services.ConfigureMessaging(messaging => _ContributeBusHandler(messaging, concurrency: 2));
        using var provider = services.BuildServiceProvider();

        // then
        var consumer = provider.GetRequiredService<ConsumerRegistry>().GetAll().Should().ContainSingle().Subject;
        consumer.ConsumerType.Should().Be<ContributedBusHandler>();
        consumer.ConsumerIdentity.Should().Be(_BeforeIdentity);
        consumer.Concurrency.Should().Be(2);
    }

    [Fact]
    public void should_apply_the_later_tuning_when_contributions_tune_one_consumer_differently()
    {
        // given
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging => _ContributeBusHandler(messaging, concurrency: 2));
        _AddMessagingHost(services);
        services.ConfigureMessaging(messaging => _ContributeBusHandler(messaging, concurrency: 7));
        using var provider = services.BuildServiceProvider();

        // when
        var consumer = provider.GetRequiredService<ConsumerRegistry>().GetAll().Should().ContainSingle().Subject;

        // then: tuning is a deployment setting layered in registration order, so the later value wins.
        consumer.Concurrency.Should().Be(7);
    }

    [Fact]
    public void should_fail_at_startup_naming_both_consumers_when_contributions_share_an_identity()
    {
        // given
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(ContributedBusMessage.Topic, MessageLanes.Bus);
            messaging.AddConsumer<ContributedBusHandler>();
        });
        _AddMessagingHost(services);
        services.ConfigureMessaging(messaging => messaging.AddConsumer<OtherContributedBusHandler>());
        using var provider = services.BuildServiceProvider();

        // when
        var drain = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        drain
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage($"*'{_BeforeIdentity}'*{nameof(ContributedBusHandler)}*{nameof(OtherContributedBusHandler)}*");
    }

    [Fact]
    public async Task should_keep_contributions_inert_when_the_host_never_adds_messaging()
    {
        // given
        var builder = Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.Services.ConfigureMessaging(messaging => _ContributeBusHandler(messaging, concurrency: 1));

        // when
        using var host = builder.Build();
        await host.StartAsync(AbortToken);
        await host.StopAsync(AbortToken);

        // then
        host.Services.GetService<IBootstrapper>().Should().BeNull();
        host.Services.GetService<IBus>().Should().BeNull();
    }

    [Fact]
    public void should_register_contributions_without_adding_messaging()
    {
        // given
        var services = new ServiceCollection();

        // when
        services.ConfigureMessaging(messaging => _ContributeBusHandler(messaging, concurrency: 1));

        // then
        services.Should().NotContain(descriptor => descriptor.ServiceType == typeof(IBootstrapper));
        services.Should().NotContain(descriptor => descriptor.ServiceType == typeof(IBus));
    }

    [Fact]
    public void should_reject_a_null_contribution()
    {
        var services = new ServiceCollection();

        var configure = () => services.ConfigureMessaging(null!);

        configure.Should().Throw<ArgumentNullException>();
    }

    private static void _ContributeBusHandler(MessagingContributionBuilder messaging, byte concurrency)
    {
        messaging.Message(ContributedBusMessage.Topic, MessageLanes.Bus);
        messaging.AddConsumer<ContributedBusHandler>();
        messaging.Tune(_BeforeIdentity, consumer => consumer.Concurrency(concurrency));
    }

    private static void _AddMessagingHost(
        IServiceCollection services,
        Action<Headless.Messaging.MessagingSetupBuilder>? configure = null
    )
    {
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
            configure?.Invoke(setup);
        });
    }

    public sealed record ContributedBusMessage(string Id)
    {
        public static readonly SignalTopic<ContributedBusMessage> Topic = new("tests.contributions.bus");
    }

    public sealed record ContributedQueueMessage(string Id)
    {
        public static readonly SignalTopic<ContributedQueueMessage> Topic = new("tests.contributions.queue");
    }

    [BusConsumer(_BeforeIdentity)]
    public sealed class ContributedBusHandler : IConsume<ContributedBusMessage>
    {
        public ValueTask<Result> ConsumeAsync(
            ConsumeContext<ContributedBusMessage> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    [BusConsumer(_BeforeIdentity)]
    public sealed class OtherContributedBusHandler : IConsume<ContributedBusMessage>
    {
        public ValueTask<Result> ConsumeAsync(
            ConsumeContext<ContributedBusMessage> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    [QueueConsumer(_AfterIdentity)]
    public sealed class ContributedQueueHandler : IConsume<ContributedQueueMessage>
    {
        public ValueTask<Result> ConsumeAsync(
            ConsumeContext<ContributedQueueMessage> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }
}
