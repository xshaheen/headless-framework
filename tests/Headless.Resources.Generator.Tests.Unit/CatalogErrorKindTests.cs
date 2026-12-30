// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generators;
using Headless.Resources.Generator;
using Headless.Resources.Generator.Parsing;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Tests.Helpers;

namespace Tests;

/// <summary>A neutral catalog states each error's kind, and the kind changes neither the code nor the member.</summary>
public sealed class CatalogErrorKindTests : TestBase
{
    private const string _EnPath = "/proj/Order.en.res.json";
    private const string _ArPath = "/proj/Order.ar.res.json";

    [Theory]
    [InlineData("invalid_request", "InvalidRequest")]
    [InlineData("validation", "Validation")]
    [InlineData("unauthenticated", "Unauthenticated")]
    [InlineData("forbidden", "Forbidden")]
    [InlineData("not_found", "NotFound")]
    [InlineData("conflict", "Conflict")]
    [InlineData("precondition_failed", "PreconditionFailed")]
    [InlineData("rate_limited", "RateLimited")]
    [InlineData("unavailable", "Unavailable")]
    public void should_keep_the_stated_kind_on_the_entry_and_out_of_the_code(string kind, string expected)
    {
        var json = $$"""
            {
              "name": "Order",
              "errors": {
                "{{kind}}": { "first": "First" },
                "payment": { "{{kind}}": { "second": "Second" } }
              }
            }
            """;

        var result = _Build((_EnPath, json));

        result.Diagnostics.Should().BeEmpty();
        result.WireCodes.Select(code => code.Code).Should().BeEquivalentTo("order:first", "order:payment:second");
        var root = result.Catalogs.Single().Errors!.Root;
        root.Entries.Single().ErrorKind.ToString().Should().Be(expected);
        root.Children.Single().Name.Should().Be("Payment");
        root.Children.Single().Entries.Single().ErrorKind.ToString().Should().Be(expected);
    }

    [Fact]
    public void should_keep_the_kind_of_a_plural_entry()
    {
        const string en = """
            {
              "name": "Order",
              "errors": {
                "validation": { "limit": { "$plural": "@count", "one": "One item.", "other": "{@count} items." } }
              }
            }
            """;
        const string ar = """
            {
              "errors": {
                "limit": {
                  "one": "عنصر واحد.",
                  "two": "عنصران.",
                  "few": "{@count} عناصر.",
                  "many": "{@count} عنصراً.",
                  "other": "{@count} عنصر."
                }
              }
            }
            """;

        var result = _Build((_EnPath, en), (_ArPath, ar));

        result.Diagnostics.Should().BeEmpty();
        var entry = result.Catalogs.Single().Errors!.Root.Entries.Single();
        entry.WireCode.Should().Be("order:limit");
        entry.IsPlural.Should().BeTrue();
        entry.ErrorKind.Should().Be(CatalogErrorKind.Validation);
    }

    [Fact]
    public void should_state_no_kind_for_messages_and_text()
    {
        const string json = """
            {
              "name": "Order",
              "messages": { "conflict": { "saved": "Saved." } },
              "text": { "conflict": { "title": "Title" } }
            }
            """;

        var result = _Build((_EnPath, json));

        // A kind name is an ordinary group outside errors.
        result.Diagnostics.Should().BeEmpty();
        result.WireCodes.Select(code => code.Code).Should().Equal("order:conflict:saved");
        result.Catalogs.Single().Messages!.Root.Children.Single().Entries.Single().ErrorKind.Should().BeNull();
        result.Catalogs.Single().Text!.Root.Children.Single().Entries.Single().ErrorKind.Should().BeNull();
    }

    [Fact]
    public void should_accept_an_entry_named_like_a_kind()
    {
        const string en = """
            {
              "name": "Order",
              "errors": {
                "invalid_request": { "invalid_request": "Invalid." },
                "conflict": { "conflict": { "$plural": "count", "one": "One.", "other": "{count}." } }
              }
            }
            """;
        const string ar = """
            {
              "errors": {
                "invalid_request": "غير صالح.",
                "conflict": {
                  "one": "واحد.",
                  "two": "اثنان.",
                  "few": "{count} عناصر.",
                  "many": "{count} عنصراً.",
                  "other": "{count}."
                }
              }
            }
            """;

        var result = _Build((_EnPath, en), (_ArPath, ar));

        result.Diagnostics.Should().BeEmpty();
        result.WireCodes.Select(code => code.Code).Should().BeEquivalentTo("order:invalid_request", "order:conflict");
    }

