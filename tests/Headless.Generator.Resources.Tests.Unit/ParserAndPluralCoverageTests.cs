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
                .Localize(new ErrorDescriptor("stock:nested:remaining", "fb", ("count", 1)))
                .Should()
                .Be("فاضل واحد بس.");
            localizer
                .Localize(new ErrorDescriptor("stock:nested:remaining", "fb", ("count", 4L)))
                .Should()
                .Be("فاضل 4 بس.");
            localizer
                .Localize(new ErrorDescriptor("stock:nested:remaining", "fb", ("count", (short)2)))
                .Should()
                .Be("فاضل 2 بس.");
            localizer
                .Localize(new ErrorDescriptor("stock:nested:remaining", "fb", ("count", (byte)3)))
                .Should()
                .Be("فاضل 3 بس.");
            localizer.Localize(new ErrorDescriptor("stock:nested:remaining", "fb", ("count", "bad"))).Should().BeNull();
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUi;
            CultureInfo.CurrentCulture = originalCulture;
        }
    }
}
