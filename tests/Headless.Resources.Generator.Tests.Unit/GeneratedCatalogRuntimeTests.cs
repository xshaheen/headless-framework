// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Reflection;
using Headless.Api;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Tests.Helpers;

namespace Tests;

public sealed class GeneratedCatalogRuntimeTests : TestBase
{
    [Fact]
    public void should_return_preallocated_singletons_and_resolve_regional_fallback()
    {
        const string enJson = """
            {
              "name": "Order",
              "prefix": "order",
              "namespace": "RuntimeDemo",
              "errors": {
                "conflict": {
                  "already_cancelled": "Order is already cancelled."
                },
                "payment": {
                  "rate_limited": {
                    "retry_limit_exceeded": "Too many attempts ({@maxAttempts}). Try again in {wait}.",
                    "@retry_limit_exceeded": {
                      "params": { "@maxAttempts": "int" }
                    }
                  }
                }
              },
              "messages": {
                "cancelled": "Order cancelled."
              },
              "text": {
                "receipt_sms": "Order {orderNumber} confirmed for {amount:N2}."
              }
            }
            """;

        const string arJson = """
            {
              "errors": {
                "already_cancelled": "الطلب ملغى بالفعل.",
                "payment": {
                  "retry_limit_exceeded": "تجاوزت الحد المسموح ({@maxAttempts}). حاول بعد {wait}."
                }
              },
              "messages": {
                "cancelled": "تم إلغاء الطلب."
              },
              "text": {
                "receipt_sms": "تم تأكيد الطلب {orderNumber} بمبلغ {amount:N2}."
              }
            }
            """;

        // Sparse regional override: only overrides already_cancelled; inherits all other keys from ar.
        const string arEgJson = """
            {
              "errors": {
                "already_cancelled": "الطلب اتلغى خلاص."
              }
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles:
            [
                ("/proj/Orders.en.res.json", enJson),
                ("/proj/Orders.ar.res.json", arJson),
                ("/proj/Orders.ar-EG.res.json", arEgJson),
            ]
        );

        var orderErrors = loaded.Assembly.GetType("RuntimeDemo.OrderErrors", throwOnError: true)!;
        var alreadyCancelled = orderErrors.GetMethod("AlreadyCancelled", [typeof(CultureInfo)])!;

        var en1 = (ConflictError)alreadyCancelled.Invoke(null, [CultureInfo.GetCultureInfo("en-US")])!;
        var en2 = (ConflictError)alreadyCancelled.Invoke(null, [CultureInfo.GetCultureInfo("fr-FR")])!;
        var arSa = (ConflictError)alreadyCancelled.Invoke(null, [CultureInfo.GetCultureInfo("ar-SA")])!;
        var arEg = (ConflictError)alreadyCancelled.Invoke(null, [CultureInfo.GetCultureInfo("ar-EG")])!;

        // Zero-allocation pre-allocated singletons
        en1.Should().BeSameAs(en2);
        en1.Code.Should().Be("order:already_cancelled");
        en1.Message.Should().Be("Order is already cancelled.");
        arSa.Message.Should().Be("الطلب ملغى بالفعل.");
        arEg.Message.Should().Be("الطلب اتلغى خلاص.");

        // Mutating via WithParam must not affect the cached singleton
        var withExtra = en1.WithParam("orderId", 42);
        withExtra.Should().NotBeSameAs(en1);
        en1.Params.Should().BeNull();
        withExtra.Params.Should().ContainKey("orderId").WhoseValue.Should().Be(42);

        // Parameterized nested entry with {@maxAttempts} capture and dual-culture formatting
        var payment = orderErrors.GetNestedType("Payment", BindingFlags.Public)!;
        var retry = payment
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m =>
                string.Equals(m.Name, "RetryLimitExceeded", StringComparison.Ordinal) && m.GetParameters().Length == 5
            )
            .MakeGenericMethod(typeof(string));

        var retryArEg = (RateLimitedError)
            retry.Invoke(
                null,
                [5, "30s", TimeSpan.FromSeconds(30), CultureInfo.GetCultureInfo("ar-EG"), CultureInfo.InvariantCulture]
            )!;
        retryArEg.Code.Should().Be("order:payment:retry_limit_exceeded");
        retryArEg.RetryAfter.Should().Be(TimeSpan.FromSeconds(30));
        // ar-EG did not override retry_limit_exceeded, so it falls back to ar (with RTL bidi isolation on placeholders).
        retryArEg.Message.Should().Be("تجاوزت الحد المسموح (\u20685\u2069). حاول بعد \u206830s\u2069.");
        retryArEg
            .Params.Should()
            .ContainSingle()
            .Which.Should()
            .Be(new KeyValuePair<string, object?>("maxAttempts", 5));

        // MessageDescriptor singleton
        var orderMessages = loaded.Assembly.GetType("RuntimeDemo.OrderMessages", throwOnError: true)!;
        var cancelled = orderMessages.GetMethod("Cancelled", [typeof(CultureInfo)])!;
        var msgAr = (MessageDescriptor)cancelled.Invoke(null, [CultureInfo.GetCultureInfo("ar-EG")])!;
        msgAr.Code.Should().Be("order:cancelled");
        msgAr.Description.Should().Be("تم إلغاء الطلب.");

        // Text with format specifier and explicit formatCulture
        var orderText = loaded.Assembly.GetType("RuntimeDemo.OrderText", throwOnError: true)!;
        var receipt = orderText
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => string.Equals(m.Name, "ReceiptSms", StringComparison.Ordinal) && m.GetParameters().Length == 4)
            .MakeGenericMethod(typeof(string), typeof(decimal));
        var sms = (string)
            receipt.Invoke(null, ["ORD-1", 1234.5m, CultureInfo.GetCultureInfo("en"), CultureInfo.InvariantCulture])!;
        sms.Should().Be("Order ORD-1 confirmed for 1,234.50.");

        // Zero-reflection HeadlessWireContract discovery
        var wireErrors = HeadlessWireContract.ReadErrorCodes([loaded.Assembly]);
        wireErrors.Select(e => e.Code).Should().Equal("order:already_cancelled", "order:payment:retry_limit_exceeded");

        var wireMessages = HeadlessWireContract.ReadMessageCodes([loaded.Assembly]);
        wireMessages.Select(m => m.Code).Should().Equal("order:cancelled");
    }

    [Fact]
    public void should_evaluate_cldr_plural_forms_for_english_and_arabic()
    {
        const string enJson = """
            {
              "name": "Cart",
              "prefix": "cart",
              "namespace": "PluralDemo",
              "errors": {
                "conflict": {
                  "items_limit": {
                    "$plural": "@count",
                    "one": "Only 1 item allowed.",
                    "other": "At most {@count} items allowed."
                  }
                }
              },
              "text": {
                "summary": {
                  "$plural": "count",
                  "zero": "No items.",
                  "one": "1 item.",
                  "other": "{count} items."
                }
              }
            }
            """;

        const string arJson = """
            {
              "errors": {
                "items_limit": {
                  "$plural": "@count",
                  "zero": "لا توجد عناصر مسموح بها.",
                  "one": "عنصر واحد فقط مسموح به.",
                  "two": "عنصران فقط مسموح بهما.",
                  "few": "الحد الأقصى {@count} عناصر.",
                  "many": "الحد الأقصى {@count} عنصراً.",
                  "other": "الحد الأقصى {@count} عنصر."
                }
              },
              "text": {
                "summary": {
                  "$plural": "count",
                  "zero": "لا عناصر.",
                  "one": "عنصر واحد.",
                  "two": "عنصران.",
                  "few": "{count} عناصر.",
                  "many": "{count} عنصراً.",
                  "other": "{count} عنصر."
                }
              }
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles: [("/proj/Cart.en.res.json", enJson), ("/proj/Cart.ar.res.json", arJson)]
        );

        var cartText = loaded.Assembly.GetType("PluralDemo.CartText", throwOnError: true)!;
        var summary = cartText.GetMethod("Summary", [typeof(long), typeof(CultureInfo), typeof(CultureInfo)])!;

        var en = CultureInfo.GetCultureInfo("en");
        var ar = CultureInfo.GetCultureInfo("ar");

        summary.Invoke(null, [0L, en, CultureInfo.InvariantCulture]).Should().Be("No items.");
        summary.Invoke(null, [1L, en, CultureInfo.InvariantCulture]).Should().Be("1 item.");
        summary.Invoke(null, [5L, en, CultureInfo.InvariantCulture]).Should().Be("5 items.");

        // Arabic 6 CLDR cardinal forms: 0 (zero), 1 (one), 2 (two), 3..10 (few), 11..99 (many), 100 (other)
        summary.Invoke(null, [0L, ar, CultureInfo.InvariantCulture]).Should().Be("لا عناصر.");
        summary.Invoke(null, [1L, ar, CultureInfo.InvariantCulture]).Should().Be("عنصر واحد.");
        summary.Invoke(null, [2L, ar, CultureInfo.InvariantCulture]).Should().Be("عنصران.");
        summary.Invoke(null, [5L, ar, CultureInfo.InvariantCulture]).Should().Be("5 عناصر.");
        summary.Invoke(null, [15L, ar, CultureInfo.InvariantCulture]).Should().Be("15 عنصراً.");
        summary.Invoke(null, [100L, ar, CultureInfo.InvariantCulture]).Should().Be("100 عنصر.");

        var cartErrors = loaded.Assembly.GetType("PluralDemo.CartErrors", throwOnError: true)!;
        var itemsLimit = cartErrors.GetMethod("ItemsLimit", [typeof(long), typeof(CultureInfo), typeof(CultureInfo)])!;
        var err = (ConflictError)itemsLimit.Invoke(null, [7L, ar, CultureInfo.InvariantCulture])!;
        err.Code.Should().Be("cart:items_limit");
        err.Message.Should().Be("الحد الأقصى 7 عناصر.");
        err.Params.Should().ContainKey("count").WhoseValue.Should().Be(7L);
    }