    [Theory]
    [InlineData("""{ "inactive": "Inactive." }""", "errors.inactive")]
    [InlineData("""{ "payment": { "inactive": "Inactive." } }""", "errors.payment.inactive")]
    [InlineData("""{ "confict": { "inactive": "Inactive." } }""", "errors.confict.inactive")]
    [InlineData("""{ "conflict": "Inactive." }""", "errors.conflict")]
    [InlineData("""{ "items": { "$plural": "count", "other": "{count}" } }""", "errors.items")]
    public void should_report_HRESX016_when_an_entry_is_not_under_a_known_kind(string errors, string path)
    {
        var json = $$"""{ "name": "Order", "errors": {{errors}} }""";

        var diagnostic = _RunSingle((_EnPath, json), (_ArPath, """{ "errors": {} }"""));

        diagnostic.Id.Should().Be("HRESX016");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain($"'{path}'")
            .And.Contain(
                "invalid_request, validation, unauthenticated, forbidden, not_found, conflict, precondition_failed, rate_limited, unavailable"
            );
        diagnostic.Location.GetLineSpan().Path.Should().Be(_EnPath);
    }

    [Theory]
    [InlineData("""{ "inactive": "Inactive." }""", "HRESX016")]
    [InlineData("""{ "confict": { "inactive": "Inactive." } }""", "HRESX016")]
    [InlineData("""{ "conflict": { "validation": { "inactive": "Inactive." } } }""", "HRESX017")]
    public void should_not_report_the_correct_translation_of_a_misplaced_entry(string errors, string expected)
    {
        var diagnostic = _RunSingle(
            (_EnPath, $$"""{ "name": "Order", "errors": {{errors}} }"""),
            (_ArPath, """{ "errors": { "inactive": "غير نشط." } }""")
        );

        diagnostic.Id.Should().Be(expected);
    }

    [Fact]
    public void should_name_the_full_path_when_a_kind_holds_an_invalid_value()
    {
        var diagnostic = _RunSingle((_EnPath, """{ "name": "Order", "errors": { "conflict": { "limit": 5 } } }"""));

        diagnostic.Id.Should().Be("HRESX001");
        diagnostic
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("'errors.conflict.limit' must be a string or plural object.");
    }

    [Theory]
    [InlineData("""{ "conflict": 5 }""", "errors.conflict")]
    [InlineData("""{ "payment": null }""", "errors.payment")]
    [InlineData("""{ "payment": { "conflict": [] } }""", "errors.payment.conflict")]
    public void should_ask_for_a_kind_or_a_group_when_an_invalid_value_is_outside_a_kind(string errors, string path)
    {
        var diagnostic = _RunSingle((_EnPath, $$"""{ "name": "Order", "errors": {{errors}} }"""));

        diagnostic.Id.Should().Be("HRESX001");
        diagnostic
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain($"'{path}' must be a JSON object: an error kind or a group.");
    }

    [Theory]
    [InlineData("""{ "conflict": { "payment": { "declined": "Declined." } } }""", "errors.conflict.payment")]
    [InlineData("""{ "conflict": { "validation": { "declined": "Declined." } } }""", "errors.conflict.validation")]
    [InlineData("""{ "conflict": { "items": { "other": "Items." } } }""", "errors.conflict.items")]
    public void should_report_HRESX017_when_a_kind_holds_a_group(string errors, string path)
    {
        var diagnostic = _RunSingle((_EnPath, $$"""{ "name": "Order", "errors": {{errors}} }"""));

        diagnostic.Id.Should().Be("HRESX017");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("'conflict'")
            .And.Contain($"'{path}'")
            .And.Contain("errors.<group>.<kind>.<name>");
    }

    [Fact]
    public void should_report_only_HRESX018_when_a_translation_repeats_the_kind()
    {
        const string en = """
            { "name": "Order", "errors": { "payment": { "conflict": { "declined": "Declined.", "late": "Late." } } } }
            """;
        const string ar = """
            { "errors": { "payment": { "conflict": { "declined": "مرفوض.", "late": "متأخر." } } } }
            """;

        var diagnostic = _RunSingle((_EnPath, en), (_ArPath, ar));

        diagnostic.Id.Should().Be("HRESX018");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("'ar'")
            .And.Contain("'errors.payment.conflict'")
            .And.EndWith("directly under 'errors.payment'.");
        diagnostic.Location.GetLineSpan().Path.Should().Be(_ArPath);
    }

