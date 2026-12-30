// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Tests.Helpers;

namespace Tests;

public sealed class PluralAndDirectiveCorrectnessTests : TestBase
{
    private const string _EnPath = "/proj/Catalog.en.res.json";
    private const string _ArPath = "/proj/Catalog.ar.res.json";
    private const string _ArEgPath = "/proj/Catalog.ar-EG.res.json";

    [Fact]
    public void should_warn_HRESX020_when_arabic_or_english_plural_omits_expected_cldr_categories()
    {
        const string enJson = """
            {
              "name": "Cart",
              "namespace": "MissingPluralDemo",
              "text": {
                "items": {
                  "$plural": "count",
                  "other": "{count} items"
                }
              }
            }
            """;

        const string arJson = """
            {
              "text": {
                "items": {
                  "one": "عنصر واحد",
                  "other": "{count} عنصر"
                }
              }
            }
            """;

        const string arEgJson = """
            {
              "text": {
                "items": {
                  "one": "حاجة واحدة",
                  "other": "{count} حاجات"
                }
              }
            }
            """;

        var (_, outputCompilation, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [(_EnPath, enJson), (_ArPath, arJson), (_ArEgPath, arEgJson)]
        );

        diagnostics.Select(d => d.Id).Should().Equal("HRESX020", "HRESX020", "HRESX020");
        diagnostics.Should().AllSatisfy(d => d.Severity.Should().Be(DiagnosticSeverity.Warning));

        var enWarning = diagnostics.Single(d =>
            string.Equals(d.Location.GetLineSpan().Path, _EnPath, StringComparison.Ordinal)
        );
        enWarning.GetMessage(CultureInfo.InvariantCulture).Should().Contain("category 'one'");

        var arWarning = diagnostics.Single(d =>
            string.Equals(d.Location.GetLineSpan().Path, _ArPath, StringComparison.Ordinal)
        );
        arWarning.GetMessage(CultureInfo.InvariantCulture).Should().Contain("categories 'two', 'few', 'many'");

        var arEgWarning = diagnostics.Single(d =>
            string.Equals(d.Location.GetLineSpan().Path, _ArEgPath, StringComparison.Ordinal)
        );
        arEgWarning.GetMessage(CultureInfo.InvariantCulture).Should().Contain("categories 'two', 'few', 'many'");

        // HRESX020 is a warning; generation still succeeds cleanly and falls back to 'other'.
        outputCompilation
            .GetDiagnostics(AbortToken)
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Should()
            .BeEmpty();
    }

    [Fact]
    public void should_not_warn_HRESX020_for_exempt_zero_or_romance_and_breton_millions_many_and_should_require_latvian_zero()
    {
        const string enJson = """
            {
              "name": "Exempt",
              "text": {
                "items": {
                  "$plural": "count",
                  "one": "1 item",
                  "other": "{count} items"
                }
              }
            }
            """;

        const string arWithoutZero = """
            {
              "text": {
                "items": {
                  "one": "1",
                  "two": "2",
                  "few": "few",
                  "many": "many",
                  "other": "other"
                }
              }
            }
            """;

        const string frWithoutMany = """{ "text": { "items": { "one": "1", "other": "{count}" } } }""";
        const string esWithoutMany = """{ "text": { "items": { "one": "1", "other": "{count}" } } }""";
        const string brWithoutMany =
            """{ "text": { "items": { "one": "1", "two": "2", "few": "few", "other": "{count}" } } }""";
        const string jaOnlyOther = """{ "text": { "items": { "other": "{count}" } } }""";
        const string viOnlyOther = """{ "text": { "items": { "other": "{count}" } } }""";
        const string lvComplete = """{ "text": { "items": { "zero": "0", "one": "1", "other": "{count}" } } }""";

        var (_, _, cleanDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles:
            [
                ("/proj/Exempt.en.res.json", enJson),
                ("/proj/Exempt.ar.res.json", arWithoutZero),
                ("/proj/Exempt.fr.res.json", frWithoutMany),
                ("/proj/Exempt.es.res.json", esWithoutMany),
                ("/proj/Exempt.br.res.json", brWithoutMany),
                ("/proj/Exempt.ja.res.json", jaOnlyOther),
                ("/proj/Exempt.vi.res.json", viOnlyOther),
                ("/proj/Exempt.lv.res.json", lvComplete),
            ]
        );

        cleanDiags.Should().BeEmpty();

        // Latvian 'zero' covers 10..20, 30, 100 etc., so omitting it must warn HRESX020.
        const string lvMissingZero = """{ "text": { "items": { "one": "1", "other": "{count}" } } }""";
        var (_, _, lvDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Exempt.en.res.json", enJson), ("/proj/Exempt.lv.res.json", lvMissingZero)]
        );

        lvDiags
            .Should()
            .ContainSingle(d => string.Equals(d.Id, "HRESX020", StringComparison.Ordinal))
            .Which.GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("category 'zero'");
    }