    [Fact]
    public void should_localize_errors_through_generated_error_localizer()
    {
        const string enJson = """
            {
              "name": "Billing",
              "prefix": "billing",
              "namespace": "LocalizerDemo",
              "errors": {
                "conflict": {
                  "card_expired": "Card is expired.",
                  "limit_exceeded": "Limit {@limit} exceeded.",
                  "@limit_exceeded": { "params": { "@limit": "int" } }
                },
                "rate_limited": {
                  "slow_down": "Slow down.",
                  "daily_limit": "At most {@limit} a day.",
                  "@daily_limit": { "params": { "@limit": "int" } }
                }
              }
            }
            """;

        const string arJson = """
            {
              "errors": {
                "card_expired": "البطاقة منتهية الصلاحية.",
                "limit_exceeded": "تم تجاوز الحد {@limit}.",
                "slow_down": "أبطئ.",
                "daily_limit": "الحد اليومي {@limit}."
              }
            }
            """;

        const string localizerCode = """
            using Headless.Primitives;

            namespace LocalizerDemo;

            [GenerateErrorLocalizer]
            public sealed partial class BillingErrorLocalizer;
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles: [("/proj/Billing.en.res.json", enJson), ("/proj/Billing.ar.res.json", arJson)],
            csharpSources: [("/proj/BillingErrorLocalizer.cs", localizerCode)]
        );

        var localizerType = loaded.Assembly.GetType("LocalizerDemo.BillingErrorLocalizer", throwOnError: true)!;
        var localizer = (IErrorDescriptionLocalizer)Activator.CreateInstance(localizerType)!;

        var originalUi = CultureInfo.CurrentUICulture;
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

            localizer
                .Localize(new ConflictError("billing:card_expired", "fallback"))
                .Should()
                .Be("البطاقة منتهية الصلاحية.");
            localizer
                .Localize(new ConflictError("billing:limit_exceeded", "fallback", ("limit", 10)))
                .Should()
                .Be("تم تجاوز الحد \u206810\u2069.");
            localizer.Localize(new ConflictError("billing:limit_exceeded", "fallback")).Should().BeNull();
            localizer.Localize(new ConflictError("unknown:code", "fallback")).Should().BeNull();
            localizer.Localize(Error.RateLimited("billing:slow_down", "fallback", default)).Should().Be("أبطئ.");
            localizer
                .Localize(Error.RateLimited("billing:daily_limit", "fallback", default).WithParam("limit", 3))
                .Should()
                .Be("الحد اليومي \u20683\u2069.");
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUi;
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void should_support_custom_code_separator_and_handwritten_partial_override()
    {
        const string enJson = """
            {
              "name": "Payment",
              "prefix": "payment",
              "separator": ".",
              "namespace": "OverrideDemo",
              "errors": {
                "rate_limited": {
                  "rate_limit": "Too many tries ({@maxAttempts}) in {window}.",
                  "@rate_limit": { "params": { "@maxAttempts": "int" } }
                }
              }
            }
            """;

        const string partialSource = """
            using System;
            using System.Globalization;
            using Headless.Primitives;

            namespace OverrideDemo;

            public static partial class PaymentErrors
            {
                public static RateLimitedError RateLimit(int maxAttempts, TimeSpan window) =>
                    _RateLimit(maxAttempts, $"{(int)window.TotalMinutes}m", window)
                        .WithParam("window", window.ToString("c", CultureInfo.InvariantCulture));
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles: [("/proj/Payment.res.json", enJson)],
            csharpSources: [("/proj/PaymentErrors.cs", partialSource)]
        );

        var type = loaded.Assembly.GetType("OverrideDemo.PaymentErrors", throwOnError: true)!;
        var publicOverloads = type.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => string.Equals(m.Name, "RateLimit", StringComparison.Ordinal))
            .ToList();
        publicOverloads.Should().ContainSingle();

