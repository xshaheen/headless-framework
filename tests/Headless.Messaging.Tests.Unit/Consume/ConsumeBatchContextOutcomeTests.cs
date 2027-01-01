// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;

namespace Tests.Consume;

/// <summary>
/// The side of a batch context only the host sees: the failed members it reads once the handler is done, and the seal
/// that stops a late <c>Fail</c> from changing an outcome already settled.
/// </summary>
public sealed class ConsumeBatchContextOutcomeTests : TestBase
{
    [Fact]
    public void should_report_each_failed_member_with_the_exception_it_failed_with()
    {
        // given
        var failed = _Message("msg-1");
        var committed = _Message("msg-2");
        var exception = new InvalidOperationException("bad payload");
        var context = new ConsumeBatchContext<BatchOrderPlaced> { Messages = [failed, committed] };

        // when
        context.Fail(failed, exception);
        context.Seal();

        // then
        context.Failures.Should().ContainSingle();
        context.Failures.Should().ContainKey(failed).WhoseValue.Exception.Should().BeSameAs(exception);
    }

    [Fact]
    public void should_report_a_member_failed_with_an_error_with_that_error()
    {
        // given
        var failed = _Message("msg-1");
        var error = Error.Conflict("order:closed", "The order is closed.");
        var context = new ConsumeBatchContext<BatchOrderPlaced> { Messages = [failed] };

        // when
        context.Fail(failed, error);
        var again = () => context.Fail(failed, error);

        // then
        again.Should().Throw<InvalidOperationException>().WithMessage("*already failed*");
        context.Failures.Should().ContainSingle().Which.Value.Error.Should().BeSameAs(error);
    }

    [Fact]
    public void should_report_no_failures_when_the_handler_failed_none()
    {
        // given
        var context = new ConsumeBatchContext<BatchOrderPlaced> { Messages = [_Message("msg-1")] };

        // when
        context.Seal();

        // then
        context.Failures.Should().BeEmpty();
    }

    [Fact]
    public void should_refuse_a_fail_after_the_batch_is_sealed_and_keep_the_outcome()
    {
        // given
        var member = _Message("msg-1");
        var context = new ConsumeBatchContext<BatchOrderPlaced> { Messages = [member] };
        context.Seal();

        // when
        var act = () => context.Fail(member, new InvalidOperationException("too late"));

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage("*complete*");
        context.Failures.Should().BeEmpty();
    }

    [Fact]
    public void should_return_the_enlisted_unit_of_work()
    {
        // given
        var unitOfWork = Substitute.For<IUnitOfWork>();

        // when
        var context = new ConsumeBatchContext<BatchOrderPlaced>
        {
            Messages = [_Message("msg-1")],
            UnitOfWork = unitOfWork,
        };

        // then
        context.GetRequiredUnitOfWork().Should().BeSameAs(unitOfWork);
    }

    private static ConsumeContext<BatchOrderPlaced> _Message(string messageId) =>
        new()
        {
            Lane = MessageLane.Queue,
            Message = new BatchOrderPlaced(messageId),
            MessageId = messageId,
            CorrelationId = null,
            Timestamp = DateTimeOffset.UnixEpoch,
            MessageName = "orders.placed",
            Headers = new MessageHeader(new Dictionary<string, string?>(StringComparer.Ordinal)),
        };

    public sealed record BatchOrderPlaced(string OrderId);
}
