// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Reflection;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Tests.Helpers;

namespace Tests;

public sealed class BidiAndDescriptionTests : TestBase
{
    private const string _EnPath = "/proj/Catalog.en.res.json";
    private const string _ArPath = "/proj/Catalog.ar.res.json";

    [Fact]
    public void should_isolate_rtl_placeholders_in_errors_and_messages_by_default_and_not_in_text()
    {
        const string enJson = """
            {
              "name": "BidiDefault",
              "prefix": "bidi",
              "namespace": "BidiDefaultDemo",
              "errors": {
                "conflict": {
                  "item_taken": "Item {@code} is taken.",
                  "@item_taken": {
                    "params": { "@code": "string" }
                  },
                  "too_many": {
                    "$plural": "@count",
                    "one": "One item in {bucket}.",
                    "other": "{@count} items in {bucket}."
                  },
                  "already_isolated": "Value {val}."
                }
              },
              "messages": {
                "saved": "Saved {name}."
              },
              "text": {
                "receipt": "Order {orderNo} confirmed."
              }
            }
            """;

        const string arJson = """
            {
              "errors": {
                "item_taken": "العنصر {@code} محجوز.",
                "too_many": {
                  "one": "عنصر واحد في {bucket}.",
                  "two": "عنصران في {bucket}.",
                  "few": "{@count} عناصر في {bucket}.",
                  "many": "{@count} عنصراً في {bucket}.",
                  "other": "{@count} عنصر في {bucket}."
                },
                "already_isolated": "القيمة \u2068{val}\u2069."
              },
              "messages": {
                "saved": "تم حفظ {name}."
              },
              "text": {
                "receipt": "تم تأكيد الطلب {orderNo}."
              }
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles: [(_EnPath, enJson), (_ArPath, arJson)]
        );

        var en = CultureInfo.GetCultureInfo("en");
        var ar = CultureInfo.GetCultureInfo("ar");

        var errors = loaded.Assembly.GetType("BidiDefaultDemo.BidiDefaultErrors", throwOnError: true)!;
        var messages = loaded.Assembly.GetType("BidiDefaultDemo.BidiDefaultMessages", throwOnError: true)!;
        var text = loaded.Assembly.GetType("BidiDefaultDemo.BidiDefaultText", throwOnError: true)!;

        // Errors: RTL isolated, LTR untouched, raw Error.Params preserved.
        var itemTaken = errors.GetMethod("ItemTaken", BindingFlags.Public | BindingFlags.Static)!;
        var enErr = (ConflictError)itemTaken.Invoke(null, ["ORD-42", en, CultureInfo.InvariantCulture])!;
        var arErr = (ConflictError)itemTaken.Invoke(null, ["ORD-42", ar, CultureInfo.InvariantCulture])!;
        enErr.Message.Should().Be("Item ORD-42 is taken.");
        arErr.Message.Should().Be("العنصر \u2068ORD-42\u2069 محجوز.");
        arErr.Params!["code"].Should().Be("ORD-42");

        // Plural count is skipped from isolation, while non-count placeholders are isolated.
        var tooMany = errors
            .GetMethod("TooMany", BindingFlags.Public | BindingFlags.Static)!
            .MakeGenericMethod(typeof(string));
        var arPlural = (ConflictError)tooMany.Invoke(null, [5L, "cart-1", ar, CultureInfo.InvariantCulture])!;
        arPlural.Message.Should().Be("5 عناصر في \u2068cart-1\u2069.");

        // Already manually isolated placeholder is not double-wrapped.
        var alreadyIsolated = errors
            .GetMethod("AlreadyIsolated", BindingFlags.Public | BindingFlags.Static)!
            .MakeGenericMethod(typeof(string));
        var arManual = (ConflictError)alreadyIsolated.Invoke(null, ["X-1", ar, CultureInfo.InvariantCulture])!;
        arManual.Message.Should().Be("القيمة \u2068X-1\u2069.");

        // Messages: RTL isolated by default.
        var saved = messages
            .GetMethod("Saved", BindingFlags.Public | BindingFlags.Static)!
            .MakeGenericMethod(typeof(string));
        var arMsg = (MessageDescriptor)saved.Invoke(null, ["INV-9", ar, CultureInfo.InvariantCulture])!;
        arMsg.Description.Should().Be("تم حفظ \u2068INV-9\u2069.");

        // Text: NOT isolated by default (safe for SMS, PDFs, filenames, headers).
        var receipt = text.GetMethod("Receipt", BindingFlags.Public | BindingFlags.Static)!
            .MakeGenericMethod(typeof(string));
        var arText = (string)receipt.Invoke(null, ["ORD-42", ar, CultureInfo.InvariantCulture])!;
        arText.Should().Be("تم تأكيد الطلب ORD-42.");
    }

    [Fact]
    public void should_respect_file_level_and_entry_level_isolate_overrides_with_entry_precedence()
    {
        const string enJson = """
            {
              "name": "BidiOverride",
              "prefix": "bidi",
              "namespace": "BidiOverrideDemo",
              "isolate": true,
              "errors": {
                "conflict": {
                  "plain_error": "Code {code}.",
                  "@plain_error": { "isolate": false }
                }
              },
              "messages": {
                "raw_message": "Ref {id}.",
                "@raw_message": { "isolate": false }
              },
              "text": {
                "isolated_by_file": "Order {orderNo}.",
                "opted_out": "Order {orderNo}.",
                "@opted_out": { "isolate": false }
              }
            }
            """;

        const string arJson = """
            {
              "errors": { "plain_error": "رمز {code}." },
              "messages": { "raw_message": "مرجع {id}." },
              "text": {
                "isolated_by_file": "طلب {orderNo}.",
                "opted_out": "طلب {orderNo}."
              }
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles: [(_EnPath, enJson), (_ArPath, arJson)]
        );

        var ar = CultureInfo.GetCultureInfo("ar");
        var errors = loaded.Assembly.GetType("BidiOverrideDemo.BidiOverrideErrors", throwOnError: true)!;
        var messages = loaded.Assembly.GetType("BidiOverrideDemo.BidiOverrideMessages", throwOnError: true)!;
        var text = loaded.Assembly.GetType("BidiOverrideDemo.BidiOverrideText", throwOnError: true)!;

        var plainErr = (ConflictError)
            errors
                .GetMethod("PlainError", BindingFlags.Public | BindingFlags.Static)!
                .MakeGenericMethod(typeof(string))
                .Invoke(null, ["A-1", ar, CultureInfo.InvariantCulture])!;
        plainErr.Message.Should().Be("رمز A-1.");

        var rawMsg = (MessageDescriptor)
            messages
                .GetMethod("RawMessage", BindingFlags.Public | BindingFlags.Static)!
                .MakeGenericMethod(typeof(string))
                .Invoke(null, ["R-1", ar, CultureInfo.InvariantCulture])!;
        rawMsg.Description.Should().Be("مرجع R-1.");

        var isolatedText = (string)
            text.GetMethod("IsolatedByFile", BindingFlags.Public | BindingFlags.Static)!
                .MakeGenericMethod(typeof(string))
                .Invoke(null, ["ORD-1", ar, CultureInfo.InvariantCulture])!;
        isolatedText.Should().Be("طلب \u2068ORD-1\u2069.");

        var optedOutText = (string)
            text.GetMethod("OptedOut", BindingFlags.Public | BindingFlags.Static)!
                .MakeGenericMethod(typeof(string))
                .Invoke(null, ["ORD-1", ar, CultureInfo.InvariantCulture])!;
        optedOutText.Should().Be("طلب ORD-1.");
    }

