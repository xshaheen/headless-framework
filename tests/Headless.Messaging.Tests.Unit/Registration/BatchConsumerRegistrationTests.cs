// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Registration;

/// <summary>
/// A batch consumer declared in a module reaches the host as a consumer descriptor that runs through its batch dispatch
/// and never through a single-message dispatch.
/// </summary>
public sealed class BatchConsumerRegistrationTests : TestBase
{
    [Fact]
    public void should_carry_the_batch_dispatch_of_a_queue_batch_consumer_to_its_descriptor()
    {
        // given
        using var provider = _BuildProvider(setup => setup.AddModule<QueueBatchModule>());

        // when
        var descriptor = _Descriptor(provider, BatchConsumers.QueueIdentity);

        // then
        descriptor.ConsumerType.Should().Be<OrderBatchProjection>();
        descriptor.MessageType.Should().Be<BatchOrderPlaced>();
        descriptor.Lane.Should().Be(MessageLane.Queue);
        descriptor.BatchDispatch.Should().BeSameAs(BatchConsumers.Dispatch);
        descriptor.Dispatch.Should().BeNull();
        descriptor.IsBatch.Should().BeTrue();
        descriptor.MessageBinding.Should().NotBeNull();
    }

    [Fact]
    public void should_carry_the_batch_dispatch_of_a_bus_batch_consumer_to_its_descriptor()
    {
        // given
        using var provider = _BuildProvider(setup => setup.AddModule<BusBatchModule>());

        // when
        var descriptor = _Descriptor(provider, BatchConsumers.BusIdentity);

        // then
        descriptor.Lane.Should().Be(MessageLane.Bus);
        descriptor.EveryInstance.Should().BeFalse();
        descriptor.BatchDispatch.Should().BeSameAs(BatchConsumers.Dispatch);
        descriptor.Dispatch.Should().BeNull();
    }

    [Fact]
    public void should_leave_a_single_message_consumer_without_a_batch_dispatch()
    {
        // given
        using var provider = _BuildProvider(setup => setup.AddModule<BillingModule>());

        // when
        var descriptor = _Descriptor(provider, TestConsumers.InvoiceProjection);

        // then
        descriptor.Dispatch.Should().NotBeNull();
        descriptor.BatchDispatch.Should().BeNull();
        descriptor.IsBatch.Should().BeFalse();
    }

    [Fact]
    public void should_refuse_one_consumer_declared_both_one_at_a_time_and_in_batches()
    {
        // given: two modules disagree on how the same class consumes the same message
        using var provider = _BuildProvider(setup =>
            setup.AddModule<QueueBatchModule>().AddModule<QueueSingleRedeclarationModule>()
        );

        // when
        var act = () => provider.GetRequiredService<IConsumerServiceSelector>().SelectCandidates();

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage("*declared more than once*conflicting settings*");
    }

    [Fact]
    public void should_reject_a_batch_declaration_without_a_dispatch()
    {
        // given
        var catalog = new MessagingCatalogBuilder();

        // when
        var queue = () =>
            catalog.AddQueueBatchConsumer<OrderBatchProjection, BatchOrderPlaced>(BatchConsumers.QueueIdentity, null!);
        var bus = () =>
            catalog.AddBusBatchConsumer<OrderBatchProjection, BatchOrderPlaced>(
                BatchConsumers.BusIdentity,
                everyInstance: false,
                null!
            );

        // then
        queue.Should().Throw<ArgumentNullException>().WithParameterName("dispatch");
        bus.Should().Throw<ArgumentNullException>().WithParameterName("dispatch");
        catalog.Consumers.Should().BeEmpty();
    }

    private static ServiceProvider _BuildProvider(Action<MessagingSetupBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<HostControlProbe>();
        services.AddHeadlessMessaging(configure);

        return services.BuildServiceProvider();
    }

    private static ConsumerExecutorDescriptor _Descriptor(IServiceProvider provider, string identity) =>
        provider
            .GetRequiredService<IConsumerServiceSelector>()
            .SelectCandidates()
            .Single(x => string.Equals(x.ConsumerIdentity, identity, StringComparison.Ordinal));
}

public sealed record BatchOrderPlaced(string OrderId)
{
    public static readonly SignalTopic<BatchOrderPlaced> Topic = new("tests.batch.order");
}

/// <summary>A batch consumer that also implements the single-message contract, so a module can redeclare it as one.</summary>
public sealed class OrderBatchProjection : IConsumeBatch<BatchOrderPlaced>, IConsume<BatchOrderPlaced>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeBatchContext<BatchOrderPlaced> context,
        CancellationToken cancellationToken
    ) => ValueTask.FromResult(Result.Success);

    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<BatchOrderPlaced> context,
        CancellationToken cancellationToken
    ) => ValueTask.FromResult(Result.Success);
}

internal static class BatchConsumers
{
    public const string QueueIdentity = "orders.batch-projection";
    public const string BusIdentity = "orders.batch-feed";

    // One shared instance, so a test can tell the declared dispatch apart from any other the host might build.
    public static readonly MessageConsumerBatchDispatch Dispatch = static (_, _, _) =>
        ValueTask.FromResult(Result.Success);
}

public sealed class QueueBatchModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddTopic(BatchOrderPlaced.Topic);

        catalog.AddQueueBatchConsumer<OrderBatchProjection, BatchOrderPlaced>(
            BatchConsumers.QueueIdentity,
            BatchConsumers.Dispatch
        );
    }
}

public sealed class BusBatchModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddTopic(BatchOrderPlaced.Topic);

        catalog.AddBusBatchConsumer<OrderBatchProjection, BatchOrderPlaced>(
            BatchConsumers.BusIdentity,
            everyInstance: false,
            BatchConsumers.Dispatch
        );
    }
}

public sealed class QueueSingleRedeclarationModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddTopic(BatchOrderPlaced.Topic);

        catalog.AddQueueConsumer<OrderBatchProjection, BatchOrderPlaced>(
            BatchConsumers.QueueIdentity,
            TestConsumers.Dispatch<OrderBatchProjection, BatchOrderPlaced>()
        );
    }
}
