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
                describer.PasswordMismatch(),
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
