// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Primitives;
using Headless.Testing.Tests;

namespace Tests;

public sealed class ConsumerContextTests : TestBase
{
    [Fact]
    public void should_create_context_from_descriptor_and_message()
    {
        // given
        var descriptor = _CreateDescriptor();
        var mediumMessage = _CreateMediumMessage();

        // when
        var context = new ConsumerContext(descriptor, mediumMessage);

        // then
        context.ConsumerDescriptor.Should().BeSameAs(descriptor);
        context.MediumMessage.Should().BeSameAs(mediumMessage);
    }

    [Fact]
    public void should_expose_deliver_message_from_medium_message()
    {
        // given
        var descriptor = _CreateDescriptor();
        var mediumMessage = _CreateMediumMessage();

        // when
        var context = new ConsumerContext(descriptor, mediumMessage);

        // then
        context.DeliverMessage.Should().BeSameAs(mediumMessage.Origin);
    }

    [Fact]
    public void should_create_context_from_another_context()
    {
        // given
        var descriptor = _CreateDescriptor();
        var mediumMessage = _CreateMediumMessage();
        var originalContext = new ConsumerContext(descriptor, mediumMessage);

        // when
        var copiedContext = new ConsumerContext(originalContext);

        // then
        copiedContext.ConsumerDescriptor.Should().BeSameAs(originalContext.ConsumerDescriptor);
        copiedContext.MediumMessage.Should().BeSameAs(originalContext.MediumMessage);
    }

    [Fact]
    public void should_throw_when_descriptor_is_null()
    {
        // given
        var mediumMessage = _CreateMediumMessage();

        // when
        var act = () => new ConsumerContext(null!, mediumMessage);

        // then
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void should_throw_when_message_is_null()
    {
        // given
        var descriptor = _CreateDescriptor();

        // when
        var act = () => new ConsumerContext(descriptor, null!);

        // then
        act.Should().Throw<ArgumentNullException>();
    }

    private static ConsumerExecutorDescriptor _CreateDescriptor()
    {
        return new ConsumerExecutorDescriptor
        {
            Lane = MessageLane.Bus,
            ConsumerType = typeof(ConsumerContextTestConsumer),
            MessageName = "test.messageName",
            SubscriptionName = "test-group",
        };
    }

    private MediumMessage _CreateMediumMessage()
    {
        var message = new Message(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = Faker.Random.Guid().ToString(),
                [Headers.MessageName] = "test.messageName",
            },
            new ContextTestMessage("test-value")
        );

        return new MediumMessage
        {
            StorageId = Guid.NewGuid(),
            Origin = message,
            Content = "{}",
            Lane = MessageLane.Bus,
            Added = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        };
    }
}

public sealed record ContextTestMessage(string Value);

public sealed class ConsumerContextTestConsumer : IConsume<ContextTestMessage>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<ContextTestMessage> context,
        CancellationToken cancellationToken
    ) => ValueTask.FromResult(Result.Success);
}
