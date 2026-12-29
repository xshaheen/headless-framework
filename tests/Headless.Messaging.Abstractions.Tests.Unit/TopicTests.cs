// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Testing.Tests;

namespace Tests;

public sealed class TopicTests : TestBase
{
    [Fact]
    public void should_hold_the_name_as_written()
    {
        OrderTopics.Placed.Name.Should().Be("orders.placed");
        OrderTopics.Placed.ToString().Should().Be("orders.placed");
        OrderTopics.Viewed.Name.Should().Be("orders.viewed");
    }

    [Fact]
    public void should_say_whether_a_service_outside_the_solution_consumes_the_message()
    {
        OrderTopics.Placed.IsConsumedElsewhere.Should().BeFalse();
        OrderTopics.Exported.IsConsumedElsewhere.Should().BeTrue();
    }

    [Fact]
    public void should_keep_the_capture_apart_by_type()
    {
        OrderTopics.Placed.Capture.Should().Be(TopicCapture.Committed);
        OrderTopics.Viewed.Capture.Should().Be(TopicCapture.Signal);
        CommittedTopic.FromRuntimeName<Placed>("orders.a").Capture.Should().Be(TopicCapture.Committed);
        SignalTopic.FromRuntimeName<Placed>("orders.a").Capture.Should().Be(TopicCapture.Signal);
    }

    [Theory]
    [InlineData("valid.message-name_123")]
    [InlineData("ORDERS")]
    public void should_accept_a_name_every_broker_can_carry(string name)
    {
        SignalTopic.FromRuntimeName<Placed>(name).Name.Should().Be(name);
        CommittedTopic.FromRuntimeName<Placed>(name).Name.Should().Be(name);
    }

    [Fact]
    public void should_accept_a_name_of_the_longest_length()
    {
        var name = new string('a', 200);

        CommittedTopic.FromRuntimeName<Placed>(name).Name.Should().Be(name);
    }

    [Theory]
    [InlineData("name@at", "*invalid character*@*")]
    [InlineData("name#hash", "*invalid character*#*")]
    [InlineData("two words", "*invalid character*")]
    [InlineData("name/slash", "*invalid character*/*")]
    [InlineData("orders.café", "*invalid character*")]
    [InlineData("orders.طلب", "*invalid character*")]
    [InlineData("orders.١٢٣", "*invalid character*")]
    [InlineData(".leading.dot", "*cannot start or end with a dot*")]
    [InlineData("trailing.dot.", "*cannot start or end with a dot*")]
    [InlineData("double..dot", "*cannot contain consecutive dots*")]
    [InlineData("", "*")]
    [InlineData("   ", "*")]
    [InlineData(null, "*")]
    public void should_refuse_a_name_a_broker_cannot_carry(string? name, string message)
    {
        var signal = () => SignalTopic.FromRuntimeName<Placed>(name!);
        var committed = () => CommittedTopic.FromRuntimeName<Placed>(name!);

        signal.Should().Throw<ArgumentException>().WithMessage(message);
        committed.Should().Throw<ArgumentException>().WithMessage(message);
    }

    [Fact]
    public void should_refuse_a_name_that_is_too_long()
    {
        var act = () => SignalTopic.FromRuntimeName<Placed>(new string('a', 201));

        act.Should().Throw<ArgumentException>().WithMessage("*maximum length of 200*");
    }

    [Fact]
    public void should_refuse_an_interface_an_abstract_class_and_object()
    {
        var contract = () => SignalTopic.FromRuntimeName<IOrderEvent>("orders.any");
        var abstraction = () => CommittedTopic.FromRuntimeName<OrderEvent>("orders.any");
        var anything = () => CommittedTopic.FromRuntimeName<object>("orders.any");

        contract.Should().Throw<InvalidOperationException>().WithMessage("*'orders.any'*IOrderEvent*concrete*");
        abstraction.Should().Throw<InvalidOperationException>().WithMessage("*'orders.any'*OrderEvent*concrete*");
        anything.Should().Throw<InvalidOperationException>().WithMessage("*'orders.any'*System.Object*concrete*");
    }

    [Fact]
    public void should_refuse_a_message_of_a_derived_type()
    {
        var topic = SignalTopic.FromRuntimeName<Placed>("orders.placed");

        var derived = () => topic.EnsureCarries(new PlacedByPartner("o-1", "acme"));

        derived.Should().Throw<ArgumentException>().WithMessage("*'orders.placed'*Placed*PlacedByPartner*");
        topic.Invoking(x => x.EnsureCarries(new Placed("o-1"))).Should().NotThrow();
        topic.Invoking(x => x.EnsureCarries(message: null)).Should().NotThrow();
    }

    private static class OrderTopics
    {
        public static readonly CommittedTopic<Placed> Placed = new("orders.placed");
        public static readonly CommittedTopic<Exported> Exported = new("orders.exported", consumedElsewhere: true);
        public static readonly SignalTopic<Viewed> Viewed = new("orders.viewed");
    }

    private record Placed(string Id);

    private sealed record PlacedByPartner(string Id, string Partner) : Placed(Id);

    private sealed record Exported(string Id);

    private sealed record Viewed(string Id);

    private interface IOrderEvent;

    private abstract record OrderEvent(string Id) : IOrderEvent;
}
