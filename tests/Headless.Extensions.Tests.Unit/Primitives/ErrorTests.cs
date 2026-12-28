// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using Headless.Primitives;

namespace Tests.Primitives;

public sealed class ErrorTests
{
    private const string _Code = "app:code";
    private const string _Message = "Message.";
    private static readonly TimeSpan _Wait = TimeSpan.FromSeconds(12);

    [Fact]
    public void should_create_each_kind_from_its_factory()
    {
        Error.InvalidRequest(_Code, _Message).Should().Be(new InvalidRequestError(_Code, _Message));
        Error.NotFound(_Code, _Message).Should().Be(new NotFoundError(_Code, _Message));
        Error.Conflict(_Message).Should().Be(new ConflictError(CommonErrorCodes.Conflict, _Message));
        Error.Conflict(_Code, _Message).Should().Be(new ConflictError(_Code, _Message));
        Error.Forbidden(_Message).Should().Be(new ForbiddenError(CommonErrorCodes.Forbidden, _Message));
        Error.Forbidden(_Code, _Message).Should().Be(new ForbiddenError(_Code, _Message));
        Error.Unauthenticated(_Code, _Message).Should().Be(new UnauthenticatedError(_Code, _Message));
        Error.PreconditionFailed(_Code, _Message).Should().Be(new PreconditionFailedError(_Code, _Message));
        Error.RateLimited(_Code, _Message, _Wait).Should().Be(new RateLimitedError(_Code, _Message, _Wait));
        Error.Unavailable(_Code, _Message).Should().Be(new UnavailableError(_Code, _Message));
    }

    [Fact]
    public void should_carry_the_code_and_message_it_was_created_with()
    {
        var error = Error.NotFound("order:not_found", "The order was not found.");

        error.Code.Should().Be("order:not_found");
        error.Message.Should().Be("The order was not found.");
        error.Params.Should().BeNull();
    }

    [Fact]
    public void should_share_one_instance_of_each_standard_error()
    {
        (Error First, Error Second, string Code)[] standard =
        [
            (Error.InvalidRequest(), Error.InvalidRequest(), "g:invalid_request"),
            (Error.Unauthenticated(), Error.Unauthenticated(), "g:unauthenticated"),
            (Error.PreconditionFailed(), Error.PreconditionFailed(), "g:precondition_failed"),
            (Error.Unavailable(), Error.Unavailable(), "g:unavailable"),
        ];

        standard
            .Should()
            .AllSatisfy(row =>
            {
                row.First.Should().BeSameAs(row.Second);
                row.First.Code.Should().Be(row.Code);
                row.First.Message.Should().NotBeNullOrWhiteSpace();
            });
        Error.RateLimited(_Wait).Code.Should().Be("g:rate_limited");
    }

    [Fact]
    public void should_compare_errors_by_kind_code_and_message()
    {
        Error error = Error.Conflict(_Code, _Message);

        error.Should().Be(Error.Conflict(_Code, _Message));
        error.GetHashCode().Should().Be(Error.Conflict(_Code, _Message).GetHashCode());
        error
            .Should()
            .Be(Error.Conflict(_Code, _Message).WithParam("id", 1), "the message already says what a param holds");
        error.Should().NotBe(Error.Conflict("app:other", _Message));
        error.Should().NotBe(Error.Conflict(_Code, "Other."));
        error.Should().NotBe(Error.Forbidden(_Code, _Message));
        error.Equals(null).Should().BeFalse();
    }

