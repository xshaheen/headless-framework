// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Primitives;
using Headless.Testing.Tests;

namespace Tests;

public sealed class ConsumeBatchContextTests : TestBase
{
    [Fact]
    public void should_expose_the_typed_messages_through_the_untyped_view()
    {
        // given
        ConsumeContext<TestMessage>[] messages = [_Message("msg-1"), _Message("msg-2")];

        // when
        ConsumeBatchContext context = new ConsumeBatchContext<TestMessage>
        {
            Messages = messages,
            TenantId = "tenant-a",
        };

        // then
        context.Messages.Should().Equal(messages);
        context.MessageType.Should().Be<TestMessage>();
        context.TenantId.Should().Be("tenant-a");
    }

    [Fact]
    public void should_reject_a_message_from_another_batch_even_when_it_equals_a_member()
    {
        // given: records compare by value, so an equal context from another batch must still be refused
        var member = _Message("msg-1");
        var context = new ConsumeBatchContext<TestMessage> { Messages = [member] };
        var foreign = member with { };

        // when
        var act = () => context.Fail(foreign, new InvalidOperationException("bad payload"));

        // then
        foreign.Should().Be(member).And.NotBeSameAs(member);
        act.Should().Throw<ArgumentException>().WithParameterName("message");
    }

    [Fact]
    public void should_refuse_to_fail_the_same_message_twice()
    {
        // given
        var member = _Message("msg-1");
        var context = new ConsumeBatchContext<TestMessage> { Messages = [member, _Message("msg-2")] };
        context.Fail(member, new InvalidOperationException("first"));

        // when
        var act = () => context.Fail(member, new InvalidOperationException("second"));

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage("*msg-1*already failed*");
    }

    [Fact]
    public void should_allow_failing_each_member_once()
    {
        // given
        var first = _Message("msg-1");
        var second = _Message("msg-2");
        var context = new ConsumeBatchContext<TestMessage> { Messages = [first, second] };

        // when
        var act = () =>
        {
            context.Fail(first, new InvalidOperationException("first"));
            context.Fail(second, new InvalidOperationException("second"));
        };

        // then
        act.Should().NotThrow();
    }

    [Fact]
    public void should_reject_null_arguments_to_fail()
    {
        // given
        var member = _Message("msg-1");
        var context = new ConsumeBatchContext<TestMessage> { Messages = [member] };

        // when
        var withoutMessage = () => context.Fail(null!, new InvalidOperationException("bad"));
        var withoutException = () => context.Fail(member, (Exception)null!);
        var withoutMessageForError = () => context.Fail(null!, new NotFoundError("order:not_found", "No order."));
        var withoutError = () => context.Fail(member, (Error)null!);

        // then
        withoutMessage.Should().Throw<ArgumentNullException>().WithParameterName("message");
        withoutException.Should().Throw<ArgumentNullException>().WithParameterName("exception");
        withoutMessageForError.Should().Throw<ArgumentNullException>().WithParameterName("message");
        withoutError.Should().Throw<ArgumentNullException>().WithParameterName("error");
    }

    [Fact]
    public void should_throw_naming_the_inbox_guarantee_when_the_batch_has_no_unit_of_work()
    {
        // given
        var context = new ConsumeBatchContext<TestMessage> { Messages = [_Message("msg-1")] };

        // when
        var act = () => context.GetRequiredUnitOfWork();

        // then
        context.UnitOfWork.Should().BeNull();
        act.Should().Throw<InvalidOperationException>().WithMessage("*no unit of work*MinimumInboxGuarantee*");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void should_reject_a_blank_tenant(string tenantId)
    {
        // when
        var act = () => new ConsumeBatchContext<TestMessage> { Messages = [_Message("msg-1")], TenantId = tenantId };

        // then
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_reject_null_messages()
    {
        // when
        var act = () => new ConsumeBatchContext<TestMessage> { Messages = null! };

        // then
        act.Should().Throw<ArgumentNullException>();
    }

    private static ConsumeContext<TestMessage> _Message(string messageId) =>
        new()
        {
            Lane = MessageLane.Bus,
            Message = new TestMessage(messageId, 10m),
            MessageId = messageId,
            CorrelationId = null,
            Timestamp = DateTimeOffset.UnixEpoch,
            MessageName = "test.message",
            Headers = new MessageHeader(new Dictionary<string, string?>(StringComparer.Ordinal)),
        };
}