    [Fact]
    public void should_detect_rtl_scripts_and_respect_explicit_ltr_script_override()
    {
        const string enJson = """
            {
              "name": "ScriptBidi",
              "prefix": "script",
              "namespace": "ScriptBidiDemo",
              "errors": {
                "conflict": {
                  "taken": "Taken {id}."
                }
              }
            }
            """;

        const string kuArabJson = """{ "errors": { "taken": "گیراوە {id}." } }""";
        const string kuLatnJson = """{ "errors": { "taken": "Girtî {id}." } }""";

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles:
            [
                (_EnPath, enJson),
                ("/proj/Catalog.ku-Arab.res.json", kuArabJson),
                ("/proj/Catalog.ku-Latn.res.json", kuLatnJson),
            ]
        );

        var errors = loaded.Assembly.GetType("ScriptBidiDemo.ScriptBidiErrors", throwOnError: true)!;
        var taken = errors
            .GetMethod("Taken", BindingFlags.Public | BindingFlags.Static)!
            .MakeGenericMethod(typeof(string));

        var arab = (ConflictError)
            taken.Invoke(null, ["ID-1", CultureInfo.GetCultureInfo("ku-Arab"), CultureInfo.InvariantCulture])!;
        var latn = (ConflictError)
            taken.Invoke(null, ["ID-1", CultureInfo.GetCultureInfo("ku-Latn"), CultureInfo.InvariantCulture])!;

