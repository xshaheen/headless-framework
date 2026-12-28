using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Headless.Primitives;

namespace Tests.Core;

public sealed class EnumExtensionsTests
{
    public enum PaymentType
    {
        Unknown = 0,

        [Locale("en", "Cash", "Payment made by cash")]
        [Locale("ar", "نقدا", "الدفع نقدا")]
        Cash = 1,

        [Locale("en", "Online", "Payment made by online methods")]
        [Locale("ar", "عبر الإنترنت", "الدفع عبر الإنترنت")]
        Online = 2,
    }

#pragma warning disable CA1707 // Underscored and acronym member names are the inputs under test.
    public enum NamingEnum
    {
        None = 0,
        HTMLParser = 1,
        Value1 = 2,
        Snake_case_name = 3,
        Id = 4,
        IOStream = 5,
    }
#pragma warning restore CA1707

    private enum TestEnum
    {
        [Display(Name = "Display Name")]
        [Description("Description Text")]
        ValueWithAttributes = 1,

        ValueWithoutAttributes = 2,

        [Display(Name = " ")]
        [Description(" ")]
        ValueWithBlankAttributes = 3,

        [FieldDisplayName("From display name")]
        [Display(Name = "From display")]
        ValueWithBothNames = 4,
    }

    private enum DerivedLocaleEnum
    {
        [Arabic("نقدا")]
        Cash = 1,
    }

    private sealed class ArabicAttribute(string displayName) : LocaleAttribute("ar", displayName);

    // DisplayNameAttribute itself does not target fields, so an enum member can carry only a derived one.
    [AttributeUsage(AttributeTargets.Field)]
    private sealed class FieldDisplayNameAttribute(string displayName) : DisplayNameAttribute(displayName);

    public enum SignedIntBackedEnum
    {
        [Locale("en", "Minus One")]
        MinusOne = -1,

        [Locale("en", "Zero")]
        Zero = 0,

        [Locale("en", "Int Min")]
        IntMin = int.MinValue,
    }

    public enum LongBackedEnum : long
    {
        [Locale("en", "Far Past")]
        FarPast = long.MinValue,

        [Locale("en", "Zero")]
        Zero = 0L,

        [Locale("en", "Far Future")]
        FarFuture = long.MaxValue,
    }

    public enum ULongBackedEnum : ulong
    {
        [Locale("en", "Zero")]
        Zero = 0UL,

        [Locale("en", "Max")]
        Max = ulong.MaxValue,
    }

    [Fact]
    public void should_return_display_name_when_get_display_name_display_attribute_exists()
    {
        // given
        const TestEnum value = TestEnum.ValueWithAttributes;

        // when
        var displayName = value.GetDisplayName();

        // then
        displayName.Should().Be("Display Name");
    }

    [Fact]
    public void should_return_enum_name_when_get_display_name_display_attribute_not_exists()
    {
        // given
        const TestEnum value = TestEnum.ValueWithoutAttributes;

        // when
        var displayName = value.GetDisplayName();

        // then
        displayName.Should().Be("Value without attributes");
    }

    [Theory]
    [InlineData(NamingEnum.HTMLParser, "HTML parser")]
    [InlineData(NamingEnum.Value1, "Value 1")]
    [InlineData(NamingEnum.Snake_case_name, "Snake case name")]
    [InlineData(NamingEnum.Id, "Id")]
    [InlineData(NamingEnum.IOStream, "IO stream")]
    public void should_build_sentence_from_member_name_when_get_display_name_has_no_attribute(
        NamingEnum value,
        string expected
    )
    {
        // when
        var displayName = value.GetDisplayName();

        // then
        displayName.Should().Be(expected);
    }

    [Fact]
    public void should_ignore_blank_attribute_text_when_get_display_name_and_description()
    {
        // given
        const TestEnum value = TestEnum.ValueWithBlankAttributes;

        // when
        var displayName = value.GetDisplayName();
        var description = value.GetDescription();

        // then
        displayName.Should().Be("Value with blank attributes");
        description.Should().BeNull();
    }

    [Fact]
    public void should_prefer_display_name_attribute_over_display_attribute_when_get_display_name()
    {
        // when
        var displayName = TestEnum.ValueWithBothNames.GetDisplayName();

        // then
        displayName.Should().Be("From display name");
    }

    [Fact]
    public void should_keep_sign_of_undefined_negative_value_when_get_display_name()
    {
        // given
        const SignedIntBackedEnum value = (SignedIntBackedEnum)(-5);

        // when
        var displayName = value.GetDisplayName();

        // then
        displayName.Should().Be("-5");
    }

    [Fact]
    public void should_return_empty_string_when_get_display_name_enum_is_null()
    {
        // given
        TestEnum? value = null;

        // when
        var displayName = value.GetDisplayName();

        // then
        displayName.Should().BeEmpty();
    }

