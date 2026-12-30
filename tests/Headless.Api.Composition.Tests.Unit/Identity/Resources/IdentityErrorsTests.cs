// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Api.Identity;
using Headless.Primitives;
using Headless.Testing.Tests;
using Humanizer;

namespace Tests.Identity.Resources;

public sealed class IdentityErrorsTests : TestBase
{
    [Fact]
    public void should_humanize_cooldown_durations_in_arabic_when_ui_culture_is_arabic()
    {
        // given: CultureInfo.CurrentUICulture flows through the async context, so this swap stays local to the test.
        var originalUiCulture = CultureInfo.CurrentUICulture;
        var arabic = CultureInfo.GetCultureInfo("ar");
        var cooldown = TimeSpan.FromMinutes(10);
        var remaining = TimeSpan.FromMinutes(5);

        try
        {
            CultureInfo.CurrentUICulture = arabic;

            // when
            var descriptor = IdentityErrors.Auth.RequestForgetPasswordCooldown(remaining, cooldown);

            // then: the durations come from Humanizer.Core.ar, not the English fallback
            var arabicRemaining = remaining.Humanize(culture: arabic);
            arabicRemaining.Should().NotBe(remaining.Humanize(culture: CultureInfo.InvariantCulture));
            arabicRemaining.Should().NotContainAny("minute", "Minute");
            descriptor.Message.Should().Contain(arabicRemaining);
            descriptor.Message.Should().Contain(cooldown.Humanize(culture: arabic));
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Fact]
    public void should_emit_aligned_user_and_auth_codes_for_identity_descriptors()
    {
        var window = TimeSpan.FromMinutes(10);
        var remaining = TimeSpan.FromMinutes(5);

        IdentityErrors.User.DuplicateUsername("alice").Code.Should().Be("user:duplicate_username");
        IdentityErrors.User.DuplicateEmail("a@b.com").Code.Should().Be("user:duplicate_email");
        IdentityErrors
            .Auth.RequestForgetPasswordAttemptsExceeded(window, maxAttempts: 3)
            .Code.Should()
            .Be("auth:request_forget_password_attempts_exceeded");
        IdentityErrors
            .Auth.RequestForgetPasswordCooldown(remaining, window)
            .Code.Should()
            .Be("auth:request_forget_password_cooldown");
        IdentityErrors
            .Auth.RequestVerifyEmailCooldown(remaining, window)
            .Code.Should()
            .Be("auth:request_verify_email_cooldown");
        IdentityErrors
            .Auth.RequestVerifyEmailAttemptsExceeded(window, maxAttempts: 3)
            .Code.Should()
            .Be("auth:request_verify_email_attempts_exceeded");
        IdentityErrors
            .Auth.EmailAlreadyLinkedToOtherUser("a@b.com")
            .Code.Should()
            .Be("auth:email_already_linked_to_other_user");
        IdentityErrors.Auth.AlreadyUnlocked().Code.Should().Be("auth:already_unlocked");
    }

    [Fact]
    public void should_send_catalog_values_as_params()
    {
        _Params(IdentityErrors.Auth.InvalidUsername("alice")).Should().Be("""{"userName":"alice"}""");
        _Params(IdentityErrors.Auth.InvalidEmail("a@b.com")).Should().Be("""{"email":"a@b.com"}""");
        _Params(IdentityErrors.Auth.InvalidRole("admin")).Should().Be("""{"name":"admin"}""");
        _Params(IdentityErrors.Auth.DuplicateRoleName("admin")).Should().Be("""{"name":"admin"}""");
        _Params(IdentityErrors.Auth.AlreadyInRole("admin")).Should().Be("""{"name":"admin"}""");
        _Params(IdentityErrors.Auth.NotInRole("admin")).Should().Be("""{"name":"admin"}""");
        _Params(IdentityErrors.Auth.PasswordTooShort(8)).Should().Be("""{"minLength":8}""");
        _Params(IdentityErrors.Auth.PasswordRequiresUniqueChars(3)).Should().Be("""{"uniqueChars":3}""");
        _Params(IdentityErrors.User.DuplicateUsername("alice")).Should().Be("""{"userName":"alice"}""");
        _Params(IdentityErrors.User.DuplicateEmail("a@b.com")).Should().Be("""{"email":"a@b.com"}""");
    }

    [Fact]
    public void should_send_request_limit_durations_as_time_spans_and_attempts_as_a_number()
    {
        var window = TimeSpan.FromMinutes(10);
        var remaining = TimeSpan.FromMinutes(5);
        const string attempts = """{"period":"00:10:00","maxAttempts":3}""";
        const string cooldown = """{"timeUntilNextRequest":"00:05:00","timeToCooldown":"00:10:00"}""";

        _Params(IdentityErrors.Auth.RequestForgetPasswordAttemptsExceeded(window, maxAttempts: 3))
            .Should()
            .Be(attempts);
        _Params(IdentityErrors.Auth.RequestVerifyEmailAttemptsExceeded(window, maxAttempts: 3))
            .Should()
            .Be("""{"maxAttempts":3,"period":"00:10:00"}""");
        _Params(IdentityErrors.Auth.RequestForgetPasswordCooldown(remaining, window)).Should().Be(cooldown);
        _Params(IdentityErrors.Auth.RequestVerifyEmailCooldown(remaining, window)).Should().Be(cooldown);
    }

    // The JSON a problem response writes, which is what clients read.
    private static string _Params(Error error) => JsonSerializer.Serialize(error.Params, JsonSerializerOptions.Web);
}
