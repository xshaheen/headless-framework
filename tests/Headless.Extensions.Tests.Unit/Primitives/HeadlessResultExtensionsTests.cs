// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Primitives;

namespace Tests.Primitives;

public sealed class HeadlessResultExtensionsTests
{
    private static readonly ErrorDescriptor _Descriptor = new("app:code", "Message.");

    [Fact]
    public void should_return_the_value_of_a_successful_result()
    {
        Result<int> result = 5;

        result.GetValueOrThrow().Should().Be(5);
    }

    [Fact]
    public void should_throw_the_not_found_exception_of_a_not_found_error()
    {
        Result<int> result = Error.NotFound("Order", 7);

        var act = () => result.GetValueOrThrow();

        var exception = act.Should().Throw<EntityNotFoundException>().Which;
        exception.Entity.Should().Be("Order");
        exception.Key.Should().Be("7");
    }

    [Fact]
    public void should_refuse_to_unwrap_a_result_that_was_never_assigned()
    {
        var act = () => default(Result<int>).GetValueOrThrow();

        act.Should().Throw<InvalidOperationException>().WithMessage("*never assigned*");
    }

    [Fact]
    public void should_carry_the_descriptors_into_the_matching_exception()
    {
        var second = new ErrorDescriptor("app:second", "Second.");

        Error
            .Conflict(_Descriptor, second)
            .ToException()
            .Should()
            .BeOfType<ConflictException>()
            .Which.Errors.Should()
            .Equal(_Descriptor, second);
        Error
            .Forbidden(_Descriptor)
            .ToException()
            .Should()
            .BeOfType<ForbiddenException>()
            .Which.Error.Should()
            .BeSameAs(_Descriptor);
        Error
            .Unauthorized(_Descriptor)
            .ToException()
            .Should()
            .BeOfType<UnauthorizedException>()
            .Which.Error.Should()
            .BeSameAs(_Descriptor);
        Error.Unauthorized().ToException().Should().BeOfType<UnauthorizedException>().Which.Error.Should().BeNull();
    }

    [Fact]
    public void should_carry_the_retry_facts_into_the_matching_exception()
    {
        var retryAfter = TimeSpan.FromSeconds(12);

        var tooMany = Error
            .TooManyRequests(retryAfter, _Descriptor, limit: 3, windowSeconds: 60)
            .ToException()
            .Should()
            .BeOfType<TooManyRequestsException>()
            .Which;
        tooMany.RetryAfter.Should().Be(retryAfter);
        tooMany.Error.Should().BeSameAs(_Descriptor);
        tooMany.Limit.Should().Be(3);
        tooMany.WindowSeconds.Should().Be(60);

        var unavailable = Error
            .ServiceUnavailable(_Descriptor, retryAfter)
            .ToException()
            .Should()
            .BeOfType<ServiceUnavailableException>()
            .Which;
        unavailable.RetryAfter.Should().Be(retryAfter);
        unavailable.Error.Should().BeSameAs(_Descriptor);
        unavailable.Message.Should().Be(_Descriptor.Description);
    }

    [Fact]
    public void should_carry_an_error_without_its_own_exception_type()
    {
        Error[] errors = [Error.Validation(("email", "Required.")), Error.PreconditionFailed(), new AppError()];

        foreach (var error in errors)
        {
            var exception = error.ToException().Should().BeOfType<ErrorException>().Which;

            exception.Error.Should().BeSameAs(error);
            exception.Message.Should().Be($"{error.Code}: {error.Message}");
        }
    }

    [Fact]
    public void should_refuse_a_null_error()
    {
        var convert = () => ((Error)null!).ToException();
        var create = () => new ErrorException(null!);

        convert.Should().Throw<ArgumentNullException>();
        create.Should().Throw<ArgumentNullException>();
    }

    [Theory]
    [InlineData(0, 60)]
    [InlineData(5, -1)]
    public void should_reject_non_positive_quota_on_a_thrown_rate_limit(int limit, int windowSeconds)
    {
        var act = () =>
            new TooManyRequestsException(TimeSpan.FromSeconds(1)) { Limit = limit, WindowSeconds = windowSeconds };

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    private sealed record AppError : CustomError
    {
        public override string Code => "app:custom";

        public override string Message => "Custom failure.";
    }
}
