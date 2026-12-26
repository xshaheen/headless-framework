// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Reflection;
using Headless.Api;
using Headless.Primitives;
using Headless.Testing.Tests;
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
                    "retry_limit_exceeded": "Too many attempts ({@maxAttempts}). Try again in {wait}."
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
            .MakeGenericMethod(typeof(int), typeof(string));

        var retryArEg = (RateLimitedError)
            retry.Invoke(
                null,
                [5, "30s", TimeSpan.FromSeconds(30), CultureInfo.GetCultureInfo("ar-EG"), CultureInfo.InvariantCulture]
            )!;
        retryArEg.Code.Should().Be("order:payment:retry_limit_exceeded");
        retryArEg.RetryAfter.Should().Be(TimeSpan.FromSeconds(30));
        // ar-EG did not override retry_limit_exceeded, so it falls back to ar!
        retryArEg.Message.Should().Be("تجاوزت الحد المسموح (5). حاول بعد 30s.");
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
                  "limit_exceeded": "Limit {@limit} exceeded."
                },
                "rate_limited": {
                  "slow_down": "Slow down.",
                  "daily_limit": "At most {@limit} a day."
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
                .Be("تم تجاوز الحد 10.");
            localizer.Localize(new ConflictError("billing:limit_exceeded", "fallback")).Should().BeNull();
            localizer.Localize(new ConflictError("unknown:code", "fallback")).Should().BeNull();
            localizer.Localize(Error.RateLimited("billing:slow_down", "fallback", default)).Should().Be("أبطئ.");
            localizer
                .Localize(Error.RateLimited("billing:daily_limit", "fallback", default).WithParam("limit", 3))
                .Should()
                .Be("الحد اليومي 3.");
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
                  "rate_limit": "Too many tries ({@maxAttempts}) in {window}."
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
                "rate_limited": { "plain": "Later.", "named": "Again in {@retryAfter}." }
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
}
