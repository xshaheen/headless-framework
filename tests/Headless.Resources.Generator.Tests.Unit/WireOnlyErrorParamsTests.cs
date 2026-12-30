// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Reflection;
using Headless.Api;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Tests.Helpers;

namespace Tests;

/// <summary>Covers structured wire-only <c>$params</c> declarations on neutral error catalog entries.</summary>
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
                  "duplicate_reference": {
                    "$params": ["existingOrderId"],
                    "message": "An order with this reference already exists."
                  }
                }
              }
            }
            """;

        const string arJson = """
            {
              "errors": {
                "duplicate_reference": "يوجد طلب بهذا المرجع بالفعل."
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
                  "quota_exceeded": {
                    "$params": ["existing_order_id", "tier"],
                    "message": "Limit {@limit} exceeded for {scope}."
                  }
                },
                "rate_limited": {
                  "throttled_client": {
                    "$params": ["clientId"],
                    "message": "Too many requests."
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

        // Template placeholders first (limit, scope), then wire-only $params (existingOrderId, tier), then uiCulture, formatCulture.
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
                    "$params": ["orderId", "maxAllowed"],
                    "one": "Only 1 item is allowed for {category}.",
                    "other": "At most {@count} items are allowed for {category}."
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
                  "reserved": {
                    "$params": ["uiCulture", "retryAfter", "event"],
                    "message": "Reserved."
                  },
                  "reserved_with_format": {
                    "$params": ["formatCulture"],
                    "message": "Wait {wait}."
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
                  "duplicate_reference": {
                    "$params": ["existingOrderId"],
                    "message": "An order with this reference already exists."
                  },
                  "limit_reached": {
                    "$params": ["existingOrderId"],
                    "message": "Limit {@limit} reached."
                  },
                  "uncaptured_with_wire": {
                    "$params": ["existingOrderId"],
                    "message": "Uncaptured {scope}."
                  }
                },
                "rate_limited": {
                  "throttled": {
                    "$params": ["clientId"],
                    "message": "Rate limited."
                  },
                  "throttled_plural": {
                    "$plural": "@attempts",
                    "$params": ["clientId"],
                    "one": "1 attempt made.",
                    "other": "{@attempts} attempts made."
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

            // Hybrid rate-limited plural entry with {@attempts} + wire-only $params localizes without clientId in Params.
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
    [InlineData("""{ "$params": "id", "message": "Dup." }""", "non-empty array of parameter name strings")]
    [InlineData("""{ "$params": [], "message": "Dup." }""", "non-empty array of parameter name strings")]
    [InlineData("""{ "$params": [123], "message": "Dup." }""", "'$params' elements must be strings.")]
    [InlineData("""{ "$params": [""], "message": "Dup." }""", "is not a valid identifier.")]
    [InlineData("""{ "$params": ["123bad"], "message": "Dup." }""", "is not a valid identifier.")]
    [InlineData("""{ "$params": ["_"], "message": "Dup." }""", "is not a valid identifier.")]
    [InlineData("""{ "$params": ["@orderId"], "message": "Dup." }""", "Remove '@' from '@orderId'")]
    [InlineData("""{ "$params": ["orderId", "orderId"], "message": "Dup." }""", "Duplicate parameter 'orderId'")]
    [InlineData(
        """{ "$params": ["order_id", "orderId"], "message": "Dup." }""",
        "collide on wire parameter name 'orderId'"
    )]
    [InlineData(
        """{ "$params": ["orderid", "orderId"], "message": "Dup." }""",
        "collide on wire parameter name 'orderId'"
    )]
    [InlineData(
        """{ "$params": ["limit"], "message": "Limit {limit} reached." }""",
        "use '{@limit}' in the message instead"
    )]
    [InlineData("""{ "$params": ["limit"], "message": "Limit {@limit} reached." }""", "already captured by '{@limit}'")]
    [InlineData(
        """{ "$params": ["orderid"], "message": "Order {orderId}." }""",
        "use '{@orderId}' in the message instead"
    )]
    [InlineData("""{ "$params": ["id"] }""", "must define a string 'message' property")]
    [InlineData("""{ "$params": ["id"], "message": 42 }""", "'message' must be a string.")]
    [InlineData("""{ "$params": ["id"], "message": "Dup.", "extra": "bad" }""", "Unknown property 'extra'")]
    [InlineData(
        """{ "$plural": "count", "$params": ["count"], "other": "{count}." }""",
        "use '\"$plural\": \"@count\"' instead"
    )]
    [InlineData(
        """{ "$plural": "@count", "$params": ["count"], "other": "{@count}." }""",
        "already captured by '$plural' ('@count')"
    )]
    [InlineData(
        """{ "$plural": "count", "$params": ["id"], "message": "Bad.", "other": "{count}." }""",
        "'message' cannot be combined with '$plural'"
    )]
    [InlineData(
        """{ "$plural": "count", "$params": ["item"], "one": "One {item}.", "other": "{count} items." }""",
        "use '{@item}' in the message instead"
    )]
    public void should_report_HRESX019_for_invalid_params_declarations(string entryJson, string expectedMessage)
    {
        var enJson = $$"""
            {
              "name": "Order",
              "errors": {
                "conflict": {
                  "duplicate_reference": {{entryJson}}
                }
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(additionalFiles: [(_EnPath, enJson)]);

        diagnostics
            .Should()
            .Contain(d => string.Equals(d.Id, "HRESX019", StringComparison.Ordinal))
            .Which.GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain(expectedMessage);
        diagnostics
            .Where(d => string.Equals(d.Id, "HRESX019", StringComparison.Ordinal))
            .Should()
            .AllSatisfy(d => d.Severity.Should().Be(DiagnosticSeverity.Error));
    }

    [Fact]
    public void should_report_HRESX019_when_params_is_used_outside_errors_section()
    {
        const string enJson = """
            {
              "name": "Order",
              "messages": {
                "saved": {
                  "$params": ["orderId"],
                  "message": "Saved."
                }
              },
              "text": {
                "items": {
                  "$plural": "count",
                  "$params": ["orderId"],
                  "other": "{count} items."
                }
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(additionalFiles: [(_EnPath, enJson)]);

        diagnostics.Where(d => string.Equals(d.Id, "HRESX019", StringComparison.Ordinal)).Should().HaveCount(2);

        const string validNeutral = """
            {
              "name": "Order",
              "messages": {
                "saved": "Saved."
              },
              "text": {
                "items": {
                  "$plural": "count",
                  "other": "{count} items."
                }
              }
            }
            """;
        const string badSibling = """
            {
              "messages": {
                "saved": {
                  "$params": ["orderId"],
                  "message": "تم الحفظ."
                }
              },
              "text": {
                "items": {
                  "$params": ["orderId"],
                  "other": "{count} عناصر."
                }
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
    public void should_report_HRESX019_when_translation_declares_params()
    {
        const string enJson = """
            {
              "name": "Order",
              "errors": {
                "conflict": {
                  "duplicate_reference": {
                    "$params": ["existingOrderId"],
                    "message": "An order with this reference already exists."
                  },
                  "too_many": {
                    "$plural": "@count",
                    "$params": ["orderId"],
                    "other": "{@count} items."
                  }
                }
              }
            }
            """;

        const string arJson = """
            {
              "errors": {
                "duplicate_reference": {
                  "$params": ["existingOrderId"],
                  "message": "يوجد طلب بالفعل."
                },
                "too_many": {
                  "$params": ["orderId"],
                  "other": "{@count} عناصر."
                }
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [(_EnPath, enJson), (_ArPath, arJson)]
        );

        diagnostics.Select(d => d.Id).Should().Equal("HRESX019", "HRESX019");
    }

    [Fact]
    public void should_report_HRESX005_when_translation_interpolates_a_wire_only_param()
    {
        const string enJson = """
            {
              "name": "Order",
              "errors": {
                "conflict": {
                  "duplicate_reference": {
                    "$params": ["existingOrderId"],
                    "message": "An order with this reference already exists."
                  },
                  "too_many": {
                    "$plural": "@count",
                    "$params": ["orderId"],
                    "other": "{@count} items."
                  }
                }
              }
            }
            """;

        const string arJson = """
            {
              "errors": {
                "duplicate_reference": "الطلب {existingOrderId} موجود بالفعل.",
                "too_many": {
                  "other": "{@count} عناصر للطلب {orderId}."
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
    public void should_report_HRESX016_for_params_entry_without_error_kind_and_avoid_orphan_warning_on_invalid_params()
    {
        const string missingKindEn = """
            {
              "name": "Order",
              "errors": {
                "duplicate_reference": {
                  "$params": ["existingOrderId"],
                  "message": "Duplicate."
                }
              }
            }
            """;

        var (_, _, missingKindDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles:
            [
                (_EnPath, missingKindEn),
                (_ArPath, """{ "errors": { "duplicate_reference": "مكرر." } }"""),
            ]
        );

        missingKindDiags.Select(d => d.Id).Should().Equal("HRESX016");

        const string invalidParamsEn = """
            {
              "name": "Order",
              "errors": {
                "conflict": {
                  "duplicate_reference": {
                    "$params": [],
                    "message": "Duplicate."
                  }
                }
              }
            }
            """;

        var (_, _, invalidParamsDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles:
            [
                (_EnPath, invalidParamsEn),
                (_ArPath, """{ "errors": { "duplicate_reference": "مكرر." } }"""),
            ]
        );

        invalidParamsDiags.Select(d => d.Id).Should().Equal("HRESX019");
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
                  "duplicate_reference": {
                    "$params": ["existingOrderId"],
                    "message": "An order with this reference already exists."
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
    public void should_handle_kind_named_entry_with_params_and_distinguish_HRESX018_from_HRESX019()
    {
        const string enJson = """
            {
              "name": "Order",
              "errors": {
                "conflict": {
                  "conflict": {
                    "$params": ["existingOrderId"],
                    "message": "Conflict."
                  }
                }
              }
            }
            """;

        var (_, _, validDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [(_EnPath, enJson), (_ArPath, """{ "errors": { "conflict": "تعارض." } }""")]
        );
        validDiags.Should().BeEmpty();

        var (_, _, repeatedKindDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles:
            [
                (_EnPath, enJson),
                (_ArPath, """{ "errors": { "conflict": { "conflict": "تعارض." } } }"""),
            ]
        );
        repeatedKindDiags.Select(d => d.Id).Should().Equal("HRESX018");

        var (_, _, translationParamsDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles:
            [
                (_EnPath, enJson),
                (_ArPath, """{ "errors": { "conflict": { "$params": ["existingOrderId"], "message": "تعارض." } } }"""),
            ]
        );
        translationParamsDiags.Select(d => d.Id).Should().Equal("HRESX019");

        var (_, _, strippedParamsDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [(_EnPath, enJson), (_ArPath, """{ "errors": { "conflict": { "message": "تعارض." } } }""")]
        );
        strippedParamsDiags.Select(d => d.Id).Should().Equal("HRESX001");
    }

    [Fact]
    public void should_keep_plain_message_and_params_groups_valid_in_messages_and_text_sections()
    {
        const string enJson = """
            {
              "name": "Order",
              "namespace": "PlainGroupDemo",
              "messages": {
                "email": {
                  "message": "Sent.",
                  "params": "Configured."
                }
              },
              "text": {
                "email": {
                  "message": "Body text",
                  "params": "Parameters"
                }
              }
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(additionalFiles: [(_EnPath, enJson)]);

        var msgEmail = loaded.Assembly.GetType("PlainGroupDemo.OrderMessages+Email", throwOnError: true)!;
        var textEmail = loaded.Assembly.GetType("PlainGroupDemo.OrderText+Email", throwOnError: true)!;

        ((MessageDescriptor)msgEmail.GetMethod("Message")!.Invoke(null, [null])!).Description.Should().Be("Sent.");
        ((MessageDescriptor)msgEmail.GetMethod("Params")!.Invoke(null, [null])!).Description.Should().Be("Configured.");
        ((string)textEmail.GetMethod("Message")!.Invoke(null, [null])!).Should().Be("Body text");
        ((string)textEmail.GetMethod("Params")!.Invoke(null, [null])!).Should().Be("Parameters");
    }

    [Fact]
    public void should_report_existing_message_diagnostics_inside_params_entry_and_HRESX017_without_dollar_params()
    {
        const string emptyMsgEn = """
            {
              "name": "Order",
              "errors": {
                "conflict": {
                  "empty_msg": {
                    "$params": ["existingOrderId"],
                    "message": "   "
                  },
                  "bad_placeholder": {
                    "$params": ["existingOrderId"],
                    "message": "Bad {0}."
                  },
                  "missing_directive": {
                    "message": "Missing directive."
                  }
                }
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(additionalFiles: [(_EnPath, emptyMsgEn)]);

        diagnostics.Select(d => d.Id).Should().BeEquivalentTo("HRESX007", "HRESX006", "HRESX017");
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
                    "$params": ["orderId"],
                    "one": "Only 1 item allowed.",
                    "other": "Only {@count} items allowed."
                  },
                  "uncaptured_plural": {
                    "$plural": "count",
                    "$params": ["orderId"],
                    "other": "Only {count} items allowed."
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
}
