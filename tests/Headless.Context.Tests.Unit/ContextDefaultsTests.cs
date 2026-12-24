// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Security.Claims;
using Headless.Context;

namespace Tests;

public sealed class ContextDefaultsTests
{
    [Fact]
    public void should_report_en_us_when_default_current_locale()
    {
        var sut = new DefaultCurrentLocale();

        sut.Language.Should().Be("en");
        sut.Locale.Should().Be("en-US");
        sut.LocaleCulture.Name.Should().BeOneOf("en-US", CultureInfo.InvariantCulture.Name);
        sut.UICulture.Should().BeSameAs(sut.LocaleCulture);
    }

    [Fact]
    public void should_follow_the_current_culture_when_current_culture_current_locale()
    {
        // given
        var previous = CultureInfo.CurrentCulture;
        var previousUi = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar-EG");

        try
        {
            // when
            var sut = new CurrentCultureCurrentLocale();

            // then
            sut.LocaleCulture.Should().BeSameAs(CultureInfo.CurrentCulture);
            sut.UICulture.Should().BeSameAs(CultureInfo.CurrentUICulture);
            sut.Locale.Should().Be("fr-FR");
            sut.Language.Should().Be("fr");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
            CultureInfo.CurrentUICulture = previousUi;
        }
    }

    [Fact]
    public void should_return_none_when_default_cancellation_token_provider()
    {
        DefaultCancellationTokenProvider.Instance.Token.Should().Be(CancellationToken.None);
    }

    [Fact]
    public void should_prefer_the_given_token_and_fall_back_to_the_provider_when_none_is_given()
    {
        // given
        using var cts = new CancellationTokenSource();
        var provider = DefaultCancellationTokenProvider.Instance;

        // then
        provider.FallbackToProvider(cts.Token).Should().Be(cts.Token);
        provider.FallbackToProvider(CancellationToken.None).Should().Be(provider.Token);
    }

    [Fact]
    public void should_return_the_local_time_zone_when_local_current_time_zone()
    {
        new LocalCurrentTimeZone().TimeZone.Should().BeSameAs(TimeZoneInfo.Local);
    }

    [Fact]
    public void should_report_an_anonymous_user_with_no_identity_when_null_current_user()
    {
        // given
        ICurrentUser sut = new NullCurrentUser();

        // then
        sut.Principal.Should().BeNull();
        sut.IsAuthenticated.Should().BeFalse();
        sut.UserId.Should().BeNull();
        sut.AccountId.Should().BeNull();
        sut.AccountType.Should().BeNull();
        sut.Roles.Should().BeEmpty();
        sut.FindClaim(ClaimTypes.Name).Should().BeNull();
        sut.FindClaims(ClaimTypes.Name).Should().BeEmpty();
    }
}
