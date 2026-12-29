// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Api;
using Headless.Primitives;
using Headless.Testing.Tests;
using Tests.Helpers;

namespace Tests;

public sealed class ParserAndPluralCoverageTests : TestBase
{
    [Theory]
    [InlineData("", "empty file")]
    [InlineData("   ", "whitespace only")]
    [InlineData("[]", "array root")]
    [InlineData("true", "boolean root")]
    [InlineData("false", "false root")]
    [InlineData("null", "null root")]
    [InlineData("123", "number root")]
    [InlineData("{ } trailing", "trailing token")]
    [InlineData("{ \"a\": 1, \"a\": 2 }", "duplicate json key")]
    [InlineData("{ 123: \"x\" }", "non-string key")]
    [InlineData("{ \"a\" \"x\" }", "missing colon")]
    [InlineData("{ \"a\": \"x\"", "unterminated object")]
    [InlineData("{ \"a\": \"x\" \"b\": \"y\" }", "missing comma")]
    [InlineData("{ \"text\": { \"a\": \"unterminated } }", "unterminated string")]
    [InlineData("{ \"text\": { \"a\": \"bad\\xescape\" } }", "invalid escape")]
    [InlineData("{ \"text\": { \"a\": \"\\u12\" } }", "short unicode escape")]
    [InlineData("{ \"text\": { \"a\": \"\\uZZZZ\" } }", "invalid hex unicode escape")]
    [InlineData("{ \"text\": { \"a\": [1, -2.5e+3, true, false, null, []] } }", "array value in section")]
    [InlineData("{ \"text\": { \"a\": -12.34e-2 } }", "number value in section")]
    [InlineData("{ \"text\": { \"a\": [1 }", "unterminated array")]
    [InlineData("{ \"text\": { \"a\": [1 2] } }", "invalid array separator")]
    [InlineData("{ \"text\": { \"a\": tru } }", "truncated literal")]
    [InlineData("{ \"text\": { \"a\": - } }", "invalid negative number")]
    [InlineData("{ \"text\": { \"a\": 1. } }", "invalid fractional number")]
    [InlineData("{ \"text\": { \"a\": 1e+ } }", "invalid exponent")]
    [InlineData("{ \"text\": 42 }", "non-object section")]
    [InlineData("{ \"name\": 123, \"text\": { \"a\": \"ok\" } }", "non-string metadata")]
    [InlineData("{ \"unknown_root\": {} }", "unknown root property")]
    public void should_report_HRESX001_for_malformed_json_inputs(string json, string because)
    {
        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Bad.res.json", json)]
        );