        var err = (RateLimitedError)publicOverloads[0].Invoke(null, [3, TimeSpan.FromMinutes(5)])!;
        err.Code.Should().Be("payment.rate_limit");
        err.RetryAfter.Should().Be(TimeSpan.FromMinutes(5));
        err.Message.Should().Be("Too many tries (3) in 5m.");
        err.Params.Should().ContainKey("maxAttempts").WhoseValue.Should().Be(3);
        err.Params.Should().ContainKey("window").WhoseValue.Should().Be("00:05:00");
    }

    [Fact]
    public void should_unescape_literal_braces_in_parameterless_errors_and_text_entries()
    {
        const string enJson = """
            {
              "name": "Validation",
              "namespace": "BracesDemo",
              "prefix": "g",
              "errors": {
                "validation": {
                  "file_size": "The size of '{{PropertyName}}' must be at least {{MinSize}} MB."
                }
              },
              "text": {
                "template": "Value '{{PropertyName}}' must be unique."
              }
            }
            """;

        const string arJson = """
            {
              "errors": {
                "file_size": "حجم '{{PropertyName}}' يجب ألا يقل عن {{MinSize}} MB."
              },
              "text": {
                "template": "قيمة '{{PropertyName}}' يجب أن تكون فريدة."
              }
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles: [("/proj/Validation.en.res.json", enJson), ("/proj/Validation.ar.res.json", arJson)]
        );

        var errorsType = loaded.Assembly.GetType("BracesDemo.ValidationErrors", throwOnError: true)!;
        var textType = loaded.Assembly.GetType("BracesDemo.ValidationText", throwOnError: true)!;

        var enErr = (ValidationError)
            errorsType.GetMethod("FileSize", [typeof(CultureInfo)])!.Invoke(null, [CultureInfo.GetCultureInfo("en")])!;
        var arErr = (ValidationError)
            errorsType.GetMethod("FileSize", [typeof(CultureInfo)])!.Invoke(null, [CultureInfo.GetCultureInfo("ar")])!;
        var enText = (string)
            textType.GetMethod("Template", [typeof(CultureInfo)])!.Invoke(null, [CultureInfo.GetCultureInfo("en")])!;
        var arText = (string)
            textType.GetMethod("Template", [typeof(CultureInfo)])!.Invoke(null, [CultureInfo.GetCultureInfo("ar")])!;

        enErr.Message.Should().Be("The size of '{PropertyName}' must be at least {MinSize} MB.");
        arErr.Message.Should().Be("حجم '{PropertyName}' يجب ألا يقل عن {MinSize} MB.");
        enText.Should().Be("Value '{PropertyName}' must be unique.");
        arText.Should().Be("قيمة '{PropertyName}' يجب أن تكون فريدة.");
    }

    [Theory]
    [InlineData("invalid_request", typeof(InvalidRequestError))]
    [InlineData("validation", typeof(ValidationError))]
    [InlineData("unauthenticated", typeof(UnauthenticatedError))]
    [InlineData("forbidden", typeof(ForbiddenError))]
    [InlineData("not_found", typeof(NotFoundError))]
    [InlineData("conflict", typeof(ConflictError))]
    [InlineData("precondition_failed", typeof(PreconditionFailedError))]
    [InlineData("rate_limited", typeof(RateLimitedError))]
    [InlineData("unavailable", typeof(UnavailableError))]
    public void should_return_the_error_kind_the_catalog_names(string kind, Type expected)
    {
        var json = $$"""
            {
              "name": "Order",
              "namespace": "KindDemo",
              "errors": {
                "{{kind}}": {
                  "plain": "Plain.",
                  "with_value": "Value {@value}.",
                  "@with_value": { "params": { "@value": "string" } },
                  "counted": { "$plural": "@count", "one": "One.", "other": "{@count}." }
                }
              }
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad([("/proj/Order.res.json", json)]);

        loaded
            .Assembly.GetType("KindDemo.OrderErrors", throwOnError: true)!
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Should()
            .HaveCount(3)
            .And.OnlyContain(method => method.ReturnType == expected);
    }

    [Fact]
    public void should_require_the_wait_of_a_rate_limited_error_beside_a_placeholder_of_the_same_name()
    {
        const string json = """
            {
              "name": "Order",
              "namespace": "WaitDemo",
              "errors": {
                "rate_limited": {
                  "plain": "Later.",
                  "named": "Again in {@retryAfter}.",
                  "@named": { "params": { "@retryAfter": "string" } }
                }
              }
            }
            """;
        // A call without the wait must not compile, so the calls below are the only ones the methods allow.
        const string usage = """
            namespace WaitDemo;

            public static class Usage
            {
                public static Headless.Primitives.RateLimitedError Plain() =>
                    OrderErrors.Plain(System.TimeSpan.FromSeconds(3));

                public static Headless.Primitives.RateLimitedError Named() =>
                    OrderErrors.Named("3 seconds", System.TimeSpan.FromSeconds(3));
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            [("/proj/Order.res.json", json)],
            [("/proj/Usage.cs", usage)]
        );

        var usageType = loaded.Assembly.GetType("WaitDemo.Usage", throwOnError: true)!;
        var named = (RateLimitedError)usageType.GetMethod("Named")!.Invoke(null, [])!;
        named.RetryAfter.Should().Be(TimeSpan.FromSeconds(3));
        named.Message.Should().Be("Again in 3 seconds.");
        named.Params!["retryAfter"].Should().Be("3 seconds");
        ((RateLimitedError)usageType.GetMethod("Plain")!.Invoke(null, [])!).RetryAfter.Should().Be(named.RetryAfter);
        loaded
            .Assembly.GetType("WaitDemo.OrderErrors")!
            .GetMethod("Plain")!
            .GetParameters()[0]
            .IsOptional.Should()
            .BeFalse();
    }

    [Fact]
    public void should_merge_multiple_catalogs_sharing_namespace_and_base_name_with_distinct_members()
    {
        const string firstJson = """
            {
              "name": "Order",
              "prefix": "order_a",
              "namespace": "SharedCatalogDemo",
              "errors": {
                "conflict": {
                  "first_failed": "First failed."
                },
                "payment": {
                  "conflict": {
                    "card_declined": "Card declined."
                  }
                }
              }
            }
            """;

        const string secondJson = """
            {
              "name": "Order",
              "prefix": "order_b",
              "namespace": "SharedCatalogDemo",
              "errors": {
                "conflict": {
                  "second_failed": "Second failed."
                },
                "payment": {
                  "conflict": {
                    "wallet_empty": "Wallet empty."
                  }
                }
              }
            }
            """;

        const string partialOverride = """
            using Headless.Primitives;

            namespace SharedCatalogDemo;

            public static partial class OrderErrors
            {
                public static ConflictError FirstFailed(string detail) =>
                    _FirstFailed().WithParam("detail", detail);
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles: [("/proj/A/Orders.en.res.json", firstJson), ("/proj/B/Orders.en.res.json", secondJson)],
            csharpSources: [("/proj/OrderErrors.Partial.cs", partialOverride)]
        );

        var orderErrors = loaded.Assembly.GetType("SharedCatalogDemo.OrderErrors", throwOnError: true)!;
        var codes = orderErrors.GetNestedType("Codes", BindingFlags.Public)!;
        var paymentCodes = codes.GetNestedType("Payment", BindingFlags.Public)!;

        codes.GetField("FirstFailed")!.GetRawConstantValue().Should().Be("order_a:first_failed");
        codes.GetField("SecondFailed")!.GetRawConstantValue().Should().Be("order_b:second_failed");
        paymentCodes.GetField("CardDeclined")!.GetRawConstantValue().Should().Be("order_a:payment:card_declined");
        paymentCodes.GetField("WalletEmpty")!.GetRawConstantValue().Should().Be("order_b:payment:wallet_empty");

        var overridden = (ConflictError)orderErrors.GetMethod("FirstFailed", [typeof(string)])!.Invoke(null, ["ctx"])!;
        overridden.Code.Should().Be("order_a:first_failed");
        overridden.Params.Should().ContainKey("detail").WhoseValue.Should().Be("ctx");
    }

    [Fact]
    public void should_compile_translations_and_format_specifiers_with_unicode_line_separators()
    {
        const string json = """
            {
              "name": "LineSep",
              "prefix": "linesep",
              "namespace": "LineSepDemo",
              "errors": {
                "conflict": {
                  "plain_sep": "LineA\u2028LineB\u2029LineC\u0085End",
                  "param_sep": "LineA\u2028{value}\u2029LineB\u0085End",
                  "fmt_sep": "Amt: {amount:0\u20280}"
                }
              }
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles: [("/proj/LineSep.res.json", json)]
        );

        var errorsType = loaded.Assembly.GetType("LineSepDemo.LineSepErrors", throwOnError: true)!;

        var plain = (ConflictError)
            errorsType.GetMethod("PlainSep", [typeof(CultureInfo)])!.Invoke(null, [CultureInfo.InvariantCulture])!;
        plain.Message.Should().Be("LineA\u2028LineB\u2029LineC\u0085End");

        var paramMethod = errorsType
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => string.Equals(m.Name, "ParamSep", StringComparison.Ordinal))
            .MakeGenericMethod(typeof(string));
        var paramErr = (ConflictError)
            paramMethod.Invoke(null, ["X", CultureInfo.InvariantCulture, CultureInfo.InvariantCulture])!;
        paramErr.Message.Should().Be("LineA\u2028X\u2029LineB\u0085End");

        var fmtMethod = errorsType
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => string.Equals(m.Name, "FmtSep", StringComparison.Ordinal))
            .MakeGenericMethod(typeof(int));
        var fmtErr = (ConflictError)
            fmtMethod.Invoke(null, [42, CultureInfo.InvariantCulture, CultureInfo.InvariantCulture])!;
        fmtErr.Message.Should().Be("Amt: 4\u20282");
    }

    [Fact]
    public void should_match_regional_neutral_culture_before_parent_language_sibling()
    {
        const string enUsJson = """
            {
              "name": "RegionalNeutral",
              "prefix": "rn",
              "namespace": "RegionalNeutralDemo",
              "errors": {
                "conflict": {
                  "color": "Color {item}."
                }
              },
              "text": {
                "label": "US label"
              }
            }
            """;

        const string enJson = """
            {
              "errors": {
                "color": "Colour {item}."
              },
              "text": {
                "label": "Base EN label"
              }
            }
            """;

        const string arEgJson = """
            {
              "errors": {
                "color": "لون {item}."
              },
              "text": {
                "label": "تسمية مصرية"
              }
            }
            """;

        var globalOptions = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["build_property.HeadlessResourcesNeutralCulture"] = "en-US",
        };

        // Case 1: only base sibling "en" alongside regional neutral "en-US" (no '-' in siblings)
        using (
            var loadedBaseOnly = ResourceGeneratorTestHarness.CompileAndLoad(
                additionalFiles: [("/proj/Regional.en-US.res.json", enUsJson), ("/proj/Regional.en.res.json", enJson)],
                globalOptions: globalOptions
            )
        )
        {
            var textType = loadedBaseOnly.Assembly.GetType(
                "RegionalNeutralDemo.RegionalNeutralText",
                throwOnError: true
            )!;
            var label = textType.GetMethod("Label", [typeof(CultureInfo)])!;

            label.Invoke(null, [CultureInfo.GetCultureInfo("en-US")]).Should().Be("US label");
            label.Invoke(null, [CultureInfo.GetCultureInfo("en-GB")]).Should().Be("Base EN label");
            label.Invoke(null, [CultureInfo.GetCultureInfo("en")]).Should().Be("Base EN label");
            label.Invoke(null, [CultureInfo.GetCultureInfo("fr-FR")]).Should().Be("US label");

            var errorsType = loadedBaseOnly.Assembly.GetType(
                "RegionalNeutralDemo.RegionalNeutralErrors",
                throwOnError: true
            )!;
            var color = errorsType
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(m => string.Equals(m.Name, "Color", StringComparison.Ordinal))
                .MakeGenericMethod(typeof(string));

            var usErr = (ConflictError)
                color.Invoke(null, ["box", CultureInfo.GetCultureInfo("en-US"), CultureInfo.InvariantCulture])!;
            var gbErr = (ConflictError)
                color.Invoke(null, ["box", CultureInfo.GetCultureInfo("en-GB"), CultureInfo.InvariantCulture])!;

            usErr.Message.Should().Be("Color box.");
            gbErr.Message.Should().Be("Colour box.");
        }

        // Case 2: also has another regional sibling "ar-EG" (Parent loop path)
        using (
            var loadedWithRegional = ResourceGeneratorTestHarness.CompileAndLoad(
                additionalFiles:
                [
                    ("/proj/Regional.en-US.res.json", enUsJson),
                    ("/proj/Regional.en.res.json", enJson),
                    ("/proj/Regional.ar-EG.res.json", arEgJson),
                ],
                globalOptions: globalOptions
            )
        )
        {
            var textType = loadedWithRegional.Assembly.GetType(
                "RegionalNeutralDemo.RegionalNeutralText",
                throwOnError: true
            )!;
            var label = textType.GetMethod("Label", [typeof(CultureInfo)])!;

            label.Invoke(null, [CultureInfo.GetCultureInfo("en-US")]).Should().Be("US label");
            label.Invoke(null, [CultureInfo.GetCultureInfo("en-GB")]).Should().Be("Base EN label");
            label.Invoke(null, [CultureInfo.GetCultureInfo("ar-EG")]).Should().Be("تسمية مصرية");
        }
    }

    [Fact]
    public void should_compile_parameterized_errors_and_messages_with_description_placeholder()
    {
        const string json = """
            {
              "name": "DescParam",
              "prefix": "desc",
              "namespace": "DescParamDemo",
              "errors": {
                "validation": {
                  "invalid_item": "Invalid description: {@description}",
                  "@invalid_item": { "params": { "@description": "string" } },
                  "invalid_message": "Invalid message: {@message}",
                  "@invalid_message": { "params": { "@message": "string" } }
                }
              },
              "messages": {
                "updated": "Updated description: {description}"
              }
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles: [("/proj/DescParam.res.json", json)]
        );

        var errorsType = loaded.Assembly.GetType("DescParamDemo.DescParamErrors", throwOnError: true)!;
        var invalidItem = errorsType
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => string.Equals(m.Name, "InvalidItem", StringComparison.Ordinal));

        var err = (ValidationError)
            invalidItem.Invoke(null, ["too short", CultureInfo.InvariantCulture, CultureInfo.InvariantCulture])!;
        err.Message.Should().Be("Invalid description: too short");
        err.Params.Should().ContainKey("description").WhoseValue.Should().Be("too short");

        var invalidMessage = errorsType
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => string.Equals(m.Name, "InvalidMessage", StringComparison.Ordinal));

        var msgErr = (ValidationError)
            invalidMessage.Invoke(null, ["blank", CultureInfo.InvariantCulture, CultureInfo.InvariantCulture])!;
        msgErr.Message.Should().Be("Invalid message: blank");
        msgErr.Params.Should().ContainKey("message").WhoseValue.Should().Be("blank");

        var messagesType = loaded.Assembly.GetType("DescParamDemo.DescParamMessages", throwOnError: true)!;
        var updated = messagesType
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => string.Equals(m.Name, "Updated", StringComparison.Ordinal))
            .MakeGenericMethod(typeof(string));

        var msg = (MessageDescriptor)
            updated.Invoke(null, ["saved", CultureInfo.InvariantCulture, CultureInfo.InvariantCulture])!;
        msg.Description.Should().Be("Updated description: saved");
    }

    [Fact]
    public void should_allow_sparse_regional_override_of_neutral_culture_without_HRESX003()
    {
        const string enJson = """
            {
              "name": "Locale",
              "prefix": "loc",
              "namespace": "SparseNeutralDemo",
              "text": {
                "color": "Color",
                "items": {
                  "$plural": "count",
                  "one": "1 item",
                  "other": "{count} items"
                }
              }
            }
            """;

        const string enGbJson = """
            {
              "text": {
                "color": "Colour"
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Locale.en.res.json", enJson), ("/proj/Locale.en-GB.res.json", enGbJson)]
        );
        diagnostics.Should().BeEmpty();

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles: [("/proj/Locale.en.res.json", enJson), ("/proj/Locale.en-GB.res.json", enGbJson)]
        );

        var textType = loaded.Assembly.GetType("SparseNeutralDemo.LocaleText", throwOnError: true)!;
        var color = textType.GetMethod("Color", [typeof(CultureInfo)])!;
        var items = textType.GetMethod("Items", [typeof(long), typeof(CultureInfo), typeof(CultureInfo)])!;

        color.Invoke(null, [CultureInfo.GetCultureInfo("en-GB")]).Should().Be("Colour");
        color.Invoke(null, [CultureInfo.GetCultureInfo("en-US")]).Should().Be("Color");
        items
            .Invoke(null, [3L, CultureInfo.GetCultureInfo("en-GB"), CultureInfo.InvariantCulture])
            .Should()
            .Be("3 items");
    }

    [Fact]
    public void should_compile_without_CS0108_warnings_when_keys_match_system_object_members()
    {
        const string json = """
            {
              "name": "ObjectMembers",
              "prefix": "obj",
              "namespace": "ObjectMembersDemo",
              "errors": {
                "conflict": {
                  "equals": "Equals error.",
                  "to_string": "ToString error.",
                  "get_hash_code": "GetHashCode error.",
                  "get_type": "GetType error.",
                  "reference_equals": "ReferenceEquals error.",
                  "finalize": "Finalize error."
                },
                "memberwise_clone": {
                  "conflict": {
                    "inner": "Inner error."
                  }
                }
              },
              "messages": {
                "equals": {
                  "done": "Nested equals message."
                }
              },
              "text": {
                "get_type": {
                  "label": "Nested get_type text."
                },
                "reference_equals": "ReferenceEquals text."
              }
            }
            """;

        var (_, outputCompilation, genDiagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/ObjectMembers.res.json", json)]
        );

        genDiagnostics.Should().BeEmpty();

        var strictDiagnostics = outputCompilation
            .GetDiagnostics(AbortToken)
            .Where(d =>
                d.Severity
                    is Microsoft.CodeAnalysis.DiagnosticSeverity.Error
                        or Microsoft.CodeAnalysis.DiagnosticSeverity.Warning
            )
            .Where(d => d.Id is "CS0108" or "CS0109" || d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            .ToList();

        strictDiagnostics.Should().BeEmpty();
    }

    [Fact]
    public void should_treat_non_culture_two_letter_stems_as_bare_catalogs_and_accept_three_letter_bcp47_locales()
    {
        const string uiJson = """
            {
              "namespace": "StemDemo",
              "text": {
                "title": "Dashboard UI"
              }
            }
            """;

        const string dbJson = """
            {
              "namespace": "StemDemo",
              "text": {
                "status": "Connected"
              }
            }
            """;

        const string enJson = """
            {
              "name": "Orders",
              "namespace": "Bcp47Demo",
              "text": {
                "greeting": "Hello"
              }
            }
            """;

        const string filJson = """
            {
              "text": {
                "greeting": "Kamusta"
              }
            }
            """;

        const string ckbJson = """
            {
              "text": {
                "greeting": "سڵاو"
              }
            }
            """;

        var (_, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles:
            [
                ("/proj/Order.UI.res.json", uiJson),
                ("/proj/Headless.Db.res.json", dbJson),
                ("/proj/Orders.en.res.json", enJson),
                ("/proj/Orders.fil.res.json", filJson),
                ("/proj/Orders.ckb.res.json", ckbJson),
            ]
        );
        diagnostics.Should().BeEmpty();

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles:
            [
                ("/proj/Order.UI.res.json", uiJson),
                ("/proj/Headless.Db.res.json", dbJson),
                ("/proj/Orders.en.res.json", enJson),
                ("/proj/Orders.fil.res.json", filJson),
                ("/proj/Orders.ckb.res.json", ckbJson),
            ]
        );

        var uiText = loaded.Assembly.GetType("StemDemo.OrderUIText", throwOnError: true)!;
        uiText
            .GetMethod("Title", [typeof(CultureInfo)])!
            .Invoke(null, [CultureInfo.InvariantCulture])
            .Should()
            .Be("Dashboard UI");

        var ordersText = loaded.Assembly.GetType("Bcp47Demo.OrdersText", throwOnError: true)!;
        var greeting = ordersText.GetMethod("Greeting", [typeof(CultureInfo)])!;
        greeting.Invoke(null, [CultureInfo.GetCultureInfo("fil")]).Should().Be("Kamusta");
        greeting.Invoke(null, [CultureInfo.GetCultureInfo("ckb")]).Should().Be("سڵاو");
        greeting.Invoke(null, [CultureInfo.GetCultureInfo("en")]).Should().Be("Hello");
    }

    [Fact]
    public void should_honor_namespace_qualification_in_generate_error_localizer_for_same_compilation_catalogs()
    {
        const string billingEn = """
            {
              "name": "Order",
              "prefix": "billing",
              "namespace": "MyApp.Billing",
              "errors": {
                "conflict": {
                  "failed": "Billing failed."
                }
              }
            }
            """;

        const string billingAr = """
            {
              "errors": {
                "failed": "فشل الفوترة."
              }
            }
            """;

        const string shippingEn = """
            {
              "name": "Order",
              "prefix": "shipping",
              "namespace": "MyApp.Shipping",
              "errors": {
                "conflict": {
                  "failed": "Shipping failed."
                }
              }
            }
            """;

        const string shippingAr = """
            {
              "errors": {
                "failed": "فشل الشحن."
              }
            }
            """;

        const string localizerCode = """
            using Headless.Primitives;

            namespace MyApp.Localization;

            [GenerateErrorLocalizer(typeof(MyApp.Billing.OrderErrors))]
            public sealed partial class BillingOnlyErrorLocalizer;
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles:
            [
                ("/proj/Billing/Order.en.res.json", billingEn),
                ("/proj/Billing/Order.ar.res.json", billingAr),
                ("/proj/Shipping/Order.en.res.json", shippingEn),
                ("/proj/Shipping/Order.ar.res.json", shippingAr),
            ],
            csharpSources: [("/proj/BillingOnlyErrorLocalizer.cs", localizerCode)]
        );

        var localizerType = loaded.Assembly.GetType(
            "MyApp.Localization.BillingOnlyErrorLocalizer",
            throwOnError: true
        )!;
        var localizer = (IErrorDescriptionLocalizer)Activator.CreateInstance(localizerType)!;

        var originalUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");

            localizer.Localize(new ConflictError("billing:failed", "fallback")).Should().Be("فشل الفوترة.");
            localizer.Localize(new ConflictError("shipping:failed", "fallback")).Should().BeNull();
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUi;
        }
    }

    [Fact]
    public void should_not_crash_when_generate_error_localizer_receives_null_catalog_array()
    {
        const string orderEn = """
            {
              "name": "Order",
              "prefix": "order",
              "namespace": "MyApp.Orders",
              "errors": {
                "conflict": {
                  "failed": "Order failed."
                }
              }
            }
            """;

        const string orderAr = """
            {
              "errors": {
                "failed": "فشل الطلب."
              }
            }
            """;

        const string localizerCode = """
            using System;
            using Headless.Primitives;

            namespace MyApp.Localization;

            [GenerateErrorLocalizer(null!)]
            public sealed partial class NullArrayLocalizer;

            [GenerateErrorLocalizer((Type[])null!)]
            public sealed partial class ExplicitNullArrayLocalizer;
            """;

        var (driver, _, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Orders/Order.en.res.json", orderEn), ("/proj/Orders/Order.ar.res.json", orderAr)],
            csharpSources: [("/proj/NullArrayLocalizers.cs", localizerCode)]
        );

        diagnostics.Should().BeEmpty();
        var generatedHintNames = driver
            .GetRunResult()
            .Results.SelectMany(r => r.GeneratedSources)
            .Select(s => s.HintName)
            .ToArray();
        generatedHintNames
            .Should()
            .Contain(name => name.Contains("NullArrayLocalizer.ErrorLocalizer", StringComparison.Ordinal));
        generatedHintNames
            .Should()
            .Contain(name => name.Contains("ExplicitNullArrayLocalizer.ErrorLocalizer", StringComparison.Ordinal));
    }

    [Fact]
    public void should_preserve_namespace_qualification_for_named_catalog_types_and_null_entries()
    {
        const string billingEn = """
            {
              "name": "Order",
              "prefix": "billing",
              "namespace": "MyApp.Billing",
              "errors": {
                "conflict": {
                  "failed": "Billing failed."
                }
              }
            }
            """;

        const string billingAr = """
            {
              "errors": {
                "failed": "فشل الفوترة."
              }
            }
            """;

        const string shippingEn = """
            {
              "name": "Order",
              "prefix": "shipping",
              "namespace": "MyApp.Shipping",
              "errors": {
                "conflict": {
                  "failed": "Shipping failed."
                }
              }
            }
            """;

        const string shippingAr = """
            {
              "errors": {
                "failed": "فشل الشحن."
              }
            }
            """;

        const string localizerCode = """
            using System;
            using Headless.Primitives;

            namespace MyApp.Localization;

            [GenerateErrorLocalizer(catalogTypes: [typeof(MyApp.Billing.OrderErrors)])]
            public sealed partial class NamedCollectionLocalizer;

            [GenerateErrorLocalizer(catalogTypes: new[] { typeof(MyApp.Billing.OrderErrors) })]
            public sealed partial class NamedArrayLocalizer;

            [GenerateErrorLocalizer(null!, typeof(MyApp.Billing.OrderErrors))]
            public sealed partial class ParamsWithLeadingNullLocalizer;

            [GenerateErrorLocalizer([null!, typeof(MyApp.Billing.OrderErrors)])]
            public sealed partial class CollectionWithLeadingNullLocalizer;
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles:
            [
                ("/proj/Billing/Order.en.res.json", billingEn),
                ("/proj/Billing/Order.ar.res.json", billingAr),
                ("/proj/Shipping/Order.en.res.json", shippingEn),
                ("/proj/Shipping/Order.ar.res.json", shippingAr),
            ],
            csharpSources: [("/proj/NamedLocalizers.cs", localizerCode)]
        );

        var originalUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");

            foreach (
                var typeName in new[]
                {
                    "MyApp.Localization.NamedCollectionLocalizer",
                    "MyApp.Localization.NamedArrayLocalizer",
                    "MyApp.Localization.ParamsWithLeadingNullLocalizer",
                    "MyApp.Localization.CollectionWithLeadingNullLocalizer",
                }
            )
            {
                var localizerType = loaded.Assembly.GetType(typeName, throwOnError: true)!;
                var localizer = (IErrorDescriptionLocalizer)Activator.CreateInstance(localizerType)!;

                localizer.Localize(new ConflictError("billing:failed", "fallback")).Should().Be("فشل الفوترة.");
                localizer.Localize(new ConflictError("shipping:failed", "fallback")).Should().BeNull();
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUi;
        }
    }

    [Fact]
    public void should_resolve_unqualified_generate_error_localizer_in_lexical_namespace_scope_order()
    {
        const string innerEn = """
            {
              "name": "Order",
              "prefix": "inner",
              "namespace": "MyApp",
              "errors": { "conflict": { "failed": "Inner failed." } }
            }
            """;

        const string innerAr = """{ "errors": { "failed": "فشل داخلي." } }""";

        const string importedEn = """
            {
              "name": "Order",
              "prefix": "imported",
              "namespace": "MyApp.Imported",
              "errors": { "conflict": { "failed": "Imported failed." } }
            }
            """;

        const string importedAr = """{ "errors": { "failed": "فشل مستورد." } }""";

        const string otherEn = """
            {
              "name": "Order",
              "prefix": "other",
              "namespace": "MyApp.Other",
              "errors": { "conflict": { "failed": "Other failed." } }
            }
            """;

        const string otherAr = """{ "errors": { "failed": "فشل آخر." } }""";

        const string localizerCode = """
            using Headless.Primitives;
            using MyApp.Imported;

            namespace MyApp
            {
                [GenerateErrorLocalizer(typeof(OrderErrors))]
                public sealed partial class InnerScopeLocalizer;
            }

            namespace MyApp.Consumer
            {
                using MyApp.Imported;

                [GenerateErrorLocalizer(typeof(OrderErrors))]
                public sealed partial class ImportedScopeLocalizer;
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles:
            [
                ("/proj/Inner/Order.en.res.json", innerEn),
                ("/proj/Inner/Order.ar.res.json", innerAr),
                ("/proj/Imported/Order.en.res.json", importedEn),
                ("/proj/Imported/Order.ar.res.json", importedAr),
                ("/proj/Other/Order.en.res.json", otherEn),
                ("/proj/Other/Order.ar.res.json", otherAr),
            ],
            csharpSources: [("/proj/ScopeLocalizers.cs", localizerCode)]
        );

        var innerLocalizer = (IErrorDescriptionLocalizer)
            Activator.CreateInstance(loaded.Assembly.GetType("MyApp.InnerScopeLocalizer", throwOnError: true)!)!;
        var importedLocalizer = (IErrorDescriptionLocalizer)
            Activator.CreateInstance(
                loaded.Assembly.GetType("MyApp.Consumer.ImportedScopeLocalizer", throwOnError: true)!
            )!;

        var originalUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");

            // InnerScopeLocalizer sits in namespace MyApp, so MyApp.OrderErrors shadows using MyApp.Imported.
            innerLocalizer.Localize(new ConflictError("inner:failed", "fb")).Should().Be("فشل داخلي.");
            innerLocalizer.Localize(new ConflictError("imported:failed", "fb")).Should().BeNull();
            innerLocalizer.Localize(new ConflictError("other:failed", "fb")).Should().BeNull();

            // ImportedScopeLocalizer sits in MyApp.Consumer with inner `using MyApp.Imported;` which shadows outer MyApp.
            importedLocalizer.Localize(new ConflictError("imported:failed", "fb")).Should().Be("فشل مستورد.");
            importedLocalizer.Localize(new ConflictError("inner:failed", "fb")).Should().BeNull();
            importedLocalizer.Localize(new ConflictError("other:failed", "fb")).Should().BeNull();
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUi;
        }
    }

    [Fact]
    public void should_resolve_generate_error_localizer_catalogs_referenced_through_using_aliases()
    {
        const string billingEn = """
            {
              "name": "Order",
              "prefix": "billing",
              "namespace": "MyApp.Billing",
              "errors": { "conflict": { "failed": "Billing failed." } }
            }
            """;

        const string billingAr = """{ "errors": { "failed": "فشل الفوترة." } }""";

        const string nestedBillingEn = """
            {
              "name": "Order",
              "prefix": "billing_res",
              "namespace": "MyApp.Billing.Resources",
              "errors": { "conflict": { "failed": "Billing resources failed." } }
            }
            """;

        const string nestedBillingAr = """{ "errors": { "failed": "فشل موارد الفوترة." } }""";

        const string shippingEn = """
            {
              "name": "Order",
              "prefix": "shipping",
              "namespace": "MyApp.Shipping",
              "errors": { "conflict": { "failed": "Shipping failed." } }
            }
            """;

        const string shippingAr = """{ "errors": { "failed": "فشل الشحن." } }""";

        const string globalAliasesCode = """
            global using GlobalBillingErr = MyApp.Billing.OrderErrors;
            """;

        const string localizerCode = """
            using Headless.Primitives;
            using BillingErr = MyApp.Billing.OrderErrors;
            using B = MyApp.Billing;

            namespace MyApp.Localization
            {
                [GenerateErrorLocalizer(typeof(BillingErr))]
                public sealed partial class TypeAliasLocalizer;

                [GenerateErrorLocalizer(typeof(B.OrderErrors))]
                public sealed partial class NamespaceAliasLocalizer;

                [GenerateErrorLocalizer(typeof(B.Resources.OrderErrors))]
                public sealed partial class NestedNamespaceAliasLocalizer;

                [GenerateErrorLocalizer(typeof(B::OrderErrors))]
                public sealed partial class AliasQualifiedLocalizer;

                [GenerateErrorLocalizer(typeof(B::Resources.OrderErrors))]
                public sealed partial class AliasQualifiedNestedLocalizer;

                [GenerateErrorLocalizer(typeof(GlobalBillingErr))]
                public sealed partial class GlobalAliasLocalizer;
            }

            namespace MyApp
            {
                using RelativeErr = Billing.OrderErrors;
                using ChainedErr = B::OrderErrors;

                [GenerateErrorLocalizer(typeof(RelativeErr))]
                public sealed partial class RelativeNamespaceAliasLocalizer;

                [GenerateErrorLocalizer(typeof(ChainedErr))]
                public sealed partial class ChainedAliasLocalizer;
            }
            """;

        using var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
            additionalFiles:
            [
                ("/proj/Billing/Order.en.res.json", billingEn),
                ("/proj/Billing/Order.ar.res.json", billingAr),
                ("/proj/Billing/Resources/Order.en.res.json", nestedBillingEn),
                ("/proj/Billing/Resources/Order.ar.res.json", nestedBillingAr),
                ("/proj/Shipping/Order.en.res.json", shippingEn),
                ("/proj/Shipping/Order.ar.res.json", shippingAr),
            ],
            csharpSources: [("/proj/GlobalUsings.cs", globalAliasesCode), ("/proj/AliasLocalizers.cs", localizerCode)]
        );

        var originalUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");

            foreach (
                var typeName in new[]
                {
                    "MyApp.Localization.TypeAliasLocalizer",
                    "MyApp.Localization.NamespaceAliasLocalizer",
                    "MyApp.Localization.AliasQualifiedLocalizer",
                    "MyApp.Localization.GlobalAliasLocalizer",
                    "MyApp.RelativeNamespaceAliasLocalizer",
                    "MyApp.ChainedAliasLocalizer",
                }
            )
            {
                var localizer = (IErrorDescriptionLocalizer)
                    Activator.CreateInstance(loaded.Assembly.GetType(typeName, throwOnError: true)!)!;

                localizer.Localize(new ConflictError("billing:failed", "fb")).Should().Be("فشل الفوترة.", typeName);
                localizer.Localize(new ConflictError("billing_res:failed", "fb")).Should().BeNull(typeName);
                localizer.Localize(new ConflictError("shipping:failed", "fb")).Should().BeNull(typeName);
            }

            foreach (
                var typeName in new[]
                {
                    "MyApp.Localization.NestedNamespaceAliasLocalizer",
                    "MyApp.Localization.AliasQualifiedNestedLocalizer",
                }
            )
            {
                var localizer = (IErrorDescriptionLocalizer)
                    Activator.CreateInstance(loaded.Assembly.GetType(typeName, throwOnError: true)!)!;

                localizer
                    .Localize(new ConflictError("billing_res:failed", "fb"))
                    .Should()
                    .Be("فشل موارد الفوترة.", typeName);
                localizer.Localize(new ConflictError("billing:failed", "fb")).Should().BeNull(typeName);
                localizer.Localize(new ConflictError("shipping:failed", "fb")).Should().BeNull(typeName);
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUi;
        }
    }

    [Fact]
    public void should_resolve_generate_error_localizer_catalogs_in_keyword_escaped_namespaces()
    {
        const string defaultNsEn = """
            {
              "name": "Order",
              "prefix": "default_ns",
              "namespace": "MyApp.default",
              "errors": { "conflict": { "failed": "Default namespace failed." } }
            }
            """;

        const string defaultNsAr = """{ "errors": { "failed": "فشل النطاق الافتراضي." } }""";

        const string otherNsEn = """
            {
              "name": "Order",
              "prefix": "other_ns",
              "namespace": "MyApp.Other",
              "errors": { "conflict": { "failed": "Other namespace failed." } }
            }
            """;

        const string otherNsAr = """{ "errors": { "failed": "فشل نطاق آخر." } }""";

        // Case 1: MyApp.@default contains ONLY generated types (leftSymbol is null during syntax resolution).
        const string generatedOnlyLocalizers = """
            using Headless.Primitives;
            using MyApp.@default;

            namespace MyApp.Localization;

            [GenerateErrorLocalizer(typeof(MyApp.@default.OrderErrors))]
            public sealed partial class QualifiedKeywordNsLocalizer;

            [GenerateErrorLocalizer(typeof(global::MyApp.@default.OrderErrors))]
            public sealed partial class GlobalQualifiedKeywordNsLocalizer;

            [GenerateErrorLocalizer(typeof(OrderErrors))]
            public sealed partial class UsingKeywordNsLocalizer;
            """;

        using (
            var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
                additionalFiles:
                [
                    ("/proj/default/Order.en.res.json", defaultNsEn),
                    ("/proj/default/Order.ar.res.json", defaultNsAr),
                    ("/proj/Other/Order.en.res.json", otherNsEn),
                    ("/proj/Other/Order.ar.res.json", otherNsAr),
                ],
                csharpSources: [("/proj/KeywordNsLocalizers.cs", generatedOnlyLocalizers)]
            )
        )
        {
            var originalUi = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");

                foreach (
                    var typeName in new[]
                    {
                        "MyApp.Localization.QualifiedKeywordNsLocalizer",
                        "MyApp.Localization.GlobalQualifiedKeywordNsLocalizer",
                        "MyApp.Localization.UsingKeywordNsLocalizer",
                    }
                )
                {
                    var localizer = (IErrorDescriptionLocalizer)
                        Activator.CreateInstance(loaded.Assembly.GetType(typeName, throwOnError: true)!)!;

                    localizer
                        .Localize(new ConflictError("default_ns:failed", "fb"))
                        .Should()
                        .Be("فشل النطاق الافتراضي.", typeName);
                    localizer.Localize(new ConflictError("other_ns:failed", "fb")).Should().BeNull(typeName);
                }
            }
            finally
            {
                CultureInfo.CurrentUICulture = originalUi;
            }
        }

        // Case 2: MyApp.@default already exists in source (leftSymbol resolves to INamespaceSymbol) and hosts a localizer.
        const string existingNsLocalizers = """
            using Headless.Primitives;

            namespace MyApp.@default
            {
                [GenerateErrorLocalizer(typeof(OrderErrors))]
                public sealed partial class SameKeywordNsLocalizer;
            }

            namespace MyApp.Localization
            {
                [GenerateErrorLocalizer(typeof(MyApp.@default.OrderErrors))]
                public sealed partial class ResolvedKeywordNsLocalizer;
            }
            """;

        using (
            var loaded = ResourceGeneratorTestHarness.CompileAndLoad(
                additionalFiles:
                [
                    ("/proj/default/Order.en.res.json", defaultNsEn),
                    ("/proj/default/Order.ar.res.json", defaultNsAr),
                    ("/proj/Other/Order.en.res.json", otherNsEn),
                    ("/proj/Other/Order.ar.res.json", otherNsAr),
                ],
                csharpSources: [("/proj/ExistingKeywordNsLocalizers.cs", existingNsLocalizers)]
            )
        )
        {
            var originalUi = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");

                foreach (
                    var typeName in new[]
                    {
                        "MyApp.default.SameKeywordNsLocalizer",
                        "MyApp.Localization.ResolvedKeywordNsLocalizer",
                    }
                )
                {
                    var localizer = (IErrorDescriptionLocalizer)
                        Activator.CreateInstance(loaded.Assembly.GetType(typeName, throwOnError: true)!)!;

                    localizer
                        .Localize(new ConflictError("default_ns:failed", "fb"))
                        .Should()
                        .Be("فشل النطاق الافتراضي.", typeName);
                    localizer.Localize(new ConflictError("other_ns:failed", "fb")).Should().BeNull(typeName);
                }
            }
            finally
            {
                CultureInfo.CurrentUICulture = originalUi;
            }
        }
    }
}
