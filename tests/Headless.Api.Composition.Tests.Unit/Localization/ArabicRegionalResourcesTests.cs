// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using System.Text.RegularExpressions;
using FluentValidation;
using Headless.Api.Identity.Resources;
using Headless.Api.Resources;
using Headless.Api.ServiceDefaults;
using Headless.FluentValidation.Resources;
using Headless.MultiTenancy.Resources;
using Headless.Testing.Tests;
using Humanizer;

namespace Tests.Localization;

/// <summary>
/// Every package that ships formal Arabic (<c>ar</c>) also ships Egyptian Arabic (<c>ar-EG</c>) overrides with valid
/// keys and matching placeholders, so an Egyptian request never mixes registers or prints a raw placeholder; every
/// other Arabic region reads <c>ar</c>.
/// </summary>
public sealed partial class ArabicRegionalResourcesTests : TestBase
{
    private static readonly CultureInfo _EgyptianArabic = CultureInfo.GetCultureInfo("ar-EG");
    private static readonly CultureInfo _Arabic = CultureInfo.GetCultureInfo("ar");

    private static readonly string[] _RegionalCultures = ["ar-EG"];

    // Literal translations a reader misreads, mapped to the framework's term. مستأجر is a renter of property; a tenant
    // here is the organization an account belongs to.
    private static readonly Dictionary<string, string> _RejectedTerms = new(StringComparer.Ordinal)
    {
        ["مستأجر"] = "الجهة",
    };

    public static TheoryData<string> ArabicResourceFiles => [.. _ArabicResourceFiles()];

    public static TheoryData<string, string> RegionalResourceFiles =>
        [.. _ArabicResourceFiles().SelectMany(file => _RegionalCultures.Select(culture => (file, culture)))];

    [Fact]
    public void should_find_the_arabic_resources()
    {
        ArabicResourceFiles.Should().NotBeEmpty("the scan must reach src/, or the parity theory checks nothing");
    }

    [Theory]
    [MemberData(nameof(RegionalResourceFiles))]
    public void should_ship_a_regional_variant_with_matching_keys_and_placeholders(string arabicFile, string culture)
    {
        // given
        var arabicPath = Path.Combine(_RepositoryRoot(), arabicFile);
        var regionalPath = arabicPath[..^".ar.res.json".Length] + $".{culture}.res.json";

        // when
        File.Exists(regionalPath).Should().BeTrue($"{arabicFile} needs an {culture} sibling");
        var arabic = _ReadValues(arabicPath);
        var regional = _ReadValues(regionalPath);

        // then: regional catalogs are sparse overrides — every overridden key must exist in ar with matching placeholders
        regional.Should().NotBeEmpty($"{regionalPath} should override at least one key");

        foreach (var (key, regionalValue) in regional)
        {
            arabic.Should().ContainKey(key, $"{key} in {culture} must exist in formal Arabic");
            regionalValue.Should().NotBeNullOrWhiteSpace($"{key} needs {culture} text");
            _Placeholders(regionalValue)
                .Should()
                .BeEquivalentTo(_Placeholders(arabic[key]), $"{key} must fill the same placeholders as formal Arabic");
        }
    }

    [Theory]
    [MemberData(nameof(RegionalResourceFiles))]
    public void should_use_the_framework_terms_in_every_arabic_register(string arabicFile, string culture)
    {
        // given
        var arabicPath = Path.Combine(_RepositoryRoot(), arabicFile);
        var regionalPath = arabicPath[..^".ar.res.json".Length] + $".{culture}.res.json";

        // when
        var values = _ReadValues(arabicPath).Concat(_ReadValues(regionalPath));

        // then
        foreach (var (key, value) in values)
        {
            foreach (var (rejected, preferred) in _RejectedTerms)
            {
                value.Should().NotContain(rejected, $"{key} must say {preferred}, not {rejected}");
            }
        }
    }

    [Fact]
    public void should_resolve_compiled_regional_variant_without_satellite_assemblies()
    {
        // when: compiled catalogs resolve ar-EG directly from each assembly with no satellite DLL lookup
        var apiEg = _InCulture(_EgyptianArabic, GeneralMessageDescriber.RateLimitExceeded).Description;
        var apiAr = _InCulture(_Arabic, GeneralMessageDescriber.RateLimitExceeded).Description;
        var identityEg = _InCulture(_EgyptianArabic, IdentityMessageDescriber.Auth.InvalidToken).Description;
        var identityAr = _InCulture(_Arabic, IdentityMessageDescriber.Auth.InvalidToken).Description;
        var validationEg = _InCulture(_EgyptianArabic, FluentValidatorErrorDescriber.Strings.InvalidSlug).Description;
        var validationAr = _InCulture(_Arabic, FluentValidatorErrorDescriber.Strings.InvalidSlug).Description;
        var tenancyEg = _InCulture(_EgyptianArabic, TenancyMessageDescriber.TenantRequired).Description;
        var tenancyAr = _InCulture(_Arabic, TenancyMessageDescriber.TenantRequired).Description;

        // then
        apiEg.Should().NotBe(apiAr);
        identityEg.Should().NotBe(identityAr);
        validationEg.Should().NotBe(validationAr);
        tenancyEg.Should().NotBe(tenancyAr);
    }

