// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Primitives;

namespace Tests.Primitives;

public sealed class ErrorTests
{
    [Fact]
    public void should_create_not_found_error_with_correct_code()
    {
        // when
        var error = new NotFoundError { Entity = "User", Key = "123" };

        // then
        error.Code.Should().Be("notfound:user");
        error.Message.Should().Be("User with key '123' was not found.");
        error.Metadata.Should().ContainKey("entity").WhoseValue.Should().Be("User");
        error.Metadata.Should().ContainKey("key").WhoseValue.Should().Be("123");
    }

    [Fact]
    public void should_create_conflict_error()
    {
        // when
        var error = new ConflictError("duplicate_email", "Email already exists");

        // then
        error.Code.Should().Be("duplicate_email");
        error.Message.Should().Be("Email already exists");
    }

    [Fact]
    public void should_preserve_all_error_descriptors_when_creating_conflict_error()
    {
        // given
        var errors = new[]
        {
            new ErrorDescriptor("user:duplicate_email", "Email already exists").WithParam("email", "a@b.com"),
            new ErrorDescriptor("user:duplicate_phone", "Phone already exists"),
        };

        // when
        var error = new ConflictError(errors);

        // then
        error.Errors.Should().Equal(errors);
        error.Errors[0].Params.Should().ContainKey("email").WhoseValue.Should().Be("a@b.com");
    }

    [Fact]
    public void should_compare_descriptor_backed_errors_by_code_and_message()
    {
        // given
        var conflictA = new ConflictError("user:duplicate", "User already exists");
        var conflictB = new ConflictError("user:duplicate", "User already exists");
        var forbiddenA = new ForbiddenError(new ErrorDescriptor("permission:missing", "Permission is required"));
        var forbiddenB = new ForbiddenError(new ErrorDescriptor("permission:missing", "Permission is required"));
        var unauthorizedA = new UnauthorizedError(new ErrorDescriptor("auth:expired", "Session expired"));
        var unauthorizedB = new UnauthorizedError(new ErrorDescriptor("auth:expired", "Session expired"));

        // then
        conflictA.Should().Be(conflictB);
        conflictA.GetHashCode().Should().Be(conflictB.GetHashCode());
        forbiddenA.Should().Be(forbiddenB);
        forbiddenA.GetHashCode().Should().Be(forbiddenB.GetHashCode());
        unauthorizedA.Should().Be(unauthorizedB);
        unauthorizedA.GetHashCode().Should().Be(unauthorizedB.GetHashCode());
    }

    [Fact]
    public void should_distinguish_generic_unauthorized_error_from_structured_descriptor()
    {
        // given
        var generic = UnauthorizedError.Instance;
        var structured = new UnauthorizedError(
            new ErrorDescriptor(CommonErrorCodes.Unauthorized, "Authentication required.")
        );

        // then
        generic.Should().NotBe(structured);
    }

    [Fact]
    public void should_create_validation_error_from_fields()
    {
        // when
        var error = ValidationError.FromFields(
            ("email", "Email is required"),
            ("email", "Email is invalid"),
            ("name", "Name is required")
        );

        // then
        error.Code.Should().Be("validation:failed");
        error.Message.Should().Be("One or more validation errors occurred.");
        error.FieldErrors.Should().HaveCount(2);
        error.FieldErrors["email"].Should().HaveCount(2);
        error.FieldErrors["name"].Should().ContainSingle();
    }

    [Fact]
    public void should_create_validation_error_with_stable_general_codes_from_message_pairs()
    {
        // when
        var error = ValidationError.FromFields(("Contact.Email", "Email is required"));

        // then
        error.Errors["Contact.Email"].Should().ContainSingle();
        error.Errors["Contact.Email"][0].Code.Should().Be(CommonErrorCodes.ValidationFailed);
    }

    [Fact]
    public void should_preserve_structured_validation_descriptors()
    {
        // given
        var descriptor = new ErrorDescriptor("g:must_be_not_empty", "Email is required").WithParam(
            "propertyPath",
            "email"
        );

        // when
        var error = Error.Validation(
            new Dictionary<string, IReadOnlyList<ErrorDescriptor>>(StringComparer.Ordinal) { ["email"] = [descriptor] }
        );

        // then
        error.Errors["email"].Should().ContainSingle().Which.Should().BeSameAs(descriptor);
        error.Errors["email"][0].Params.Should().ContainKey("propertyPath");
    }

