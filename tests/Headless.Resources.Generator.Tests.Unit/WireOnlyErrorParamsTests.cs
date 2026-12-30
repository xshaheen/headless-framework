// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Reflection;
using Headless.Api;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Tests.Helpers;

namespace Tests;

/// <summary>Covers ARB-style sibling <c>@&lt;key&gt;</c> metadata and wire-only <c>params</c> on neutral error catalog entries.</summary>
public sealed class WireOnlyErrorParamsTests : TestBase
{
    private const string _EnPath = "/proj/Orders.en.res.json";
    private const string _ArPath = "/proj/Orders.ar.res.json";
    private const string _ArEgPath = "/proj/Orders.ar-EG.res.json";

    [Fact]
    public void should_generate_wire_only_params_without_interpolating_them_into_message()
    {
        const string enJson = """
            {
              "name": "Order",
              "prefix": "order",
              "namespace": "WireOnlyDemo",
              "errors": {
                "conflict": {
                  "duplicate_reference": "An order with this reference already exists.",
                  "@duplicate_reference": {
                    "params": ["existingOrderId"]
                  },
                  "@metadata_first": {
                    "params": ["reference"]
                  },
                  "metadata_first": "Metadata declared before its entry."
                },
                "payment": {
                  "conflict": {
                    "duplicate_charge": "A charge with this key already exists.",
                    "@duplicate_charge": {
                      "params": ["existingChargeId"]
                    }
                  }
                }
              }
            }
            """;

        const string arJson = """
            {
              "errors": {
                "duplicate_reference": "يوجد طلب بهذا المرجع بالفعل.",
                "metadata_first": "بيانات قبل المدخل.",
                "payment": {
                  "duplicate_charge": "يوجد خصم بهذا المفتاح بالفعل."
                }
              }
            }
            """;

        const string arEgJson = """
            {
              "errors": {
                "duplicate_reference": "في طلب بنفس المرجع موجود فعلاً."
              }
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles: [(_EnPath, enJson), (_ArPath, arJson), (_ArEgPath, arEgJson)]
        );

        var orderErrors = loaded.Assembly.GetType("WireOnlyDemo.OrderErrors", throwOnError: true)!;
        var method = orderErrors
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => string.Equals(m.Name, "DuplicateReference", StringComparison.Ordinal));

        // No template placeholders -> no formatCulture parameter, only (TExistingOrderId existingOrderId, CultureInfo? uiCulture = null)
        var parameters = method.GetParameters();
        parameters.Should().HaveCount(2);
        parameters[0].Name.Should().Be("existingOrderId");
        parameters[1].Name.Should().Be("uiCulture");
        parameters[1].HasDefaultValue.Should().BeTrue();
        method.GetGenericArguments().Select(t => t.Name).Should().Equal("TExistingOrderId");

        var closed = method.MakeGenericMethod(typeof(Guid));
        var existingId = Guid.Parse("11111111-2222-3333-4444-555555555555");

        var enError = (ConflictError)closed.Invoke(null, [existingId, CultureInfo.GetCultureInfo("en-US")])!;
        enError.Code.Should().Be("order:duplicate_reference");
        enError.Message.Should().Be("An order with this reference already exists.");
        enError
            .Params.Should()
            .ContainSingle()
            .Which.Should()
            .Be(new KeyValuePair<string, object?>("existingOrderId", existingId));

        var arError = (ConflictError)closed.Invoke(null, [existingId, CultureInfo.GetCultureInfo("ar-SA")])!;
        arError.Message.Should().Be("يوجد طلب بهذا المرجع بالفعل.");
        arError.Params.Should().ContainKey("existingOrderId").WhoseValue.Should().Be(existingId);

        var arEgError = (ConflictError)closed.Invoke(null, [existingId, CultureInfo.GetCultureInfo("ar-EG")])!;
        arEgError.Message.Should().Be("في طلب بنفس المرجع موجود فعلاً.");
        arEgError.Params.Should().ContainKey("existingOrderId").WhoseValue.Should().Be(existingId);

        // @<key> declared before <key> works identically.
        var metadataFirst = orderErrors
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => string.Equals(m.Name, "MetadataFirst", StringComparison.Ordinal))
            .MakeGenericMethod(typeof(string));
        var firstErr = (ConflictError)metadataFirst.Invoke(null, ["REF-1", CultureInfo.GetCultureInfo("en")])!;
        firstErr.Params!["reference"].Should().Be("REF-1");

        // Nested group error with @<key> metadata.
        var payment = orderErrors.GetNestedType("Payment", BindingFlags.Public)!;
        var chargeMethod = payment
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => string.Equals(m.Name, "DuplicateCharge", StringComparison.Ordinal))
            .MakeGenericMethod(typeof(string));
        var chargeErr = (ConflictError)chargeMethod.Invoke(null, ["chg-1", CultureInfo.GetCultureInfo("ar")])!;
        chargeErr.Code.Should().Be("order:payment:duplicate_charge");
        chargeErr.Message.Should().Be("يوجد خصم بهذا المفتاح بالفعل.");
        chargeErr.Params!["existingChargeId"].Should().Be("chg-1");
    }

    [Fact]
    public void should_combine_wire_only_params_with_template_placeholders_and_rate_limit_wait()
    {
        const string enJson = """
            {
              "name": "Order",
              "prefix": "order",
              "namespace": "CombinedDemo",
              "errors": {
                "conflict": {
                  "quota_exceeded": "Limit {@limit} exceeded for {scope}.",
                  "@quota_exceeded": {
                    "params": ["existing_order_id", "tier"]
                  }
                },
                "rate_limited": {
                  "throttled_client": "Too many requests.",
                  "@throttled_client": {
                    "params": ["clientId"]
                  }
                }
              }
            }
            """;

        const string arJson = """
            {
              "errors": {
                "quota_exceeded": "تم تجاوز الحد {@limit} للنطاق {scope}.",
                "throttled_client": "طلبات كثيرة جداً."
              }
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles: [(_EnPath, enJson), (_ArPath, arJson)]
        );

        var orderErrors = loaded.Assembly.GetType("CombinedDemo.OrderErrors", throwOnError: true)!;

        // Template placeholders first (limit, scope), then wire-only params (existingOrderId, tier), then uiCulture, formatCulture.
        var quotaMethod = orderErrors
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => string.Equals(m.Name, "QuotaExceeded", StringComparison.Ordinal));
        quotaMethod
            .GetParameters()
            .Select(p => p.Name)
            .Should()
            .Equal("limit", "scope", "existingOrderId", "tier", "uiCulture", "formatCulture");