    [Fact]
    public void should_resolve_each_register_under_its_own_culture()
    {
        // when
        var egyptian = _InCulture(_EgyptianArabic, GeneralMessageDescriber.RateLimitExceeded);
        var arabic = _InCulture(_Arabic, GeneralMessageDescriber.RateLimitExceeded);
        var saudi = _InCulture(CultureInfo.GetCultureInfo("ar-SA"), GeneralMessageDescriber.RateLimitExceeded);

        // then
        egyptian.Code.Should().Be(arabic.Code);
        egyptian.Description.Should().Be("عدد الطلبات كتير. جرّب تاني بعد شوية.");
        arabic.Description.Should().Be("عدد الطلبات كبير جداً. حاول مرة أخرى بعد قليل.");
        saudi.Description.Should().Be(arabic.Description, "an Arabic region without its own file falls back to ar");
    }

    [Theory]
    [InlineData("ar-EG", "ينفع تطلب استعادة كلمة السر")]
    [InlineData("ar-SA", "يمكنك طلب استعادة كلمة المرور")]
    public void should_humanize_throttling_durations_in_arabic_under_a_regional_culture(string culture, string prefix)
    {
        // given
        var cooldown = TimeSpan.FromMinutes(10);
        var remaining = TimeSpan.FromMinutes(5);

        // when
        var descriptor = _InCulture(
            CultureInfo.GetCultureInfo(culture),
            () => IdentityMessageDescriber.Passwords.RequestForgetCooldown(remaining, cooldown)
        );

        // then: Humanizer falls back from the region to the Arabic resources the package ships
        descriptor.Description.Should().StartWith(prefix);
        descriptor
            .Description.Should()
            .Contain(remaining.Humanize(culture: _Arabic))
            .And.Contain(cooldown.Humanize(culture: _Arabic));
        descriptor.Description.Should().NotContainAny("minute", "Minute");
    }

    [Fact]
    public void should_add_regional_validation_messages_when_configuring_global_settings()
    {
        // when: no reset, since SetupApiTests toggles the same process-wide guard in parallel; the call returns only
        // after some call has applied the translations, and a reset never removes them
        SetupApi.ConfigureGlobalSettings();

        // then
        var manager = ValidatorOptions.Global.LanguageManager;
        manager.GetString("NotEmptyValidator", _EgyptianArabic).Should().Be("الحقل ده مطلوب.");
        manager.GetString("NotEmptyValidator", _Arabic).Should().Be("هذا الحقل مطلوب.");
    }

    private static IEnumerable<string> _ArabicResourceFiles()
    {
        return Directory
            .EnumerateFiles(Path.Combine(_RepositoryRoot(), "src"), "*.ar.res.json", SearchOption.AllDirectories)
            .Where(path => !_IsBuildOutput(path))
            .Select(path => Path.GetRelativePath(_RepositoryRoot(), path).Replace('\\', '/'))
            .Order(StringComparer.Ordinal);
    }

    private static Dictionary<string, string> _ReadValues(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        _Flatten(document.RootElement, prefix: "", values);

        return values;
    }

    private static void _Flatten(JsonElement element, string prefix, Dictionary<string, string> values)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                var nextPrefix = prefix.Length == 0 ? property.Name : $"{prefix}.{property.Name}";
                _Flatten(property.Value, nextPrefix, values);
            }

            return;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            values[prefix] = element.GetString() ?? "";
        }
    }

    private static List<string> _Placeholders(string value)
    {
        return [.. _PlaceholderRegex.Matches(value).Select(match => match.Value).Order(StringComparer.Ordinal)];
    }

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

    private static bool _IsBuildOutput(string path)
    {
        var separator = Path.DirectorySeparatorChar;

        return path.Contains($"{separator}bin{separator}", StringComparison.Ordinal)
            || path.Contains($"{separator}obj{separator}", StringComparison.Ordinal);
    }

    private static string _RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "headless-framework.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    [GeneratedRegex(@"\{[^{}]+\}", RegexOptions.None, 200)]
    private static partial Regex _PlaceholderRegex { get; }
}