    [Fact]
    public void should_create_forbidden_error()
    {
        // when
        var error = new ForbiddenError(new ErrorDescriptor(CommonErrorCodes.Forbidden, "You cannot delete this"));

        // then
        error.Code.Should().Be(CommonErrorCodes.Forbidden);
        error.Message.Should().Be("You cannot delete this");
    }

    [Fact]
    public void should_preserve_structured_forbidden_and_unauthorized_descriptors()
    {
        // given
        var forbidden = new ErrorDescriptor("permission:missing", "Permission is required");
        var unauthorized = new ErrorDescriptor("auth:expired", "Session expired");

        // when
        var forbiddenError = new ForbiddenError(forbidden);
        var unauthorizedError = new UnauthorizedError(unauthorized);

        // then
        forbiddenError.Descriptor.Should().BeSameAs(forbidden);
        forbiddenError.Code.Should().Be("permission:missing");
        unauthorizedError.Descriptor.Should().BeSameAs(unauthorized);
        unauthorizedError.Code.Should().Be("auth:expired");
    }

    [Fact]
    public void should_reuse_unauthorized_error_instance()
    {
        // when
        var error1 = UnauthorizedError.Instance;
        var error2 = UnauthorizedError.Instance;

        // then
        error1.Should().BeSameAs(error2);
        error1.Code.Should().Be(CommonErrorCodes.Unauthorized);
        error1.Message.Should().Be("Authentication required.");
    }

