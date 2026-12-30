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
        diagnostics
            .Single(d => string.Equals(d.Id, "HRESX003", StringComparison.Ordinal))
            .Severity.Should()
            .Be(Microsoft.CodeAnalysis.DiagnosticSeverity.Warning);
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
                  "mismatch_capture": "Max {@limit} reached.",
                  "@mismatch_capture": { "params": { "@limit": "int" } }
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
                  },
                  "@limit": { "params": { "@name": "string" } }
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

    [Fact]
    public void should_report_HRESX014_for_file_scoped_partial_class_and_partial_record_error_localizers()
    {
        const string fileLocal = """
            using Headless.Primitives;

            namespace Demo;

            [GenerateErrorLocalizer]
            file sealed partial class FileLocalErrorLocalizer;
            """;

        var (fileDriver, _, fileDiagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [],
            csharpSources: [("/proj/FileLocal.cs", fileLocal)]
        );

        fileDiagnostics.Should().ContainSingle(d => d.Id == "HRESX014");
        fileDriver.GetRunResult().Results.Single().GeneratedSources.Should().BeEmpty();

        const string recordLocalizers = """
            using Headless.Primitives;

            namespace Demo;

            [GenerateErrorLocalizer]
            public sealed partial record RecordErrorLocalizer;

            [GenerateErrorLocalizer]
            public sealed partial record class RecordClassErrorLocalizer;
            """;

        var (recordDriver, _, recordDiagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [],
            csharpSources: [("/proj/RecordLocalizers.cs", recordLocalizers)]
        );

        recordDiagnostics.Where(d => string.Equals(d.Id, "HRESX014", StringComparison.Ordinal)).Should().HaveCount(2);
        recordDriver.GetRunResult().Results.Single().GeneratedSources.Should().BeEmpty();
    }

    [Fact]
    public void should_report_HRESX011_for_colliding_member_names_across_catalogs_sharing_namespace_and_base_name()
    {
        const string firstJson = """
            {
              "name": "Order",
              "namespace": "CollisionDemo",
              "text": {
                "greeting": "Hello"
              }
            }
            """;

        const string secondJson = """
            {
              "name": "Order",
              "namespace": "CollisionDemo",
              "text": {
                "greeting": "Hi"
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/A/Order.res.json", firstJson), ("/proj/B/Order.res.json", secondJson)]
        );

        diagnostics.Should().ContainSingle(d => string.Equals(d.Id, "HRESX011", StringComparison.Ordinal));
    }

    [Fact]
    public void should_report_HRESX009_when_locale_defines_unsupported_plural_category()
    {
        const string enJson = """
            {
              "name": "UnsupportedPlural",
              "namespace": "UnsupportedPluralDemo",
              "text": {
                "items": {
                  "$plural": "count",
                  "one": "1 item",
                  "few": "few items",
                  "other": "{count} items"
                }
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/UnsupportedPlural.en.res.json", enJson)]
        );

        diagnostics.Should().ContainSingle(d => string.Equals(d.Id, "HRESX009", StringComparison.Ordinal));

        const string enTwoJson = """
            {
              "name": "EnTwo",
              "text": {
                "items": {
                  "$plural": "count",
                  "one": "1 item",
                  "two": "2 items",
                  "other": "{count} items"
                }
              }
            }
            """;

        var (_, _, enTwoDiagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/EnTwo.en.res.json", enTwoJson)]
        );
        enTwoDiagnostics.Should().ContainSingle(d => string.Equals(d.Id, "HRESX009", StringComparison.Ordinal));

        const string enValidJson = """
            {
              "name": "SouthSlavic",
              "text": {
                "items": {
                  "$plural": "count",
                  "one": "1 item",
                  "other": "{count} items"
                }
              }
            }
            """;

        const string hrManyJson = """
            {
              "text": {
                "items": {
                  "one": "{count} stavka",
                  "few": "{count} stavke",
                  "many": "{count} stavki",
                  "other": "{count} stavki"
                }
              }
            }
            """;

        var (_, _, hrDiagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles:
            [
                ("/proj/SouthSlavic.en.res.json", enValidJson),
                ("/proj/SouthSlavic.hr.res.json", hrManyJson),
            ]
        );
        hrDiagnostics.Should().ContainSingle(d => string.Equals(d.Id, "HRESX009", StringComparison.Ordinal));
    }

    [Fact]
    public void should_diagnose_invalid_sibling_plural_declaration_and_missing_non_plural_placeholders()
    {
        const string enJson = """
            {
              "name": "PluralParity",
              "namespace": "PluralParityDemo",
              "errors": {
                "conflict": {
                  "non_string_plural": {
                    "$plural": "count",
                    "one": "1 item",
                    "other": "{count} items"
                  },
                  "mismatched_at": {
                    "$plural": "count",
                    "one": "1 item",
                    "other": "{count} items"
                  },
                  "missing_placeholder": {
                    "$plural": "count",
                    "one": "1 item for {user}",
                    "other": "{count} items for {user}"
                  }
                }
              },
              "messages": {
                "msg_plural": {
                  "$plural": "count",
                  "one": "1 msg",
                  "other": "{count} msgs"
                }
              }
            }
            """;

        const string arJson = """
            {
              "errors": {
                "non_string_plural": {
                  "$plural": 123,
                  "other": "{count} عناصر"
                },
                "mismatched_at": {
                  "$plural": "@count",
                  "other": "{count} عناصر"
                },
                "missing_placeholder": {
                  "$plural": "count",
                  "one": "عنصر واحد",
                  "other": "{count} عناصر"
                }
              },
              "messages": {
                "msg_plural": {
                  "$plural": "@count",
                  "other": "{count} رسائل"
                }
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/PluralParity.en.res.json", enJson), ("/proj/PluralParity.ar.res.json", arJson)]
        );

        diagnostics.Should().Contain(d => string.Equals(d.Id, "HRESX009", StringComparison.Ordinal));
        diagnostics.Should().Contain(d => string.Equals(d.Id, "HRESX008", StringComparison.Ordinal));
        diagnostics.Where(d => string.Equals(d.Id, "HRESX005", StringComparison.Ordinal)).Should().HaveCount(2);
    }

    [Fact]
    public void should_report_HRESX001_for_duplicate_culture_files_in_same_catalog_group()
    {
        const string enJson = """{ "name": "DupCulture", "namespace": "DupCultureDemo", "text": { "hi": "Hi" } }""";
        const string arLower = """{ "text": { "hi": "مرحبا" } }""";
        const string arUpper = """{ "text": { "hi": "أهلاً" } }""";

        var (_, outputCompilation, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles:
            [
                ("/proj/DupCulture.en.res.json", enJson),
                ("/proj/DupCulture.ar.res.json", arLower),
                ("/proj/DupCulture.AR.res.json", arUpper),
            ]
        );

        diagnostics.Should().ContainSingle(d => string.Equals(d.Id, "HRESX001", StringComparison.Ordinal));
        outputCompilation
            .GetDiagnostics(AbortToken)
            .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            .Should()
            .BeEmpty();

        var (_, _, neutralDupDiagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/DupCulture.en.res.json", enJson), ("/proj/DupCulture.EN.res.json", enJson)]
        );

        neutralDupDiagnostics.Should().ContainSingle(d => string.Equals(d.Id, "HRESX001", StringComparison.Ordinal));
    }

    [Fact]
    public void should_validate_visibility_values_and_sibling_json_and_msbuild_metadata_consistency()
    {
        // 1. Invalid visibility reports HRESX001 and does not emit a public class
        var (badVisDriver, _, badVisDiagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/BadVis.res.json", """{ "visibility": "internl", "text": { "hi": "Hi" } }""")]
        );
        badVisDiagnostics.Should().ContainSingle(d => string.Equals(d.Id, "HRESX001", StringComparison.Ordinal));
        badVisDriver.GetRunResult().Results.Single().GeneratedSources.Should().BeEmpty();

        // 2. Sibling JSON conflicting prefix (HRESX012) and non-string name (HRESX001)
        const string enJson = """{ "name": "Meta", "prefix": "order", "text": { "hi": "Hi" } }""";
        const string arBadJson = """{ "name": 123, "prefix": "other", "text": { "hi": "مرحبا" } }""";
        var (_, _, siblingJsonDiagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Meta.en.res.json", enJson), ("/proj/Meta.ar.res.json", arBadJson)]
        );
        siblingJsonDiagnostics.Should().Contain(d => string.Equals(d.Id, "HRESX001", StringComparison.Ordinal));
        siblingJsonDiagnostics.Should().Contain(d => string.Equals(d.Id, "HRESX012", StringComparison.Ordinal));

        // 3. Matching neutral JSON + sibling MSBuild metadata produces no false HRESX012
        const string arCleanJson = """{ "text": { "hi": "مرحبا" } }""";
        var (_, _, matchingDiagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Meta.en.res.json", enJson), ("/proj/Meta.ar.res.json", arCleanJson)],
            perFileMetadata: new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal)
            {
                ["/proj/Meta.ar.res.json"] = new(StringComparer.Ordinal)
                {
                    ["build_metadata.AdditionalFiles.Prefix"] = "order",
                },
            }
        );
        matchingDiagnostics.Should().BeEmpty();
    }

    [Fact]
    public void should_report_HRESX006_and_HRESX009_for_underscore_only_placeholders_and_plural_names()
    {
        const string json = """
            {
              "text": {
                "single_underscore": "Value {_}",
                "double_underscore": "Value {__}",
                "bad_plural": {
                  "$plural": "_",
                  "other": "Items"
                },
                "bad_plural_two": {
                  "$plural": "__",
                  "other": "Items"
                }
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Underscores.res.json", json)]
        );

        diagnostics.Where(d => string.Equals(d.Id, "HRESX006", StringComparison.Ordinal)).Should().HaveCount(2);
        diagnostics.Where(d => string.Equals(d.Id, "HRESX009", StringComparison.Ordinal)).Should().HaveCount(2);
    }

    [Fact]
    public void should_report_HRESX006_when_distinct_placeholders_normalize_to_same_parameter_name()
    {
        const string json = """
            {
              "text": {
                "case_collision": "{Name} ({name})",
                "snake_camel_collision": "{user_name} / {userName}",
                "leading_underscore_collision": "{_id} -> {id}"
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/PlaceholderCollision.res.json", json)]
        );

        diagnostics.Where(d => string.Equals(d.Id, "HRESX006", StringComparison.Ordinal)).Should().HaveCount(3);

        const string enJson = """{ "text": { "order": "Order {OrderId}" } }""";
        const string arJson = """{ "text": { "order": "الطلب {order_id}" } }""";
        var (_, _, crossLocaleDiagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles:
            [
                ("/proj/CrossPlaceholder.en.res.json", enJson),
                ("/proj/CrossPlaceholder.ar.res.json", arJson),
            ]
        );

        crossLocaleDiagnostics.Should().ContainSingle(d => string.Equals(d.Id, "HRESX005", StringComparison.Ordinal));
    }
}