    [Fact]
    public void should_use_configured_neutral_culture_cldr_rules_for_bare_catalog_files()
    {
        const string bareArabicIncomplete = """
            {
              "name": "BareAr",
              "namespace": "BareArDemo",
              "text": {
                "items": {
                  "$plural": "count",
                  "one": "واحد",
                  "other": "{count}"
                }
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/BareAr.res.json", bareArabicIncomplete)],
            globalOptions: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["build_property.HeadlessResourcesNeutralCulture"] = "ar",
            }
        );

        diagnostics
            .Should()
            .ContainSingle(d => string.Equals(d.Id, "HRESX020", StringComparison.Ordinal))
            .Which.GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("'two', 'few', 'many'");

        const string bareArabicComplete = """
            {
              "name": "BareArFull",
              "namespace": "BareArFullDemo",
              "text": {
                "items": {
                  "$plural": "count",
                  "one": "one",
                  "two": "two",
                  "few": "few",
                  "many": "many",
                  "other": "other"
                }
              }
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles: [("/proj/BareArFull.res.json", bareArabicComplete)],
            globalOptions: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["build_property.HeadlessResourcesNeutralCulture"] = "ar",
            }
        );

        var type = loaded.Assembly.GetType("BareArFullDemo.BareArFullText", throwOnError: true)!;
        var items = type.GetMethod("Items", [typeof(long), typeof(CultureInfo), typeof(CultureInfo)])!;

