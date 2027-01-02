// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Reflection;
using Headless.Api;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Tests.Helpers;

namespace Tests;

/// <summary>Covers typed <c>@&lt;key&gt;.params</c> declarations, wire-only and nullable params, and the internal <c>__Format</c> localizer helper.</summary>
public sealed class WireOnlyErrorParamsTests : TestBase
{
    private const string _EnPath = "/proj/Orders.en.res.json";
    private const string _ArPath = "/proj/Orders.ar.res.json";
    private const string _ArEgPath = "/proj/Orders.ar-EG.res.json";

    [Theory]
    [InlineData("OrderErrors+Codes", "Captured", "limit,owner,note,extra")]
    [InlineData("OrderErrors+Codes", "TooMany", "count")]
    [InlineData("OrderErrors+Codes", "Plain", "")]
    [InlineData("OrderErrors+Codes", "Bare", "")]
    [InlineData("OrderErrors+Codes+Payment", "Declined", "reason")]
    [InlineData("OrderMessages+Codes", "Shipped", null)]
    public void should_name_the_declared_params_on_each_error_code(string type, string name, string? expected)
    {
        const string json = """
            {
              "name": "Order",
              "prefix": "order",
              "namespace": "DeclaredDemo",
              "errors": {
                "conflict": {
                  "captured": "The limit is {@limit}.",
                  "@captured": {
                    "params": { "@limit": "int", "@owner": "string", "@note": "string?", "@extra": "any" }
                  },
                  "too_many": { "$plural": "@count", "one": "One order.", "other": "{count} orders." },
                  "plain": "The total is {amount}.",
                  "bare": "The order is closed."
                },
                "payment": {
                  "conflict": {
                    "declined": "Declined.",
                    "@declined": { "params": { "@Reason": "string" } }
                  }
                }
              },
              "messages": { "shipped": "The order is on its way." }
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(additionalFiles: [(_EnPath, json)]);

        var declared = loaded
            .Assembly.GetType($"DeclaredDemo.{type}", throwOnError: true)!
            .GetField(name)!
            .GetCustomAttribute<ResourceCatalogParamsAttribute>();

        (declared is null ? null : string.Join(',', declared.Names)).Should().Be(expected);
    }

    [Fact]
    public void should_generate_typed_wire_only_params_without_interpolating_them_into_message()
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
                    "params": { "@existingOrderId": "Guid" }
                  },
                  "@metadata_first": {
                    "params": { "@reference": "string" }
                  },
                  "metadata_first": "Metadata declared before its entry."
                },
                "payment": {
                  "conflict": {
                    "duplicate_charge": "A charge with this key already exists.",
                    "@duplicate_charge": {
                      "params": { "@existingChargeId": "string" }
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

        // Concrete scalar type -> non-generic method; no template placeholders -> no formatCulture parameter.
        method.IsGenericMethodDefinition.Should().BeFalse();
        var parameters = method.GetParameters();
        parameters.Should().HaveCount(2);
        parameters[0].Name.Should().Be("existingOrderId");
        parameters[0].ParameterType.Should().Be<Guid>();
        parameters[1].Name.Should().Be("uiCulture");
        parameters[1].HasDefaultValue.Should().BeTrue();

        var existingId = Guid.Parse("11111111-2222-3333-4444-555555555555");

        var enError = (ConflictError)method.Invoke(null, [existingId, CultureInfo.GetCultureInfo("en-US")])!;
        enError.Code.Should().Be("order:duplicate_reference");
        enError.Message.Should().Be("An order with this reference already exists.");
        enError
            .Params.Should()
            .ContainSingle()
            .Which.Should()
            .Be(new KeyValuePair<string, object?>("existingOrderId", existingId));

        var arError = (ConflictError)method.Invoke(null, [existingId, CultureInfo.GetCultureInfo("ar-SA")])!;
        arError.Message.Should().Be("يوجد طلب بهذا المرجع بالفعل.");
        arError.Params.Should().ContainKey("existingOrderId").WhoseValue.Should().Be(existingId);

        var arEgError = (ConflictError)method.Invoke(null, [existingId, CultureInfo.GetCultureInfo("ar-EG")])!;
        arEgError.Message.Should().Be("في طلب بنفس المرجع موجود فعلاً.");
        arEgError.Params.Should().ContainKey("existingOrderId").WhoseValue.Should().Be(existingId);

        // @<key> declared before <key> works identically.
        var metadataFirst = orderErrors
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => string.Equals(m.Name, "MetadataFirst", StringComparison.Ordinal));
        metadataFirst.IsGenericMethodDefinition.Should().BeFalse();
        var firstErr = (ConflictError)metadataFirst.Invoke(null, ["REF-1", CultureInfo.GetCultureInfo("en")])!;
        firstErr.Params!["reference"].Should().Be("REF-1");

        // Nested group error with @<key> metadata.
        var payment = orderErrors.GetNestedType("Payment", BindingFlags.Public)!;
        var chargeMethod = payment
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => string.Equals(m.Name, "DuplicateCharge", StringComparison.Ordinal));
        var chargeErr = (ConflictError)chargeMethod.Invoke(null, ["chg-1", CultureInfo.GetCultureInfo("ar")])!;
        chargeErr.Code.Should().Be("order:payment:duplicate_charge");
        chargeErr.Message.Should().Be("يوجد خصم بهذا المفتاح بالفعل.");
        chargeErr.Params!["existingChargeId"].Should().Be("chg-1");
    }

    [Fact]
    public void should_support_all_closed_scalar_types_any_escape_hatch_and_nullable_wire_only_params_after_retry_after()
    {
        const string enJson = """
            {
              "name": "Scalar",
              "prefix": "scalar",
              "namespace": "ScalarDemo",
              "errors": {
                "conflict": {
                  "all_types": "Count {@count} ratio {@ratio:0.##}.",
                  "@all_types": {
                    "params": {
                      "@count": "int",
                      "@ratio": "double",
                      "@name": "string",
                      "@active": "bool",
                      "@total": "long",
                      "@amount": "decimal",
                      "@id": "Guid",
                      "@effectiveOn": "DateOnly",
                      "@createdAt": "DateTimeOffset",
                      "@duration": "TimeSpan",
                      "@extra": "any",
                      "@expiresAt": "DateTimeOffset?",
                      "@hint": "string?"
                    }
                  }
                },
                "rate_limited": {
                  "throttled": "Limit {@limit} reached.",
                  "@throttled": {
                    "params": {
                      "@limit": "int",
                      "@clientId": "Guid",
                      "@resetAt": "DateTimeOffset?",
                      "@reason": "string?"
                    }
                  }
                }
              }
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(additionalFiles: [(_EnPath, enJson)]);

        var scalarErrors = loaded.Assembly.GetType("ScalarDemo.ScalarErrors", throwOnError: true)!;

        // Only 'any' (@extra) remains a generic type parameter.
        var allTypes = scalarErrors.GetMethod("AllTypes")!;
        allTypes.GetGenericArguments().Select(t => t.Name).Should().Equal("TExtra");
        var allParams = allTypes.GetParameters();
        allParams
            .Select(p => (p.Name, p.ParameterType, p.HasDefaultValue))
            .Should()
            .Equal(
                ("count", typeof(int), false),
                ("ratio", typeof(double), false),
                ("name", typeof(string), false),
                ("active", typeof(bool), false),
                ("total", typeof(long), false),
                ("amount", typeof(decimal), false),
                ("id", typeof(Guid), false),
                ("effectiveOn", typeof(DateOnly), false),
                ("createdAt", typeof(DateTimeOffset), false),
                ("duration", typeof(TimeSpan), false),
                ("extra", allTypes.GetGenericArguments()[0], false),
                ("expiresAt", typeof(DateTimeOffset?), true),
                ("hint", typeof(string), true),
                ("uiCulture", typeof(CultureInfo), true),
                ("formatCulture", typeof(CultureInfo), true)
            );

        // Rate-limited entry places optional nullable wire-only params AFTER required retryAfter and BEFORE uiCulture (no CS1737).
        var throttled = scalarErrors.GetMethod("Throttled")!;
        throttled.IsGenericMethodDefinition.Should().BeFalse();
        throttled
            .GetParameters()
            .Select(p => (p.Name, p.ParameterType, p.HasDefaultValue))
            .Should()
            .Equal(
                ("limit", typeof(int), false),
                ("clientId", typeof(Guid), false),
                ("retryAfter", typeof(TimeSpan), false),
                ("resetAt", typeof(DateTimeOffset?), true),
                ("reason", typeof(string), true),
                ("uiCulture", typeof(CultureInfo), true),
                ("formatCulture", typeof(CultureInfo), true)
            );

        var clientId = Guid.Parse("22222222-3333-4444-5555-666666666666");
        var err = (RateLimitedError)
            throttled.Invoke(
                null,
                [10, clientId, TimeSpan.FromSeconds(30), null, "burst", CultureInfo.InvariantCulture, null]
            )!;
        err.Message.Should().Be("Limit 10 reached.");
        err.RetryAfter.Should().Be(TimeSpan.FromSeconds(30));
        err.Params!["limit"].Should().Be(10);
        err.Params["clientId"].Should().Be(clientId);
        err.Params["resetAt"].Should().BeNull();
        err.Params["reason"].Should().Be("burst");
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
                    "params": {
                      "@limit": "int",
                      "@existing_order_id": "string",
                      "@tier": "string"
                    }
                  }
                },
                "rate_limited": {
                  "throttled_client": "Too many requests.",
                  "@throttled_client": {
                    "params": { "@clientId": "string" }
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
        // Only plain {scope} is generic.
        var quotaMethod = orderErrors
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => string.Equals(m.Name, "QuotaExceeded", StringComparison.Ordinal));
        quotaMethod.GetGenericArguments().Select(t => t.Name).Should().Equal("TScope");
        quotaMethod
            .GetParameters()
            .Select(p => p.Name)
            .Should()
            .Equal("limit", "scope", "existingOrderId", "tier", "uiCulture", "formatCulture");

        var quota = (ConflictError)
            quotaMethod
                .MakeGenericMethod(typeof(string))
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

        // Rate-limited wire-only entry: clientId, retryAfter, uiCulture (no formatCulture, non-generic).
        var throttledMethod = orderErrors
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => string.Equals(m.Name, "ThrottledClient", StringComparison.Ordinal));
        throttledMethod.IsGenericMethodDefinition.Should().BeFalse();
        throttledMethod.GetParameters().Select(p => p.Name).Should().Equal("clientId", "retryAfter", "uiCulture");

