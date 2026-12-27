// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

#pragma warning disable xUnit1045 // The rows are error object graphs; these theories do not need per-row enumeration in Test Explorer.
namespace Tests.Primitives;

public sealed class ErrorExceptionTests
{
    private static readonly ErrorDescriptor _Descriptor = new("order:closed", "The order is closed.");
    private static readonly InvalidOperationException _Cause = new("cause");

    public static TheoryData<Error, Type> Kinds =>
        new()
        {
            { Error.NotFound("Order", 7), typeof(NotFoundException) },
            { Error.Conflict(_Descriptor), typeof(ConflictException) },
            { Error.Validation(("email", "Required.")), typeof(ValidationFailedException) },
            { Error.Forbidden(_Descriptor), typeof(ForbiddenException) },
            { Error.Unauthorized(), typeof(UnauthorizedException) },
            { Error.PreconditionFailed(), typeof(PreconditionFailedException) },
            { Error.TooManyRequests(TimeSpan.FromSeconds(12), _Descriptor, 3, 60), typeof(TooManyRequestsException) },
            { Error.ServiceUnavailable(_Descriptor, TimeSpan.FromSeconds(12)), typeof(ServiceUnavailableException) },
            { new AppError(), typeof(ErrorException) },
        };

    [Theory]
    [MemberData(nameof(Kinds))]
    public void should_throw_an_error_as_the_exception_named_after_its_kind(Error error, Type exceptionType)
    {
        // when
        Action act = () => throw error;

        // then
        var exception = act.Should().Throw<ErrorException>().Which;
        exception.Should().BeOfType(exceptionType);
        exception.Error.Should().BeSameAs(error);
        exception.Message.Should().StartWith($"{error.Code}: {error.Message}");
        exception.InnerException.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void should_throw_an_error_with_the_cause_and_the_log_message_it_was_given(Error error, Type exceptionType)
    {
        // when
        Action act = () => throw error.ToException(_Cause, "log text");

        // then
        var exception = act.Should().Throw<ErrorException>().Which;
        exception.Should().BeOfType(exceptionType);
        exception.Error.Should().BeSameAs(error);
        exception.InnerException.Should().BeSameAs(_Cause);
        exception.Message.Should().Be("log text");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void should_describe_the_error_in_the_log_message_when_only_a_cause_is_given(Error error, Type exceptionType)
    {
        // when
        var exception = error.ToException(_Cause);

        // then
        exception.Should().BeOfType(exceptionType);
        exception.InnerException.Should().BeSameAs(_Cause);
        exception.Message.Should().StartWith($"{error.Code}: {error.Message}");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void should_throw_the_error_of_a_failed_result_when_the_value_is_read(Error error, Type exceptionType)
    {
        // given
        var result = Result<int>.Failure(error);

        // when
        var act = () => result.GetValueOrThrow();

        // then
        var exception = act.Should().Throw<ErrorException>().Which;
        exception.Should().BeOfType(exceptionType);
        exception.Error.Should().BeSameAs(error);
    }

    [Fact]
    public void should_return_the_value_of_a_successful_result()
    {
        Result<int> result = 5;

        result.GetValueOrThrow().Should().Be(5);
    }

    [Fact]
    public void should_refuse_to_unwrap_a_result_that_was_never_assigned()
    {
        var act = () => default(Result<int>).GetValueOrThrow();

        act.Should().Throw<InvalidOperationException>().WithMessage("*never assigned*");
    }

    [Fact]
    public void should_list_every_reason_of_a_conflict_in_the_log_message()
    {
        // given
        var error = Error.Conflict(_Descriptor, new ErrorDescriptor("order:paid", "The order is paid."));

        // when
        var exception = error.ToException();

        // then
        exception
            .Message.Split(Environment.NewLine)
            .Should()
            .Equal(
                "conflict:multiple_errors: 2 conflicts occurred.",
                "-- order:closed: The order is closed.",
                "-- order:paid: The order is paid."
            );
    }

    [Fact]
    public void should_list_every_field_of_a_validation_error_in_the_log_message()
    {
        // given
        var error = Error.Validation(("email", "Required."), ("lines[0].quantity", "Must be positive."));

        // when
        var exception = error.ToException();

        // then
        exception
            .Message.Split(Environment.NewLine)
            .Should()
            .SatisfyRespectively(
                line => line.Should().Be($"{error.Code}: {error.Message}"),
                line => line.Should().StartWith("-- email: ").And.EndWith("Required."),
                line => line.Should().StartWith("-- lines[0].quantity: ").And.EndWith("Must be positive.")
            );
    }

    [Fact]
    public void should_write_the_log_message_only_when_it_is_read()
    {
        // given
        var error = new CountingError();
        Action act = () => throw error;

        // when
        var exception = act.Should().Throw<ErrorException>().Which;

        // then
        error.Reads.Should().Be(0);
        exception.Message.Should().Be("app:counting: Counting failure.");
        exception.ToString().Should().Contain("app:counting: Counting failure.");
        error.Reads.Should().Be(1);
    }

    [Fact]
    public void should_keep_the_log_message_and_the_cause_it_was_given()
    {
        // given
        ErrorException[] exceptions =
        [
            new ErrorException(new AppError(), "log text", _Cause),
            new NotFoundException(Error.NotFound("Order", 7), "log text", _Cause),
            new ConflictException(Error.Conflict(_Descriptor), "log text", _Cause),
            new VersionMismatchException(Error.Conflict(_Descriptor), "log text", _Cause),
            new ValidationFailedException(Error.Validation(("email", "Required.")), "log text", _Cause),
            new ForbiddenException(Error.Forbidden(_Descriptor), "log text", _Cause),
            new UnauthorizedException(Error.Unauthorized(), "log text", _Cause),
            new PreconditionFailedException(Error.PreconditionFailed(), "log text", _Cause),
            new TooManyRequestsException(Error.TooManyRequests(TimeSpan.FromSeconds(3)), "log text", _Cause),
            new ServiceUnavailableException(Error.ServiceUnavailable(), "log text", _Cause),
        ];

        // then
        exceptions
            .Should()
            .AllSatisfy(exception =>
            {
                exception.Message.Should().Be("log text");
                exception.InnerException.Should().BeSameAs(_Cause);
            });
    }

    [Fact]
    public void should_catch_an_application_failure_by_its_own_type_and_by_its_kind()
    {
        // when
        Action act = () => throw new OrderAlreadyShippedException(42);

        // then
        var exception = act.Should().Throw<ConflictException>().Which;
        exception.Should().BeOfType<OrderAlreadyShippedException>().Which.OrderId.Should().Be(42);
        exception.Error.Should().Be(Error.Conflict("order:already_shipped", "The order has already shipped."));
        exception.Message.Should().Be("Order 42 has already shipped.");
    }

    [Fact]
    public void should_catch_a_version_mismatch_as_a_conflict()
    {
        Action act = () => throw new VersionMismatchException(Error.Conflict(_Descriptor), innerException: _Cause);

        act.Should().Throw<ConflictException>().Which.Error.Should().Be(Error.Conflict(_Descriptor));
    }

    [Fact]
    public void should_expose_the_reasons_of_a_conflict_on_its_exception_and_on_the_types_derived_from_it()
    {
        // given
        var error = Error.Conflict(_Descriptor, new ErrorDescriptor("order:paid", "The order is paid."));

        // then
        error.ToException().Errors.Should().BeSameAs(error.Errors);
        new VersionMismatchException(error).Errors.Should().BeSameAs(error.Errors);
        new OrderAlreadyShippedException(42)
            .Errors.Should()
            .ContainSingle()
            .Which.Code.Should()
            .Be("order:already_shipped");
    }

    [Fact]
    public void should_expose_the_fields_of_a_validation_error_on_its_exception()
    {
        var error = Error.Validation(("email", "Required."), ("lines[0].quantity", "Must be positive."));

        error.ToException().Errors.Should().BeSameAs(error.Errors);
    }

    [Fact]
    public void should_expose_the_retry_delay_of_an_error_on_its_exception()
    {
        var delay = TimeSpan.FromSeconds(12);

        Error.TooManyRequests(delay).ToException().RetryAfter.Should().Be(delay);
        Error.ServiceUnavailable(_Descriptor, delay).ToException().RetryAfter.Should().Be(delay);
        Error.ServiceUnavailable().ToException().RetryAfter.Should().BeNull();
    }

    [Fact]
    public void should_let_a_custom_error_choose_the_exception_it_is_thrown_as()
    {
        // given
        var error = new QuotaError();

        // when
        Action act = () => throw error;

        // then
        act.Should().Throw<QuotaException>().Which.Error.Should().BeSameAs(error);
    }

    [Fact]
    public void should_refuse_a_null_error()
    {
        Action throwNull = () => throw (Error)null!;
        var create = () => new ErrorException(null!);
        var createWithMessage = () => new ErrorException(null!, "log text");
        var createKind = () => new ConflictException(null!);

        throwNull.Should().Throw<ArgumentNullException>().WithParameterName("error");
        create.Should().Throw<ArgumentNullException>().WithParameterName("error");
        createWithMessage.Should().Throw<ArgumentNullException>().WithParameterName("error");
        createKind.Should().Throw<ArgumentNullException>().WithParameterName("error");
    }

    private sealed class OrderAlreadyShippedException(int orderId)
        : ConflictException(
            Error.Conflict("order:already_shipped", "The order has already shipped."),
            $"Order {orderId} has already shipped."
        )
    {
        public int OrderId { get; } = orderId;
    }

    private sealed record AppError : CustomError
    {
        public override string Code => "app:custom";

        public override string Message => "Custom failure.";
    }

    private sealed record CountingError : CustomError
    {
        public int Reads { get; private set; }

        public override string Code => "app:counting";

        public override string Message
        {
            get
            {
                Reads++;

                return "Counting failure.";
            }
        }
    }

    private sealed record QuotaError : CustomError
    {
        public override string Code => "billing:quota_used";

        public override string Message => "The plan's quota is used up.";

        public override QuotaException ToException(Exception? innerException = null, string? message = null)
        {
            return new QuotaException(this, message, innerException);
        }
    }

    private sealed class QuotaException(QuotaError error, string? message, Exception? innerException)
        : ErrorException(error, message, innerException);
}