    [Fact]
    public void should_create_and_compare_precondition_failed_too_many_requests_and_service_unavailable_errors()
    {
        // given
        var preconditionDescriptor = new ErrorDescriptor("app:stale", "The document changed.");
        var rateDescriptor = new ErrorDescriptor("app:otp_limit", "Too many OTP attempts.");
        var unavailableDescriptor = new ErrorDescriptor("app:redis_down", "Cache unavailable.");

        // when
        var preconditionDefault = PreconditionFailedError.Instance;
        var preconditionStructured = new PreconditionFailedError(preconditionDescriptor);
        var tooManyA = new TooManyRequestsError(TimeSpan.FromSeconds(30), rateDescriptor, limit: 5, windowSeconds: 60);
        var tooManyB = new TooManyRequestsError(
            TimeSpan.FromSeconds(30),
            new ErrorDescriptor("app:otp_limit", "Too many OTP attempts."),
            limit: 5,
            windowSeconds: 60
        );
        var unavailableDefault = ServiceUnavailableError.Instance;
        var unavailableStructured = new ServiceUnavailableError(unavailableDescriptor, TimeSpan.FromSeconds(15));

        // then
        preconditionDefault.Code.Should().Be(CommonErrorCodes.PreconditionFailed);
        preconditionDefault.Message.Should().Be("A precondition the request sent evaluated to false.");
        preconditionDefault.Should().NotBe(preconditionStructured);
        preconditionDefault.GetHashCode().Should().Be(PreconditionFailedError.Instance.GetHashCode());
        preconditionDefault.Equals((PreconditionFailedError?)null).Should().BeFalse();
        preconditionStructured
            .Should()
            .Be(new PreconditionFailedError(new ErrorDescriptor("app:stale", "The document changed.")));
        preconditionStructured
            .GetHashCode()
            .Should()
            .Be(new PreconditionFailedError(new ErrorDescriptor("app:stale", "The document changed.")).GetHashCode());
        preconditionStructured
            .Should()
            .NotBe(new PreconditionFailedError(new ErrorDescriptor("app:other", "The document changed.")));
        preconditionStructured.Should().NotBe(new PreconditionFailedError(new ErrorDescriptor("app:stale", "Other.")));
        preconditionStructured.Code.Should().Be("app:stale");
        preconditionStructured.Message.Should().Be("The document changed.");

        tooManyA.Should().Be(tooManyB);
        tooManyA.GetHashCode().Should().Be(tooManyB.GetHashCode());
        tooManyA.Equals((TooManyRequestsError?)null).Should().BeFalse();
        tooManyA
            .Should()
            .NotBe(new TooManyRequestsError(TimeSpan.FromSeconds(31), rateDescriptor, limit: 5, windowSeconds: 60));
        tooManyA
            .Should()
            .NotBe(new TooManyRequestsError(TimeSpan.FromSeconds(30), rateDescriptor, limit: 6, windowSeconds: 60));
        tooManyA
            .Should()
            .NotBe(new TooManyRequestsError(TimeSpan.FromSeconds(30), rateDescriptor, limit: 5, windowSeconds: 61));
        tooManyA
            .Should()
            .NotBe(new TooManyRequestsError(TimeSpan.FromSeconds(30), descriptor: null, limit: 5, windowSeconds: 60));
        tooManyA
            .Should()
            .NotBe(
                new TooManyRequestsError(
                    TimeSpan.FromSeconds(30),
                    new ErrorDescriptor("app:other", "Too many OTP attempts."),
                    limit: 5,
                    windowSeconds: 60
                )
            );
        tooManyA
            .Should()
            .NotBe(
                new TooManyRequestsError(
                    TimeSpan.FromSeconds(30),
                    new ErrorDescriptor("app:otp_limit", "Other."),
                    limit: 5,
                    windowSeconds: 60
                )
            );
        new TooManyRequestsError(TimeSpan.FromSeconds(10)).Code.Should().Be(CommonErrorCodes.RateLimitExceeded);
        new TooManyRequestsError(TimeSpan.FromSeconds(10)).Message.Should().Be("Too many requests. Try again later.");
        tooManyA.Code.Should().Be("app:otp_limit");
        tooManyA.Limit.Should().Be(5);
        tooManyA.WindowSeconds.Should().Be(60);

        unavailableDefault.Code.Should().Be(CommonErrorCodes.ServiceUnavailable);
        unavailableDefault.Message.Should().Be("The service is temporarily unavailable. Try again later.");
        unavailableDefault.RetryAfter.Should().BeNull();
        unavailableDefault.GetHashCode().Should().Be(ServiceUnavailableError.Instance.GetHashCode());
        unavailableDefault.Equals((ServiceUnavailableError?)null).Should().BeFalse();
        unavailableStructured
            .Should()
            .Be(
                new ServiceUnavailableError(
                    new ErrorDescriptor("app:redis_down", "Cache unavailable."),
                    TimeSpan.FromSeconds(15)
                )
            );
        unavailableStructured
            .GetHashCode()
            .Should()
            .Be(
                new ServiceUnavailableError(
                    new ErrorDescriptor("app:redis_down", "Cache unavailable."),
                    TimeSpan.FromSeconds(15)
                ).GetHashCode()
            );
        unavailableStructured
            .Should()
            .NotBe(new ServiceUnavailableError(unavailableDescriptor, TimeSpan.FromSeconds(20)));
        unavailableStructured.Should().NotBe(new ServiceUnavailableError(descriptor: null, TimeSpan.FromSeconds(15)));
        unavailableStructured
            .Should()
            .NotBe(
                new ServiceUnavailableError(
                    new ErrorDescriptor("app:other", "Cache unavailable."),
                    TimeSpan.FromSeconds(15)
                )
            );
        unavailableStructured
            .Should()
            .NotBe(
                new ServiceUnavailableError(new ErrorDescriptor("app:redis_down", "Other."), TimeSpan.FromSeconds(15))
            );
        unavailableStructured.Code.Should().Be("app:redis_down");
        unavailableStructured.RetryAfter.Should().Be(TimeSpan.FromSeconds(15));
        unavailableDefault.Should().NotBe(unavailableStructured);
    }

    [Theory]
    [InlineData(0, 60, "limit")]
    [InlineData(-1, 60, "limit")]
    [InlineData(5, 0, "windowSeconds")]
    [InlineData(5, -2, "windowSeconds")]
    public void should_reject_non_positive_quota_metadata_on_too_many_requests_error(
        int limit,
        int windowSeconds,
        string expectedParam
    )
    {
        var act = () => new TooManyRequestsError(TimeSpan.FromSeconds(10), limit: limit, windowSeconds: windowSeconds);

        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(expectedParam);
    }

    [Fact]
    public void should_snapshot_conflict_and_validation_collections()
    {
        // given
        var first = new ErrorDescriptor("first", "First");
        var conflictInput = new[] { first };
        var validationInput = new[] { first };
        var validationMap = new Dictionary<string, IReadOnlyList<ErrorDescriptor>>(StringComparer.Ordinal)
        {
            ["email"] = validationInput,
        };
        var conflict = new ConflictError(conflictInput);
        var validation = Error.Validation(validationMap);

        // when
        conflictInput[0] = new ErrorDescriptor("changed", "Changed");
        validationInput[0] = new ErrorDescriptor("changed", "Changed");
        validationMap["email"] = [new ErrorDescriptor("replaced", "Replaced")];

        // then
        conflict.Errors.Should().ContainSingle().Which.Should().BeSameAs(first);
        validation.Errors["email"].Should().ContainSingle().Which.Should().BeSameAs(first);
    }

