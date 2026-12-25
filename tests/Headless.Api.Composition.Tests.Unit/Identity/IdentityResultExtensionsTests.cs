// Copyright (c) Mahmoud Shaheen. All rights reserved.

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
    public void should_carry_every_identity_error_as_a_conflict()
    {
        // given
        var failed = IdentityResult.Failed(
            new IdentityError { Code = "user:duplicate_email", Description = "The email is taken." },
            new IdentityError { Code = "user:weak_password", Description = "The password is too weak." }
        );

        // when
        failed.ToResult().TryGetError(out var error).Should().BeTrue();

        // then
        error
            .Should()
            .BeOfType<ConflictError>()
            .Which.Errors.Select(descriptor => descriptor.Code)
            .Should()
            .Equal("user:duplicate_email", "user:weak_password");
    }

    [Fact]
    public void should_report_an_unknown_error_when_identity_failed_without_one()
    {
        // when
        IdentityResult.Failed().ToResult().TryGetError(out var error).Should().BeTrue();

        // then
        error.Should().BeOfType<ConflictError>().Which.Errors.Should().ContainSingle();
    }
}
