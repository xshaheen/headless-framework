// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;

namespace Tests.Core;

public sealed class CultureHelperTests
{
    [Theory]
    [InlineData("en-US")]
    [InlineData("en")]
    [InlineData("ar")]
    [InlineData("ar-SA")]
    [InlineData("ar-001")]
    [InlineData("en-AE")]
    [InlineData("en-001")]
    [InlineData("fr-FR")]
    // The short forms .NET lists only under a script: zh-Hans-CN, zh-Hant-TW, pa-Guru-IN, sr-Cyrl-RS.
    [InlineData("zh-CN")]
    [InlineData("zh-HK")]
    [InlineData("zh-SG")]
    [InlineData("zh-TW")]
    [InlineData("pa-IN")]
    [InlineData("ur-IN")]
    [InlineData("ur-PK")]
    [InlineData("sr-RS")]
    [InlineData("uz-UZ")]
    public void should_accept_known_cultures_when_is_valid_culture_code(string code)
    {
        // when / then
        CultureHelper.IsValidCultureCode(code).Should().BeTrue();
    }

    [Theory]
    [InlineData("xx-XX")]
    [InlineData("zz")]
    [InlineData("klingon")]
    [InlineData("en-ZZ")]
    [InlineData("und")]
    public void should_reject_synthesized_cultures_when_is_valid_culture_code(string code)
    {
        // given - on ICU runtimes GetCultureInfo does not throw for well-formed-but-unknown tags; it
        // synthesizes a placeholder (UserCustomCulture) culture that must be treated as invalid.

        // when / then
        CultureHelper.IsValidCultureCode(code).Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" en-US")]
    [InlineData("en-US ")]
    [InlineData("en-US\n")]
    public void should_reject_blank_or_padded_input_when_is_valid_culture_code(string? code)
    {
        // when / then
        CultureHelper.IsValidCultureCode(code).Should().BeFalse();
        CultureHelper.TryGetCultureInfo(code, out var culture).Should().BeFalse();
        culture.Should().BeNull();
    }

    [Fact]
    public void should_return_resolved_culture_when_try_get_culture_info_succeeds()
    {
        // when
        var found = CultureHelper.TryGetCultureInfo("ar-EG", out var culture);

        // then
        found.Should().BeTrue();
        culture.Should().NotBeNull();
        culture!.Name.Should().Be("ar-EG");
    }

    [Fact]
    public void should_resolve_every_script_specific_runtime_culture_by_its_short_form()
    {
        // given
        var shortForms = CultureInfo
            .GetCultures(CultureTypes.SpecificCultures)
            .Select(static culture => culture.Name.Split('-'))
            .Where(static parts => parts is [_, { Length: 4 }, _])
            .Select(static parts => $"{parts[0]}-{parts[2]}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // when
        var resolvedNames = shortForms.Select(static code =>
            CultureHelper.TryGetCultureInfo(code, out var culture) ? culture.Name : null
        );

        // then - the short name is kept, so a stored or sent tag reads back unchanged.
        shortForms.Should().Contain(["zh-CN", "zh-TW", "pa-IN"]);
        resolvedNames.Should().Equal(shortForms);
    }

    [Fact]
    public void should_temporarily_apply_split_culture_and_ui_culture_and_restore_on_dispose()
    {
        // given
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;

        // when
        using (CultureHelper.Use("en-US", "ar-EG"))
        {
            CultureInfo.CurrentCulture.Name.Should().Be("en-US");
            CultureInfo.CurrentUICulture.Name.Should().Be("ar-EG");
        }

        // then
        CultureInfo.CurrentCulture.Should().BeSameAs(originalCulture);
        CultureInfo.CurrentUICulture.Should().BeSameAs(originalUiCulture);
    }

    [Fact]
    public void should_apply_partial_override_and_return_null_when_no_change_for_use_overrides()
    {
        using (CultureHelper.Use("en-US", "en-GB"))
        {
            CultureHelper.UseOverrides(culture: null, uiCulture: null).Should().BeNull();
            CultureHelper
                .UseOverrides(CultureInfo.GetCultureInfo("en-US"), CultureInfo.GetCultureInfo("en-GB"))
                .Should()
                .BeNull();

            using (var scope = CultureHelper.UseOverrides(culture: null, CultureInfo.GetCultureInfo("ar-EG")))
            {
                scope.Should().NotBeNull();
                CultureInfo.CurrentCulture.Name.Should().Be("en-US");
                CultureInfo.CurrentUICulture.Name.Should().Be("ar-EG");
            }

            CultureInfo.CurrentCulture.Name.Should().Be("en-US");
            CultureInfo.CurrentUICulture.Name.Should().Be("en-GB");
        }
    }

    [Fact]
    public void should_resolve_explicit_and_ambient_culture_tags_via_try_resolve_tags()
    {
        using (CultureHelper.Use("fr-FR", "ar-EG"))
        {
            // Explicit culture alone applies to both.
            CultureHelper
                .TryResolveTags("de-DE", null, captureAmbient: true, 128, out var c1, out var u1, out var bad1, out _)
                .Should()
                .BeTrue();
            c1.Should().Be("de-DE");
            u1.Should().Be("de-DE");
            bad1.Should().BeNull();

            // Explicit UI culture alone preserves ambient formatting culture when captureAmbient is true.
            CultureHelper
                .TryResolveTags(null, "ja-JP", captureAmbient: true, 128, out var c2, out var u2, out _, out _)
                .Should()
                .BeTrue();
            c2.Should().Be("fr-FR");
            u2.Should().Be("ja-JP");

            // Invalid UI tag reports invalidIsUICulture = true.
            CultureHelper
                .TryResolveTags("en-US", "xx-ZZ", captureAmbient: true, 128, out _, out _, out var bad3, out var isUi3)
                .Should()
                .BeFalse();
            bad3.Should().Be("xx-ZZ");
            isUi3.Should().BeTrue();
        }
    }

    [Fact]
    public void should_round_trip_regional_icu_cultures_and_reject_und_in_try_resolve_tags()
    {
        // Explicit ar-001 and en-AE are accepted and normalized.
        CultureHelper
            .TryResolveTags("ar-001", "en-AE", captureAmbient: false, 128, out var c1, out var u1, out _, out _)
            .Should()
            .BeTrue();
        c1.Should().Be("ar-001");
        u1.Should().Be("en-AE");

        // Ambient ar-001 / en-AE capture and re-resolve cleanly.
        using (CultureHelper.Use("ar-001", "en-AE"))
        {
            CultureHelper
                .TryResolveTags(null, null, captureAmbient: true, 128, out var c2, out var u2, out _, out _)
                .Should()
                .BeTrue();
            c2.Should().Be("ar-001");
            u2.Should().Be("en-AE");
        }

        // Invariant alias "und" is rejected in both slots.
        CultureHelper
            .TryResolveTags("und", null, captureAmbient: false, 128, out _, out _, out var badCulture, out var isUi1)
            .Should()
            .BeFalse();
        badCulture.Should().Be("und");
        isUi1.Should().BeFalse();

        CultureHelper
            .TryResolveTags("en-US", "und", captureAmbient: false, 128, out _, out _, out var badUi, out var isUi2)
            .Should()
            .BeFalse();
        badUi.Should().Be("und");
        isUi2.Should().BeTrue();
    }

    [Fact]
    public void should_leave_the_culture_unset_when_only_the_ui_tag_is_given_and_capture_is_off()
    {
        using (CultureHelper.Use("fr-FR"))
        {
            CultureHelper
                .TryResolveTags(
                    null,
                    "ja-JP",
                    captureAmbient: false,
                    128,
                    out var culture,
                    out var uiCulture,
                    out _,
                    out _
                )
                .Should()
                .BeTrue();
            culture.Should().BeNull();
            uiCulture.Should().Be("ja-JP");
        }
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(4, false)]
    public void should_accept_a_tag_up_to_the_maximum_length_in_try_resolve_tags(int maxLength, bool fits)
    {
        using (CultureHelper.Use("fr-FR"))
        {
            var isExplicitValid = CultureHelper.TryResolveTags(
                "de-DE",
                null,
                captureAmbient: false,
                maxLength,
                out var explicitCulture,
                out _,
                out _,
                out _
            );
            CultureHelper.TryResolveTags(
                null,
                null,
                captureAmbient: true,
                maxLength,
                out var ambientCulture,
                out _,
                out _,
                out _
            );

            isExplicitValid.Should().Be(fits);
            explicitCulture.Should().Be(fits ? "de-DE" : null);
            ambientCulture.Should().Be(fits ? "fr-FR" : null);
        }
    }

    [Theory]
    [InlineData("sh", "sr-Latn", 5)]
    [InlineData("tl", "fil", 2)]
    public void should_reject_expanding_alias_whose_normalized_name_exceeds_max_length_in_try_resolve_tags(
        string alias,
        string expandedName,
        int tooShortMaxLength
    )
    {
        var expanded = CultureInfo.GetCultureInfo(expandedName);

        bool resolveWithAlias(string? tag, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CultureInfo? culture)
        {
            if (string.Equals(tag, alias, StringComparison.OrdinalIgnoreCase))
            {
                culture = expanded;
                return true;
            }

            return CultureHelper.TryGetCultureInfo(tag, out culture);
        }

        // Raw alias fits within tooShortMaxLength, but its normalized CultureInfo.Name exceeds it.
        CultureHelper
            .TryResolveTags(
                alias,
                null,
                captureAmbient: false,
                tooShortMaxLength,
                resolveWithAlias,
                out var resolvedCulture,
                out var resolvedUiCulture,
                out var invalidTag,
                out var invalidIsUi
            )
            .Should()
            .BeFalse();
        resolvedCulture.Should().BeNull();
        resolvedUiCulture.Should().BeNull();
        invalidTag.Should().Be(alias);
        invalidIsUi.Should().BeFalse();

        CultureHelper
            .TryResolveTags(
                null,
                alias,
                captureAmbient: false,
                tooShortMaxLength,
                resolveWithAlias,
                out resolvedCulture,
                out resolvedUiCulture,
                out invalidTag,
                out invalidIsUi
            )
            .Should()
            .BeFalse();
        resolvedCulture.Should().BeNull();
        resolvedUiCulture.Should().BeNull();
        invalidTag.Should().Be(alias);
        invalidIsUi.Should().BeTrue();

        // Exact normalized length succeeds and returns the normalized tag.
        CultureHelper
            .TryResolveTags(
                alias,
                null,
                captureAmbient: false,
                expanded.Name.Length,
                resolveWithAlias,
                out resolvedCulture,
                out resolvedUiCulture,
                out invalidTag,
                out invalidIsUi
            )
            .Should()
            .BeTrue();
        resolvedCulture.Should().Be(expanded.Name);
        resolvedUiCulture.Should().Be(expanded.Name);
        invalidTag.Should().BeNull();
        invalidIsUi.Should().BeFalse();
    }

    [Fact]
    public void should_capture_only_ambient_cultures_that_resolve_again_in_try_resolve_tags()
    {
        // A calendar extension formats on this thread, but no receiver can validate the tag it would be sent as.
        using (CultureHelper.Use("ar-SA-u-ca-gregory", "zh-CN"))
        {
            CultureHelper
                .TryResolveTags(null, null, captureAmbient: true, 128, out var culture, out var uiCulture, out _, out _)
                .Should()
                .BeTrue();
            culture.Should().BeNull();
            uiCulture.Should().Be("zh-CN");
        }
    }

    [Fact]
    public void should_apply_use_overrides_when_active_culture_has_custom_formatting_with_same_name()
    {
        var customFrench = (CultureInfo)CultureInfo.GetCultureInfo("fr-FR").Clone();
        customFrench.NumberFormat.NumberDecimalSeparator = "!";
        var standardFrench = CultureInfo.GetCultureInfo("fr-FR");

        using (CultureHelper.Use(customFrench, customFrench))
        {
            1.2m.ToString(CultureInfo.CurrentCulture).Should().Be("1!2");

            using (var scope = CultureHelper.UseOverrides(standardFrench, uiCulture: null))
            {
                scope.Should().NotBeNull();
                1.2m.ToString(CultureInfo.CurrentCulture).Should().Be("1,2");
            }

            1.2m.ToString(CultureInfo.CurrentCulture).Should().Be("1!2");
        }
    }

    [Fact]
    public void should_restore_original_culture_when_nested_scopes_are_disposed_out_of_order()
    {
        // given
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;

        // when
        var s1 = CultureHelper.Use("fr-FR");
        var s2 = CultureHelper.Use("de-DE");

        s1.Dispose();

        // then - inner scope stays active after outer scope disposes early
        CultureInfo.CurrentCulture.Name.Should().Be("de-DE");
        CultureInfo.CurrentUICulture.Name.Should().Be("de-DE");

        // when
        s2.Dispose();

        // then - baseline culture is restored, not s1's culture
        CultureInfo.CurrentCulture.Should().BeSameAs(originalCulture);
        CultureInfo.CurrentUICulture.Should().BeSameAs(originalUiCulture);
    }

    [Fact]
    public void should_restore_outer_scope_when_middle_scope_disposes_before_inner_scope()
    {
        // given
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;

        // when
        var s1 = CultureHelper.Use("fr-FR", "ar-EG");
        var s2 = CultureHelper.Use("de-DE", "ja-JP");
        var s3 = CultureHelper.Use("es-ES", "it-IT");

        s2.Dispose();
        CultureInfo.CurrentCulture.Name.Should().Be("es-ES");
        CultureInfo.CurrentUICulture.Name.Should().Be("it-IT");

        s3.Dispose();
        CultureInfo.CurrentCulture.Name.Should().Be("fr-FR");
        CultureInfo.CurrentUICulture.Name.Should().Be("ar-EG");

        s1.Dispose();
        CultureInfo.CurrentCulture.Should().BeSameAs(originalCulture);
        CultureInfo.CurrentUICulture.Should().BeSameAs(originalUiCulture);
    }

    [Fact]
    public void should_restore_original_culture_without_retaining_closed_scopes_in_sliding_window()
    {
        // given - sliding window keeping 2 culture scopes open at rest while disposing the oldest
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;

        var oldest = CultureHelper.Use("fr-FR");
        var newest = CultureHelper.Use("de-DE");

        for (var i = 0; i < 40; i++)
        {
            var next = CultureHelper.Use(i % 2 == 0 ? "es-ES" : "it-IT");
            oldest.Dispose();
            oldest = newest;
            newest = next;
        }

        try
        {
            var scopeField = typeof(CultureHelper).GetField(
                "_CurrentScope",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic
            )!;
            var asyncLocal = scopeField.GetValue(null)!;
            var top = asyncLocal.GetType().GetProperty("Value")!.GetValue(asyncLocal);
            var depth = 0;

            while (top is not null)
            {
                depth++;
                var state = top.GetType().GetProperty("State")!.GetValue(top)!;
                top = state.GetType().GetProperty("Parent")!.GetValue(state);
            }

            depth.Should().BeLessThanOrEqualTo(3);
        }
        finally
        {
            newest.Dispose();
            oldest.Dispose();
        }

        CultureInfo.CurrentCulture.Should().BeSameAs(originalCulture);
        CultureInfo.CurrentUICulture.Should().BeSameAs(originalUiCulture);
    }
}