    [Fact]
    public void should_stay_equal_after_reading_code_and_metadata_when_not_found_errors()
    {
        // given - two logically-equal errors
        var a = new NotFoundError { Entity = "User", Key = "123" };
        var b = new NotFoundError { Entity = "User", Key = "123" };

        // when - reading the computed members on one (a `field`-backed cache here would poison record equality)
        _ = a.Code;
        _ = a.Metadata;

        // then - record equality and hashing remain stable
        a.Should().Be(b);
        (a == b).Should().BeTrue();
        a.GetHashCode().Should().Be(b.GetHashCode());
    }

    [Fact]
    public void should_stay_equal_after_reading_metadata_when_validation_errors()
    {
        // given - two errors sharing the same FieldErrors instance, so they are logically equal
        var fieldErrors = new Dictionary<string, IReadOnlyList<ErrorDescriptor>>(StringComparer.Ordinal)
        {
            ["email"] = [new ErrorDescriptor(CommonErrorCodes.ValidationFailed, "Email is required")],
        };
        var a = new ValidationError { Errors = fieldErrors };
        var b = a with { };

        // when - reading Metadata on one (a `field`-backed cache here would poison record equality)
        _ = a.Metadata;

        // then - record equality and hashing remain stable
        a.Should().Be(b);
        (a == b).Should().BeTrue();
        a.GetHashCode().Should().Be(b.GetHashCode());
    }

    [Fact]
    public void should_compare_separately_created_validation_errors_by_field_code_and_message()
    {
        // given
        var a = Error.Validation(
            new Dictionary<string, IReadOnlyList<ErrorDescriptor>>(StringComparer.Ordinal)
            {
                ["email"] = [new ErrorDescriptor("g:required", "Email is required")],
            }
        );
        var b = Error.Validation(
            new Dictionary<string, IReadOnlyList<ErrorDescriptor>>(StringComparer.Ordinal)
            {
                ["email"] = [new ErrorDescriptor("g:required", "Email is required")],
            }
        );

        // then
        a.Should().Be(b);
        a.GetHashCode().Should().Be(b.GetHashCode());
    }

    [Fact]
    public void should_create_each_kind_from_its_factory()
    {
        var descriptor = new ErrorDescriptor("app:code", "Message.");
        var second = new ErrorDescriptor("app:second", "Second.");
        var retryAfter = TimeSpan.FromSeconds(12);

        Error.NotFound("Order", 7).Should().Be(new NotFoundError { Entity = "Order", Key = "7" });
        Error.Conflict("Taken.").Should().Be(new ConflictError(CommonErrorCodes.Conflict, "Taken."));
        Error.Conflict("app:code", "Message.").Should().Be(new ConflictError(descriptor));
        Error.Conflict(descriptor).Errors.Should().ContainSingle().Which.Should().BeSameAs(descriptor);
        Error.Conflict(descriptor, second).Errors.Should().Equal(descriptor, second);
        Error.Validation(("email", "Required.")).Should().Be(ValidationError.FromFields(("email", "Required.")));
        Error.Forbidden("No.").Code.Should().Be(CommonErrorCodes.Forbidden);
        Error.Forbidden(descriptor).Descriptor.Should().BeSameAs(descriptor);
        Error.Unauthorized().Should().BeSameAs(UnauthorizedError.Instance);
        Error.Unauthorized("Expired.").Code.Should().Be(CommonErrorCodes.Unauthorized);
        Error.Unauthorized("Expired.", "auth:expired").Code.Should().Be("auth:expired");
        Error.Unauthorized(descriptor).Descriptor.Should().BeSameAs(descriptor);
        Error.PreconditionFailed().Should().BeSameAs(PreconditionFailedError.Instance);
        Error.PreconditionFailed("Changed.").Code.Should().Be(CommonErrorCodes.PreconditionFailed);
        Error.PreconditionFailed("Changed.", "app:stale").Code.Should().Be("app:stale");
        Error.PreconditionFailed(descriptor).Descriptor.Should().BeSameAs(descriptor);
        Error
            .TooManyRequests(retryAfter, descriptor, limit: 3, windowSeconds: 60)
            .Should()
            .Be(new TooManyRequestsError(retryAfter, descriptor, limit: 3, windowSeconds: 60));
        Error.ServiceUnavailable().Should().BeSameAs(ServiceUnavailableError.Instance);
        Error
            .ServiceUnavailable(descriptor, retryAfter)
            .Should()
            .Be(new ServiceUnavailableError(descriptor, retryAfter));
    }

