// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using FluentValidation.TestHelper;
using Headless;
using Headless.FluentValidation;
using Headless.Primitives;
using Headless.Testing.Tests;

namespace Tests;

public sealed class LocalizedTextValidatorsTests : TestBase
{
    [Fact]
    public void should_validate_has_any_translation()
    {
        var validator = new InlineValidator<Model>();
        validator.RuleFor(x => x.Name).HasAnyTranslation();

        validator.TestValidate(new Model { Name = null }).ShouldNotHaveAnyValidationErrors();
        validator
            .TestValidate(new Model { Name = LocalizedText.FromSingle("en", "Hi") })
            .ShouldNotHaveAnyValidationErrors();

        var result = validator.TestValidate(new Model { Name = LocalizedText.Empty });
        result.ShouldHaveValidationErrorFor(x => x.Name).WithErrorCode(FluentValidatorErrors.Codes.MissingTranslation);
    }

    [Fact]
    public void should_validate_required_culture_and_required_cultures()
    {
        var single = new InlineValidator<Model>();
        single.RuleFor(x => x.Name).HasTranslation("ar-eg");

        single
            .TestValidate(new Model { Name = LocalizedText.FromSingle("AR-EG", "قهوة") })
            .ShouldNotHaveAnyValidationErrors();

        var singleResult = single.TestValidate(new Model { Name = LocalizedText.FromSingle("en", "Coffee") });
        singleResult
            .ShouldHaveValidationErrorFor(x => x.Name)
            .WithErrorCode(FluentValidatorErrors.Codes.MissingRequiredCulture);
        singleResult.Errors[0].ErrorMessage.Should().Contain("ar-EG");

        var multi = new InlineValidator<Model>();
        multi.RuleFor(x => x.Name).HasRequiredCultures("ar", "en");

        multi
            .TestValidate(new Model { Name = LocalizedText.Create(("ar", "قهوة"), ("en", "Coffee")) })
            .ShouldNotHaveAnyValidationErrors();

        var multiResult = multi.TestValidate(new Model { Name = LocalizedText.FromSingle("fr", "Café") });
        multiResult
            .ShouldHaveValidationErrorFor(x => x.Name)
            .WithErrorCode(FluentValidatorErrors.Codes.MissingRequiredCultures);
        multiResult.Errors[0].ErrorMessage.Should().Contain("ar, en");
    }

    [Fact]
    public void should_validate_translation_min_and_max_length()
    {
        var validator = new InlineValidator<Model>();
        validator.RuleFor(x => x.Name).MinTranslationLength(3).MaxTranslationLength(5);

        validator
            .TestValidate(new Model { Name = LocalizedText.Create(("en", "Tea"), ("ar", "قهوة")) })
            .ShouldNotHaveAnyValidationErrors();

        var tooShort = validator.TestValidate(new Model { Name = LocalizedText.Create(("en", "Hi"), ("ar", "قهوة")) });
        tooShort
            .ShouldHaveValidationErrorFor(x => x.Name)
            .WithErrorCode(FluentValidatorErrors.Codes.TranslationMinLength);

        var tooLong = validator.TestValidate(
            new Model { Name = LocalizedText.Create(("en", "Espresso"), ("ar", "قهوة")) }
        );
        tooLong
            .ShouldHaveValidationErrorFor(x => x.Name)
            .WithErrorCode(FluentValidatorErrors.Codes.TranslationMaxLength);
    }

    [Fact]
    public void should_validate_allowed_and_valid_cultures()
    {
        var allowed = new InlineValidator<Model>();
        allowed.RuleFor(x => x.Name).AllowedCultures("ar", "en");

        allowed
            .TestValidate(new Model { Name = LocalizedText.Create(("ar", "قهوة"), ("en", "Coffee")) })
            .ShouldNotHaveAnyValidationErrors();

        var disallowed = allowed.TestValidate(
            new Model { Name = LocalizedText.Create(("ar", "قهوة"), ("fr", "Café")) }
        );
        disallowed
            .ShouldHaveValidationErrorFor(x => x.Name)
            .WithErrorCode(FluentValidatorErrors.Codes.DisallowedCulture);
        disallowed.Errors[0].ErrorMessage.Should().Contain("fr");

        var valid = new InlineValidator<Model>();
        valid.RuleFor(x => x.Name).ValidCultures();

        valid
            .TestValidate(new Model { Name = LocalizedText.Create(("ar-EG", "قهوة"), ("en-US", "Coffee")) })
            .ShouldNotHaveAnyValidationErrors();

        var synthetic = valid.TestValidate(new Model { Name = LocalizedText.FromSingle("xx-XX", "Unknown") });
        synthetic
            .ShouldHaveValidationErrorFor(x => x.Name)
            .WithErrorCode(FluentValidatorErrors.Codes.InvalidLocalizedCulture);
    }

    [Theory]
    [InlineData("en", "must include a translation for 'ar'")]
    [InlineData("ar", "ترجمة للغة '\u2068ar\u2069'")]
    [InlineData("ar-EG", "لازم يكون فيه ترجمة للغة '\u2068ar\u2069'")]
    public void should_localize_validation_messages_in_english_arabic_and_egyptian_arabic(
        string uiCulture,
        string expectedSubstring
    )
    {
        using (CultureHelper.Use(uiCulture, uiCulture))
        {
            var validator = new InlineValidator<Model>();
            validator.RuleFor(x => x.Name).HasTranslation("ar");

            var result = validator.TestValidate(new Model { Name = LocalizedText.FromSingle("en", "Coffee") });

            result.Errors.Should().ContainSingle();
            result.Errors[0].ErrorMessage.Should().Contain(expectedSubstring);
        }
    }

    private sealed class Model
    {
        public LocalizedText? Name { get; init; }
    }
}
