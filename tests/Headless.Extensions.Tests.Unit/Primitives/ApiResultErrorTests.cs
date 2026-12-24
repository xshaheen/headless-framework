// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Tests.Primitives;

public sealed class ApiResultErrorTests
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
            new ErrorDescriptor(ApiResultErrorCodes.Unauthorized, "Authentication required.")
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
        error.Errors["Contact.Email"][0].Code.Should().Be(ApiResultErrorCodes.ValidationFailed);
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
        var error = ValidationError.FromErrorDescriptors(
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
        var error = new ForbiddenError(new ErrorDescriptor(ApiResultErrorCodes.Forbidden, "You cannot delete this"));

        // then
        error.Code.Should().Be(ApiResultErrorCodes.Forbidden);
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
        forbiddenError.Error.Should().BeSameAs(forbidden);
        forbiddenError.Code.Should().Be("permission:missing");
        unauthorizedError.Error.Should().BeSameAs(unauthorized);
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
        error1.Code.Should().Be(ApiResultErrorCodes.Unauthorized);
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
        preconditionDefault.Code.Should().Be(ApiResultErrorCodes.PreconditionFailed);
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
            .NotBe(new TooManyRequestsError(TimeSpan.FromSeconds(30), error: null, limit: 5, windowSeconds: 60));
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
        new TooManyRequestsError(TimeSpan.FromSeconds(10)).Code.Should().Be(ApiResultErrorCodes.RateLimitExceeded);
        new TooManyRequestsError(TimeSpan.FromSeconds(10)).Message.Should().Be("Too many requests. Try again later.");
        tooManyA.Code.Should().Be("app:otp_limit");
        tooManyA.Limit.Should().Be(5);
        tooManyA.WindowSeconds.Should().Be(60);

        unavailableDefault.Code.Should().Be(ApiResultErrorCodes.ServiceUnavailable);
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
        unavailableStructured.Should().NotBe(new ServiceUnavailableError(error: null, TimeSpan.FromSeconds(15)));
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
    public void should_construct_412_429_and_503_results_from_api_result_factories()
    {
        var genericPrecondition = ApiResult<string>.PreconditionFailed();
        var genericPreconditionMsg = ApiResult<string>.PreconditionFailed("Version changed.");
        var genericPreconditionDescriptor = ApiResult<string>.PreconditionFailed(
            new ErrorDescriptor("app:stale", "Stale.")
        );
        var unitPreconditionDefault = ApiResult.PreconditionFailed();
        var unitPrecondition = ApiResult.PreconditionFailed("Version changed.");
        var genericTooMany = ApiResult<string>.TooManyRequests(TimeSpan.FromSeconds(12));
        var unitTooMany = ApiResult.TooManyRequests(
            TimeSpan.FromSeconds(12),
            new ErrorDescriptor("app:limit", "Slow down."),
            limit: 3,
            windowSeconds: 60
        );
        var genericUnavailable = ApiResult<string>.ServiceUnavailable();
        var genericUnavailableStructured = ApiResult<string>.ServiceUnavailable(
            new ErrorDescriptor("app:down", "Try later."),
            TimeSpan.FromSeconds(5)
        );
        var unitUnavailableDefault = ApiResult.ServiceUnavailable();
        var unitUnavailable = ApiResult.ServiceUnavailable(
            new ErrorDescriptor("app:down", "Try later."),
            TimeSpan.FromSeconds(5)
        );

        genericPrecondition.Error.Should().BeSameAs(PreconditionFailedError.Instance);
        genericPreconditionMsg
            .Error.Should()
            .BeOfType<PreconditionFailedError>()
            .Which.Message.Should()
            .Be("Version changed.");
        genericPreconditionDescriptor
            .Error.Should()
            .BeOfType<PreconditionFailedError>()
            .Which.Code.Should()
            .Be("app:stale");
        unitPreconditionDefault.Error.Should().BeSameAs(PreconditionFailedError.Instance);
        unitPrecondition
            .Error.Should()
            .BeOfType<PreconditionFailedError>()
            .Which.Message.Should()
            .Be("Version changed.");
        genericTooMany
            .Error.Should()
            .BeOfType<TooManyRequestsError>()
            .Which.RetryAfter.Should()
            .Be(TimeSpan.FromSeconds(12));
        unitTooMany.Error.Should().BeOfType<TooManyRequestsError>().Which.Limit.Should().Be(3);
        genericUnavailable.Error.Should().BeSameAs(ServiceUnavailableError.Instance);
        genericUnavailableStructured
            .Error.Should()
            .BeOfType<ServiceUnavailableError>()
            .Which.RetryAfter.Should()
            .Be(TimeSpan.FromSeconds(5));
        unitUnavailableDefault.Error.Should().BeSameAs(ServiceUnavailableError.Instance);
        unitUnavailable
            .Error.Should()
            .BeOfType<ServiceUnavailableError>()
            .Which.RetryAfter.Should()
            .Be(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void should_preserve_structured_descriptors_when_flattening_412_429_and_503_errors()
    {
        var stale = new ErrorDescriptor("app:stale", "Stale version.", ValidationSeverity.Warning, ("version", 7));
        var limited = new ErrorDescriptor("app:limit", "Slow down.", ValidationSeverity.Warning, ("budget", 3));
        var down = new ErrorDescriptor("app:down", "Try later.", ValidationSeverity.Information, ("region", "west"));
        var aggregate = new AggregateError
        {
            Errors =
            [
                new PreconditionFailedError(stale),
                new AggregateError
                {
                    Errors =
                    [
                        new TooManyRequestsError(TimeSpan.FromMinutes(1), limited),
                        new ServiceUnavailableError(down),
                    ],
                },
            ],
        };

        aggregate
            .ToErrorDescriptors()
            .Should()
            .BeEquivalentTo(new[] { stale, limited, down }, options => options.WithStrictOrdering());
    }

    [Fact]
    public void should_create_aggregate_error()
    {
        // given
        var errors = new ApiResultError[]
        {
            new NotFoundError { Entity = "User", Key = "1" },
            new NotFoundError { Entity = "Order", Key = "2" },
        };

        // when
        var error = new AggregateError { Errors = errors };

        // then
        error.Code.Should().Be("aggregate:multiple_errors");
        error.Message.Should().Be("2 errors occurred.");
        error.Errors.Should().HaveCount(2);
    }

    [Fact]
    public void should_compare_independent_aggregates_by_ordered_errors()
    {
        // given
        var a = new AggregateError
        {
            Errors = [new ConflictError("first", "First"), new ConflictError("second", "Second")],
        };
        var b = new AggregateError
        {
            Errors = [new ConflictError("first", "First"), new ConflictError("second", "Second")],
        };

        // then
        a.Should().Be(b);
        a.GetHashCode().Should().Be(b.GetHashCode());
    }

    [Fact]
    public void should_snapshot_conflict_aggregate_and_validation_collections()
    {
        // given
        var first = new ErrorDescriptor("first", "First");
        var conflictInput = new[] { first };
        var aggregateInput = new ApiResultError[] { new ConflictError(first) };
        var validationInput = new[] { first };
        var validationMap = new Dictionary<string, IReadOnlyList<ErrorDescriptor>>(StringComparer.Ordinal)
        {
            ["email"] = validationInput,
        };
        var conflict = new ConflictError(conflictInput);
        var aggregate = new AggregateError { Errors = aggregateInput };
        var validation = ValidationError.FromErrorDescriptors(validationMap);

        // when
        conflictInput[0] = new ErrorDescriptor("changed", "Changed");
        aggregateInput[0] = new ConflictError("changed", "Changed");
        validationInput[0] = new ErrorDescriptor("changed", "Changed");
        validationMap["email"] = [new ErrorDescriptor("replaced", "Replaced")];

        // then
        conflict.Errors.Should().ContainSingle().Which.Should().BeSameAs(first);
        aggregate.Errors.Should().ContainSingle().Which.Code.Should().Be("first");
        validation.Errors["email"].Should().ContainSingle().Which.Should().BeSameAs(first);
    }

    [Fact]
    public void should_create_custom_error()
    {
        // when
        var error = ApiResultError.Custom("custom:error", "Custom error message");

        // then
        error.Code.Should().Be("custom:error");
        error.Message.Should().Be("Custom error message");
        error.Metadata.Should().BeNull();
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
            ["email"] = [new ErrorDescriptor(ApiResultErrorCodes.ValidationFailed, "Email is required")],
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
        var a = ValidationError.FromErrorDescriptors(
            new Dictionary<string, IReadOnlyList<ErrorDescriptor>>(StringComparer.Ordinal)
            {
                ["email"] = [new ErrorDescriptor("g:required", "Email is required")],
            }
        );
        var b = ValidationError.FromErrorDescriptors(
            new Dictionary<string, IReadOnlyList<ErrorDescriptor>>(StringComparer.Ordinal)
            {
                ["email"] = [new ErrorDescriptor("g:required", "Email is required")],
            }
        );

        // then
        a.Should().Be(b);
        a.GetHashCode().Should().Be(b.GetHashCode());
    }
}