    [Theory]
    [InlineData("\"Conflict.\"", "\"تعارض.\"")]
    [InlineData(
        """{ "$plural": "count", "one": "1.", "other": "{count}." }""",
        """{ "one": "1.", "two": "2.", "few": "{count}.", "many": "{count}.", "other": "{count}." }"""
    )]
    public void should_report_HRESX018_when_the_entry_is_named_like_its_kind(string en, string ar)
    {
        var diagnostic = _RunSingle(
            (_EnPath, $$"""{ "name": "Order", "errors": { "conflict": { "conflict": {{en}} } } }"""),
            (_ArPath, $$"""{ "errors": { "conflict": { "conflict": {{ar}} } } }""")
        );

        diagnostic.Id.Should().Be("HRESX018");
    }

    [Fact]
    public void should_report_only_HRESX018_when_the_repeated_kind_also_holds_an_entry_named_like_a_plural_category()
    {
        const string en = """
            {
              "name": "Order",
              "errors": {
                "conflict": {
                  "conflict": { "$plural": "count", "one": "1.", "other": "{count}." },
                  "other": "Other."
                }
              }
            }
            """;
        const string ar = """
            {
              "errors": {
                "conflict": {
                  "conflict": { "one": "1.", "two": "2.", "few": "{count}.", "many": "{count}.", "other": "{count}." },
                  "other": "أخرى."
                }
              }
            }
            """;

        var diagnostic = _RunSingle((_EnPath, en), (_ArPath, ar));

        diagnostic.Id.Should().Be("HRESX018");
    }

    [Fact]
    public void should_report_HRESX018_when_the_repeated_kind_leaves_out_the_plural_entry_named_like_it()
    {
        const string en = """
            {
              "name": "Order",
              "errors": {
                "conflict": {
                  "conflict": { "$plural": "count", "one": "1.", "other": "{count}." },
                  "late": "Late."
                }
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [(_EnPath, en), (_ArPath, """{ "errors": { "conflict": { "late": "متأخر." } } }""")]
        );

        diagnostics.Select(d => d.Id).Should().BeEquivalentTo("HRESX018", "HRESX003");
    }

    [Theory]
    [InlineData("""{ "othr": "{count}." }""")]
    [InlineData("{}")]
    public void should_report_the_plural_mistake_when_a_translated_plural_entry_is_named_like_its_kind(string ar)
    {
        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles:
            [
                (
                    _EnPath,
                    """
                    {
                      "name": "Order",
                      "errors": { "conflict": { "conflict": { "$plural": "count", "one": "1.", "other": "{count}." } } }
                    }
                    """
                ),
                (_ArPath, $$"""{ "errors": { "conflict": {{ar}} } }"""),
            ]
        );

        // A misspelled category is reported twice: as unknown, and as the missing "other".
        diagnostics.Select(d => d.Id).Distinct(StringComparer.Ordinal).Should().Equal("HRESX009");
    }

    [Fact]
    public void should_still_report_a_missing_key_beside_HRESX018()
    {
        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles:
            [
                (
                    _EnPath,
                    """{ "name": "Order", "errors": { "conflict": { "first": "First.", "second": "Second." } } }"""
                ),
                (_ArPath, """{ "errors": { "conflict": { "first": "أول." } } }"""),
            ]
        );

        diagnostics.Select(d => d.Id).Should().BeEquivalentTo("HRESX018", "HRESX003");
        diagnostics
            .Single(d => string.Equals(d.Id, "HRESX003", StringComparison.Ordinal))
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("errors.second");
    }

    [Fact]
    public void should_fail_when_two_kinds_declare_the_same_code()
    {
        const string json = """
            {
              "name": "Order",
              "errors": { "conflict": { "inactive": "Inactive." }, "forbidden": { "inactive": "Inactive." } }
            }
            """;

        var diagnostic = _RunSingle((_EnPath, json));

        diagnostic.Id.Should().Be("HRESX011");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("'errors.conflict.inactive'");
    }

    private static Diagnostic _RunSingle(params (string Path, string Content)[] files)
    {
        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(additionalFiles: files);

        return diagnostics.Should().ContainSingle().Which;
    }

    private static CatalogBuildResult _Build(params (string Path, string Content)[] files)
    {
        return CatalogModelBuilder.Build(
            files
                .Select(file => new CatalogFileInput(
                    file.Path,
                    file.Content,
                    IsExplicitResource: true,
                    SkipFile: false,
                    Namespace: "Demo",
                    ClassName: null,
                    Prefix: null,
                    Visibility: null,
                    CodeSeparator: null,
                    NeutralCulture: null,
                    Link: null
                ))
                .ToEquatableArray(),
            new ResourceCatalogGlobalOptions(
                RootNamespace: "Demo",
                ProjectDir: "/proj",
                NeutralCulture: "en",
                CodeSeparator: ":",
                Visibility: "public"
            ),
            new CompilationEnvironment("Demo", HasHeadlessPrimitives: true, HasIErrorDescriptionLocalizer: true)
        );
    }
}