    [Fact]
    public void should_compare_the_members_a_kind_adds()
    {
        var limited = Error.RateLimited(_Code, _Message, _Wait) with { Limit = 5, WindowSeconds = 60 };
        var unavailable = Error.Unavailable(_Code, _Message) with { RetryAfter = _Wait };

        limited.Should().Be(Error.RateLimited(_Code, _Message, _Wait) with { Limit = 5, WindowSeconds = 60 });
        limited.Should().NotBe(limited with { RetryAfter = TimeSpan.FromSeconds(13) });
        limited.Should().NotBe(limited with { Limit = 6 });
        limited.Should().NotBe(limited with { WindowSeconds = 61 });
        unavailable.Should().Be(Error.Unavailable(_Code, _Message) with { RetryAfter = _Wait });
        unavailable.Should().NotBe(Error.Unavailable(_Code, _Message));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void should_refuse_a_quota_that_is_not_positive(int value)
    {
        var limit = () => Error.RateLimited(_Wait) with { Limit = value };
        var window = () => Error.RateLimited(_Wait) with { WindowSeconds = value };

        limit.Should().Throw<ArgumentOutOfRangeException>();
        window.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void should_refuse_a_null_code_or_message()
    {
        var code = () => Error.Conflict(null!, _Message);
        var message = () => Error.Conflict(_Code, null!);

        code.Should().Throw<ArgumentNullException>();
        message.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void should_group_the_messages_of_a_repeated_field()
    {
        var error = Error.Validation(
            ("email", "Email is required"),
            ("email", "Email is invalid"),
            ("name", "Name is required")
        );

        error.Code.Should().Be("g:validation_failed");
        error.Message.Should().Be("One or more validation errors occurred.");
        error.FieldErrors.Should().HaveCount(2);
        error.FieldErrors["email"].Should().Equal("Email is required", "Email is invalid");
        error.Errors["name"].Should().ContainSingle().Which.Code.Should().Be(CommonErrorCodes.ValidationFailed);
    }

    [Fact]
    public void should_be_one_rule_until_a_field_is_named()
    {
        // given
        var rule = new ValidationError("order:quantity_too_small", "Order at least 1.", ("minimum", 1));

        // when
        var error = Error.Validation("quantity", rule);

        // then
        rule.Errors.Should().BeEmpty();
        rule.FieldErrors.Should().BeEmpty();
        error.Errors.Should().ContainSingle().Which.Key.Should().Be("quantity");
        error.Errors["quantity"].Should().ContainSingle().Which.Should().BeSameAs(rule);
        error.Should().NotBe(rule);
    }

    [Fact]
    public void should_refuse_a_validation_error_without_rules()
    {
        Action[] acts =
        [
            () => Error.Validation(),
            () => Error.Validation("quantity"),
            () => Error.Validation(_Fields()),
            () => Error.Validation(_Fields(("quantity", []))),
            () => Error.Validation(_Fields(("quantity", [null!]))),
        ];

        acts.Should().AllSatisfy(act => act.Should().Throw<ArgumentException>());
    }

    [Fact]
    public void should_refuse_fields_inside_a_field()
    {
        var act = () => Error.Validation("lines", Error.Validation(("quantity", "Too small.")));

        act.Should().Throw<ArgumentException>().WithMessage("*reports fields itself*");
    }

    [Fact]
    public void should_snapshot_the_rules_of_each_field()
    {
        // given
        var first = new ValidationError("app:first", "First");
        ValidationError[] rules = [first];
        var fields = _Fields(("email", rules));
        var error = Error.Validation(fields);

        // when
        rules[0] = new ValidationError("app:changed", "Changed");
        fields["email"] = [new ValidationError("app:replaced", "Replaced")];

        // then
        error.Errors["email"].Should().ContainSingle().Which.Should().BeSameAs(first);
    }

    [Fact]
    public void should_compare_validation_errors_by_their_fields_and_rules()
    {
        var error = Error.Validation(("email", "Required."), ("name", "Too long."));

        error.Should().Be(Error.Validation(("name", "Too long."), ("email", "Required.")));
        error.GetHashCode().Should().Be(Error.Validation(("name", "Too long."), ("email", "Required.")).GetHashCode());
        error.Should().NotBe(Error.Validation(("email", "Required.")));
        error.Should().NotBe(Error.Validation(("email", "Other."), ("name", "Too long.")));
        error.Should().NotBe(Error.Validation(("mail", "Required."), ("name", "Too long.")));
        new ValidationError(_Code, _Message).Should().Be(new ValidationError(_Code, _Message));
        new ValidationError(_Code, _Message).Should().NotBe(new ValidationError("app:other", _Message));
    }

    [Fact]
    public void should_find_an_error_by_its_code()
    {
        // given
        var taken = new ValidationError("user:taken", "Taken.", ("field", "email"));
        var required = new ValidationError("user:required", "Required.");
        var fields = Error.Validation(_Fields(("name", [required]), ("email", [required, taken])));
        Error conflict = Error.Conflict(_Code, _Message);

        // then
        fields.Find("user:taken").Should().BeSameAs(taken);
        fields.Find("user:TAKEN").Should().BeNull();
        fields.Find(fields.Code).Should().BeNull();
        taken.Find("user:taken").Should().BeSameAs(taken);
        conflict.Find(_Code).Should().BeSameAs(conflict);
        conflict.Find("app:missing").Should().BeNull();
    }

    [Fact]
    public void should_keep_the_kind_when_a_parameter_is_added()
    {
        // when: the variables' declared types are the proof that the kind survives
        ConflictError conflict = Error.Conflict(_Code, _Message).WithParam("OrderId", 10);
        RateLimitedError limited = (Error.RateLimited(_Code, _Message, _Wait) with { Limit = 5 }).WithParam("a", 1);
        AppError custom = new AppError(2).WithParam("extra", true);

        // then
        conflict.Params.Should().Equal(new Dictionary<string, object?>(StringComparer.Ordinal) { ["orderId"] = 10 });
        limited.RetryAfter.Should().Be(_Wait);
        limited.Limit.Should().Be(5);
        custom.Count.Should().Be(2);
        custom.Params!.Keys.Should().BeEquivalentTo("count", "extra");

        // and a kind known only as Error keeps its runtime kind
        Error unknown = conflict;
        unknown.WithParam("more", 1).Should().BeOfType<ConflictError>();
    }

    [Fact]
    public void should_not_change_the_error_a_parameter_is_added_to()
    {
        // given
        var original = Error.Conflict("order:cancelled", "Order is cancelled.");

        // when
        var one = original.WithParam("orderId", 10);
        var two = one.WithParams(
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["OrderId"] = 20, ["Reason"] = "timeout" }
        );

        // then
        original.Params.Should().BeNull();
        one.Params!["orderId"].Should().Be(10);
        two.Params.Should().HaveCount(2);
        two.Params!["orderId"].Should().Be(20);
        two.Params!["reason"].Should().Be("timeout");
        two.WithParams(new Dictionary<string, object?>(StringComparer.Ordinal)).Should().BeSameAs(two);
    }

    [Fact]
    public void should_name_params_in_camel_case_from_every_entry_point()
    {
        // given
        var values = new Dictionary<string, object?>(StringComparer.Ordinal) { ["MinLength"] = 8 };

        // when
        var fromTuples = new ConflictError(_Code, _Message, ("MinLength", 8), ("MINLENGTH", 9));
        var fromInit = Error.Conflict(_Code, _Message) with { Params = values };
        var fromWith = Error.Conflict(_Code, _Message).WithParams(values);

        // then
        fromTuples.Params.Should().ContainSingle();
        fromInit.Params.Should().ContainKey("minLength").WhoseValue.Should().Be(8);
        fromWith.Params!["MINLENGTH"].Should().Be(8, "lookups ignore case");
        (fromInit with { Params = null }).Params.Should().BeNull();
        (fromInit with { Params = new Dictionary<string, object?>(StringComparer.Ordinal) }).Params.Should().BeNull();
    }

    [Fact]
    public void should_give_no_caller_a_way_to_change_shared_params()
    {
        // given
        var source = new Dictionary<string, object?>(StringComparer.Ordinal) { ["id"] = 1 };
        var error = Error.Conflict(_Code, _Message) with { Params = source };

        // when
        source["id"] = 2;
        var write = () => ((IDictionary<string, object?>)error.Params!)["id"] = 3;
        var clear = () => ((IDictionary)error.Params!).Clear();

        // then
        write.Should().Throw<NotSupportedException>();
        clear.Should().Throw<NotSupportedException>();
        error.Params.Should().NotBeAssignableTo<Dictionary<string, object?>>();
        error.Params!["id"].Should().Be(1);
    }

    [Fact]
    public void should_convert_a_kind_to_a_result_with_and_without_a_value()
    {
        // given
        var missing = Error.NotFound("order:not_found", "The order was not found.");

        // when
        Result plain = missing;
        Result<int> valued = missing;

        // then
        plain.TryGetError(out var plainError).Should().BeTrue();
        plainError.Should().BeSameAs(missing);
        valued.TryGetError(out var valuedError).Should().BeTrue();
        valuedError.Should().BeSameAs(missing);
    }

    [Fact]
    public void should_throw_a_new_exception_each_time_one_shared_error_is_thrown()
    {
        // given
        var shared = Error.Unauthenticated();
        Action act = () => throw shared;

        // when
        var first = act.Should().Throw<UnauthenticatedException>().Which;
        first.Data["request"] = "first";
        var second = act.Should().Throw<UnauthenticatedException>().Which;

        // then
        second.Should().NotBeSameAs(first);
        second.Data.Count.Should().Be(0);
        second.Error.Should().BeSameAs(first.Error).And.BeSameAs(shared);
    }

    [Fact]
    public void should_match_every_kind_in_a_switch_without_a_default_arm()
    {
        // The build treats the compiler's missing-kind warning as an error, so this compiles only while it is complete.
        static int status(Error error) =>
            error switch
            {
                InvalidRequestError => 400,
                NotFoundError => 404,
                UnauthenticatedError => 401,
                ForbiddenError => 403,
                ConflictError => 409,
                PreconditionFailedError => 412,
                ValidationError => 422,
                RateLimitedError => 429,
                UnavailableError => 503,
                CustomError => 402,
            };

        status(Error.Conflict("Taken.")).Should().Be(409);
        status(new AppError(2)).Should().Be(402);
    }

    private static Dictionary<string, IReadOnlyList<ValidationError>> _Fields(
        params (string Field, IReadOnlyList<ValidationError> Rules)[] fields
    )
    {
        return fields.ToDictionary(field => field.Field, field => field.Rules, StringComparer.Ordinal);
    }

    private sealed record AppError(int Count) : CustomError("app:custom", "Custom failure.", ("count", Count));
}
