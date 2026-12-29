// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel.DataAnnotations;
using System.Reflection;
using Headless.Api.ServiceDefaults.Internal;
using Headless.Testing.Tests;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Validation;

namespace Tests;

/// <summary>
/// The Arabic fallback behind ASP.NET Core's validation localizer: it covers every built-in attribute, speaks only
/// Arabic, and yields to the application's resources and explicit messages.
/// </summary>
public sealed class DataAnnotationsLocalizationTests : TestBase
{
    private const string _DisplayName = "Field";

    private static readonly ValidationAttribute[] _BuiltInAttributes =
    [
        new AllowedValuesAttribute("a"),
        new Base64StringAttribute(),
        new CompareAttribute("Other"),
        new CreditCardAttribute(),
        new DataTypeAttribute(DataType.Date),
        new DeniedValuesAttribute("a"),
        new EmailAddressAttribute(),
        new EnumDataTypeAttribute(typeof(DayOfWeek)),
        new FileExtensionsAttribute(),
        new LengthAttribute(2, 5),
        new MaxLengthAttribute(5),
        new MinLengthAttribute(2),
        new PhoneAttribute(),
        new RangeAttribute(1, 10),
        new RegularExpressionAttribute("a+"),
        new RequiredAttribute(),
        new StringLengthAttribute(5) { MinimumLength = 2 },
        new UrlAttribute(),
    ];

    [Fact]
    public void should_cover_every_built_in_attribute_that_has_a_default_message()
    {
        // given - CustomValidationAttribute reports the message its method returns, so it has none of its own
        var expected = typeof(ValidationAttribute)
            .Assembly.GetExportedTypes()
            .Where(type =>
                type.IsSubclassOf(typeof(ValidationAttribute))
                && !type.IsAbstract
                && type != typeof(CustomValidationAttribute)
            );

        // then
        _BuiltInAttributes.Select(attribute => attribute.GetType()).Should().BeEquivalentTo(expected);
    }

    [Theory]
    [InlineData("ar")]
    [InlineData("ar-EG")]
    [InlineData("ar-SA")]
    public void should_format_an_arabic_message_for_every_built_in_attribute(string culture)
    {
        _InCulture(culture, () =>
        {
            foreach (var attribute in _BuiltInAttributes)
            {
                // when
                var template = _Find(_CreateLocalizer(typeof(Model)), attribute, typeof(Model), "Name");

                // then
                template.Should().NotBeNull($"{attribute.GetType().Name} needs {culture} text");
                var message = attribute.FormatMessage(template!, _DisplayName);
                message.Should().Contain(_DisplayName).And.NotContain("{");
                message.Should().MatchRegex(@"\p{IsArabic}");
            }
        });
    }

    [Fact]
    public void should_keep_the_arabic_length_message_beside_the_internal_copy_in_a_dotnet_package()
    {
        // given - loading the package is what puts its internal LengthAttribute in front of the scan
        var package = typeof(Microsoft.Extensions.Http.Resilience.HttpStandardResilienceOptions).Assembly;
        package.GetType("Microsoft.Shared.Data.Validation.LengthAttribute").Should().NotBeNull();

        _InCulture("ar", () =>
        {
            // when
            var template = _Find(_CreateLocalizer(typeof(Model)), new LengthAttribute(2, 5), typeof(Model), "Name");

            // then
            template.Should().NotBeNull();
        });
    }

    [Fact]
    public void should_define_every_message_in_each_shipped_catalog()
    {
        var methods = typeof(DataAnnotationsText).GetMethods(
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly
        );

        methods.Should().HaveCount(_BuiltInAttributes.Length);

        foreach (var method in methods)
        {
            var english = (string)method.Invoke(null, [CultureInfo.GetCultureInfo("en")])!;
            var arabic = (string)method.Invoke(null, [CultureInfo.GetCultureInfo("ar")])!;
            var egyptian = (string)method.Invoke(null, [CultureInfo.GetCultureInfo("ar-EG")])!;

            english.Should().NotBeNullOrWhiteSpace();
            arabic.Should().NotBeNullOrWhiteSpace().And.NotBe(english);
            egyptian.Should().NotBeNullOrWhiteSpace().And.NotBe(english);
        }
    }

