// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Tests.Helpers;

namespace Tests;

public sealed class ResourceCatalogDiagnosticTests : TestBase
{
    [Fact]
    public void should_report_HRESX001_for_invalid_json_syntax()
    {
        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Broken.res.json", "{ \"errors\": { \"a\": } }")]
        );

        diagnostics.Should().ContainSingle(d => d.Id == "HRESX001");
    }

    [Fact]
    public void should_report_HRESX002_when_neutral_locale_file_is_missing()
    {
        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Orders.ar.res.json", """{ "text": { "hello": "مرحبا" } }""")]
        );

        diagnostics.Should().ContainSingle(d => d.Id == "HRESX002");
    }

    [Fact]
    public void should_report_HRESX003_for_missing_key_in_base_locale_and_HRESX004_for_orphan_key()
    {
        const string enJson = """
            {
              "name": "Order",
              "text": {
                "first": "First",
                "second": "Second"
              }
            }
            """;

        const string arJson = """
            {
              "text": {
                "first": "أول",
                "extra_key": "زيادة"
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Order.en.res.json", enJson), ("/proj/Order.ar.res.json", arJson)]
        );

        diagnostics.Select(d => d.Id).Should().BeEquivalentTo(["HRESX003", "HRESX004"]);
    }

    [Fact]
    public void should_report_HRESX005_for_placeholder_name_or_capture_mismatch()
    {
        const string enJson = """
            {
              "name": "Order",
              "errors": {
                "conflict": {
                  "mismatch_name": "Need {expected}.",
                  "mismatch_capture": "Max {@limit} reached."
                }
              }
            }
            """;

        const string arJson = """
            {
              "errors": {
                "mismatch_name": "مطلوب {wrong}.",
                "mismatch_capture": "الحد {limit}."
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Order.en.res.json", enJson), ("/proj/Order.ar.res.json", arJson)]
        );

        diagnostics.Where(d => string.Equals(d.Id, "HRESX005", StringComparison.Ordinal)).Should().HaveCount(2);
    }

    [Theory]
    [InlineData("{count} x {wrong}", "Unexpected placeholder '{wrong}' in plural form 'other'.")]
    [InlineData("{count} x {name}", "Placeholder 'name' capture ('@') does not match the neutral catalog.")]
    public void should_report_HRESX005_once_when_a_sibling_plural_form_uses_another_placeholder(
        string other,
        string expected
    )
    {
        const string enJson = """
            {
              "name": "Order",
              "errors": {
                "conflict": {
                  "limit": {
                    "$plural": "count",
                    "one": "One {@name}",
                    "other": "{count} x {@name}"
                  }
                }
              }
            }
            """;

        var arJson = $$"""
            { "errors": { "limit": { "other": "{{other}}" } } }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Order.en.res.json", enJson), ("/proj/Order.ar.res.json", arJson)]
        );

        diagnostics
            .Should()
            .ContainSingle(d => d.Id == "HRESX005")
            .Which.GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain(expected);
    }

    [Theory]
    [InlineData("Hello {0}", "positional")]
    [InlineData("Hello {unclosed", "unclosed")]
    [InlineData("Hello stray}", "unmatched")]
    [InlineData("Hello {name:}", "empty format")]
    [InlineData("Hello {name,abc}", "invalid alignment")]
    public void should_report_HRESX006_for_invalid_placeholder_syntax(string template, string because)
    {
        var json = $$"""{ "text": { "bad": "{{template}}" } }""";

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Bad.res.json", json)]
        );

        diagnostics.Should().Contain(d => d.Id == "HRESX006", because);
    }

    [Fact]
    public void should_report_HRESX007_for_empty_or_whitespace_translation()
    {
        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Blank.res.json", """{ "text": { "empty": "   " } }""")]
        );

        diagnostics.Should().ContainSingle(d => d.Id == "HRESX007");
    }

    [Fact]
    public void should_report_HRESX008_when_param_capture_is_used_in_messages_or_text()
    {
        const string json = """
            {
              "messages": {
                "done": "Done {@id}."
              },
              "text": {
                "sms": "Hi {@name}."
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Bad.res.json", json)]
        );

        diagnostics.Where(d => string.Equals(d.Id, "HRESX008", StringComparison.Ordinal)).Should().HaveCount(2);
    }

    [Fact]
    public void should_report_HRESX009_for_invalid_plural_entry_missing_other_or_unknown_category()
    {
        const string json = """
            {
              "text": {
                "missing_other": {
                  "$plural": "count",
                  "one": "1 item"
                },
                "bad_category": {
                  "$plural": "count",
                  "bogus": "x",
                  "other": "{count} items"
                }
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Plural.res.json", json)]
        );

        diagnostics.Where(d => string.Equals(d.Id, "HRESX009", StringComparison.Ordinal)).Should().HaveCount(2);
    }

    [Fact]
    public void should_report_HRESX010_for_duplicate_wire_code_across_catalogs()
    {
        const string aJson =
            """{ "name": "Alpha", "prefix": "shared", "errors": { "conflict": { "dup": "First" } } }""";
        const string bJson =
            """{ "name": "Beta", "prefix": "shared", "errors": { "conflict": { "dup": "Second" } } }""";

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Alpha.res.json", aJson), ("/proj/Beta.res.json", bJson)]
        );

        diagnostics.Should().ContainSingle(d => d.Id == "HRESX010");
    }

    [Fact]
    public void should_report_HRESX011_for_colliding_or_reserved_member_names()
    {
        const string json = """
            {
              "name": "Order",
              "errors": {
                "conflict": {
                  "codes": "Reserved",
                  "foo_bar": "First",
                  "foo-bar": "Second"
                }
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Order.res.json", json)]
        );

        diagnostics.Where(d => string.Equals(d.Id, "HRESX011", StringComparison.Ordinal)).Should().HaveCount(2);
    }

    [Fact]
    public void should_report_HRESX012_for_inconsistent_sibling_metadata()
    {
        const string enJson = """{ "text": { "hi": "Hi" } }""";
        const string arJson = """{ "text": { "hi": "أهلاً" } }""";

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Hi.en.res.json", enJson), ("/proj/Hi.ar.res.json", arJson)],
            perFileMetadata: new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal)
            {
                ["/proj/Hi.en.res.json"] = new(StringComparer.Ordinal)
                {
                    ["build_metadata.AdditionalFiles.Namespace"] = "A",
                },
                ["/proj/Hi.ar.res.json"] = new(StringComparer.Ordinal)
                {
                    ["build_metadata.AdditionalFiles.Namespace"] = "B",
                },
            }
        );

        diagnostics.Should().ContainSingle(d => d.Id == "HRESX012");
    }

    [Fact]
    public void should_report_HRESX013_when_errors_used_without_primitives_reference()
    {
        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Order.res.json", """{ "errors": { "conflict": { "bad": "Bad." } } }""")],
            references: ResourceGeneratorTestHarness.MinimalReferencesWithoutPrimitives()
        );

        diagnostics.Should().ContainSingle(d => d.Id == "HRESX013");
    }

    [Fact]
    public void should_report_HRESX014_and_HRESX015_for_invalid_error_localizer_targets()
    {
        const string nonPartial = """
            using Headless.Primitives;

            namespace Demo;

            [GenerateErrorLocalizer]
            public sealed class NotPartialLocalizer;
            """;

        var (_, _, diagnostics14) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [],
            csharpSources: [("/proj/NotPartial.cs", nonPartial)]
        );

        diagnostics14.Should().ContainSingle(d => d.Id == "HRESX014");

        const string partialValid = """
            using Headless.Primitives;

            namespace Demo;

            [GenerateErrorLocalizer]
            public sealed partial class MissingApiLocalizer;
            """;

        var (_, _, diagnostics15) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [],
            csharpSources: [("/proj/MissingApi.cs", partialValid)],
            references: ResourceGeneratorTestHarness.ReferencesWithoutApiAbstractions()
        );

        diagnostics15.Should().ContainSingle(d => d.Id == "HRESX015");
    }
}