        var quota = (ConflictError)
            quotaMethod
                .MakeGenericMethod(typeof(int), typeof(string), typeof(string), typeof(string))
                .Invoke(
                    null,
                    [10, "checkout", "ord-42", "pro", CultureInfo.GetCultureInfo("en"), CultureInfo.InvariantCulture]
                )!;
        quota.Message.Should().Be("Limit 10 exceeded for checkout.");
        quota.Params.Should().HaveCount(3);
        quota.Params!["limit"].Should().Be(10);
        quota.Params["existingOrderId"].Should().Be("ord-42");
        quota.Params["tier"].Should().Be("pro");
        quota.Params.Should().NotContainKey("scope");

        // Rate-limited wire-only entry: clientId, retryAfter, uiCulture (no formatCulture).
        var throttledMethod = orderErrors
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => string.Equals(m.Name, "ThrottledClient", StringComparison.Ordinal));
        throttledMethod.GetParameters().Select(p => p.Name).Should().Equal("clientId", "retryAfter", "uiCulture");

        var throttled = (RateLimitedError)
            throttledMethod
                .MakeGenericMethod(typeof(string))
                .Invoke(null, ["client-7", TimeSpan.FromSeconds(45), CultureInfo.GetCultureInfo("ar")])!;
        throttled.Message.Should().Be("طلبات كثيرة جداً.");
        throttled.RetryAfter.Should().Be(TimeSpan.FromSeconds(45));
        throttled
            .Params.Should()
            .ContainSingle()
            .Which.Should()
            .Be(new KeyValuePair<string, object?>("clientId", "client-7"));
    }

    [Fact]
    public void should_combine_wire_only_params_with_plural_error_entries()
    {
        const string enJson = """
            {
              "name": "Order",
              "prefix": "order",
              "namespace": "PluralWireDemo",
              "errors": {
                "validation": {
                  "too_many_items": {
                    "$plural": "@count",
                    "one": "Only 1 item is allowed for {category}.",
                    "other": "At most {@count} items are allowed for {category}."
                  },
                  "@too_many_items": {
                    "params": ["orderId", "maxAllowed"]
                  }
                }
              }
            }
            """;

        const string arJson = """
            {
              "errors": {
                "too_many_items": {
                  "one": "يسمح بعنصر واحد فقط للفئة {category}.",
                  "other": "يسمح بحد أقصى {@count} عناصر للفئة {category}."
                }
              }
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles: [(_EnPath, enJson), (_ArPath, arJson)]
        );

        var orderErrors = loaded.Assembly.GetType("PluralWireDemo.OrderErrors", throwOnError: true)!;
        var method = orderErrors
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => string.Equals(m.Name, "TooManyItems", StringComparison.Ordinal));

        method
            .GetParameters()
            .Select(p => p.Name)
            .Should()
            .Equal("count", "category", "orderId", "maxAllowed", "uiCulture", "formatCulture");

        var closed = method.MakeGenericMethod(typeof(string), typeof(string), typeof(int));
        var enError = (ValidationError)
            closed.Invoke(
                null,
                [5L, "books", "ord-99", 3, CultureInfo.GetCultureInfo("en"), CultureInfo.InvariantCulture]
            )!;
        enError.Message.Should().Be("At most 5 items are allowed for books.");
        enError.Params.Should().HaveCount(3);
        enError.Params!["count"].Should().Be(5L);
        enError.Params["orderId"].Should().Be("ord-99");
        enError.Params["maxAllowed"].Should().Be(3);
        enError.Params.Should().NotContainKey("category");

        var arOne = (ValidationError)
            closed.Invoke(
                null,
                [1L, "كتب", "ord-99", 3, CultureInfo.GetCultureInfo("ar"), CultureInfo.InvariantCulture]
            )!;
        arOne.Message.Should().Be("يسمح بعنصر واحد فقط للفئة كتب.");
        arOne.Params!["orderId"].Should().Be("ord-99");
        arOne.Params["maxAllowed"].Should().Be(3);
    }

    [Fact]
    public void should_escape_reserved_parameter_names_and_keywords_for_wire_only_params()
    {
        const string enJson = """
            {
              "name": "Order",
              "prefix": "order",
              "namespace": "EscapedWireDemo",
              "errors": {
                "rate_limited": {
                  "reserved": "Reserved.",
                  "@reserved": {
                    "params": ["uiCulture", "retryAfter", "event"]
                  },
                  "reserved_with_format": "Wait {wait}.",
                  "@reserved_with_format": {
                    "params": ["formatCulture"]
                  }
                }
              }
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(additionalFiles: [(_EnPath, enJson)]);

        var orderErrors = loaded.Assembly.GetType("EscapedWireDemo.OrderErrors", throwOnError: true)!;
        var method = orderErrors
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => string.Equals(m.Name, "Reserved", StringComparison.Ordinal));

        method
            .GetParameters()
            .Select(p => p.Name)
            .Should()
            .Equal("uiCulture", "retryAfter", "event", "__retryAfter", "__uiCulture");

        var error = (RateLimitedError)
            method
                .MakeGenericMethod(typeof(string), typeof(int), typeof(string))
                .Invoke(null, ["en", 10, "submit", TimeSpan.FromSeconds(5), CultureInfo.InvariantCulture])!;
        error.RetryAfter.Should().Be(TimeSpan.FromSeconds(5));
        error.Params!["uiCulture"].Should().Be("en");
        error.Params["retryAfter"].Should().Be(10);
        error.Params["event"].Should().Be("submit");

        var withFormat = orderErrors
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => string.Equals(m.Name, "ReservedWithFormat", StringComparison.Ordinal));
        withFormat
            .GetParameters()
            .Select(p => p.Name)
            .Should()
            .Equal("wait", "formatCulture", "retryAfter", "uiCulture", "__formatCulture");

        var formatError = (RateLimitedError)
            withFormat
                .MakeGenericMethod(typeof(string), typeof(string))
                .Invoke(
                    null,
                    [
                        "10s",
                        "en-US",
                        TimeSpan.FromSeconds(10),
                        CultureInfo.InvariantCulture,
                        CultureInfo.InvariantCulture,
                    ]
                )!;
        formatError.Message.Should().Be("Wait 10s.");
        formatError.Params!["formatCulture"].Should().Be("en-US");
    }

    [Fact]
    public void should_localize_wire_only_and_hybrid_errors_via_generate_error_localizer_without_requiring_wire_only_params()
    {
        const string enJson = """
            {
              "name": "Order",
              "prefix": "order",
              "namespace": "LocalizerWireDemo",
              "errors": {
                "conflict": {
                  "duplicate_reference": "An order with this reference already exists.",
                  "@duplicate_reference": {
                    "params": ["existingOrderId"]
                  },
                  "limit_reached": "Limit {@limit} reached.",
                  "@limit_reached": {
                    "params": ["existingOrderId"]
                  },
                  "uncaptured_with_wire": "Uncaptured {scope}.",
                  "@uncaptured_with_wire": {
                    "params": ["existingOrderId"]
                  }
                },
                "rate_limited": {
                  "throttled": "Rate limited.",
                  "@throttled": {
                    "params": ["clientId"]
                  },
                  "throttled_plural": {
                    "$plural": "@attempts",
                    "one": "1 attempt made.",
                    "other": "{@attempts} attempts made."
                  },
                  "@throttled_plural": {
                    "params": ["clientId"]
                  }
                }
              }
            }
            """;

        const string arJson = """
            {
              "errors": {
                "duplicate_reference": "يوجد طلب بهذا المرجع بالفعل.",
                "limit_reached": "تم الوصول للحد {@limit}.",
                "uncaptured_with_wire": "غير ملتقط {scope}.",
                "throttled": "تم تقييد المعدل.",
                "throttled_plural": {
                  "one": "محاولة واحدة.",
                  "other": "{@attempts} محاولات."
                }
              }
            }
            """;

        const string localizerSource = """
            using Headless.Primitives;

            namespace LocalizerWireDemo;

            [GenerateErrorLocalizer(typeof(OrderErrors))]
            public sealed partial class OrderErrorLocalizer;
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles: [(_EnPath, enJson), (_ArPath, arJson)],
            csharpSources: [("/proj/OrderErrorLocalizer.cs", localizerSource)]
        );

        var localizerType = loaded.Assembly.GetType("LocalizerWireDemo.OrderErrorLocalizer", throwOnError: true)!;
        var localizer = (IErrorDescriptionLocalizer)Activator.CreateInstance(localizerType)!;

        var originalUi = CultureInfo.CurrentUICulture;
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

            // Wire-only entry localizes even when Params is null.
            localizer
                .Localize(new ConflictError("order:duplicate_reference", "fallback"))
                .Should()
                .Be("يوجد طلب بهذا المرجع بالفعل.");

            // Rate-limited wire-only entry localizes even when Params is null.
            localizer
                .Localize(new RateLimitedError("order:throttled", "fallback", TimeSpan.FromSeconds(10)))
                .Should()
                .Be("تم تقييد المعدل.");

            // Hybrid rate-limited plural entry with {@attempts} + wire-only params localizes without clientId in Params.
            localizer
                .Localize(
                    new RateLimitedError(
                        "order:throttled_plural",
                        "fallback",
                        TimeSpan.FromSeconds(10),
                        ("attempts", 4)
                    )
                )
                .Should()
                .Be("4 محاولات.");

            // Hybrid entry with {@limit} + wire-only param localizes when only "limit" is present in Params.
            localizer
                .Localize(new ConflictError("order:limit_reached", "fallback", ("limit", 5)))
                .Should()
                .Be("تم الوصول للحد 5.");

            // Hybrid entry still returns null when required captured template param is missing.
            localizer.Localize(new ConflictError("order:limit_reached", "fallback")).Should().BeNull();

            // Entry with uncaptured template placeholder {scope} is still excluded from localizer.
            localizer
                .Localize(new ConflictError("order:uncaptured_with_wire", "fallback", ("existingOrderId", "1")))
                .Should()
                .BeNull();
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUi;
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Theory]
    [InlineData("\"Dup.\"", "42", "must be a JSON object.")]
    [InlineData("\"Dup.\"", "[]", "must be a JSON object.")]
    [InlineData("\"Dup.\"", "{}", "must define a non-empty 'params' array.")]
    [InlineData("\"Dup.\"", """{ "extra": true, "params": ["id"] }""", "Unknown property 'extra'")]
    [InlineData("\"Dup.\"", """{ "$params": ["id"] }""", "Unknown property '$params'")]
    [InlineData("\"Dup.\"", """{ "params": "id" }""", "non-empty array of parameter name strings")]
    [InlineData("\"Dup.\"", """{ "params": [] }""", "non-empty array of parameter name strings")]
    [InlineData("\"Dup.\"", """{ "params": [123] }""", "'params' elements must be strings.")]
    [InlineData("\"Dup.\"", """{ "params": [""] }""", "is not a valid identifier.")]
    [InlineData("\"Dup.\"", """{ "params": ["123bad"] }""", "is not a valid identifier.")]
    [InlineData("\"Dup.\"", """{ "params": ["_"] }""", "is not a valid identifier.")]
    [InlineData("\"Dup.\"", """{ "params": ["@orderId"] }""", "Remove '@' from '@orderId'")]
    [InlineData("\"Dup.\"", """{ "params": ["orderId", "orderId"] }""", "Duplicate parameter 'orderId'")]
    [InlineData("\"Dup.\"", """{ "params": ["order_id", "orderId"] }""", "collide on wire parameter name 'orderId'")]
    [InlineData("\"Dup.\"", """{ "params": ["orderid", "orderId"] }""", "collide on wire parameter name 'orderId'")]
    [InlineData("\"Limit {limit} reached.\"", """{ "params": ["limit"] }""", "use '{@limit}' in the message instead")]
    [InlineData("\"Limit {@limit} reached.\"", """{ "params": ["limit"] }""", "already captured by '{@limit}'")]
    [InlineData("\"Order {orderId}.\"", """{ "params": ["orderid"] }""", "use '{@orderId}' in the message instead")]
    [InlineData(
        """{ "$plural": "count", "one": "1.", "other": "{count}." }""",
        """{ "params": ["count"] }""",
        "use '\"$plural\": \"@count\"' instead"
    )]
    [InlineData(
        """{ "$plural": "@count", "one": "1.", "other": "{@count}." }""",
        """{ "params": ["count"] }""",
        "already captured by '$plural' ('@count')"
    )]
    [InlineData(
        """{ "$plural": "count", "one": "One {item}.", "other": "{count} items." }""",
        """{ "params": ["item"] }""",
        "use '{@item}' in the message instead"
    )]
    public void should_report_HRESX019_for_invalid_entry_metadata_and_params(
        string entryJson,
        string metadataJson,
        string expectedMessage
    )
    {
        var enJson = $$"""
            {
              "name": "Order",
              "errors": {
                "conflict": {
                  "duplicate_reference": {{entryJson}},
                  "@duplicate_reference": {{metadataJson}}
                }
              }
            }
            """;

        var (driver, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(additionalFiles: [(_EnPath, enJson)]);

        var diagnostic = diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("HRESX019");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.Location.GetLineSpan().Path.Should().Be(_EnPath);
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain(expectedMessage);
        driver.GetRunResult().Results.Single().GeneratedSources.Should().BeEmpty();
    }

    [Fact]
    public void should_report_HRESX019_for_orphan_bare_or_misplaced_metadata_keys()
    {
        const string enJson = """
            {
              "name": "Order",
              "errors": {
                "@outside_kind": { "params": ["id"] },
                "conflict": {
                  "duplicate_reference": "Duplicate.",
                  "@missing_entry": { "params": ["id"] },
                  "@": { "params": ["id"] }
                }
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(additionalFiles: [(_EnPath, enJson)]);

        diagnostics.Select(d => d.Id).Should().Equal("HRESX019", "HRESX019", "HRESX019");
        var messages = diagnostics.Select(d => d.GetMessage(CultureInfo.InvariantCulture)).ToList();
        messages.Should().Contain(m => m.Contains("inside an error kind object", StringComparison.Ordinal));
        messages
            .Should()
            .Contain(m => m.Contains("no matching sibling entry 'missing_entry'", StringComparison.Ordinal));
        messages.Should().Contain(m => m.Contains("must name a sibling entry", StringComparison.Ordinal));
    }

    [Fact]
    public void should_report_HRESX019_when_metadata_is_used_outside_errors_section()
    {
        const string enJson = """
            {
              "name": "Order",
              "messages": {
                "saved": "Saved.",
                "@saved": { "params": ["orderId"] }
              },
              "text": {
                "items": "Items.",
                "@items": { "params": ["orderId"] }
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(additionalFiles: [(_EnPath, enJson)]);

        diagnostics.Select(d => d.Id).Should().Equal("HRESX019", "HRESX019");
        diagnostics
            .Should()
            .AllSatisfy(d =>
                d.GetMessage(CultureInfo.InvariantCulture).Should().Contain("only supported in the 'errors' section")
            );

        const string validNeutral = """
            {
              "name": "Order",
              "messages": {
                "saved": "Saved."
              },
              "text": {
                "items": "Items."
              }
            }
            """;
        const string badSibling = """
            {
              "messages": {
                "saved": "تم الحفظ.",
                "@saved": { "params": ["orderId"] }
              },
              "text": {
                "items": "عناصر.",
                "@items": { "params": ["orderId"] }
              }
            }
            """;

        var (_, _, sibDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [(_EnPath, validNeutral), (_ArPath, badSibling)]
        );
        sibDiags.Select(d => d.Id).Should().Equal("HRESX019", "HRESX019");
        sibDiags
            .Should()
            .AllSatisfy(d =>
                d.GetMessage(CultureInfo.InvariantCulture).Should().Contain("only supported in the 'errors' section")
            );
    }

    [Fact]
    public void should_report_HRESX019_when_translation_declares_metadata_without_reporting_HRESX004()
    {
        const string enJson = """
            {
              "name": "Order",
              "errors": {
                "conflict": {
                  "duplicate_reference": "An order with this reference already exists.",
                  "@duplicate_reference": { "params": ["existingOrderId"] },
                  "too_many": {
                    "$plural": "@count",
                    "one": "1 item.",
                    "other": "{@count} items."
                  },
                  "@too_many": { "params": ["orderId"] }
                }
              }
            }
            """;

        const string arJson = """
            {
              "errors": {
                "duplicate_reference": "يوجد طلب بالفعل.",
                "@duplicate_reference": { "params": ["existingOrderId"] },
                "too_many": {
                  "one": "عنصر واحد.",
                  "two": "عنصران.",
                  "few": "{@count} عناصر.",
                  "many": "{@count} عنصراً.",
                  "other": "{@count} عنصر."
                },
                "@too_many": { "params": ["orderId"] }
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [(_EnPath, enJson), (_ArPath, arJson)]
        );

        diagnostics.Select(d => d.Id).Should().Equal("HRESX019", "HRESX019");
        diagnostics
            .Should()
            .AllSatisfy(d =>
                d.GetMessage(CultureInfo.InvariantCulture).Should().Contain("only in the neutral catalog")
            );
    }

    [Fact]
    public void should_report_HRESX005_when_translation_interpolates_a_wire_only_param()
    {
        const string enJson = """
            {
              "name": "Order",
              "errors": {
                "conflict": {
                  "duplicate_reference": "An order with this reference already exists.",
                  "@duplicate_reference": { "params": ["existingOrderId"] },
                  "too_many": {
                    "$plural": "@count",
                    "one": "1 item.",
                    "other": "{@count} items."
                  },
                  "@too_many": { "params": ["orderId"] }
                }
              }
            }
            """;

        const string arJson = """
            {
              "errors": {
                "duplicate_reference": "الطلب {existingOrderId} موجود بالفعل.",
                "too_many": {
                  "one": "عنصر للطلب {orderId}.",
                  "two": "عنصران للطلب {orderId}.",
                  "few": "{@count} عناصر للطلب {orderId}.",
                  "many": "{@count} عنصراً للطلب {orderId}.",
                  "other": "{@count} عنصر للطلب {orderId}."
                }
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [(_EnPath, enJson), (_ArPath, arJson)]
        );

        diagnostics.Select(d => d.Id).Should().Equal("HRESX005", "HRESX005");
    }

    [Fact]
    public void should_avoid_orphan_warning_on_invalid_metadata_and_support_kind_named_entries()
    {
        const string invalidMetadataEn = """
            {
              "name": "Order",
              "errors": {
                "conflict": {
                  "duplicate_reference": "Duplicate.",
                  "@duplicate_reference": { "params": [] }
                }
              }
            }
            """;

        var (_, _, invalidDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles:
            [
                (_EnPath, invalidMetadataEn),
                (_ArPath, """{ "errors": { "duplicate_reference": "مكرر." } }"""),
            ]
        );
        invalidDiags.Select(d => d.Id).Should().Equal("HRESX019");

        const string kindNamedEn = """
            {
              "name": "Order",
              "errors": {
                "conflict": {
                  "conflict": "Conflict.",
                  "@conflict": { "params": ["existingOrderId"] }
                }
              }
            }
            """;

        var (_, _, validDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [(_EnPath, kindNamedEn), (_ArPath, """{ "errors": { "conflict": "تعارض." } }""")]
        );
        validDiags.Should().BeEmpty();

        var (_, _, repeatedKindDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles:
            [
                (_EnPath, kindNamedEn),
                (_ArPath, """{ "errors": { "conflict": { "conflict": "تعارض." } } }"""),
            ]
        );
        repeatedKindDiags.Select(d => d.Id).Should().Equal("HRESX018");
    }

    [Fact]
    public void should_emit_private_backing_helper_when_partial_override_exists_for_wire_only_entry()
    {
        const string enJson = """
            {
              "name": "Order",
              "prefix": "order",
              "namespace": "OverrideWireDemo",
              "errors": {
                "conflict": {
                  "duplicate_reference": "An order with this reference already exists.",
                  "@duplicate_reference": {
                    "params": ["existingOrderId"]
                  }
                }
              }
            }
            """;

        const string partialOverride = """
            using System;
            using Headless.Primitives;

            namespace OverrideWireDemo;

            public static partial class OrderErrors
            {
                public static ConflictError DuplicateReference(Guid existingOrderId) =>
                    _DuplicateReference(existingOrderId);
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles: [(_EnPath, enJson)],
            csharpSources: [("/proj/OrderErrors.cs", partialOverride)]
        );

        var orderErrors = loaded.Assembly.GetType("OverrideWireDemo.OrderErrors", throwOnError: true)!;
        var method = orderErrors.GetMethod("DuplicateReference", [typeof(Guid)])!;
        var id = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

        var error = (ConflictError)method.Invoke(null, [id])!;
        error.Code.Should().Be("order:duplicate_reference");
        error.Message.Should().Be("An order with this reference already exists.");
        error.Params!["existingOrderId"].Should().Be(id);
    }

    [Fact]
    public void should_report_existing_message_diagnostics_for_entries_with_metadata()
    {
        const string enJson = """
            {
              "name": "Order",
              "errors": {
                "conflict": {
                  "empty_msg": "   ",
                  "@empty_msg": { "params": ["existingOrderId"] },
                  "bad_placeholder": "Bad {0}.",
                  "@bad_placeholder": { "params": ["existingOrderId"] }
                }
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(additionalFiles: [(_EnPath, enJson)]);

        diagnostics.Select(d => d.Id).Should().BeEquivalentTo("HRESX007", "HRESX006");
    }

    [Fact]
    public void should_localize_plural_error_with_wire_only_params_without_requiring_wire_only_param()
    {
        const string enJson = """
            {
              "name": "Order",
              "prefix": "order",
              "namespace": "PluralLocalizerWireDemo",
              "errors": {
                "validation": {
                  "captured_plural": {
                    "$plural": "@count",
                    "one": "Only 1 item allowed.",
                    "other": "Only {@count} items allowed."
                  },
                  "@captured_plural": {
                    "params": ["orderId"]
                  },
                  "uncaptured_plural": {
                    "$plural": "count",
                    "other": "Only {count} items allowed."
                  },
                  "@uncaptured_plural": {
                    "params": ["orderId"]
                  }
                }
              }
            }
            """;

        const string arJson = """
            {
              "errors": {
                "captured_plural": {
                  "one": "عنصر واحد فقط.",
                  "other": "{@count} عناصر فقط."
                },
                "uncaptured_plural": {
                  "other": "{count} عناصر فقط."
                }
              }
            }
            """;

        const string localizerSource = """
            using Headless.Primitives;

            namespace PluralLocalizerWireDemo;

            [GenerateErrorLocalizer(typeof(OrderErrors))]
            public sealed partial class OrderErrorLocalizer;
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles: [(_EnPath, enJson), (_ArPath, arJson)],
            csharpSources: [("/proj/OrderErrorLocalizer.cs", localizerSource)]
        );

        var localizerType = loaded.Assembly.GetType("PluralLocalizerWireDemo.OrderErrorLocalizer", throwOnError: true)!;
        var localizer = (IErrorDescriptionLocalizer)Activator.CreateInstance(localizerType)!;

        var originalUi = CultureInfo.CurrentUICulture;
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

            localizer
                .Localize(new ValidationError("order:captured_plural", "fallback", ("count", 3)))
                .Should()
                .Be("3 عناصر فقط.");

            localizer
                .Localize(new ValidationError("order:uncaptured_plural", "fallback", ("orderId", "ord-1")))
                .Should()
                .BeNull();
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUi;
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Theory]
    [InlineData("""{ "dup": "D.", "@dup": { "params": ["id"] } }""")]
    [InlineData("""{ "conflic": { "dup": "D.", "@dup": { "params": ["id"] } } }""")]
    [InlineData("""{ "payment": { "dup": "D.", "@dup": { "params": ["id"] } } }""")]
    public void should_report_only_HRESX016_when_a_misplaced_entry_also_has_metadata(string errorsJson)
    {
        var enJson = $$"""{ "name": "Order", "errors": {{errorsJson}} }""";

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(additionalFiles: [(_EnPath, enJson)]);

        diagnostics.Select(d => d.Id).Should().Equal("HRESX016");
    }

    [Fact]
    public void should_report_HRESX009_when_metadata_is_nested_inside_a_translated_plural_including_kind_named_entries()
    {
        const string enJson = """
            {
              "name": "Order",
              "errors": {
                "conflict": {
                  "conflict": { "$plural": "@n", "one": "1.", "other": "{@n}." },
                  "items": { "$plural": "@n", "one": "1.", "other": "{@n}." }
                }
              }
            }
            """;

        const string arJson = """
            {
              "errors": {
                "conflict": { "other": "{@n}.", "@conflict": { "params": ["id"] } },
                "items": { "other": "{@n}.", "@items": { "params": ["id"] } }
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [(_EnPath, enJson), (_ArPath, arJson)]
        );

        diagnostics.Select(d => d.Id).Should().Equal("HRESX009", "HRESX009");
    }

    [Fact]
    public void should_not_add_extra_HRESX019_when_metadata_targets_a_rejected_entry_and_handle_repeated_kinds_with_metadata()
    {
        const string badValueEn = """
            { "name": "Order", "errors": { "conflict": { "limit": 5, "@limit": { "params": ["id"] } } } }
            """;
        var (_, _, badValueDiags) = ResourceGeneratorTestHarness.RunGenerator(additionalFiles: [(_EnPath, badValueEn)]);
        badValueDiags.Select(d => d.Id).Should().Equal("HRESX001");

        const string groupInKindEn = """
            {
              "name": "Order",
              "errors": {
                "conflict": {
                  "payment": { "declined": "Declined." },
                  "@payment": { "params": ["id"] }
                }
              }
            }
            """;
        var (_, _, groupInKindDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [(_EnPath, groupInKindEn)]
        );
        groupInKindDiags.Select(d => d.Id).Should().Equal("HRESX017");

        const string repeatedKindEn = """
            {
              "name": "Order",
              "errors": {
                "conflict": {
                  "conflict": "Conflict.",
                  "@conflict": { "params": ["id"] }
                }
              }
            }
            """;
        const string repeatedKindAr = """
            {
              "errors": {
                "conflict": {
                  "conflict": "تعارض.",
                  "@conflict": { "params": ["id"] }
                }
              }
            }
            """;
        var (_, _, repeatedDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [(_EnPath, repeatedKindEn), (_ArPath, repeatedKindAr)]
        );
        repeatedDiags.Select(d => d.Id).Should().BeEquivalentTo("HRESX018", "HRESX019");
    }

    [Fact]
    public void should_report_HRESX019_for_regional_and_nested_group_translation_metadata_and_cross_file_orphan_metadata()
    {
        const string enJson = """
            {
              "name": "Order",
              "errors": {
                "payment": {
                  "conflict": {
                    "dup": "Dup.",
                    "@dup": { "params": ["id"] }
                  }
                }
              }
            }
            """;
        const string arJson = """
            {
              "errors": {
                "payment": {
                  "dup": "مكرر.",
                  "@dup": { "params": ["id"] }
                }
              }
            }
            """;
        const string arEgJson = """
            {
              "errors": {
                "payment": {
                  "@dup": { "params": ["id"] }
                }
              }
            }
            """;

        var (_, _, localeDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [(_EnPath, enJson), (_ArPath, arJson), (_ArEgPath, arEgJson)]
        );
        localeDiags.Select(d => d.Id).Should().Equal("HRESX019", "HRESX019");

        // Two partial catalogs sharing a class: metadata in one cannot bind to an entry in the other.
        const string catalogA = """
            { "name": "Order", "namespace": "SharedNs", "errors": { "conflict": { "first": "First." } } }
            """;
        const string catalogB = """
            { "name": "Order", "namespace": "SharedNs", "errors": { "conflict": { "second": "Second.", "@first": { "params": ["id"] } } } }
            """;
        var (_, _, crossFileDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/A/Order.en.res.json", catalogA), ("/proj/B/Order.en.res.json", catalogB)]
        );
        crossFileDiags.Select(d => d.Id).Should().Equal("HRESX019");
    }

    [Fact]
    public void should_compile_generate_error_localizer_alongside_partial_override_of_wire_only_entry()
    {
        const string enJson = """
            {
              "name": "Order",
              "prefix": "order",
              "namespace": "OverrideLocalizerDemo",
              "errors": {
                "conflict": {
                  "duplicate_reference": "Duplicate reference.",
                  "@duplicate_reference": { "params": ["existingOrderId"] },
                  "other_error": "Other error.",
                  "@other_error": { "params": ["reason"] }
                }
              }
            }
            """;

        const string arJson = """
            {
              "errors": {
                "duplicate_reference": "مرجع مكرر.",
                "other_error": "خطأ آخر."
              }
            }
            """;

        const string source = """
            using System;
            using Headless.Primitives;

            namespace OverrideLocalizerDemo;

            public static partial class OrderErrors
            {
                public static ConflictError DuplicateReference(Guid existingOrderId) =>
                    _DuplicateReference(existingOrderId);
            }

            [GenerateErrorLocalizer(typeof(OrderErrors))]
            public sealed partial class OrderErrorLocalizer;
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles: [(_EnPath, enJson), (_ArPath, arJson)],
            csharpSources: [("/proj/OrderOverrides.cs", source)]
        );

        var localizerType = loaded.Assembly.GetType("OverrideLocalizerDemo.OrderErrorLocalizer", throwOnError: true)!;
        var localizer = (IErrorDescriptionLocalizer)Activator.CreateInstance(localizerType)!;

        var originalUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
            localizer.Localize(new ConflictError("order:other_error", "fb")).Should().Be("خطأ آخر.");
            // Overridden entry is excluded from localizer as usual.
            localizer.Localize(new ConflictError("order:duplicate_reference", "fb")).Should().BeNull();
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUi;
        }
    }
}