        var throttled = (RateLimitedError)
            throttledMethod.Invoke(null, ["client-7", TimeSpan.FromSeconds(45), CultureInfo.GetCultureInfo("ar")])!;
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
                    "params": { "@orderId": "string", "@maxAllowed": "int" }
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
                  "two": "يسمح بعنصرين فقط للفئة {category}.",
                  "few": "يسمح بحد أقصى {@count} عناصر للفئة {category}.",
                  "many": "يسمح بحد أقصى {@count} عنصراً للفئة {category}.",
                  "other": "يسمح بحد أقصى {@count} عنصر للفئة {category}."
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

        method.GetGenericArguments().Select(t => t.Name).Should().Equal("TCategory");
        method
            .GetParameters()
            .Select(p => p.Name)
            .Should()
            .Equal("count", "category", "orderId", "maxAllowed", "uiCulture", "formatCulture");

        var closed = method.MakeGenericMethod(typeof(string));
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
        arOne.Message.Should().Be("يسمح بعنصر واحد فقط للفئة \u2068كتب\u2069.");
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
                    "params": { "@uiCulture": "string", "@retryAfter": "int", "@event": "string?" }
                  },
                  "reserved_with_format": "Wait {wait}.",
                  "@reserved_with_format": {
                    "params": { "@formatCulture": "string" }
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

        method.IsGenericMethodDefinition.Should().BeFalse();
        method
            .GetParameters()
            .Select(p => p.Name)
            .Should()
            .Equal("uiCulture", "retryAfter", "__retryAfter", "event", "__uiCulture");

        var error = (RateLimitedError)
            method.Invoke(null, ["en", 10, TimeSpan.FromSeconds(5), "submit", CultureInfo.InvariantCulture])!;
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
                .MakeGenericMethod(typeof(string))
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
    public void should_localize_concrete_typed_wire_only_and_hybrid_errors_via_internal_format_helper()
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
                    "params": { "@existingOrderId": "Guid" }
                  },
                  "limit_reached": "Limit {@limit} reached.",
                  "@limit_reached": {
                    "params": { "@limit": "int", "@existingOrderId": "Guid", "@expiresAt": "DateTimeOffset?" }
                  },
                  "uncaptured_with_wire": "Uncaptured {scope}.",
                  "@uncaptured_with_wire": {
                    "params": { "@existingOrderId": "Guid" }
                  }
                },
                "rate_limited": {
                  "throttled": "Rate limited.",
                  "@throttled": {
                    "params": { "@clientId": "Guid" }
                  },
                  "throttled_plural": {
                    "$plural": "@attempts",
                    "one": "1 attempt made.",
                    "other": "{@attempts} attempts made."
                  },
                  "@throttled_plural": {
                    "params": { "@clientId": "Guid" }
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
                  "two": "محاولتان.",
                  "few": "{@attempts} محاولات.",
                  "many": "{@attempts} محاولة.",
                  "other": "{@attempts} محاولة."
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

            // Concrete Guid wire-only entry compiles and localizes via __Format even when Params is null.
            localizer
                .Localize(new ConflictError("order:duplicate_reference", "fallback"))
                .Should()
                .Be("يوجد طلب بهذا المرجع بالفعل.");

            // Rate-limited Guid wire-only entry localizes even when Params is null.
            localizer
                .Localize(new RateLimitedError("order:throttled", "fallback", TimeSpan.FromSeconds(10)))
                .Should()
                .Be("تم تقييد المعدل.");

            // Hybrid rate-limited plural entry with {@attempts} + Guid wire-only param localizes without clientId in Params.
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

            // Concrete int + Guid + DateTimeOffset? hybrid entry localizes without CS1503 casts and without wire-only params.
            localizer
                .Localize(new ConflictError("order:limit_reached", "fallback", ("limit", 5)))
                .Should()
                .Be("تم الوصول للحد \u20685\u2069.");

            // Hybrid entry still returns null when required captured template param is missing.
            localizer.Localize(new ConflictError("order:limit_reached", "fallback")).Should().BeNull();

            // Entry with uncaptured template placeholder {scope} is still excluded from localizer.
            localizer
                .Localize(new ConflictError("order:uncaptured_with_wire", "fallback", ("existingOrderId", Guid.Empty)))
                .Should()
                .BeNull();
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUi;
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void should_report_HRESX019_with_exact_json_hint_when_captured_placeholder_lacks_metadata_and_suggest_closest_typo()
    {
        const string missingMetadataEn = """
            {
              "name": "Order",
              "errors": {
                "conflict": {
                  "too_many": "Limit {@limit} reached for {@scope}."
                }
              }
            }
            """;

        var (_, _, missingDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles:
            [
                (_EnPath, missingMetadataEn),
                (_ArPath, """{ "errors": { "too_many": "الحد {@limit} للنطاق {@scope}." } }"""),
            ]
        );
        var missingDiag = missingDiags.Should().ContainSingle().Which;
        missingDiag.Id.Should().Be("HRESX019");
        missingDiag
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("\"@too_many\": { \"params\": { \"@limit\": \"<type>\", \"@scope\": \"<type>\" } }");

        // Typo in @<key>.params suggests closest wire-only name.
        const string typoEn = """
            {
              "name": "Order",
              "errors": {
                "conflict": {
                  "too_many": "Limit {@limit} reached.",
                  "@too_many": {
                    "params": { "@limt": "int" }
                  }
                }
              }
            }
            """;

        var (_, _, typoDiags) = ResourceGeneratorTestHarness.RunGenerator(additionalFiles: [(_EnPath, typoEn)]);
        var typoDiag = typoDiags.Should().ContainSingle().Which;
        typoDiag.Id.Should().Be("HRESX019");
        typoDiag
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("Rename '@limt' to '@limit' or add \"@limit\": \"<type>\" to '@too_many.params'.");
    }

    [Theory]
    [InlineData("""{ "params": { "@limit": "nt" } }""", "Unsupported parameter type 'nt'")]
    [InlineData("""{ "params": { "@limit": 5 } }""", "must specify a scalar type string")]
    [InlineData("""{ "params": { "@limit": "any?" } }""", "Type 'any?' on '@limit' is not valid")]
    [InlineData("""{ "params": { "limit": "int" } }""", "Prefix 'limit' with '@' ('@limit')")]
    public void should_report_only_one_HRESX019_when_a_captured_param_declaration_is_malformed(
        string metadataJson,
        string expectedMessage
    )
    {
        var enJson = $$"""
            {
              "name": "Order",
              "errors": {
                "conflict": {
                  "too_many": "Limit {@limit} reached.",
                  "@too_many": {{metadataJson}}
                }
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(additionalFiles: [(_EnPath, enJson)]);

        var diagnostic = diagnostics.Should().ContainSingle().Which;
        diagnostic.Id.Should().Be("HRESX019");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain(expectedMessage);
    }

    [Fact]
    public void should_compile_partial_catalogs_sharing_format_helpers_and_object_member_names_without_warnings()
    {
        // Two partial catalogs sharing root and nested 'payment' group __Format classes must not trigger CS0579.
        const string catalogA = """
            {
              "name": "Order",
              "prefix": "order_a",
              "namespace": "MergedFormatDemo",
              "errors": {
                "conflict": {
                  "first": "First {@a}.",
                  "@first": { "params": { "@a": "int" } }
                },
                "payment": {
                  "conflict": {
                    "card_failed": "Card {@code}.",
                    "@card_failed": { "params": { "@code": "string" } }
                  }
                }
              }
            }
            """;

        const string catalogB = """
            {
              "name": "Order",
              "prefix": "order_b",
              "namespace": "MergedFormatDemo",
              "errors": {
                "conflict": {
                  "second": "Second {@b}.",
                  "@second": { "params": { "@b": "Guid" } }
                },
                "payment": {
                  "conflict": {
                    "charge_failed": "Charge {@id}.",
                    "@charge_failed": { "params": { "@id": "Guid" } }
                  }
                }
              }
            }
            """;

        var (_, mergedComp, mergedGenDiags) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/A/Order.en.res.json", catalogA), ("/proj/B/Order.en.res.json", catalogB)]
        );
        mergedGenDiags.Should().BeEmpty();
        mergedComp
            .GetDiagnostics(AbortToken)
            .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
            .Should()
            .BeEmpty();

        // Entries named after System.Object members must emit valid `new` modifiers without CS0108 or CS0109 warnings
        // (both 0-param neutral-only wire-only entries and parameterized/translated entries).
        const string objNamesEn = """
            {
              "name": "ObjNames",
              "prefix": "obj",
              "namespace": "ObjNamesDemo",
              "errors": {
                "conflict": {
                  "equals": "Equals {@v}.",
                  "@equals": { "params": { "@v": "int" } },
                  "reference_equals": "RefEq {@v}.",
                  "@reference_equals": { "params": { "@v": "int" } },
                  "to_string": "ToString.",
                  "@to_string": { "params": { "@id": "Guid" } },
                  "get_hash_code": "Hash {@v}.",
                  "@get_hash_code": { "params": { "@v": "int" } },
                  "get_type": "Type.",
                  "@get_type": { "params": { "@id": "Guid" } },
                  "memberwise_clone": "Clone {@v}.",
                  "@memberwise_clone": { "params": { "@v": "int" } }
                }
              }
            }
            """;

        const string objNamesAr = """
            {
              "errors": {
                "equals": "يساوي {@v}.",
                "reference_equals": "مرجع {@v}.",
                "to_string": "نص.",
                "get_hash_code": "تجزئة {@v}.",
                "get_type": "نوع.",
                "memberwise_clone": "نسخ {@v}."
              }
            }
            """;

        // Both neutral-only (0-param __Format.ToString / __Format.GetType) and translated (1-param __ui) compile with zero warnings.
        foreach (
            var files in new (string, string)[][]
            {
                [("/proj/ObjNames.en.res.json", objNamesEn)],
                [("/proj/ObjNames.en.res.json", objNamesEn), ("/proj/ObjNames.ar.res.json", objNamesAr)],
            }
        )
        {
            var (_, objComp, objGenDiags) = ResourceGeneratorTestHarness.RunGenerator(additionalFiles: files);
            objGenDiags.Should().BeEmpty();
            objComp
                .GetDiagnostics(AbortToken)
                .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
                .Should()
                .BeEmpty();
        }
    }

    [Theory]
    [InlineData("\"Dup.\"", "42", "must be a JSON object.")]
    [InlineData("\"Dup.\"", "[]", "must be a JSON object.")]
    [InlineData("\"Dup.\"", "{}", "must define at least one of 'params', 'description', or 'isolate'")]
    [InlineData("\"Dup.\"", """{ "extra": true, "params": { "@id": "Guid" } }""", "Unknown property 'extra'")]
    [InlineData("\"Dup.\"", """{ "$params": { "@id": "Guid" } }""", "Unknown property '$params'")]
    [InlineData("\"Dup.\"", """{ "params": ["id"] }""", "array form is no longer supported")]
    [InlineData("\"Dup.\"", """{ "params": "id" }""", "non-empty JSON object mapping '@name' to a scalar type")]
    [InlineData("\"Dup.\"", """{ "params": {} }""", "non-empty JSON object mapping '@name' to a scalar type")]
    [InlineData("\"Dup.\"", """{ "params": { "orderId": "Guid" } }""", "Prefix 'orderId' with '@' ('@orderId')")]
    [InlineData("\"Dup.\"", """{ "params": { "@": "Guid" } }""", "Parameter key '@' in 'params' is missing a name")]
    [InlineData("\"Dup.\"", """{ "params": { "@123bad": "Guid" } }""", "is not a valid identifier.")]
    [InlineData("\"Dup.\"", """{ "params": { "@_": "Guid" } }""", "is not a valid identifier.")]
    [InlineData("\"Dup.\"", """{ "params": { "@id": 123 } }""", "must specify a scalar type string")]
    [InlineData("\"Dup.\"", """{ "params": { "@id": "OrderId" } }""", "Unsupported parameter type 'OrderId'")]
    [InlineData("\"Dup.\"", """{ "params": { "@id": "any?" } }""", "Type 'any?' on '@id' is not valid")]
    [InlineData(
        "\"Dup.\"",
        """{ "params": { "@order_id": "Guid", "@orderId": "Guid" } }""",
        "collide on wire parameter name 'orderId'"
    )]
    [InlineData(
        "\"Dup.\"",
        """{ "params": { "@orderid": "Guid", "@orderId": "Guid" } }""",
        "collide on wire parameter name 'orderId'"
    )]
    [InlineData(
        "\"Limit {limit} reached.\"",
        """{ "params": { "@limit": "int" } }""",
        "collides with non-captured template placeholder '{limit}'"
    )]
    [InlineData(
        "\"Limit {@limit} reached.\"",
        """{ "params": { "@limit": "int?" } }""",
        "Template placeholder '{@limit}' cannot be nullable ('int?')"
    )]
    [InlineData(
        "\"Order {@orderId}.\"",
        """{ "params": { "@orderid": "Guid" } }""",
        "collides case-insensitively with template placeholder '{@orderId}'"
    )]
    [InlineData(
        """{ "$plural": "count", "one": "1.", "other": "{count}." }""",
        """{ "params": { "@count": "long" } }""",
        "use '\"$plural\": \"@count\"' instead"
    )]
    [InlineData(
        """{ "$plural": "@count", "one": "1.", "other": "{@count}." }""",
        """{ "params": { "@count": "long" } }""",
        "already typed as 'long' by '$plural'"
    )]
    [InlineData(
        """{ "$plural": "count", "one": "One {item}.", "other": "{count} items." }""",
        """{ "params": { "@item": "string" } }""",
        "collides with non-captured template placeholder '{item}'"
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
                "@outside_kind": { "params": { "@id": "Guid" } },
                "conflict": {
                  "duplicate_reference": "Duplicate.",
                  "@missing_entry": { "params": { "@id": "Guid" } },
                  "@": { "params": { "@id": "Guid" } }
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
                "@saved": { "params": { "@orderId": "Guid" } }
              },
              "text": {
                "items": "Items.",
                "@items": { "params": { "@orderId": "Guid" } }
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
                "@saved": { "params": { "@orderId": "Guid" } }
              },
              "text": {
                "items": "عناصر.",
                "@items": { "params": { "@orderId": "Guid" } }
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
                  "@duplicate_reference": { "params": { "@existingOrderId": "Guid" } },
                  "too_many": {
                    "$plural": "@count",
                    "one": "1 item.",
                    "other": "{@count} items."
                  },
                  "@too_many": { "params": { "@orderId": "Guid" } }
                }
              }
            }
            """;

        const string arJson = """
            {
              "errors": {
                "duplicate_reference": "يوجد طلب بالفعل.",
                "@duplicate_reference": { "params": { "@existingOrderId": "Guid" } },
                "too_many": {
                  "one": "عنصر واحد.",
                  "two": "عنصران.",
                  "few": "{@count} عناصر.",
                  "many": "{@count} عنصراً.",
                  "other": "{@count} عنصر."
                },
                "@too_many": { "params": { "@orderId": "Guid" } }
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
                  "@duplicate_reference": { "params": { "@existingOrderId": "Guid" } },
                  "too_many": {
                    "$plural": "@count",
                    "one": "1 item.",
                    "other": "{@count} items."
                  },
                  "@too_many": { "params": { "@orderId": "Guid" } }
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
                  "@duplicate_reference": { "params": {} }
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
                  "@conflict": { "params": { "@existingOrderId": "Guid" } }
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
                    "params": { "@existingOrderId": "Guid" }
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
                  "@empty_msg": { "params": { "@existingOrderId": "Guid" } },
                  "bad_placeholder": "Bad {0}.",
                  "@bad_placeholder": { "params": { "@existingOrderId": "Guid" } }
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
                    "params": { "@orderId": "string" }
                  },
                  "uncaptured_plural": {
                    "$plural": "count",
                    "one": "Only 1 item allowed.",
                    "other": "Only {count} items allowed."
                  },
                  "@uncaptured_plural": {
                    "params": { "@orderId": "string" }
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
                  "two": "عنصران فقط.",
                  "few": "{@count} عناصر فقط.",
                  "many": "{@count} عنصراً فقط.",
                  "other": "{@count} عنصر فقط."
                },
                "uncaptured_plural": {
                  "one": "عنصر واحد فقط.",
                  "two": "عنصران فقط.",
                  "few": "{count} عناصر فقط.",
                  "many": "{count} عنصراً فقط.",
                  "other": "{count} عنصر فقط."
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
    [InlineData("""{ "dup": "D.", "@dup": { "params": { "@id": "Guid" } } }""")]
    [InlineData("""{ "conflic": { "dup": "D.", "@dup": { "params": { "@id": "Guid" } } } }""")]
    [InlineData("""{ "payment": { "dup": "D.", "@dup": { "params": { "@id": "Guid" } } } }""")]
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
                "conflict": { "other": "{@n}.", "@conflict": { "params": { "@id": "Guid" } } },
                "items": { "other": "{@n}.", "@items": { "params": { "@id": "Guid" } } }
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
            { "name": "Order", "errors": { "conflict": { "limit": 5, "@limit": { "params": { "@id": "Guid" } } } } }
            """;
        var (_, _, badValueDiags) = ResourceGeneratorTestHarness.RunGenerator(additionalFiles: [(_EnPath, badValueEn)]);
        badValueDiags.Select(d => d.Id).Should().Equal("HRESX001");

        const string groupInKindEn = """
            {
              "name": "Order",
              "errors": {
                "conflict": {
                  "payment": { "declined": "Declined." },
                  "@payment": { "params": { "@id": "Guid" } }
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
                  "@conflict": { "params": { "@id": "Guid" } }
                }
              }
            }
            """;
        const string repeatedKindAr = """
            {
              "errors": {
                "conflict": {
                  "conflict": "تعارض.",
                  "@conflict": { "params": { "@id": "Guid" } }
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
                    "@dup": { "params": { "@id": "Guid" } }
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
                  "@dup": { "params": { "@id": "Guid" } }
                }
              }
            }
            """;
        const string arEgJson = """
            {
              "errors": {
                "payment": {
                  "@dup": { "params": { "@id": "Guid" } }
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
            { "name": "Order", "namespace": "SharedNs", "errors": { "conflict": { "second": "Second.", "@first": { "params": { "@id": "Guid" } } } } }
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
                  "@duplicate_reference": { "params": { "@existingOrderId": "Guid" } },
                  "other_error": "Other error.",
                  "@other_error": { "params": { "@reason": "string" } }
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
            CultureInfo.CurrentCulture = CultureInfo.CurrentCulture;
        }
    }

    [Fact]
    public void should_emit_typed_param_metadata_in_assembly_resource_catalog()
    {
        const string enJson = """
            {
              "name": "Contract",
              "prefix": "contract",
              "namespace": "ContractCatalogDemo",
              "errors": {
                "conflict": {
                  "no_params": "No params here.",
                  "plain_only": "Plain {displayName} only.",
                  "all_types": "Limit {@limit} on {@ratio} for {displayName}.",
                  "@all_types": {
                    "params": {
                      "@limit": "int",
                      "@ratio": "double",
                      "@label": "string",
                      "@enabled": "bool",
                      "@total": "long",
                      "@amount": "decimal",
                      "@entityId": "Guid",
                      "@effectiveOn": "DateOnly",
                      "@expiresAt": "DateTimeOffset?",
                      "@timeout": "TimeSpan?",
                      "@payload": "any"
                    }
                  },
                  "plural_with_wire": {
                    "$plural": "@count",
                    "one": "One item for {@owner}.",
                    "other": "{@count} items for {@owner}."
                  },
                  "@plural_with_wire": {
                    "params": {
                      "@owner": "string",
                      "@cursor": "Guid?"
                    }
                  }
                }
              },
              "messages": {
                "created": "Created {name}."
              }
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(additionalFiles: [(_EnPath, enJson)]);

        var catalogAttr = loaded
            .Assembly.GetCustomAttributes(typeof(ResourceCatalogAttribute), inherit: false)
            .Cast<ResourceCatalogAttribute>()
            .Should()
            .ContainSingle()
            .Which;

        var entries = catalogAttr.CreateCatalog().Entries.ToDictionary(e => e.Code, StringComparer.Ordinal);

        entries["contract:no_params"].Params.Should().NotBeNull().And.BeEmpty();
        entries["contract:plain_only"].Params.Should().NotBeNull().And.BeEmpty();
        entries["contract:created"].Params.Should().BeNull();

        entries["contract:all_types"]
            .Params.Should()
            .Equal(
                new ResourceCatalogParam("limit", ResourceCatalogParamType.Int),
                new ResourceCatalogParam("ratio", ResourceCatalogParamType.Double),
                new ResourceCatalogParam("label", ResourceCatalogParamType.String),
                new ResourceCatalogParam("enabled", ResourceCatalogParamType.Bool),
                new ResourceCatalogParam("total", ResourceCatalogParamType.Long),
                new ResourceCatalogParam("amount", ResourceCatalogParamType.Decimal),
                new ResourceCatalogParam("entityId", ResourceCatalogParamType.Guid),
                new ResourceCatalogParam("effectiveOn", ResourceCatalogParamType.DateOnly),
                new ResourceCatalogParam("expiresAt", ResourceCatalogParamType.DateTimeOffset, IsNullable: true),
                new ResourceCatalogParam("timeout", ResourceCatalogParamType.TimeSpan, IsNullable: true),
                new ResourceCatalogParam("payload", ResourceCatalogParamType.Any)
            );

        entries["contract:plural_with_wire"]
            .Params.Should()
            .Equal(
                new ResourceCatalogParam("count", ResourceCatalogParamType.Long),
                new ResourceCatalogParam("owner", ResourceCatalogParamType.String),
                new ResourceCatalogParam("cursor", ResourceCatalogParamType.Guid, IsNullable: true)
            );
    }
}
