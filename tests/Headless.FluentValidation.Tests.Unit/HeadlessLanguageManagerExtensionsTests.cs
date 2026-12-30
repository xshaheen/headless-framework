// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Text.RegularExpressions;
using FluentValidation;
using FluentValidation.Internal;
using FluentValidation.Resources;
using Headless.FluentValidation;
using Headless.Primitives;
using Headless.Testing.Tests;

namespace Tests;

public sealed partial class HeadlessLanguageManagerExtensionsTests : TestBase
{
    private static readonly CultureInfo _EgyptianArabic = CultureInfo.GetCultureInfo("ar-EG");
    private static readonly CultureInfo _Arabic = CultureInfo.GetCultureInfo("ar");
    private static readonly CultureInfo _EmiratiArabic = CultureInfo.GetCultureInfo("ar-AE");
    private static readonly CultureInfo _English = CultureInfo.GetCultureInfo("en");

    // Every key FluentValidation 12 keeps a default message under; StringEnumValidator reads EnumValidator's.
    private static readonly string[] _BuiltInKeys =
    [
        "NotNullValidator",
        "NotEmptyValidator",
        "EmptyValidator",
        "NullValidator",
        "EmailValidator",
        "RegularExpressionValidator",
        "CreditCardValidator",
        "EnumValidator",
        "PredicateValidator",
        "AsyncPredicateValidator",
        "EqualValidator",
        "NotEqualValidator",
        "GreaterThanValidator",
        "GreaterThanOrEqualValidator",
        "LessThanValidator",
        "LessThanOrEqualValidator",
        "InclusiveBetweenValidator",
        "InclusiveBetween_Simple",
        "ExclusiveBetweenValidator",
        "LengthValidator",
        "Length_Simple",
        "MinimumLengthValidator",
        "MinimumLength_Simple",
        "MaximumLengthValidator",
        "MaximumLength_Simple",
        "ExactLengthValidator",
        "ExactLength_Simple",
        "ScalePrecisionValidator",
    ];

    public static TheoryData<string, string> ArabicBuiltInKeys =>
        [.. _BuiltInKeys.SelectMany(key => new[] { ("ar", key), ("ar-EG", key) })];

    [Theory]
    [MemberData(nameof(ArabicBuiltInKeys))]
    public void should_translate_every_built_in_message_for_arabic_and_keep_english(string culture, string key)
    {
        // given
        var arabic = CultureInfo.GetCultureInfo(culture);
        var stock = new LanguageManager();
        var manager = new LanguageManager();

        // when
        manager.AddHeadlessArabicTranslations();
        manager.AddHeadlessEgyptianArabicTranslations();

        // then
        var regional = manager.GetString(key, arabic);
        regional.Should().NotBeNullOrWhiteSpace();
        regional.Should().NotBe(stock.GetString(key, arabic), $"{culture} must not keep FluentValidation's Arabic");
        manager.GetString(key, _English).Should().Be(stock.GetString(key, _English));

        // The English template defines which placeholders the validator fills; an unknown one would print raw.
        _Placeholders(regional).Should().BeSubsetOf(_Placeholders(stock.GetString(key, _English)));
        _Placeholders(regional).Should().NotContain("{PropertyName}");
        _WithoutIsolatedTokens(regional).Should().NotContainAny("{", "}", "\u2068", "\u2069");
    }

    [Theory]
    [InlineData("ar", "يجب أن تكون القيمة أكبر من \u2068-5\u2069.")]
    [InlineData("ar-EG", "القيمة لازم تكون أكبر من \u2068-5\u2069.")]
    public void should_isolate_the_formatted_value_in_arabic_built_in_messages(string culture, string expected)
    {
        // given
        var manager = new LanguageManager();
        manager.AddHeadlessArabicTranslations();
        manager.AddHeadlessEgyptianArabicTranslations();
        var formatter = new MessageFormatter().AppendArgument("ComparisonValue", -5);

        // when
        var message = formatter.BuildMessage(
            manager.GetString("GreaterThanValidator", CultureInfo.GetCultureInfo(culture))
        );

        // then
        message.Should().Be(expected);
    }

    [Theory]
    [InlineData("ar")]
    [InlineData("ar-EG")]
    public void should_isolate_every_runtime_token_in_arabic_headless_messages(string culture)
    {
        // given
        var catalog = typeof(FluentValidatorErrors)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(method =>
                typeof(Error).IsAssignableFrom(method.ReturnType)
                && !method.IsGenericMethod
                && method.GetParameters().All(parameter => parameter.IsOptional)
            )
            .ToList();

        // when
        var messages = _InCulture(CultureInfo.GetCultureInfo(culture), () =>
            catalog.ConvertAll(method =>
                ((Error)method.Invoke(null, [.. method.GetParameters().Select(p => p.DefaultValue)])!).Message
            )
        );

        // then
        messages.Should().Contain(message => message.Contains("{PropertyName}", StringComparison.Ordinal));
        messages.Should().AllSatisfy(message => _WithoutIsolatedTokens(message).Should().NotContainAny("{", "}"));
    }