        diagnostics.Should().Contain(d => string.Equals(d.Id, "HRESX001", StringComparison.Ordinal), because);
    }

    [Fact]
    public void should_parse_all_json_string_escapes_and_utf8_bom_and_escaped_braces()
    {
        const string json =
            "\uFEFF"
            + """
                {
                  "name": "Escapes",
                  "prefix": "",
                  "visibility": "internal",
                  "namespace": "EscapeDemo",
                  "messages": {
                    "formatted_msg": "Line1\nLine2\r\t\"\\\/\b\f\u0041 {{literal}} {val,5:N1} {event}"
                  },
                  "text": {
                    "plain": "Plain {{braces}} and {a} then {a}."
                  }
                }
                """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles: [("/proj/Escapes.res.json", json)]
        );

        var msgType = loaded.Assembly.GetType("EscapeDemo.EscapesMessages", throwOnError: true)!;
        msgType.IsNotPublic.Should().BeTrue();

        var formattedMsg = msgType
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Single(m =>
                string.Equals(m.Name, "FormattedMsg", StringComparison.Ordinal) && m.GetParameters().Length == 4
            )
            .MakeGenericMethod(typeof(decimal), typeof(string));

        var msg = (MessageDescriptor)
            formattedMsg.Invoke(null, [3.5m, "evt", CultureInfo.InvariantCulture, CultureInfo.InvariantCulture])!;
        msg.Code.Should().Be("formatted_msg");
        msg.Description.Should().Contain("{literal}");
        msg.Description.Should().Contain("  3.5");
        msg.Description.Should().Contain("evt");
    }

    [Theory]
    [InlineData("Empty {}", "empty placeholder")]
    [InlineData("Missing {@}", "missing param name")]
    [InlineData("Mixed {@x} and {x}", "mixed capture in same template")]
    public void should_report_HRESX006_for_additional_template_syntax_errors(string template, string because)
    {
        var json = $$"""{ "errors": { "conflict": { "bad": "{{template}}" } } }""";

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Bad.res.json", json)]
        );

        diagnostics.Should().Contain(d => string.Equals(d.Id, "HRESX006", StringComparison.Ordinal), because);
    }

    [Fact]
    public void should_evaluate_cldr_plurals_for_french_russian_polish_czech_and_japanese()
    {
        const string enJson = """
            {
              "name": "MultiPlural",
              "namespace": "MultiPluralDemo",
              "text": {
                "files": {
                  "$plural": "count",
                  "one": "1 file",
                  "other": "{count} files"
                }
              }
            }
            """;

        const string frJson = """
            {
              "text": {
                "files": {
                  "zero": "aucun fichier",
                  "one": "1 fichier",
                  "other": "{count} fichiers"
                }
              }
            }
            """;

        const string ruJson = """
            {
              "text": {
                "files": {
                  "zero": "0 файлов",
                  "one": "{count} файл",
                  "few": "{count} файла",
                  "many": "{count} файлов",
                  "other": "{count} файла"
                }
              }
            }
            """;

        const string plJson = """
            {
              "text": {
                "files": {
                  "zero": "0 plików",
                  "one": "1 plik",
                  "few": "{count} pliki",
                  "many": "{count} plików",
                  "other": "{count} pliku"
                }
              }
            }
            """;

        const string csJson = """
            {
              "text": {
                "files": {
                  "zero": "0 souborů",
                  "one": "1 soubor",
                  "few": "{count} soubory",
                  "other": "{count} souborů"
                }
              }
            }
            """;

        const string jaJson = """
            {
              "text": {
                "files": {
                  "zero": "ファイルなし",
                  "other": "{count}件のファイル"
                }
              }
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles:
            [
                ("/proj/MultiPlural.en.res.json", enJson),
                ("/proj/MultiPlural.fr.res.json", frJson),
                ("/proj/MultiPlural.ru.res.json", ruJson),
                ("/proj/MultiPlural.pl.res.json", plJson),
                ("/proj/MultiPlural.cs.res.json", csJson),
                ("/proj/MultiPlural.ja.res.json", jaJson),
            ]
        );

        var type = loaded.Assembly.GetType("MultiPluralDemo.MultiPluralText", throwOnError: true)!;
        var files = type.GetMethod("Files", [typeof(long), typeof(CultureInfo), typeof(CultureInfo)])!;

        string Call(string lang, long count) =>
            (string)files.Invoke(null, [count, CultureInfo.GetCultureInfo(lang), CultureInfo.InvariantCulture])!;

        Call("fr", 0).Should().Be("aucun fichier");
        Call("fr", 1).Should().Be("1 fichier");
        Call("fr", 3).Should().Be("3 fichiers");

        Call("ru", 1).Should().Be("1 файл");
        Call("ru", 2).Should().Be("2 файла");
        Call("ru", 5).Should().Be("5 файлов");
        Call("ru", 21).Should().Be("21 файл");

        Call("pl", 1).Should().Be("1 plik");
        Call("pl", 3).Should().Be("3 pliki");
        Call("pl", 5).Should().Be("5 plików");

        Call("cs", 1).Should().Be("1 soubor");
        Call("cs", 3).Should().Be("3 soubory");
        Call("cs", 5).Should().Be("5 souborů");

        Call("ja", 0).Should().Be("ファイルなし");
        Call("ja", 5).Should().Be("5件のファイル");
    }

    [Fact]
    public void should_localize_plural_and_filtered_catalog_errors_through_generate_error_localizer()
    {
        const string enJson = """
            {
              "name": "Stock",
              "prefix": "stock",
              "namespace": "FilteredDemo",
              "errors": {
                "nested": {
                  "conflict": {
                    "remaining": {
                      "$plural": "@count",
                      "one": "Only 1 left.",
                      "other": "Only {@count} left."
                    }
                  }
                }
              }
            }
            """;

        const string arJson = """
            {
              "errors": {
                "nested": {
                  "remaining": {
                    "one": "متبقي 1 فقط.",
                    "other": "متبقي {@count} فقط."
                  }
                }
              }
            }
            """;

        const string arEgJson = """
            {
              "errors": {
                "nested": {
                  "remaining": {
                    "one": "فاضل واحد بس.",
                    "other": "فاضل {@count} بس."
                  }
                }
              }
            }
            """;

        const string localizerCode = """
            using Headless.Primitives;

            namespace FilteredDemo;

            [GenerateErrorLocalizer(typeof(StockErrors))]
            public sealed partial class StockErrorLocalizer;
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles:
            [
                ("/proj/Stock.en.res.json", enJson),
                ("/proj/Stock.ar.res.json", arJson),
                ("/proj/Stock.ar-EG.res.json", arEgJson),
            ],
            csharpSources: [("/proj/StockErrorLocalizer.cs", localizerCode)]
        );

        var localizerType = loaded.Assembly.GetType("FilteredDemo.StockErrorLocalizer", throwOnError: true)!;
        var localizer = (IErrorDescriptionLocalizer)Activator.CreateInstance(localizerType)!;

        var originalUi = CultureInfo.CurrentUICulture;
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar-EG");
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

            localizer
                .Localize(new ConflictError("stock:nested:remaining", "fb", ("count", 1)))
                .Should()
                .Be("فاضل واحد بس.");
            localizer
                .Localize(new ConflictError("stock:nested:remaining", "fb", ("count", 4L)))
                .Should()
                .Be("فاضل 4 بس.");
            localizer
                .Localize(new ConflictError("stock:nested:remaining", "fb", ("count", (short)2)))
                .Should()
                .Be("فاضل 2 بس.");
            localizer
                .Localize(new ConflictError("stock:nested:remaining", "fb", ("count", (byte)3)))
                .Should()
                .Be("فاضل 3 بس.");
            localizer.Localize(new ConflictError("stock:nested:remaining", "fb", ("count", "bad"))).Should().BeNull();
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUi;
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void should_evaluate_cldr_plurals_for_pt_pt_fr_many_and_additional_languages()
    {
        const string enJson = """
            {
              "name": "ExtendedPlural",
              "namespace": "ExtendedPluralDemo",
              "text": {
                "items": {
                  "$plural": "count",
                  "one": "1 item",
                  "other": "{count} items"
                }
              }
            }
            """;

        const string ptJson = """
            {
              "text": {
                "items": {
                  "one": "pt-one:{count}",
                  "many": "pt-many:{count}",
                  "other": "pt-other:{count}"
                }
              }
            }
            """;

        const string ptPtJson = """
            {
              "text": {
                "items": {
                  "one": "ptpt-one:{count}",
                  "many": "ptpt-many:{count}",
                  "other": "ptpt-other:{count}"
                }
              }
            }
            """;

        const string frJson = """
            {
              "text": {
                "items": {
                  "one": "fr-one:{count}",
                  "many": "fr-many:{count}",
                  "other": "fr-other:{count}"
                }
              }
            }
            """;

        const string roJson = """
            {
              "text": {
                "items": {
                  "one": "ro-one:{count}",
                  "few": "ro-few:{count}",
                  "other": "ro-other:{count}"
                }
              }
            }
            """;

        const string ltJson = """
            {
              "text": {
                "items": {
                  "one": "lt-one:{count}",
                  "few": "lt-few:{count}",
                  "other": "lt-other:{count}"
                }
              }
            }
            """;

        const string slJson = """
            {
              "text": {
                "items": {
                  "one": "sl-one:{count}",
                  "two": "sl-two:{count}",
                  "few": "sl-few:{count}",
                  "other": "sl-other:{count}"
                }
              }
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles:
            [
                ("/proj/ExtendedPlural.en.res.json", enJson),
                ("/proj/ExtendedPlural.pt.res.json", ptJson),
                ("/proj/ExtendedPlural.pt-PT.res.json", ptPtJson),
                ("/proj/ExtendedPlural.fr.res.json", frJson),
                ("/proj/ExtendedPlural.ro.res.json", roJson),
                ("/proj/ExtendedPlural.lt.res.json", ltJson),
                ("/proj/ExtendedPlural.sl.res.json", slJson),
            ]
        );

        var type = loaded.Assembly.GetType("ExtendedPluralDemo.ExtendedPluralText", throwOnError: true)!;
        var items = type.GetMethod("Items", [typeof(long), typeof(CultureInfo), typeof(CultureInfo)])!;

        string Call(string lang, long count) =>
            (string)items.Invoke(null, [count, CultureInfo.GetCultureInfo(lang), CultureInfo.InvariantCulture])!;

        // pt-PT: 0 is other, 1 is one, 1_000_000 is many
        Call("pt-PT", 0).Should().Be("ptpt-other:0");
        Call("pt-PT", 1).Should().Be("ptpt-one:1");
        Call("pt-PT", 1_000_000).Should().Be("ptpt-many:1000000");

        // pt / pt-BR: 0 and 1 are one, 1_000_000 is many
        Call("pt-BR", 0).Should().Be("pt-one:0");
        Call("pt-BR", 1).Should().Be("pt-one:1");
        Call("pt-BR", 1_000_000).Should().Be("pt-many:1000000");

        // fr: 0 and 1 are one, 1_000_000 is many
        Call("fr", 0).Should().Be("fr-one:0");
        Call("fr", 1_000_000).Should().Be("fr-many:1000000");

        // ro: 0 and 2..19 and 101..119 are few, 1 is one, 20 is other
        Call("ro", 0).Should().Be("ro-few:0");
        Call("ro", 1).Should().Be("ro-one:1");
        Call("ro", 5).Should().Be("ro-few:5");
        Call("ro", 20).Should().Be("ro-other:20");
        Call("ro", 101).Should().Be("ro-few:101");

        // lt: 21 is one, 22 is few, 11 is other
        Call("lt", 21).Should().Be("lt-one:21");
        Call("lt", 22).Should().Be("lt-few:22");
        Call("lt", 11).Should().Be("lt-other:11");

        // sl: 101 is one, 102 is two, 103 is few, 105 is other
        Call("sl", 101).Should().Be("sl-one:101");
        Call("sl", 102).Should().Be("sl-two:102");
        Call("sl", 103).Should().Be("sl-few:103");
        Call("sl", 105).Should().Be("sl-other:105");
    }

    [Fact]
    public void should_evaluate_cldr_plurals_for_long_min_value_in_checked_and_unchecked_builds()
    {
        const string enJson = """
            {
              "name": "MinValPlural",
              "namespace": "MinValPluralDemo",
              "text": {
                "items": {
                  "$plural": "count",
                  "one": "one",
                  "other": "other"
                }
              }
            }
            """;

        const string arJson = """
            {
              "text": {
                "items": {
                  "zero": "zero",
                  "one": "one",
                  "two": "two",
                  "few": "few",
                  "many": "many",
                  "other": "other"
                }
              }
            }
            """;

        const string ruJson = """
            {
              "text": {
                "items": {
                  "one": "one",
                  "few": "few",
                  "many": "many",
                  "other": "other"
                }
              }
            }
            """;

        var (_, outputCompilation, genDiagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles:
            [
                ("/proj/MinValPlural.en.res.json", enJson),
                ("/proj/MinValPlural.ar.res.json", arJson),
                ("/proj/MinValPlural.ru.res.json", ruJson),
            ]
        );
        genDiagnostics.Should().BeEmpty();

        // Check both unchecked and checked compilations
        foreach (var checkOverflow in new[] { false, true })
        {
            var options = (
                (Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions)outputCompilation.Options
            ).WithOverflowChecks(checkOverflow);
            var compilation = outputCompilation.WithOptions(options);
            using var ms = new MemoryStream();
            var emitResult = compilation.Emit(ms, cancellationToken: AbortToken);
            emitResult.Success.Should().BeTrue();
            ms.Position = 0;

            var alc = new System.Runtime.Loader.AssemblyLoadContext($"MinVal_{checkOverflow}", isCollectible: true);
            try
            {
                var asm = alc.LoadFromStream(ms);
                var type = asm.GetType("MinValPluralDemo.MinValPluralText", throwOnError: true)!;
                var items = type.GetMethod("Items", [typeof(long), typeof(CultureInfo), typeof(CultureInfo)])!;

                // |long.MinValue| = 9223372036854775808 -> % 100 == 8 (Arabic few), % 10 == 8 (Russian many)
                items
                    .Invoke(null, [long.MinValue, CultureInfo.GetCultureInfo("ar"), CultureInfo.InvariantCulture])
                    .Should()
                    .Be("few");
                items
                    .Invoke(null, [long.MinValue, CultureInfo.GetCultureInfo("ru"), CultureInfo.InvariantCulture])
                    .Should()
                    .Be("many");
                items
                    .Invoke(null, [long.MinValue, CultureInfo.GetCultureInfo("en"), CultureInfo.InvariantCulture])
                    .Should()
                    .Be("other");
            }
            finally
            {
                alc.Unload();
            }
        }
    }

    [Fact]
    public void should_report_HRESX001_for_excessive_json_nesting_unpaired_surrogates_and_non_ascii_digits()
    {
        var deepNested =
            "{\"text\":" + string.Concat(Enumerable.Repeat("{\"a\":", 80)) + "\"x\"" + new string('}', 80) + "}";

        var (_, _, deepDiagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Deep.res.json", deepNested)]
        );
        deepDiagnostics
            .Should()
            .ContainSingle(d => string.Equals(d.Id, "HRESX001", StringComparison.Ordinal))
            .Which.GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("depth");

        var (_, _, highSurrogateDiagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/HighSurr.res.json", """{ "text": { "bad": "A\uD800B" } }""")]
        );
        highSurrogateDiagnostics
            .Should()
            .ContainSingle(d => string.Equals(d.Id, "HRESX001", StringComparison.Ordinal))
            .Which.GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("surrogate");

        var (_, _, lowSurrogateDiagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/LowSurr.res.json", """{ "text": { "bad": "A\uDC00B" } }""")]
        );
        lowSurrogateDiagnostics
            .Should()
            .ContainSingle(d => string.Equals(d.Id, "HRESX001", StringComparison.Ordinal))
            .Which.GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("surrogate");

        var (_, _, validSurrogateDiagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/ValidSurr.res.json", """{ "text": { "ok": "Smile \uD83D\uDE00" } }""")]
        );
        validSurrogateDiagnostics.Should().BeEmpty();

        var (_, _, nonAsciiDigitDiagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/ArabicDigit.res.json", "{ \"text\": { \"bad\": -\u0665 } }")]
        );
        nonAsciiDigitDiagnostics
            .Should()
            .ContainSingle(d => string.Equals(d.Id, "HRESX001", StringComparison.Ordinal))
            .Which.GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("Invalid JSON number");
    }

    [Fact]
    public void should_evaluate_cldr_plurals_for_south_slavic_and_remaining_supported_languages()
    {
        const string enJson = """
            {
              "name": "AllRulesPlural",
              "namespace": "AllRulesPluralDemo",
              "text": {
                "items": {
                  "$plural": "count",
                  "one": "en-one:{count}",
                  "other": "en-other:{count}"
                }
              }
            }
            """;

        const string hrJson = """
            {
              "text": {
                "items": {
                  "one": "hr-one:{count}",
                  "few": "hr-few:{count}",
                  "other": "hr-other:{count}"
                }
              }
            }
            """;

        const string beJson = """
            {
              "text": {
                "items": {
                  "one": "be-one:{count}",
                  "few": "be-few:{count}",
                  "many": "be-many:{count}",
                  "other": "be-other:{count}"
                }
              }
            }
            """;

        const string esJson = """
            {
              "text": {
                "items": {
                  "one": "es-one:{count}",
                  "many": "es-many:{count}",
                  "other": "es-other:{count}"
                }
              }
            }
            """;

        const string heJson = """
            {
              "text": {
                "items": {
                  "one": "he-one:{count}",
                  "two": "he-two:{count}",
                  "other": "he-other:{count}"
                }
              }
            }
            """;

        const string gaJson = """
            {
              "text": {
                "items": {
                  "one": "ga-one:{count}",
                  "two": "ga-two:{count}",
                  "few": "ga-few:{count}",
                  "many": "ga-many:{count}",
                  "other": "ga-other:{count}"
                }
              }
            }
            """;

        const string cyJson = """
            {
              "text": {
                "items": {
                  "zero": "cy-zero:{count}",
                  "one": "cy-one:{count}",
                  "two": "cy-two:{count}",
                  "few": "cy-few:{count}",
                  "many": "cy-many:{count}",
                  "other": "cy-other:{count}"
                }
              }
            }
            """;

        const string mtJson = """
            {
              "text": {
                "items": {
                  "one": "mt-one:{count}",
                  "two": "mt-two:{count}",
                  "few": "mt-few:{count}",
                  "many": "mt-many:{count}",
                  "other": "mt-other:{count}"
                }
              }
            }
            """;

        const string lvJson = """
            {
              "text": {
                "items": {
                  "zero": "lv-zero:{count}",
                  "one": "lv-one:{count}",
                  "other": "lv-other:{count}"
                }
              }
            }
            """;

        const string isJson = """
            {
              "text": {
                "items": {
                  "one": "is-one:{count}",
                  "other": "is-other:{count}"
                }
              }
            }
            """;

        const string hiJson = """
            {
              "text": {
                "items": {
                  "one": "hi-one:{count}",
                  "other": "hi-other:{count}"
                }
              }
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles:
            [
                ("/proj/AllRulesPlural.en.res.json", enJson),
                ("/proj/AllRulesPlural.hr.res.json", hrJson),
                ("/proj/AllRulesPlural.be.res.json", beJson),
                ("/proj/AllRulesPlural.es.res.json", esJson),
                ("/proj/AllRulesPlural.he.res.json", heJson),
                ("/proj/AllRulesPlural.ga.res.json", gaJson),
                ("/proj/AllRulesPlural.cy.res.json", cyJson),
                ("/proj/AllRulesPlural.mt.res.json", mtJson),
                ("/proj/AllRulesPlural.lv.res.json", lvJson),
                ("/proj/AllRulesPlural.is.res.json", isJson),
                ("/proj/AllRulesPlural.hi.res.json", hiJson),
            ]
        );

        var type = loaded.Assembly.GetType("AllRulesPluralDemo.AllRulesPluralText", throwOnError: true)!;
        var items = type.GetMethod("Items", [typeof(long), typeof(CultureInfo), typeof(CultureInfo)])!;

        string Call(string lang, long count) =>
            (string)items.Invoke(null, [count, CultureInfo.GetCultureInfo(lang), CultureInfo.InvariantCulture])!;

        // South Slavic (hr): 0, 5, 20, 25 -> other; 1, 21 -> one; 2, 22 -> few
        Call("hr", 0).Should().Be("hr-other:0");
        Call("hr", 1).Should().Be("hr-one:1");
        Call("hr", 2).Should().Be("hr-few:2");
        Call("hr", 5).Should().Be("hr-other:5");
        Call("hr", 21).Should().Be("hr-one:21");
        Call("hr", 25).Should().Be("hr-other:25");

        // East Slavic (be): 5 -> many
        Call("be", 5).Should().Be("be-many:5");

        // Spanish (es): 0 -> other, 1 -> one, 1_000_000 -> many
        Call("es", 0).Should().Be("es-other:0");
        Call("es", 1).Should().Be("es-one:1");
        Call("es", 1_000_000).Should().Be("es-many:1000000");

        // Hebrew (he): 1 -> one, 2 -> two, 3 -> other
        Call("he", 1).Should().Be("he-one:1");
        Call("he", 2).Should().Be("he-two:2");
        Call("he", 3).Should().Be("he-other:3");

        // Irish (ga): 3..6 -> few, 7..10 -> many, 11 -> other
        Call("ga", 3).Should().Be("ga-few:3");
        Call("ga", 7).Should().Be("ga-many:7");
        Call("ga", 11).Should().Be("ga-other:11");

        // Welsh (cy): 0 -> zero, 3 -> few, 6 -> many, 4 -> other
        Call("cy", 0).Should().Be("cy-zero:0");
        Call("cy", 3).Should().Be("cy-few:3");
        Call("cy", 6).Should().Be("cy-many:6");
        Call("cy", 4).Should().Be("cy-other:4");

        // Maltese (mt): 0 and 3..10 -> few, 11..19 -> many, 20 -> other
        Call("mt", 0).Should().Be("mt-few:0");
        Call("mt", 3).Should().Be("mt-few:3");
        Call("mt", 11).Should().Be("mt-many:11");
        Call("mt", 20).Should().Be("mt-other:20");

        // Latvian (lv): 0/10/11 -> zero, 1/21 -> one, 2 -> other
        Call("lv", 0).Should().Be("lv-zero:0");
        Call("lv", 11).Should().Be("lv-zero:11");
        Call("lv", 21).Should().Be("lv-one:21");
        Call("lv", 2).Should().Be("lv-other:2");

        // Icelandic (is): 21 -> one, 11 -> other
        Call("is", 21).Should().Be("is-one:21");
        Call("is", 11).Should().Be("is-other:11");

        // Hindi (hi): 0 and 1 -> one, 2 -> other
        Call("hi", 0).Should().Be("hi-one:0");
        Call("hi", 1).Should().Be("hi-one:1");
        Call("hi", 2).Should().Be("hi-other:2");
    }

    [Theory]
    [InlineData("en", true)]
    [InlineData("ar", true)]
    [InlineData("ar-EG", true)]
    [InlineData("fil", true)]
    [InlineData("fil-PH", true)]
    [InlineData("ckb", true)]
    [InlineData("zh-Hans-CN", true)]
    [InlineData("es-419", true)]
    [InlineData("iw", true)]
    [InlineData("UI", false)]
    [InlineData("Db", false)]
    [InlineData("App", false)]
    [InlineData("Api", false)]
    public void should_recognize_static_bcp47_culture_tags_independently_of_host_globalization(
        string candidate,
        bool expected
    )
    {
        Headless.Resources.Generator.Parsing.CatalogModelBuilder.IsCultureTag(candidate, "en").Should().Be(expected);
    }
}