    [Fact]
    public void should_return_description_when_get_description_description_attribute_exists()
    {
        // given
        const TestEnum value = TestEnum.ValueWithAttributes;

        // when
        var description = value.GetDescription();

        // then
        description.Should().Be("Description Text");
    }

    [Fact]
    public void should_return_null_when_get_description_description_attribute_not_exists()
    {
        // given
        const TestEnum value = TestEnum.ValueWithoutAttributes;

        // when
        var description = value.GetDescription();

        // then
        description.Should().BeNull();
    }

    [Fact]
    public void should_return_empty_string_when_get_description_enum_is_null()
    {
        // given
        TestEnum? value = null;

        // when
        var description = value.GetDescription();

        // then
        description.Should().BeNull();
    }

    [Fact]
    public void should_return_all_locale_values_for_enum_member_when_get_locale()
    {
        // given
        const PaymentType value = PaymentType.Cash;

        // when
        var locales = value.GetAllLocales().Locales;

        // then
        locales.Should().HaveCount(2);
        locales
            .Should()
            .ContainSingle(l =>
                l.Key == "en"
                && l.Locale.DisplayName == "Cash"
                && l.Locale.Description == "Payment made by cash"
                && l.Locale.Value == PaymentType.Cash
            );
        locales
            .Should()
            .ContainSingle(l =>
                l.Key == "ar"
                && l.Locale.DisplayName == "نقدا"
                && l.Locale.Description == "الدفع نقدا"
                && l.Locale.Value == PaymentType.Cash
            );
    }

    [Fact]
    public void should_read_derived_locale_attribute_when_get_locale()
    {
        // when
        var locale = DerivedLocaleEnum.Cash.GetLocale("ar");

        // then
        locale.DisplayName.Should().Be("نقدا");
    }

    [Fact]
    public void should_return_empty_when_get_locale_no_locale_attributes()
    {
        // given
        const PaymentType value = PaymentType.Unknown;

        // when
        var locales = value.GetAllLocales().Locales;

        // then
        locales.Should().BeEmpty();
    }

    [Theory]
    [InlineData(SignedIntBackedEnum.MinusOne, "Minus One")]
    [InlineData(SignedIntBackedEnum.Zero, "Zero")]
    [InlineData(SignedIntBackedEnum.IntMin, "Int Min")]
    public void should_distinguish_negative_values_for_signed_int_backed_enums_when_get_all_locales(
        SignedIntBackedEnum value,
        string expectedName
    )
    {
        // when
        var locales = value.GetAllLocales().Locales;

        // then — verifies signed→ulong bit-pattern keying doesn't collide negative values
        // with their positive counterparts after zero-extension
        locales.Should().ContainSingle(l => l.Key == "en" && l.Locale.DisplayName == expectedName);
    }

    [Theory]
    [InlineData(LongBackedEnum.FarPast, "Far Past")]
    [InlineData(LongBackedEnum.Zero, "Zero")]
    [InlineData(LongBackedEnum.FarFuture, "Far Future")]
    public void should_not_overflow_for_long_backed_enums_when_get_all_locales(
        LongBackedEnum value,
        string expectedName
    )
    {
        // when
        var locales = value.GetAllLocales().Locales;

        // then
        locales.Should().ContainSingle(l => l.Key == "en" && l.Locale.DisplayName == expectedName);
    }

    [Theory]
    [InlineData(ULongBackedEnum.Zero, "Zero")]
    [InlineData(ULongBackedEnum.Max, "Max")]
    public void should_not_overflow_for_ulong_backed_enums_when_get_all_locales(
        ULongBackedEnum value,
        string expectedName
    )
    {
        // when
        var locales = value.GetAllLocales().Locales;

        // then
        locales.Should().ContainSingle(l => l.Key == "en" && l.Locale.DisplayName == expectedName);
    }

    [Fact]
    public void should_distinguish_min_and_max_values_for_long_backed_enums_when_get_all_locales()
    {
        // given
        const LongBackedEnum minValue = LongBackedEnum.FarPast;
        const LongBackedEnum maxValue = LongBackedEnum.FarFuture;

        // when
        var minLocales = minValue.GetAllLocales().Locales;
        var maxLocales = maxValue.GetAllLocales().Locales;

        // then — proves the raw-value cache key disambiguates extreme values rather than
        // colliding through int truncation (which would map both to 0 or similar)
        minLocales.Should().ContainSingle(l => l.Locale.DisplayName == "Far Past");
        maxLocales.Should().ContainSingle(l => l.Locale.DisplayName == "Far Future");
    }

    [Fact]
    public void should_fall_back_to_number_for_undefined_enum_value_when_get_display_name()
    {
        // given - an undefined cast has no declared member; GetMember(...)[0] previously threw IndexOutOfRange
        const PaymentType value = (PaymentType)999;

        // when
        var displayName = value.GetDisplayName();

        // then
        displayName.Should().Be("999");
    }

