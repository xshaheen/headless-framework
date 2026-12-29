// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests.Messaging;

/// <summary>
/// The calls the compiler refuses: another payload than the topic carries, a signal through the outbox, and a committed
/// topic sent on its own. Each case differs from an accepted call only in the part that is refused.
/// </summary>
public sealed class RefusedCallTests : TestBase
{
    [Theory]
    [InlineData("bus.PublishAsync(Topics.Reloaded, new Reloaded())")]
    [InlineData("bus.PublishAsync(Topics.Reloaded, new Reloaded(), new PublishOptions())")]
    [InlineData("queue.EnqueueAsync(Topics.Reloaded, new Reloaded())")]
    [InlineData("queue.EnqueueAsync(Topics.Reloaded, new Reloaded(), new QueueOptions())")]
    [InlineData("requests.RequestAsync<Reloaded, Placed>(Topics.Reloaded, new Reloaded())")]
    [InlineData("outbox.PublishAsync(Topics.Placed, new Placed())")]
    [InlineData("outbox.EnqueueAsync(Topics.Placed, new Placed())")]
    [InlineData("subscriber.SubscribeAsync(Topics.Placed, (context, _, _) => default)")]
    [InlineData("subscriber.SubscribeAsync(Topics.Reloaded, (context, _, _) => default)")]
    public void should_accept_a_topic_with_its_own_message_where_its_kind_belongs(string call)
    {
        _Errors(call).Should().BeEmpty();
    }

    [Theory]
    [InlineData("bus.PublishAsync(Topics.Reloaded, new Placed())")]
    [InlineData("queue.EnqueueAsync(Topics.Reloaded, new Placed())")]
    [InlineData("requests.RequestAsync<Reloaded, Placed>(Topics.Reloaded, new Placed())")]
    [InlineData("outbox.PublishAsync(Topics.Placed, new Reloaded())")]
    [InlineData("outbox.EnqueueAsync(Topics.Placed, new Reloaded())")]
    public void should_refuse_a_message_the_topic_does_not_carry(string call)
    {
        _Errors(call).Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("outbox.PublishAsync(Topics.Reloaded, new Reloaded())")]
    [InlineData("outbox.EnqueueAsync(Topics.Reloaded, new Reloaded())")]
    public void should_refuse_a_signal_through_the_outbox(string call)
    {
        _Errors(call).Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("bus.PublishAsync(Topics.Placed, new Placed())")]
    [InlineData("queue.EnqueueAsync(Topics.Placed, new Placed())")]
    [InlineData("requests.RequestAsync<Placed, Reloaded>(Topics.Placed, new Placed())")]
    public void should_refuse_a_committed_topic_sent_on_its_own(string call)
    {
        _Errors(call).Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("bus.PublishAsync(new Reloaded())")]
    [InlineData("queue.EnqueueAsync(new Reloaded())")]
    [InlineData("requests.RequestAsync<Reloaded, Placed>(new Reloaded())")]
    [InlineData("outbox.PublishAsync(new Placed())")]
    [InlineData("outbox.EnqueueAsync(new Placed())")]
    public void should_refuse_a_message_without_a_topic(string call)
    {
        _Errors(call).Should().NotBeEmpty();
    }

    private static IEnumerable<Diagnostic> _Errors(string call)
    {
        var compilation = GeneratorTestHelper.CreateCompilation(
            "Refused",
            [
                (
                    "Refused.cs",
                    $$"""
                    using Headless.Messaging;
                    using Headless.UnitOfWork;

                    public sealed record Placed;
                    public sealed record Reloaded;

                    public static class Topics
                    {
                        public static readonly CommittedTopic<Placed> Placed = new("orders.placed");
                        public static readonly SignalTopic<Reloaded> Reloaded = new("prices.reloaded");
                    }

                    public sealed class Caller(IBus bus, IQueue queue, IRequestClient requests, UnitOfWorkOutbox outbox, IRuntimeSubscriber subscriber)
                    {
                        public object Call() => {{call}};
                    }
                    """
                ),
            ],
            module: ""
        );

        return compilation
            .AddReferences(
                MetadataReference.CreateFromFile(typeof(IBus).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Headless.UnitOfWork.IUnitOfWork).Assembly.Location)
            )
            .GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }
}