        arab.Message.Should().Be("گیراوە \u2068ID-1\u2069.");
        latn.Message.Should().Be("Girtî ID-1.");
    }

    [Fact]
    public void should_emit_description_into_xml_docs_and_assembly_resource_catalog_across_all_sections()
    {
        const string enJson = """
            {
              "name": "Described",
              "prefix": "desc",
              "namespace": "DescribedDemo",
              "errors": {
                "conflict": {
                  "already_cancelled": "Order is already cancelled.",
                  "@already_cancelled": {
                    "description": "Returned when cancelling an order that is already in the cancelled state."
                  },
                  "limit_exceeded": "Limit {@limit} reached.",
                  "@limit_exceeded": {
                    "description": "Account quota for active items was reached.",
                    "params": { "@limit": "int" }
                  }
                }
              },
              "messages": {
                "saved": "Saved.",
                "@saved": {
                  "description": "Emitted after an entity is persisted."
                }
              },
              "text": {
                "greeting": "Hello {name}.",
                "@greeting": {
                  "description": "Welcome banner for signed-in users.",
                  "isolate": true
                }
              }
            }
            """;

        var (driver, compilation, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [(_EnPath, enJson)]
        );

        diagnostics.Should().BeEmpty();
        compilation.GetDiagnostics(AbortToken).Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        var generated = driver.GetRunResult().Results.Single().GeneratedSources;
        var catalogSource = generated
            .Single(s => s.HintName.EndsWith("Described.g.cs", StringComparison.Ordinal))
            .SourceText.ToString();

        catalogSource.Should().Contain("Returned when cancelling an order that is already in the cancelled state.");
        catalogSource.Should().Contain("Account quota for active items was reached.");
        catalogSource.Should().Contain("Emitted after an entity is persisted.");
        catalogSource.Should().Contain("Welcome banner for signed-in users.");

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(additionalFiles: [(_EnPath, enJson)]);
        var catalogAttr = loaded
            .Assembly.GetCustomAttributes(typeof(ResourceCatalogAttribute), inherit: false)
            .Cast<ResourceCatalogAttribute>()
            .Should()
            .ContainSingle()
            .Which;
        var entries = catalogAttr.CreateCatalog().Entries.ToDictionary(e => e.Code, StringComparer.Ordinal);

        entries["desc:already_cancelled"]
            .Description.Should()
            .Be("Returned when cancelling an order that is already in the cancelled state.");
        entries["desc:already_cancelled"].Params.Should().NotBeNull().And.BeEmpty();

        entries["desc:limit_exceeded"].Description.Should().Be("Account quota for active items was reached.");
        entries["desc:limit_exceeded"]
            .Params.Should()
            .Equal(new ResourceCatalogParam("limit", ResourceCatalogParamType.Int));

        entries["desc:saved"].Description.Should().Be("Emitted after an entity is persisted.");
        entries["desc:saved"].Params.Should().BeNull();
    }

    [Theory]
    [InlineData("""{ "description": "" }""", "'description' in '@item' must be a non-empty string")]
    [InlineData("""{ "description": "   " }""", "'description' in '@item' must be a non-empty string")]
    [InlineData("""{ "description": 123 }""", "'description' in '@item' must be a non-empty string")]
    [InlineData("""{ "isolate": "true" }""", "'isolate' in '@item' must be a boolean")]
    [InlineData("""{ "isolate": 1 }""", "'isolate' in '@item' must be a boolean")]
    [InlineData("""{}""", "must define at least one of 'description' or 'isolate'")]
    [InlineData("""{ "unknown": true }""", "Unknown property 'unknown' in '@item'")]
    [InlineData("""{ "params": { "@id": "Guid" } }""", "'params' in '@item' is only supported in the 'errors' section")]
    public void should_report_HRESX019_for_invalid_description_or_isolate_metadata(
        string metadataJson,
        string expectedMessage
    )
    {
        var enJson = $$"""
            {
              "name": "Meta",
              "text": {
                "item": "Hello {name}.",
                "@item": {{metadataJson}}
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(additionalFiles: [(_EnPath, enJson)]);

        var diagnostic = diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("HRESX019");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain(expectedMessage);
    }

    [Fact]
    public void should_report_HRESX019_when_error_has_description_only_but_still_captures_placeholder()
    {
        const string enJson = """
            {
              "name": "Order",
              "errors": {
                "conflict": {
                  "limit": "Limit {@limit}.",
                  "@limit": { "description": "Quota reached." }
                }
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(additionalFiles: [(_EnPath, enJson)]);

        var diagnostic = diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("HRESX019");
        diagnostic
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("Add \"params\": { \"@limit\": \"<type>\" }");
    }

    [Fact]
    public void should_reject_metadata_attached_to_group_and_non_boolean_root_isolate()
    {
        const string groupMetaEn = """
            {
              "name": "GroupMeta",
              "text": {
                "emails": { "subject": "Hi" },
                "@emails": { "description": "Group desc." },
                "@missing": { "description": "Orphan." },
                "@": { "description": "Bare." }
              }
            }
            """;

        var (_, _, groupDiags) = ResourceGeneratorTestHarness.RunGenerator(additionalFiles: [(_EnPath, groupMetaEn)]);
        groupDiags.Select(d => d.Id).Should().Equal("HRESX019", "HRESX019", "HRESX019");
        var msgs = groupDiags.Select(d => d.GetMessage(CultureInfo.InvariantCulture)).ToList();
        msgs.Should().Contain(m => m.Contains("cannot attach to group 'emails'", StringComparison.Ordinal));
        msgs.Should().Contain(m => m.Contains("no matching sibling entry 'missing'", StringComparison.Ordinal));
        msgs.Should().Contain(m => m.Contains("must name a sibling entry", StringComparison.Ordinal));

        const string badRootIsolateEn = """
            {
              "name": "BadRoot",
              "isolate": "yes",
              "text": { "hi": "Hi" }
            }
            """;

        var (_, _, rootDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [(_EnPath, badRootIsolateEn)]
        );
        var rootDiag = rootDiags.Should().ContainSingle().Which;
        rootDiag.Id.Should().Be("HRESX001");
        rootDiag.GetMessage(CultureInfo.InvariantCulture).Should().Contain("must be a boolean");

        // Inconsistent root isolate in sibling warns with HRESX012.
        const string neutralIsolateEn = """
            {
              "name": "Sync",
              "isolate": true,
              "text": { "hi": "Hi" }
            }
            """;
        const string mismatchIsolateAr = """
            {
              "isolate": false,
              "text": { "hi": "مرحبا" }
            }
            """;

        var (_, _, syncDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [(_EnPath, neutralIsolateEn), (_ArPath, mismatchIsolateAr)]
        );
        syncDiags.Should().ContainSingle().Which.Id.Should().Be("HRESX012");

        // Translation setting isolate when neutral omits it also warns with HRESX012.
        const string neutralNoIsolateEn = """{ "name": "Sync2", "text": { "hi": "Hi" } }""";
        var (_, _, omitDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [(_EnPath, neutralNoIsolateEn), (_ArPath, mismatchIsolateAr)]
        );
        omitDiags.Should().ContainSingle().Which.Id.Should().Be("HRESX012");

        // Translation declaring @<key> with description or isolate in messages/text reports HRESX019.
        const string enMeta = """
            {
              "name": "TransMeta",
              "messages": { "saved": "Saved." },
              "text": { "hi": "Hi." }
            }
            """;
        const string arMeta = """
            {
              "messages": { "saved": "تم.", "@saved": { "description": "Bad." } },
              "text": { "hi": "مرحبا.", "@hi": { "isolate": true } }
            }
            """;
        var (_, _, transMetaDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [(_EnPath, enMeta), (_ArPath, arMeta)]
        );
        transMetaDiags.Select(d => d.Id).Should().Equal("HRESX019", "HRESX019");
        transMetaDiags
            .Should()
            .OnlyContain(d => d.GetMessage(CultureInfo.InvariantCulture).Contains("Declare", StringComparison.Ordinal));
    }

    [Fact]
    public void should_isolate_bare_rtl_neutral_catalog_aligned_formats_escaped_braces_and_nested_group_metadata()
    {
        const string bareArJson = """
            {
              "name": "BareRtl",
              "prefix": "bare",
              "namespace": "BareRtlDemo",
              "errors": {
                "conflict": {
                  "amount_limit": "المبلغ {amount,8:N2} والرمز {{{code}}}.",
                  "items_limit": {
                    "$plural": "@count",
                    "one": "عنصر واحد في {box}.",
                    "two": "عنصران في {box}.",
                    "few": "{@count} عناصر في {box}.",
                    "many": "{@count} عنصراً في {box}.",
                    "other": "{@count} عنصر في {box}."
                  },
                  "@items_limit": {
                    "description": "Plural error with <xml> & ]]> \"quotes\"\nand control\b\f chars."
                  }
                }
              },
              "messages": {
                "nested": {
                  "done": "تم {refId}.",
                  "@done": {
                    "description": "Nested message description.",
                    "isolate": false
                  }
                }
              },
              "text": {
                "nested": {
                  "label": "الطلب {id}.",
                  "@label": {
                    "description": "Nested text description.",
                    "isolate": true
                  }
                }
              }
            }
            """;

        var globalOptions = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["build_property.HeadlessResourcesNeutralCulture"] = "ar",
        };

        var (driver, compilation, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/BareRtl.res.json", bareArJson)],
            globalOptions: globalOptions
        );

        diagnostics.Should().BeEmpty();
        // Verify XML doc comments compile cleanly even with <, &, ]]>, quotes, newlines, and C0 control characters.
        var xmlDiagCompilation = compilation
            .RemoveAllSyntaxTrees()
            .AddSyntaxTrees(
                compilation.SyntaxTrees.Select(t =>
                    Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
                        t.GetText(AbortToken),
                        new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(
                            Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview,
                            documentationMode: DocumentationMode.Diagnose
                        ),
                        t.FilePath,
                        AbortToken
                    )
                )
            );
        xmlDiagCompilation
            .GetDiagnostics(AbortToken)
            .Where(d =>
                d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning
                && !string.Equals(d.Id, "CS1591", StringComparison.Ordinal)
            )
            .Should()
            .BeEmpty();

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles: [("/proj/BareRtl.res.json", bareArJson)],
            globalOptions: globalOptions
        );

        var ar = CultureInfo.GetCultureInfo("ar");
        var errors = loaded.Assembly.GetType("BareRtlDemo.BareRtlErrors", throwOnError: true)!;
        var amountLimit = errors
            .GetMethod("AmountLimit", BindingFlags.Public | BindingFlags.Static)!
            .MakeGenericMethod(typeof(decimal), typeof(string));
        var err = (ConflictError)amountLimit.Invoke(null, [12.5m, "X-1", ar, CultureInfo.InvariantCulture])!;
        err.Message.Should().Be("المبلغ \u2068   12.50\u2069 والرمز {\u2068X-1\u2069}.");

        var messagesNested = loaded
            .Assembly.GetType("BareRtlDemo.BareRtlMessages", throwOnError: true)!
            .GetNestedType("Nested", BindingFlags.Public)!;
        var done = (MessageDescriptor)
            messagesNested
                .GetMethod("Done", BindingFlags.Public | BindingFlags.Static)!
                .MakeGenericMethod(typeof(string))
                .Invoke(null, ["R-7", ar, CultureInfo.InvariantCulture])!;
        done.Description.Should().Be("تم R-7.");

        var textNested = loaded
            .Assembly.GetType("BareRtlDemo.BareRtlText", throwOnError: true)!
            .GetNestedType("Nested", BindingFlags.Public)!;
        var label = (string)
            textNested
                .GetMethod("Label", BindingFlags.Public | BindingFlags.Static)!
                .MakeGenericMethod(typeof(string))
                .Invoke(null, ["ORD-7", ar, CultureInfo.InvariantCulture])!;
        label.Should().Be("الطلب \u2068ORD-7\u2069.");

        driver.GetRunResult().Results.Single().GeneratedSources.Should().NotBeEmpty();
    }

    [Fact]
    public void should_allow_file_isolate_false_with_entry_isolate_true_and_handle_deterministic_rtl_regions()
    {
        const string enJson = """
            {
              "name": "FileFalse",
              "prefix": "ff",
              "namespace": "FileFalseDemo",
              "isolate": false,
              "errors": {
                "conflict": {
                  "raw_err": "Code {code}.",
                  "iso_err": "Code {code}.",
                  "@iso_err": { "isolate": true }
                }
              },
              "messages": {
                "raw_msg": "Id {id}."
              }
            }
            """;

        const string arJson = """
            {
              "errors": { "raw_err": "رمز {code}.", "iso_err": "رمز {code}." },
              "messages": { "raw_msg": "معرف {id}." }
            }
            """;
        const string paPkJson = """
            {
              "errors": { "raw_err": "کوڈ {code}.", "iso_err": "کوڈ {code}." },
              "messages": { "raw_msg": "آئی ڈی {id}." }
            }
            """;
        const string sdInJson = """
            {
              "errors": { "raw_err": "कोड {code}.", "iso_err": "कोड {code}." },
              "messages": { "raw_msg": "आईडी {id}." }
            }
            """;
        const string sdhJson = """
            {
              "errors": { "raw_err": "کۆد {code}.", "iso_err": "کۆد {code}." },
              "messages": { "raw_msg": "ناسنامە {id}." }
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles:
            [
                (_EnPath, enJson),
                (_ArPath, arJson),
                ("/proj/Catalog.pa-PK.res.json", paPkJson),
                ("/proj/Catalog.sd-IN.res.json", sdInJson),
                ("/proj/Catalog.sdh.res.json", sdhJson),
            ]
        );

        var errors = loaded.Assembly.GetType("FileFalseDemo.FileFalseErrors", throwOnError: true)!;
        var messages = loaded.Assembly.GetType("FileFalseDemo.FileFalseMessages", throwOnError: true)!;

        var rawErr = errors
            .GetMethod("RawErr", BindingFlags.Public | BindingFlags.Static)!
            .MakeGenericMethod(typeof(string));
        var isoErr = errors
            .GetMethod("IsoErr", BindingFlags.Public | BindingFlags.Static)!
            .MakeGenericMethod(typeof(string));
        var rawMsg = messages
            .GetMethod("RawMsg", BindingFlags.Public | BindingFlags.Static)!
            .MakeGenericMethod(typeof(string));

        var ar = CultureInfo.GetCultureInfo("ar");
        ((ConflictError)rawErr.Invoke(null, ["A-1", ar, CultureInfo.InvariantCulture])!)
            .Message.Should()
            .Be("رمز A-1.");
        ((MessageDescriptor)rawMsg.Invoke(null, ["M-1", ar, CultureInfo.InvariantCulture])!)
            .Description.Should()
            .Be("معرف M-1.");
        ((ConflictError)isoErr.Invoke(null, ["A-1", ar, CultureInfo.InvariantCulture])!)
            .Message.Should()
            .Be("رمز \u2068A-1\u2069.");

        // Region- and language-specific deterministic RTL detection: pa-PK and sdh are RTL; sd-IN is LTR.
        (
            (ConflictError)
                isoErr.Invoke(null, ["A-1", CultureInfo.GetCultureInfo("pa-PK"), CultureInfo.InvariantCulture])!
        )
            .Message.Should()
            .Be("کوڈ \u2068A-1\u2069.");
        ((ConflictError)isoErr.Invoke(null, ["A-1", CultureInfo.GetCultureInfo("sdh"), CultureInfo.InvariantCulture])!)
            .Message.Should()
            .Be("کۆد \u2068A-1\u2069.");
        (
            (ConflictError)
                isoErr.Invoke(null, ["A-1", CultureInfo.GetCultureInfo("sd-IN"), CultureInfo.InvariantCulture])!
        )
            .Message.Should()
            .Be("कोड A-1.");
    }
}
