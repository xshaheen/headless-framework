// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Context;
using Headless.Primitives;

namespace Tests;

public sealed class LocalizedTextContextExtensionsTests
{
    [Fact]
    public void should_pick_using_explicit_current_locale_culture()
    {
        var text = LocalizedText.Create(("ar", "قهوة"), ("en", "Coffee"));
        ICurrentLocale locale = new FixedCurrentLocale("ar", "ar-SA");

        text.Pick(locale, defaultCulture: "en").Should().Be("قهوة");
    }

    [Fact]
    public void should_fall_back_to_locale_string_when_culture_is_invariant()
    {
        var text = LocalizedText.Create(("ar", "قهوة"), ("en", "Coffee"));
        ICurrentLocale locale = new FixedCurrentLocale("en", "en-US", CultureInfo.InvariantCulture);

        text.Pick(locale, defaultCulture: "ar").Should().Be("Coffee");
    }

    [Fact]
    public void should_fall_back_to_language_and_default_culture_when_invariant()
    {
        var text = LocalizedText.Create(("ar", "قهوة"), ("en", "Coffee"));

        // Falls back to Language when LocaleCulture and Locale are empty
        ICurrentLocale languageOnly = new FixedCurrentLocale("ar", "", CultureInfo.InvariantCulture);
        text.Pick(languageOnly, defaultCulture: "en").Should().Be("قهوة");

        // Ignores "iv" (InvariantCulture.TwoLetterISOLanguageName) and falls back to defaultCulture / fallbackToAny
        ICurrentLocale invariant = new FixedCurrentLocale("iv", "", CultureInfo.InvariantCulture);
        text.Pick(invariant, defaultCulture: "en").Should().Be("Coffee");
        text.Pick(invariant, defaultCulture: null, fallbackToAny: true).Should().Be("قهوة");
        text.Pick(invariant, defaultCulture: null, fallbackToAny: false).Should().BeNull();
    }

    [Fact]
    public void should_use_locale_culture_rather_than_ui_culture_when_cultures_are_split()
    {
        var text = LocalizedText.Create(("fr", "Café"), ("ar", "قهوة"), ("en", "Coffee"));
        ICurrentLocale locale = new FixedCurrentLocale(
            "fr",
            "fr-FR",
            CultureInfo.GetCultureInfo("fr-FR"),
            CultureInfo.GetCultureInfo("ar-EG")
        );

        text.Pick(locale, defaultCulture: "en").Should().Be("Café");
    }

    private sealed class FixedCurrentLocale(
        string language,
        string locale,
        CultureInfo? culture = null,
        CultureInfo? uiCulture = null
    ) : ICurrentLocale
    {
        public string Language { get; } = language;

        public string Locale { get; } = locale;

        public CultureInfo LocaleCulture { get; } = culture ?? CultureInfo.GetCultureInfo(locale);

        public CultureInfo UICulture { get; } = uiCulture ?? culture ?? CultureInfo.GetCultureInfo(locale);
    }
}