        items.Invoke(null, [2L, null, CultureInfo.InvariantCulture]).Should().Be("two");
        items.Invoke(null, [5L, null, CultureInfo.InvariantCulture]).Should().Be("few");
        items.Invoke(null, [15L, null, CultureInfo.InvariantCulture]).Should().Be("many");
        items.Invoke(null, [100L, null, CultureInfo.InvariantCulture]).Should().Be("other");
    }

    [Fact]
    public void should_evaluate_expanded_cldr_48_plural_rules_for_bn_gd_fil_br_gv_kw_tzm_shi_sgs_dsb_and_ksh()
    {
        const string enJson = """
            {
              "name": "Cldr48",
              "namespace": "Cldr48Demo",
              "text": {
                "items": {
                  "$plural": "count",
                  "one": "en-one",
                  "other": "en-other"
                }
              }
            }
            """;

        const string bnJson = """{ "text": { "items": { "one": "bn-one", "other": "bn-other" } } }""";
        const string gdJson =
            """{ "text": { "items": { "one": "gd-one", "two": "gd-two", "few": "gd-few", "other": "gd-other" } } }""";
        const string filJson = """{ "text": { "items": { "one": "fil-one", "other": "fil-other" } } }""";
        const string brJson =
            """{ "text": { "items": { "one": "br-one", "two": "br-two", "few": "br-few", "many": "br-many", "other": "br-other" } } }""";
        const string gvJson =
            """{ "text": { "items": { "one": "gv-one", "two": "gv-two", "few": "gv-few", "other": "gv-other" } } }""";
        const string kwJson =
            """{ "text": { "items": { "zero": "kw-zero", "one": "kw-one", "two": "kw-two", "few": "kw-few", "many": "kw-many", "other": "kw-other" } } }""";
        const string tzmJson = """{ "text": { "items": { "one": "tzm-one", "other": "tzm-other" } } }""";
        const string shiJson =
            """{ "text": { "items": { "one": "shi-one", "few": "shi-few", "other": "shi-other" } } }""";
        const string sgsJson =
            """{ "text": { "items": { "one": "sgs-one", "two": "sgs-two", "few": "sgs-few", "other": "sgs-other" } } }""";
        const string dsbJson =
            """{ "text": { "items": { "one": "dsb-one", "two": "dsb-two", "few": "dsb-few", "other": "dsb-other" } } }""";
        const string kshJson =
            """{ "text": { "items": { "zero": "ksh-zero", "one": "ksh-one", "other": "ksh-other" } } }""";

        var (_, _, genDiagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles:
            [
                ("/proj/Cldr48.en.res.json", enJson),
                ("/proj/Cldr48.bn.res.json", bnJson),
                ("/proj/Cldr48.gd.res.json", gdJson),
                ("/proj/Cldr48.fil.res.json", filJson),
                ("/proj/Cldr48.br.res.json", brJson),
                ("/proj/Cldr48.gv.res.json", gvJson),
                ("/proj/Cldr48.kw.res.json", kwJson),
                ("/proj/Cldr48.tzm.res.json", tzmJson),
                ("/proj/Cldr48.shi.res.json", shiJson),
                ("/proj/Cldr48.sgs.res.json", sgsJson),
                ("/proj/Cldr48.dsb.res.json", dsbJson),
                ("/proj/Cldr48.ksh.res.json", kshJson),
            ]
        );
        genDiagnostics.Should().BeEmpty();

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles:
            [
                ("/proj/Cldr48.en.res.json", enJson),
                ("/proj/Cldr48.bn.res.json", bnJson),
                ("/proj/Cldr48.gd.res.json", gdJson),
                ("/proj/Cldr48.fil.res.json", filJson),
                ("/proj/Cldr48.br.res.json", brJson),
                ("/proj/Cldr48.gv.res.json", gvJson),
                ("/proj/Cldr48.kw.res.json", kwJson),
                ("/proj/Cldr48.tzm.res.json", tzmJson),
                ("/proj/Cldr48.shi.res.json", shiJson),
                ("/proj/Cldr48.sgs.res.json", sgsJson),
                ("/proj/Cldr48.dsb.res.json", dsbJson),
                ("/proj/Cldr48.ksh.res.json", kshJson),
            ]
        );

        var type = loaded.Assembly.GetType("Cldr48Demo.Cldr48Text", throwOnError: true)!;
        var items = type.GetMethod("Items", [typeof(long), typeof(CultureInfo), typeof(CultureInfo)])!;

        string Call(string lang, long count) =>
            (string)items.Invoke(null, [count, CultureInfo.GetCultureInfo(lang), CultureInfo.InvariantCulture])!;

        // Bengali: 0 and 1 are one
        Call("bn", 0).Should().Be("bn-one");
        Call("bn", 1).Should().Be("bn-one");
        Call("bn", 2).Should().Be("bn-other");

        // Scottish Gaelic: 1/11 one, 2/12 two, 3..10/13..19 few, 0/20 other
        Call("gd", 0).Should().Be("gd-other");
        Call("gd", 1).Should().Be("gd-one");
        Call("gd", 11).Should().Be("gd-one");
        Call("gd", 2).Should().Be("gd-two");
        Call("gd", 12).Should().Be("gd-two");
        Call("gd", 3).Should().Be("gd-few");
        Call("gd", 19).Should().Be("gd-few");
        Call("gd", 20).Should().Be("gd-other");

        // Filipino: ends in 4, 6, 9 -> other; else -> one
        Call("fil", 0).Should().Be("fil-one");
        Call("fil", 3).Should().Be("fil-one");
        Call("fil", 4).Should().Be("fil-other");
        Call("fil", 6).Should().Be("fil-other");
        Call("fil", 9).Should().Be("fil-other");
        Call("fil", 14).Should().Be("fil-other");
        Call("fil", 15).Should().Be("fil-one");

        // Breton
        Call("br", 1).Should().Be("br-one");
        Call("br", 71).Should().Be("br-other");
        Call("br", 22).Should().Be("br-two");
        Call("br", 72).Should().Be("br-other");
        Call("br", 9).Should().Be("br-few");
        Call("br", 19).Should().Be("br-other");
        Call("br", 1_000_000).Should().Be("br-many");

        // Manx
        Call("gv", 11).Should().Be("gv-one");
        Call("gv", 12).Should().Be("gv-two");
        Call("gv", 20).Should().Be("gv-few");
        Call("gv", 5).Should().Be("gv-other");

        // Cornish
        Call("kw", 0).Should().Be("kw-zero");
        Call("kw", 1).Should().Be("kw-one");
        Call("kw", 22).Should().Be("kw-two");
        Call("kw", 1000).Should().Be("kw-two");
        Call("kw", 23).Should().Be("kw-few");
        Call("kw", 21).Should().Be("kw-many");
        Call("kw", 5).Should().Be("kw-other");

        // Central Atlas Tamazight
        Call("tzm", 0).Should().Be("tzm-one");
        Call("tzm", 11).Should().Be("tzm-one");
        Call("tzm", 5).Should().Be("tzm-other");

        // Tachelhit
        Call("shi", 0).Should().Be("shi-one");
        Call("shi", 5).Should().Be("shi-few");
        Call("shi", 11).Should().Be("shi-other");

        // Samogitian
        Call("sgs", 21).Should().Be("sgs-one");
        Call("sgs", 2).Should().Be("sgs-two");
        Call("sgs", 22).Should().Be("sgs-few");
        Call("sgs", 11).Should().Be("sgs-other");

        // Lower Sorbian (same integer rule as Slovenian)
        Call("dsb", 101).Should().Be("dsb-one");
        Call("dsb", 102).Should().Be("dsb-two");
        Call("dsb", 103).Should().Be("dsb-few");
        Call("dsb", 105).Should().Be("dsb-other");

        // Colognian
        Call("ksh", 0).Should().Be("ksh-zero");
        Call("ksh", 1).Should().Be("ksh-one");
        Call("ksh", 2).Should().Be("ksh-other");
    }

    [Fact]
    public void should_report_HRESX009_for_plural_in_locale_without_cldr_rule_and_still_allow_plain_strings()
    {
        const string enJson = """
            {
              "name": "UnsupportedLang",
              "text": {
                "hello": "Hello",
                "items": {
                  "$plural": "count",
                  "one": "1 item",
                  "other": "{count} items"
                }
              }
            }
            """;

        // Latin ('la') is an ISO 639-1 language tag with no CLDR cardinal plural rule.
        const string laJson = """
            {
              "text": {
                "hello": "Salve",
                "items": {
                  "one": "1 res",
                  "other": "{count} res"
                }
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles:
            [
                ("/proj/UnsupportedLang.en.res.json", enJson),
                ("/proj/UnsupportedLang.la.res.json", laJson),
            ]
        );

        var diag = diagnostics.Should().ContainSingle().Which;
        diag.Id.Should().Be("HRESX009");
        diag.Severity.Should().Be(DiagnosticSeverity.Error);
        diag.GetMessage(CultureInfo.InvariantCulture).Should().Contain("no built-in CLDR cardinal plural rule");

        // Plain string entries in 'la' work without any diagnostic.
        const string enPlain = """{ "name": "PlainLa", "text": { "hello": "Hello" } }""";
        const string laPlain = """{ "text": { "hello": "Salve" } }""";
        var (_, _, plainDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/PlainLa.en.res.json", enPlain), ("/proj/PlainLa.la.res.json", laPlain)]
        );
        plainDiags.Should().BeEmpty();
    }

    [Fact]
    public void should_default_format_culture_to_explicit_ui_culture_before_current_culture()
    {
        const string enJson = """
            {
              "name": "Invoice",
              "prefix": "invoice",
              "namespace": "FormatCultureDemo",
              "errors": {
                "validation": {
                  "over_limit": "Amount {@amount:N2} exceeds limit.",
                  "@over_limit": { "params": { "@amount": "decimal" } }
                }
              },
              "messages": {
                "paid": "Paid {amount:N2}."
              },
              "text": {
                "total": "Total {amount:N2}.",
                "named_ui": "UI {uiCulture} amount {amount:N2}.",
                "named_fmt": "Fmt {formatCulture} amount {amount:N2}."
              }
            }
            """;

        const string deJson = """
            {
              "errors": {
                "over_limit": "Betrag {@amount:N2} zu hoch."
              },
              "messages": {
                "paid": "Bezahlt {amount:N2}."
              },
              "text": {
                "total": "Summe {amount:N2}.",
                "named_ui": "UI {uiCulture} Betrag {amount:N2}.",
                "named_fmt": "Fmt {formatCulture} Betrag {amount:N2}."
              }
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles: [("/proj/Invoice.en.res.json", enJson), ("/proj/Invoice.de.res.json", deJson)]
        );

        var errorsType = loaded.Assembly.GetType("FormatCultureDemo.InvoiceErrors", throwOnError: true)!;
        var messagesType = loaded.Assembly.GetType("FormatCultureDemo.InvoiceMessages", throwOnError: true)!;
        var textType = loaded.Assembly.GetType("FormatCultureDemo.InvoiceText", throwOnError: true)!;

        var overLimit = errorsType.GetMethod("OverLimit")!;
        var paid = messagesType.GetMethod("Paid")!.MakeGenericMethod(typeof(decimal));
        var total = textType.GetMethod("Total")!.MakeGenericMethod(typeof(decimal));
        var namedUi = textType.GetMethod("NamedUi")!.MakeGenericMethod(typeof(string), typeof(decimal));
        var namedFmt = textType.GetMethod("NamedFmt")!.MakeGenericMethod(typeof(string), typeof(decimal));

        var deDe = CultureInfo.GetCultureInfo("de-DE");
        var enUs = CultureInfo.GetCultureInfo("en-US");
        var expectedDeNumber = string.Create(deDe, $"{1234.5m:N2}");
        var expectedUsNumber = string.Create(enUs, $"{1234.5m:N2}");
        expectedDeNumber.Should().NotBe(expectedUsNumber);

        var origUi = CultureInfo.CurrentUICulture;
        var origCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentUICulture = enUs;
            CultureInfo.CurrentCulture = enUs;

            // Passing only uiCulture drives formatting too.
            var err = (ValidationError)overLimit.Invoke(null, [1234.5m, deDe, null])!;
            err.Message.Should().Be($"Betrag {expectedDeNumber} zu hoch.");

            var msg = (MessageDescriptor)paid.Invoke(null, [1234.5m, deDe, null])!;
            msg.Description.Should().Be($"Bezahlt {expectedDeNumber}.");

            var txt = (string)total.Invoke(null, [1234.5m, deDe, null])!;
            txt.Should().Be($"Summe {expectedDeNumber}.");

            // Escaped __uiCulture and __formatCulture parameters still drive __fmt cleanly.
            var escapedTxt = (string)namedUi.Invoke(null, ["tag", 1234.5m, deDe, null])!;
            escapedTxt.Should().Be($"UI tag Betrag {expectedDeNumber}.");

            var escapedFmtDefault = (string)namedFmt.Invoke(null, ["tag", 1234.5m, deDe, null])!;
            escapedFmtDefault.Should().Be($"Fmt tag Betrag {expectedDeNumber}.");

            var escapedFmtOverride = (string)namedFmt.Invoke(null, ["tag", 1234.5m, deDe, enUs])!;
            escapedFmtOverride.Should().Be($"Fmt tag Betrag {expectedUsNumber}.");

            // Explicit formatCulture still overrides uiCulture.
            var explicitFmt = (string)total.Invoke(null, [1234.5m, deDe, enUs])!;
            explicitFmt.Should().Be($"Summe {expectedUsNumber}.");

            // Omitting both falls back to CurrentUICulture / CurrentCulture.
            var bothNull = (string)total.Invoke(null, [1234.5m, null, null])!;
            bothNull.Should().Be($"Total {expectedUsNumber}.");
        }
        finally
        {
            CultureInfo.CurrentUICulture = origUi;
            CultureInfo.CurrentCulture = origCulture;
        }
    }

    [Theory]
    [InlineData("{count:N}")]
    [InlineData("{count:n}")]
    [InlineData("{count:N1}")]
    [InlineData("{count:N2}")]
    [InlineData("{count:N1000}")]
    [InlineData("{count:F}")]
    [InlineData("{count:F1}")]
    [InlineData("{count:C}")]
    [InlineData("{count:C2}")]
    [InlineData("{count:E}")]
    [InlineData("{count:E0}")]
    [InlineData("{count:E2}")]
    [InlineData("{count:P}")]
    [InlineData("{count:P0}")]
    [InlineData("{count:P1}")]
    [InlineData("{count:G1}")]
    [InlineData("{count:G2}")]
    [InlineData("{count:R}")]
    [InlineData("{count:Y}")]
    [InlineData("{count:0.0}")]
    [InlineData("{count:#,##0.00}")]
    [InlineData("{count:0.#}")]
    [InlineData("{count:0%}")]
    [InlineData("{count:0‰}")]
    [InlineData("{count:0,}")]
    [InlineData("{count:#,##0,}")]
    [InlineData("{count:0,,}")]
    [InlineData("{count:0,,K}")]
    [InlineData("{count:0E+0}")]
    public void should_report_HRESX006_for_fractional_or_scaling_format_on_plural_count(string placeholder)
    {
        var enJson = $$"""
            {
              "name": "BadPluralFormat",
              "text": {
                "items": {
                  "$plural": "count",
                  "one": "{{placeholder}} item",
                  "other": "{count} items"
                }
              }
            }
            """;

        var (_, _, neutralDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/BadPluralFormat.en.res.json", enJson)]
        );
        neutralDiags.Select(d => d.Id).Should().Equal("HRESX006");

        // Also caught when only a localized sibling 'other' form uses the bad format, without reporting a false HRESX009 for missing 'other'.
        const string validEn = """
            {
              "name": "BadPluralFormatSib",
              "text": {
                "items": {
                  "$plural": "count",
                  "one": "1 item",
                  "other": "{count} items"
                }
              }
            }
            """;
        var badDe = $$"""
            {
              "text": {
                "items": {
                  "one": "1 Element",
                  "other": "{{placeholder}} Elemente"
                }
              }
            }
            """;

        var (_, _, sibDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles:
            [
                ("/proj/BadPluralFormatSib.en.res.json", validEn),
                ("/proj/BadPluralFormatSib.de.res.json", badDe),
            ]
        );
        sibDiags.Select(d => d.Id).Should().Equal("HRESX006");
    }

    [Theory]
    [InlineData("{count:N0}")]
    [InlineData("{count:F0}")]
    [InlineData("{count:C0}")]
    [InlineData("{count:D}")]
    [InlineData("{count:D4}")]
    [InlineData("{count:X}")]
    [InlineData("{count:B}")]
    [InlineData("{count:G}")]
    [InlineData("{count:G0}")]
    [InlineData("{count:#,##0}")]
    [InlineData("{count:000}")]
    [InlineData("{count:0\\\\.}")]
    [InlineData("{count:0'%'}")]
    [InlineData("{count:0\\\\,}")]
    public void should_allow_integer_formats_on_plural_count_and_fractional_formats_on_other_placeholders(
        string countPlaceholder
    )
    {
        var enJson = $$"""
            {
              "name": "ValidPluralFormat",
              "text": {
                "items": {
                  "$plural": "count",
                  "one": "{{countPlaceholder}} item ({amount:N2})",
                  "other": "{{countPlaceholder}} items ({amount:N2})"
                }
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/ValidPluralFormat.en.res.json", enJson)]
        );

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void should_reject_reserved_dollar_keys_everywhere_with_HRESX001()
    {
        // 1. Root unknown $ key in neutral and sibling (while $schema remains valid)
        const string rootEn = """
            {
              "$schema": "https://example.invalid/schema.json",
              "$select": "role",
              "name": "RootDollar",
              "text": { "ok": "Ok" }
            }
            """;
        const string rootAr = """
            {
              "$schema": "https://example.invalid/schema.json",
              "$unknown": "val",
              "text": { "ok": "تمام" }
            }
            """;

        var (_, _, rootDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/RootDollar.en.res.json", rootEn), ("/proj/RootDollar.ar.res.json", rootAr)]
        );
        rootDiags.Select(d => d.Id).Should().Equal("HRESX001", "HRESX001");
        rootDiags
            .Should()
            .AllSatisfy(d => d.GetMessage(CultureInfo.InvariantCulture).Should().Contain("Reserved directive key"));

        // 2. Unknown $ key inside text, messages, errors (root, group, kind), and plural object
        const string nestedEn = """
            {
              "name": "NestedDollar",
              "errors": {
                "$bad_root": "x",
                "conflict": {
                  "$bad_kind": "x",
                  "greeting": {
                    "$select": "gender",
                    "male": "He",
                    "other": "They"
                  },
                  "items": {
                    "$plural": "count",
                    "$select": "gender",
                    "one": "1",
                    "other": "{count}"
                  },
                  "ok": "Ok."
                }
              },
              "messages": {
                "$plural": "count",
                "saved": "Saved."
              },
              "text": {
                "$select": "role",
                "hello": "Hello"
              }
            }
            """;

        const string nestedAr = """
            {
              "errors": {
                "$sib_bad": "x",
                "greeting": "تحية",
                "ok": "تمام."
              },
              "messages": {
                "saved": "تم."
              },
              "text": {
                "$sib_select": "role",
                "hello": "أهلاً"
              }
            }
            """;

        var (driver, _, nestedDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles:
            [
                ("/proj/NestedDollar.en.res.json", nestedEn),
                ("/proj/NestedDollar.ar.res.json", nestedAr),
            ]
        );

        // Expect 8 HRESX001 errors: $bad_root, $bad_kind, $select in greeting, $select in items, $sib_bad, $plural under messages, $select under text, $sib_select under text.
        // Crucially: NO HRESX016, NO HRESX017, NO HRESX004 orphan for greeting, and NO generated Select() method.
        nestedDiags.Select(d => d.Id).Should().Equal(Enumerable.Repeat("HRESX001", 8));

        var generatedText = string.Join(
            '\n',
            driver.GetRunResult().Results.Single().GeneratedSources.Select(s => s.SourceText.ToString())
        );
        generatedText.Should().NotContain("Select(");
        generatedText.Should().NotContain("Plural(");

        // 3. A $ directive inside a nested error kind reports HRESX001 without a false HRESX004 orphan warning on translated entries.
        const string nestedKindEn = """
            {
              "name": "NestedKindDollar",
              "errors": {
                "conflict": {
                  "validation": { "$x": "x", "a": "A." },
                  "b": "B."
                }
              }
            }
            """;
        const string nestedKindAr = """
            {
              "errors": {
                "a": "أ.",
                "b": "ب."
              }
            }
            """;
        var (_, _, nestedKindDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles:
            [
                ("/proj/NestedKindDollar.en.res.json", nestedKindEn),
                ("/proj/NestedKindDollar.ar.res.json", nestedKindAr),
            ]
        );
        nestedKindDiags.Select(d => d.Id).Should().Equal("HRESX001");
    }

    [Fact]
    public void should_name_effective_culture_when_bare_neutral_file_uses_unsupported_plural_category()
    {
        const string bareEnWithFew = """
            {
              "name": "BareBadCategory",
              "text": {
                "items": {
                  "$plural": "count",
                  "one": "1",
                  "few": "few",
                  "other": "{count}"
                }
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/BareBadCategory.res.json", bareEnWithFew)]
        );

        var diag = diagnostics.Should().ContainSingle().Which;
        diag.Id.Should().Be("HRESX009");
        diag.GetMessage(CultureInfo.InvariantCulture).Should().Contain("locale 'neutral' (resolved as 'en')");
    }
}
