// Copyright (c) Mahmoud Shaheen. All rights reserved.

using AwesomeAssertions.Specialized;
using Headless.Primitives;
using Headless.Testing.Tests;
using Xunit.Sdk;

namespace Tests.Assertions;

public sealed class AsyncFunctionAssertionsExtensionsTests : TestBase
{
    private static readonly Error _Closed = Error.Conflict("order:closed", "The order is closed.");

    [Fact]
    public async Task should_pass_when_the_call_throws_an_equal_error()
    {
        var act = _Throwing(Error.Conflict("order:closed", "The order is closed."));

        var assertions = await act.Should().ThrowErrorAsync(_Closed);

        assertions.Which.Should().BeOfType<ConflictException>();
    }

    [Fact]
    public async Task should_pass_when_an_exception_with_its_own_base_class_carries_the_error()
    {
        var act = _Throwing(new OrderClosedException(_Closed));

        var assertions = await act.Should().ThrowErrorAsync(_Closed);

        assertions.Which.Should().BeOfType<OrderClosedException>();
    }

    [Fact]
    public async Task should_fail_when_the_call_throws_another_error()
    {
        var act = _Throwing(Error.Conflict("order:shipped", "The order has shipped."));

        await _AssertFailsAsync(act, "*order:closed*order:shipped*");
    }

    [Fact]
    public async Task should_fail_when_the_exception_carries_no_error()
    {
        var act = _Throwing(new InvalidOperationException("The order is closed."));

        await _AssertFailsAsync(act, "*IHasError*InvalidOperationException*");
    }

    [Fact]
    public async Task should_fail_when_the_call_does_not_throw()
    {
        Func<Task> act = () => Task.CompletedTask;

        await _AssertFailsAsync(act, "*no exception was thrown*");
    }

    private static Func<Task> _Throwing(Exception exception)
    {
        return () => Task.FromException(exception);
    }

    private static async Task _AssertFailsAsync(Func<Task> act, string message)
    {
        var assert = () => act.Should().ThrowErrorAsync(_Closed);

        await assert.Should().ThrowAsync<XunitException>().WithMessage(message);
    }

    private sealed class OrderClosedException(Error error) : InvalidOperationException, IHasError
    {
        public Error Error { get; } = error;
    }
}
