// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Api.Identity.Resources;
using Headless.Testing.Tests;
using Humanizer;

namespace Tests.Identity.Resources;

public sealed class IdentityMessageDescriberTests : TestBase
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
            var descriptor = IdentityMessageDescriber.Passwords.RequestForgetCooldown(remaining, cooldown);

            // then: the durations come from Humanizer.Core.ar, not the English fallback
            var arabicRemaining = remaining.Humanize(culture: arabic);
            arabicRemaining.Should().NotBe(remaining.Humanize(culture: CultureInfo.InvariantCulture));
            arabicRemaining.Should().NotContainAny("minute", "Minute");
            descriptor.Description.Should().Contain(arabicRemaining);
            descriptor.Description.Should().Contain(cooldown.Humanize(culture: arabic));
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

        IdentityMessageDescriber.Users.DuplicateUserName("alice").Code.Should().Be("user:duplicate_username");
        IdentityMessageDescriber.Users.DuplicateEmail("a@b.com").Code.Should().Be("user:duplicate_email");
        IdentityMessageDescriber
            .Passwords.RequestForgetAttemptsExceeded(window, maxAttempts: 3)
            .Code.Should()
            .Be("auth:request_forget_password_attempts_exceeded");
        IdentityMessageDescriber
            .Passwords.RequestForgetCooldown(remaining, window)
            .Code.Should()
            .Be("auth:request_forget_password_cooldown");
        IdentityMessageDescriber
            .Emails.RequestVerifyCooldown(remaining, window)
            .Code.Should()
            .Be("auth:request_verify_email_cooldown");
        IdentityMessageDescriber
            .Emails.RequestVerifyAttemptsExceeded(window, maxAttempts: 3)
            .Code.Should()
            .Be("auth:request_verify_email_attempts_exceeded");
        IdentityMessageDescriber
            .Emails.AlreadyLinkedToOtherUser("a@b.com")
            .Code.Should()
            .Be("auth:email_already_linked_to_other_user");
        IdentityMessageDescriber.Lockouts.AlreadyUnlocked().Code.Should().Be("auth:already_unlocked");
    }
}
