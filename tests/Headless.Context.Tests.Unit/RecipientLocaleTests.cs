// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Context;
using Headless.Primitives;

namespace Tests;

public sealed class RecipientLocaleTests
{
    [Fact]
    public void should_convert_preferred_locale_to_matching_specific_culture()
    {
        // given
        var preferred = new PreferredLocale("EGY", "ar");

        // when
        var culture = preferred.ToCultureInfo();

        // then
        culture.Should().NotBeNull();
        culture.Name.Should().Be("ar-EG");
    }

    [Fact]
    public void should_fall_back_to_neutral_language_when_country_has_no_specific_culture_for_language()
    {
        // given
        var preferred = new PreferredLocale("JPN", "ar");

        // when
        var culture = preferred.ToCultureInfo();

        // then
        culture.Should().NotBeNull();
        culture.TwoLetterISOLanguageName.Should().Be("ar");
    }

    [Fact]
    public void should_throw_when_preferred_locale_is_null()
    {
        // given
        PreferredLocale? preferred = null;

        // when
        var act = () => preferred!.ToCultureInfo();

        // then
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void should_preserve_recipient_locale_context_properties()
    {
        // given
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["channel"] = "email" };

        // when
        var context = new RecipientLocaleContext
        {
            TenantId = "tenant-1",
            RecipientKind = "user",
            RecipientId = "user-42",
            Metadata = metadata,
        };

        // then
        context.TenantId.Should().Be("tenant-1");
        context.RecipientKind.Should().Be("user");
        context.RecipientId.Should().Be("user-42");
        context.Metadata.Should().BeSameAs(metadata);
    }
}