    [Fact]
    public void should_report_ar_eg_ar_and_en_messages_when_validating_under_each_culture()
    {
        // given: validators read only the process-wide manager. Adding the Arabic entries to it is what the API
        // defaults do at startup, and it changes no non-Arabic culture's lookup.
        var global = ValidatorOptions.Global.LanguageManager.Should().BeAssignableTo<LanguageManager>().Subject;
        global.AddHeadlessArabicTranslations();
        global.AddHeadlessEgyptianArabicTranslations();
        var validator = new InlineValidator<Person>();
        validator.RuleFor(x => x.Name).NotEmpty();

        // when
        var egyptian = _InCulture(_EgyptianArabic, () => validator.Validate(new Person(Name: "")));
        var arabic = _InCulture(_Arabic, () => validator.Validate(new Person(Name: "")));
        var emirati = _InCulture(_EmiratiArabic, () => validator.Validate(new Person(Name: "")));
        var english = _InCulture(_English, () => validator.Validate(new Person(Name: "")));

        // then
        egyptian.Errors.Should().ContainSingle().Which.ErrorMessage.Should().Be("الحقل ده مطلوب.");
        arabic.Errors.Should().ContainSingle().Which.ErrorMessage.Should().Be("هذا الحقل مطلوب.");
        emirati
            .Errors.Should()
            .ContainSingle()
            .Which.ErrorMessage.Should()
            .Be("هذا الحقل مطلوب.", "an Arabic region without its own entries falls back to ar");
        english.Errors.Should().ContainSingle().Which.ErrorMessage.Should().Be("'Name' must not be empty.");
    }

    [Fact]
    public void should_let_a_later_translation_replace_the_regional_defaults()
    {
        // given
        var manager = new LanguageManager();
        manager.AddHeadlessArabicTranslations();
        manager.AddHeadlessEgyptianArabicTranslations();

        // when
        manager.AddTranslation("ar-EG", "NotEmptyValidator", "اكتب قيمة.");
        manager.AddTranslation("ar", "NotEmptyValidator", "أدخل قيمة.");

        // then
        manager.GetString("NotEmptyValidator", _EgyptianArabic).Should().Be("اكتب قيمة.");
        manager.GetString("NotEmptyValidator", _Arabic).Should().Be("أدخل قيمة.");
    }

    [Fact]
    public void should_throw_when_the_language_manager_is_null()
    {
        // when
        var egyptian = () => HeadlessLanguageManagerExtensions.AddHeadlessEgyptianArabicTranslations(null!);
        var arabic = () => HeadlessLanguageManagerExtensions.AddHeadlessArabicTranslations(null!);

        // then
        egyptian.Should().Throw<ArgumentNullException>();
        arabic.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void should_resolve_headless_validator_messages_in_each_register()
    {
        // when: the UI culture, not the static FluentValidatorErrors.Culture, which is process-wide and would hand
        // its culture to every test in the module reading these messages at the same time
        var egyptian = _InCulture(_EgyptianArabic, () => FluentValidatorErrors.OnlyNumbers().Message);
        var arabic = _InCulture(_Arabic, () => FluentValidatorErrors.OnlyNumbers().Message);

        // then
        egyptian.Should().Be("الحقل ده لازم يكون أرقام بس.");
        arabic.Should().Be("أدخل أرقاماً فقط.");
    }

    private static HashSet<string> _Placeholders(string template) =>
        _PlaceholderRegex.Matches(template).Select(match => match.Value).ToHashSet(StringComparer.Ordinal);

    private static string _WithoutIsolatedTokens(string template) => _IsolatedTokenRegex.Replace(template, "");

    private static T _InCulture<T>(CultureInfo culture, Func<T> action)
    {
        var previous = CultureInfo.CurrentUICulture;

        try
        {
            CultureInfo.CurrentUICulture = culture;

            return action();
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [GeneratedRegex(@"\{[A-Za-z]+\}", RegexOptions.None, 200)]
    private static partial Regex _PlaceholderRegex { get; }

    [GeneratedRegex(@"\u2068\{[A-Za-z]+\}\u2069", RegexOptions.None, 200)]
    private static partial Regex _IsolatedTokenRegex { get; }

    private sealed record Person(string Name);
}
