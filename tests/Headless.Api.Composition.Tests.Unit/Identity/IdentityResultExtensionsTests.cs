// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Api.Identity;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Identity;

namespace Tests.Identity;

public sealed class IdentityResultExtensionsTests : TestBase
{
    [Fact]
    public void should_succeed_without_a_value_when_identity_succeeded()
    {
        IdentityResult.Success.ToResult().IsSuccess.Should().BeTrue();
    }

    [Fact]
    public void should_carry_the_first_error_as_a_conflict_when_no_field_broke_a_rule()
    {
        // given
        var describer = new IdentityErrorDescriber();
        var failed = IdentityResult.Failed(
            describer.DuplicateUserName("sara"),
            describer.DuplicateEmail("s@example.com")
        );

        // when
        var error = _ErrorOf(failed);

        // then
        error.Should().BeOfType<ConflictError>().Which.Code.Should().Be(nameof(describer.DuplicateUserName));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_report_every_input_failure_under_its_field(bool headlessDescriber)
    {
        // given
        var describer = headlessDescriber ? new HeadlessIdentityErrorDescriber() : new IdentityErrorDescriber();
        IdentityError[] password =
        [
            describer.PasswordTooShort(8),
            describer.PasswordRequiresUniqueChars(3),
            describer.PasswordRequiresNonAlphanumeric(),
            describer.PasswordRequiresDigit(),
            describer.PasswordRequiresLower(),
            describer.PasswordRequiresUpper(),
        ];
        var failed = IdentityResult.Failed([
            .. password,
            describer.InvalidUserName("a b"),
            describer.InvalidEmail("x"),
            describer.InvalidRoleName(""),
        ]);

        // when
        var error = _ErrorOf(failed);

        // then
        var fields = error.Should().BeOfType<ValidationError>().Subject.Errors;
        fields.Keys.Should().BeEquivalentTo("password", "userName", "email", "role");
        fields["password"].Select(x => x.Code).Should().Equal(password.Select(x => x.Code));
    }

    [Fact]
    public void should_leave_every_failure_that_depends_on_what_is_stored_a_conflict()
    {
        // given
        IdentityErrorDescriber[] describers = [new HeadlessIdentityErrorDescriber(), new IdentityErrorDescriber()];

        foreach (var describer in describers)
        {
            IdentityError[] failures =
            [
                describer.DefaultError(),
                describer.ConcurrencyFailure(),
                describer.InvalidToken(),
                describer.RecoveryCodeRedemptionFailed(),
                describer.LoginAlreadyAssociated(),
                describer.DuplicateUserName("sara"),
                describer.DuplicateEmail("s@example.com"),
                describer.DuplicateRoleName("admin"),
                describer.UserAlreadyHasPassword(),
                describer.UserLockoutNotEnabled(),
                describer.UserAlreadyInRole("admin"),
                describer.UserNotInRole("admin"),
            ];

            foreach (var failure in failures)
            {
                // when
                var error = _ErrorOf(IdentityResult.Failed(failure));

                // then
                error.Should().BeOfType<ConflictError>(failure.Code).Which.Code.Should().Be(failure.Code);
            }
        }
    }

    [Fact]
    public void should_report_only_the_input_failures_when_identity_reports_both_kinds()
    {
        // given
        var describer = new HeadlessIdentityErrorDescriber();
        var failed = IdentityResult.Failed(describer.DuplicateUserName("sara"), describer.InvalidEmail("x"));

        // when
        var error = _ErrorOf(failed);

        // then
        error.Should().BeOfType<ValidationError>().Which.Errors.Keys.Should().Equal("email");
    }

    [Fact]
    public void should_report_a_weak_password_under_the_field_the_caller_names()
    {
        // given
        var failed = IdentityResult.Failed(new HeadlessIdentityErrorDescriber().PasswordTooShort(8));

        // when
        failed.ToResult(passwordField: "newPassword").TryGetError(out var error).Should().BeTrue();

        // then
        error.Should().BeOfType<ValidationError>().Which.Errors.Keys.Should().Equal("newPassword");
    }

    // ChangePasswordAsync reports this one: the caller typed a wrong value into a field, which they can correct.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_report_a_wrong_current_password_under_its_own_field(bool headlessDescriber)
    {
        // given
        var describer = headlessDescriber ? new HeadlessIdentityErrorDescriber() : new IdentityErrorDescriber();
        var mismatch = describer.PasswordMismatch();
        var failed = IdentityResult.Failed(mismatch);

        // when
        var byDefault = _ErrorOf(failed);
        failed
            .ToResult("newPassword", currentPasswordField: "oldPassword")
            .TryGetError(out var named)
            .Should()
            .BeTrue();

        // then
        var fields = byDefault.Should().BeOfType<ValidationError>().Subject.Errors;
        fields.Should().ContainSingle().Which.Key.Should().Be("currentPassword");
        fields["currentPassword"].Should().ContainSingle().Which.Code.Should().Be(mismatch.Code);
        named.Should().BeOfType<ValidationError>().Which.Errors.Keys.Should().Equal("oldPassword");
    }

    [Fact]
    public void should_keep_the_kind_and_params_of_an_error_an_own_validator_reports()
    {
        // given
        var rule = new ValidationError("app:password_has_name", "Leave your name out.", ("name", "sara"));
        var refusal = new ForbiddenError("app:sign_up_closed", "Sign-up is closed.");

        // when
        var broken = _ErrorOf(IdentityResult.Failed(rule.ToIdentityError()));
        var refused = _ErrorOf(IdentityResult.Failed(refusal.ToIdentityError()));

        // then - no field is known for an application's own rule
        var fields = broken.Should().BeOfType<ValidationError>().Subject.Errors;
        fields.Keys.Should().Equal("");
        fields[""].Should().ContainSingle().Which.Params.Should().ContainKey("name").WhoseValue.Should().Be("sara");
        refused.Should().BeSameAs(refusal);
    }

    [Fact]
    public void should_report_the_fields_an_own_validator_named()
    {
        // given
        var rule = new ValidationError("app:password_has_name", "Leave your name out.");
        var describer = new IdentityErrorDescriber();

        // when
        var error = _ErrorOf(
            IdentityResult.Failed(
                describer.PasswordTooShort(8),
                Error.Validation("password", rule).ToIdentityError(),
                Error.Validation("nickname", rule).ToIdentityError()
            )
        );

        // then
        var fields = error.Should().BeOfType<ValidationError>().Subject.Errors;
        fields.Keys.Should().BeEquivalentTo("password", "nickname");
        fields["password"]
            .Select(broken => broken.Code)
            .Should()
            .Equal(nameof(describer.PasswordTooShort), "app:password_has_name");
        fields["nickname"].Should().Equal(rule);
    }

    [Fact]
    public void should_stay_a_conflict_when_an_own_validator_leaves_out_the_code_or_the_description()
    {
        // when
        var withoutCode = _ErrorOf(IdentityResult.Failed(new IdentityError { Description = "Leave your name out." }));
        var withoutText = _ErrorOf(IdentityResult.Failed(new IdentityError { Code = "HasName" }));

        // then
        var unknown = GeneralErrors.UnknownError();
        withoutCode.Should().Be(new ConflictError(unknown.Code, "Leave your name out."));
        withoutText.Should().Be(new ConflictError("HasName", unknown.Message));
    }

    [Fact]
    public void should_report_an_unknown_error_when_identity_failed_without_one()
    {
        // when
        var error = _ErrorOf(IdentityResult.Failed());

        // then
        error.Should().BeOfType<ConflictError>().Which.Code.Should().Be(GeneralErrors.UnknownError().Code);
    }

    private static Error _ErrorOf(IdentityResult failed)
    {
        failed.ToResult().TryGetError(out var error).Should().BeTrue();

        return error!;
    }
}