    [Fact]
    public void should_write_a_not_found_key_with_the_invariant_culture()
    {
        using var _ = CultureHelper.Use("ar-EG");

        Error.NotFound("Rate", 1234.5m).Key.Should().Be("1234.5");
        Error.NotFound("Order", new MoneyAmount(1234.5m)).Key.Should().Be("1234.5");
        Error.NotFound("Order", new Uri("urn:a")).Key.Should().Be("urn:a");
    }

    [Fact]
    public void should_refuse_a_null_not_found_key()
    {
        var act = () => Error.NotFound("User", (UserId)null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("key");
    }

    [Fact]
    public void should_find_the_descriptor_inside_a_conflict_or_a_validation_error()
    {
        var first = new ErrorDescriptor("user:taken", "Taken.", ValidationSeverity.Warning, ("field", "email"));
        var other = new ErrorDescriptor("user:required", "Required.");
        var validation = Error.Validation(
            new Dictionary<string, IReadOnlyList<ErrorDescriptor>>(StringComparer.Ordinal)
            {
                ["name"] = [other],
                ["email"] = [other, first],
            }
        );
        var conflict = Error.Conflict(other, first);

        validation.FindDescriptor(first.Code).Should().BeSameAs(first);
        conflict.FindDescriptor(first.Code).Should().BeSameAs(first);
        validation.FindDescriptor("user:TAKEN").Should().BeNull();
        validation.FindDescriptor(validation.Code).Should().BeNull();
        conflict.FindDescriptor(conflict.Code).Should().BeNull();
    }

    [Fact]
    public void should_keep_the_original_descriptor_on_single_errors()
    {
        var descriptor = new ErrorDescriptor("app:locked", "Locked.", ValidationSeverity.Warning, ("id", 17));
        Error[] errors =
        [
            Error.Forbidden(descriptor),
            Error.Unauthorized(descriptor),
            Error.PreconditionFailed(descriptor),
            Error.TooManyRequests(TimeSpan.FromSeconds(5), descriptor),
            Error.ServiceUnavailable(descriptor),
        ];

        foreach (var error in errors)
        {
            error.FindDescriptor(descriptor.Code).Should().BeSameAs(descriptor);
            error.FindDescriptor("app:missing").Should().BeNull();
        }
    }

    [Fact]
    public void should_describe_an_error_that_carries_no_descriptor_by_its_code_message_and_metadata()
    {
        Error[] errors =
        [
            Error.NotFound("User", 1),
            Error.Unauthorized(),
            Error.PreconditionFailed(),
            Error.TooManyRequests(TimeSpan.FromSeconds(5)),
            Error.ServiceUnavailable(),
            new AppError(),
        ];

        foreach (var error in errors)
        {
            var match = error.FindDescriptor(error.Code);

            match.Should().NotBeNull();
            match.Code.Should().Be(error.Code);
            match.Description.Should().Be(error.Message);
            match.Params.Should().BeEquivalentTo(error.Metadata);
        }
    }

    [Fact]
    public void should_match_every_kind_in_a_switch_without_a_default_arm()
    {
        // The build treats the compiler's missing-kind warning as an error, so this compiles only while it is complete.
        static int status(Error error) =>
            error switch
            {
                NotFoundError => 404,
                UnauthorizedError => 401,
                ForbiddenError => 403,
                ConflictError => 409,
                PreconditionFailedError => 412,
                ValidationError => 422,
                TooManyRequestsError => 429,
                ServiceUnavailableError => 503,
                CustomError => 400,
            };

        status(Error.Conflict("Taken.")).Should().Be(409);
        status(new AppError()).Should().Be(400);
    }

    private sealed record AppError : CustomError
    {
        public override string Code => "app:custom";

        public override string Message => "Custom failure.";

        public override IReadOnlyDictionary<string, object?> Metadata =>
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["count"] = 2 };
    }
}