    [Theory]
    [InlineData("en")]
    [InlineData("fr")]
    [InlineData("")]
    public void should_leave_other_languages_to_the_built_in_messages(string culture)
    {
        _InCulture(culture, () =>
        {
            foreach (var attribute in _BuiltInAttributes)
            {
                _Find(_CreateLocalizer(typeof(Model)), attribute, typeof(Model), "Name").Should().BeNull();
            }
        });
    }

    [Theory]
    [InlineData("Model_Name_RequiredAttribute_Error")]
    [InlineData("Model_RequiredAttribute_Error")]
    [InlineData("RequiredAttribute_Error")]
    public void should_prefer_the_application_resource(string key)
    {
        _InCulture("ar", () =>
        {
            // given
            var localizer = _CreateLocalizer(typeof(Model), (key, "من التطبيق"));

            // when
            var template = _Find(localizer, new RequiredAttribute(), typeof(Model), "Name");

            // then
            template.Should().Be("من التطبيق");
        });
    }

    [Theory]
    [InlineData("Custom literal message")]
    [InlineData("Model_Name_Custom")]
    public void should_keep_an_explicit_error_message_the_application_does_not_translate(string errorMessage)
    {
        _InCulture("ar", () =>
        {
            var attribute = new RequiredAttribute { ErrorMessage = errorMessage };

            _Find(_CreateLocalizer(typeof(Model)), attribute, typeof(Model), "Name").Should().BeNull();
        });
    }

    [Theory]
    [InlineData(typeof(int?), "size")]
    [InlineData(typeof(Page<string>), "Cursor")]
    public void should_supply_the_fallback_for_nullable_and_generic_types(Type declaringType, string member)
    {
        _InCulture("ar", () =>
        {
            var template = _Find(_CreateLocalizer(declaringType), new RequiredAttribute(), declaringType, member);

            template.Should().NotBeNull();
        });
    }

    [Fact]
    public void should_pass_through_a_provider_that_returns_no_localizer()
    {
        // given - ASP.NET Core throws its own descriptive error when the provider returns null
        var options = new ValidationOptions { LocalizerProvider = (_, _) => null! };

        // when
        HeadlessDataAnnotationsLocalization.Configure(options);

        // then
        options.LocalizerProvider(typeof(Model), Substitute.For<IStringLocalizerFactory>()).Should().BeNull();
    }

    private static IStringLocalizer _CreateLocalizer(Type type, params (string Key, string Value)[] resources)
    {
        var inner = Substitute.For<IStringLocalizer>();
        inner[Arg.Any<string>()]
            .Returns(call => new LocalizedString(call.Arg<string>(), call.Arg<string>(), resourceNotFound: true));

        foreach (var (key, value) in resources)
        {
            inner[key].Returns(new LocalizedString(key, value));
        }

        var factory = Substitute.For<IStringLocalizerFactory>();
        factory.Create(type).Returns(inner);

        var options = new ValidationOptions();
        HeadlessDataAnnotationsLocalization.Configure(options);

        return options.LocalizerProvider(type, factory);
    }

    // The lookups ASP.NET Core's generated resolvers make for one failed attribute, in their order.
    private static string? _Find(IStringLocalizer localizer, ValidationAttribute attribute, Type type, string member)
    {
        var typeName = (Nullable.GetUnderlyingType(type) ?? type).Name.Split('`')[0];
        var attributeName = attribute.GetType().Name;
        string?[] keys =
        [
            attribute.ErrorMessage,
            $"{typeName}_{member}_{attributeName}_Error",
            $"{typeName}_{attributeName}_Error",
            $"{attributeName}_Error",
        ];

        return keys.Where(key => !string.IsNullOrEmpty(key))
            .Select(key => localizer[key!])
            .FirstOrDefault(result => !result.ResourceNotFound)
            ?.Value;
    }

    private static void _InCulture(string culture, Action action)
    {
        var previous = CultureInfo.CurrentUICulture;

        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            action();
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    private sealed class Model;

    private sealed class Page<T>;
}