    [Fact]
    public void should_return_null_for_undefined_enum_value_when_get_description()
    {
        // given
        const PaymentType value = (PaymentType)999;

        // when / then
        value.GetDescription().Should().BeNull();
    }

    [Fact]
    public void should_return_null_for_undefined_enum_value_when_get_first_attribute()
    {
        // given
        const PaymentType value = (PaymentType)999;

        // when / then
        value.GetFirstAttribute<DescriptionAttribute>().Should().BeNull();
    }

    [Fact]
    public void should_be_empty_for_undefined_enum_value_when_get_all_locales()
    {
        // given
        const PaymentType value = (PaymentType)999;

        // when
        var locales = value.GetAllLocales().Locales;

        // then
        locales.Should().BeEmpty();
    }

    private enum MethodNameCollisionEnum
    {
        [Display(Name = "Is equal")]
        [Description("Exact match")]
        [Locale("ar", "يساوي")]
        Equals = 1,

        [Display(Name = "Has flag")]
        HasFlag = 2,
    }

    private enum LocaleCasingAndBlankEnum
    {
        [Locale("ar-eg", "نقدا")]
        [Locale("EN", "Cash")]
        CaseMismatch = 1,

        [Locale("ar-EG", " ")]
        [Locale("ar", "نقدا")]
        BlankPrimary = 2,
    }

    private enum CacheBoundEnum
    {
        Known = 1,
    }

    [Fact]
    public void should_read_field_attributes_when_enum_member_matches_enum_method_name()
    {
        // when / then
        MethodNameCollisionEnum.Equals.GetEnumMemberInfo().Should().BeAssignableTo<System.Reflection.FieldInfo>();
        MethodNameCollisionEnum.Equals.GetDisplayName().Should().Be("Is equal");
        MethodNameCollisionEnum.Equals.GetDescription().Should().Be("Exact match");
        MethodNameCollisionEnum.Equals.GetLocale("ar").DisplayName.Should().Be("يساوي");
        MethodNameCollisionEnum.HasFlag.GetDisplayName().Should().Be("Has flag");
    }

    [Fact]
    public void should_not_cache_undefined_enum_values_in_static_caches()
    {
        // given - prime cache with the one defined member
        _ = CacheBoundEnum.Known.GetDisplayName();
        _ = CacheBoundEnum.Known.GetDescription();
        _ = CacheBoundEnum.Known.GetAllLocales();

        // when - call with many distinct undefined values
        for (var i = 1000; i < 1050; i++)
        {
            var undefined = (CacheBoundEnum)i;
            undefined.GetDisplayName().Should().Be(i.ToString(CultureInfo.InvariantCulture));
            undefined.GetDescription().Should().BeNull();
            undefined.GetAllLocales().Locales.Should().BeEmpty();
        }

        // then - static caches remain bounded to declared members only
        var type = typeof(HeadlessEnumExtensions);
        const System.Reflection.BindingFlags flags =
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;

        var displayCache = (System.Runtime.CompilerServices.ConditionalWeakTable<
            Type,
            System.Collections.Concurrent.ConcurrentDictionary<Enum, string>
        >)
            type.GetField("_DisplayNameCache", flags)!.GetValue(null)!;
        var descriptionCache = (System.Runtime.CompilerServices.ConditionalWeakTable<
            Type,
            System.Collections.Concurrent.ConcurrentDictionary<Enum, string?>
        >)
            type.GetField("_DescriptionCache", flags)!.GetValue(null)!;
        var localeCache = (System.Runtime.CompilerServices.ConditionalWeakTable<
            Type,
            System.Collections.Concurrent.ConcurrentDictionary<ulong, object>
        >)
            type.GetField("_LocaleCache", flags)!.GetValue(null)!;

        displayCache.TryGetValue(typeof(CacheBoundEnum), out var displayInner).Should().BeTrue();
        displayInner!.Should().ContainSingle();
        descriptionCache.TryGetValue(typeof(CacheBoundEnum), out var descInner).Should().BeTrue();
        descInner!.Should().ContainSingle();
        localeCache.TryGetValue(typeof(CacheBoundEnum), out var localeInner).Should().BeTrue();
        localeInner!.Should().ContainSingle();
    }

    [Fact]
    public void should_match_locale_case_insensitively_and_fall_back_on_blank_primary_display_name()
    {
        // when / then
        LocaleCasingAndBlankEnum.CaseMismatch.GetLocale("ar-EG", "en").DisplayName.Should().Be("نقدا");
        LocaleCasingAndBlankEnum.CaseMismatch.GetLocale("fr-FR", "en").DisplayName.Should().Be("Cash");
        LocaleCasingAndBlankEnum.BlankPrimary.GetLocale("ar-EG", "ar").DisplayName.Should().Be("نقدا");
        LocaleCasingAndBlankEnum.BlankPrimary.GetLocale("ar-EG").DisplayName.Should().Be("Blank primary");
    }
}
