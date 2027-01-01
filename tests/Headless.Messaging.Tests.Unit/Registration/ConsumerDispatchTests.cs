// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Registration;

/// <summary>The dispatch that Messaging supplies for a consumer class the build generates none for.</summary>
public sealed class ConsumerDispatchTests : TestBase
{
    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_make_the_consumer_from_the_scope_of_each_delivery(MessageLane lane)
    {
        // given a consumer the container does not hold
        var log = new Log();
        await using var provider = new ServiceCollection().AddSingleton(log).BuildServiceProvider();
        var consumer = _Declare(lane);

        // when
        (await consumer.Dispatch!(provider, _Context(new Stocked("a")), AbortToken)).ThrowIfFailed();
        (await consumer.Dispatch!(provider, _Context(new Stocked("b")), AbortToken)).ThrowIfFailed();

        // then each delivery had an object of its own
        log.Messages.Should().Equal("a", "b");
        log.Consumers.Distinct().Should().HaveCount(2);
        consumer.OnSubscriptionEstablished.Should().BeNull();
        consumer.Lane.Should().Be(lane);
    }

    [Fact]
    public async Task should_use_the_registration_of_the_application()
    {
        // given
        var log = new Log();
        await using var provider = new ServiceCollection()
            .AddSingleton(log)
            .AddSingleton<StockProjection>()
            .BuildServiceProvider();
        var consumer = _Declare(MessageLane.Bus);

        // when
        (await consumer.Dispatch!(provider, _Context(new Stocked("a")), AbortToken)).ThrowIfFailed();
        (await consumer.Dispatch!(provider, _Context(new Stocked("b")), AbortToken)).ThrowIfFailed();

        // then
        log.Consumers.Should().Equal([provider.GetRequiredService<StockProjection>(), log.Consumers[0]]);
    }

    [Fact]
    public async Task should_name_the_consumer_and_the_message_when_it_gets_another_message()
    {
        // given
        await using var provider = new ServiceCollection().AddSingleton(new Log()).BuildServiceProvider();

        // when
        var dispatch = async () =>
            await _Declare(MessageLane.Bus).Dispatch!(provider, _Context(new Counted()), AbortToken);

        // then
        await dispatch
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage(
                $"Consumer Tests.Registration.ConsumerDispatchTests.StockProjection does not consume {typeof(Counted).FullName}."
            );
    }

    private static MessagingConsumerDeclaration _Declare(MessageLane lane)
    {
        var catalog = new MessagingCatalogBuilder();

        if (lane is MessageLane.Bus)
        {
            catalog.AddBusConsumer<StockProjection, Stocked>("stock.projection", everyInstance: false);
        }
        else
        {
            catalog.AddQueueConsumer<StockProjection, Stocked>("stock.projection");
        }

        return catalog.Consumers.Single();
    }

    private static ConsumeContext<T> _Context<T>(T message)
        where T : class =>
        new()
        {
            Lane = MessageLane.Bus,
            Message = message,
            MessageId = "message-1",
            CorrelationId = null,
            Headers = new MessageHeader(new Dictionary<string, string?>(StringComparer.Ordinal)),
            Timestamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            MessageName = "stock.stocked",
        };

    public sealed record Stocked(string Sku);

    public sealed record Counted;

    public sealed class Log
    {
        public List<string> Messages { get; } = [];

        public List<object> Consumers { get; } = [];
    }

    public sealed class StockProjection(Log log) : IConsume<Stocked>
    {
        public ValueTask<Result> ConsumeAsync(ConsumeContext<Stocked> context, CancellationToken cancellationToken)
        {
            log.Messages.Add(context.Message.Sku);
            log.Consumers.Add(this);

            return ValueTask.FromResult(Result.Success);
        }
    }
}
