// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Tests.Helpers;

namespace Tests;

public sealed class ResourceCatalogGeneratorTests : TestBase
{
    [Fact]
    public async Task should_generate_errors_messages_text_and_assembly_catalog_from_json_pair()
    {
        const string enJson = """
            {
              "name": "Order",
              "prefix": "order",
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
                  "retry_limit_exceeded": "تجاوزت الحد المسموح ({@maxAttempts}). حاول مرة أخرى بعد {wait}."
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

        var (driver, compilation, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles:
            [
                ("/proj/Orders/Resources/Orders.en.res.json", enJson),
                ("/proj/Orders/Resources/Orders.ar.res.json", arJson),
            ],
            globalOptions: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["build_property.RootNamespace"] = "MyApp",
                ["build_property.ProjectDir"] = "/proj",
            }
        );

        diagnostics.Should().BeEmpty();
        compilation.GetDiagnostics(AbortToken).Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        await Verify(driver).UseDirectory("Snapshots");
    }

    [Fact]
    public async Task should_emit_private_backing_helper_when_handwritten_partial_method_exists()
    {
        const string enJson = """
            {
              "name": "Order",
              "prefix": "order",
              "namespace": "MyApp.Orders",
              "errors": {
                "payment": {
                  "rate_limited": {
                    "retry_limit_exceeded": "Too many attempts ({@maxAttempts}). Try again in {wait}.",
                    "@retry_limit_exceeded": {
                      "params": { "@maxAttempts": "int" }
                    }
                  }
                }
              }
            }
            """;

        const string arJson = """
            {
              "errors": {
                "payment": {
                  "retry_limit_exceeded": "تجاوزت الحد المسموح ({@maxAttempts}). حاول مرة أخرى بعد {wait}."
                }
              }
            }
            """;

        const string partialOverride = """
            using System;
            using System.Globalization;
            using Headless.Primitives;

            namespace MyApp.Orders;

            public static partial class OrderErrors
            {
                public static partial class Payment
                {
                    public static RateLimitedError RetryLimitExceeded(int maxAttempts, TimeSpan period) =>
                        _RetryLimitExceeded(maxAttempts, $"{period.TotalSeconds}s", period)
                            .WithParam("period", period.ToString("c", CultureInfo.InvariantCulture));
                }
            }
            """;

        var (driver, compilation, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Orders.en.res.json", enJson), ("/proj/Orders.ar.res.json", arJson)],
            csharpSources: [("/proj/OrderErrors.cs", partialOverride)]
        );

        diagnostics.Should().BeEmpty();
        compilation.GetDiagnostics(AbortToken).Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        await Verify(driver).UseDirectory("Snapshots");
    }

    [Fact]
    public async Task should_generate_error_localizer_when_marked_with_attribute()
    {
        const string enJson = """
            {
              "name": "Billing",
              "prefix": "billing",
              "namespace": "MyApp.Billing",
              "errors": {
                "conflict": {
                  "card_expired": "Card is expired.",
                  "limit_exceeded": "Limit {@limit} exceeded.",
                  "@limit_exceeded": {
                    "params": { "@limit": "int" }
                  }
                }
              }
            }
            """;

        const string arJson = """
            {
              "errors": {
                "card_expired": "البطاقة منتهية الصلاحية.",
                "limit_exceeded": "تم تجاوز الحد {@limit}."
              }
            }
            """;

        const string localizerSource = """
            using Headless.Primitives;

            namespace MyApp.Billing;

            [GenerateErrorLocalizer]
            public sealed partial class BillingErrorLocalizer;
            """;

        var (driver, compilation, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Billing.en.res.json", enJson), ("/proj/Billing.ar.res.json", arJson)],
            csharpSources: [("/proj/BillingErrorLocalizer.cs", localizerSource)]
        );

        diagnostics.Should().BeEmpty();
        compilation.GetDiagnostics(AbortToken).Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        await Verify(driver).UseDirectory("Snapshots");
    }

    [Fact]
    public void should_generate_text_only_catalog_without_headless_primitives_reference()
    {
        const string enJson = """
            {
              "name": "Greeting",
              "namespace": "StandaloneApp",
              "text": {
                "welcome": "Welcome, {userName}!"
              }
            }
            """;

        var (driver, compilation, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Greeting.res.json", enJson)],
            references: ResourceGeneratorTestHarness.MinimalReferencesWithoutPrimitives()
        );

        diagnostics.Should().BeEmpty();
        compilation.GetDiagnostics(AbortToken).Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        var sources = driver.GetRunResult().Results.Single().GeneratedSources;
        sources.Should().ContainSingle(s => s.HintName.EndsWith("Greeting.g.cs", StringComparison.Ordinal));
        sources
            .Should()
            .NotContain(s => string.Equals(s.HintName, "HeadlessResourceCatalog.g.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void should_support_plain_json_when_marked_with_headless_resource_metadata()
    {
        const string enJson = """
            {
              "name": "Sample",
              "namespace": "MyApp",
              "text": {
                "hello": "Hello!"
              }
            }
            """;

        const string ignoredJson = """{ "ConnectionStrings": { "Default": "Host=localhost" } }""";

        var (driver, compilation, diagnostics) = ResourceGeneratorTestHarness.RunGenerator(
            additionalFiles: [("/proj/Resources/Sample.en.json", enJson), ("/proj/appsettings.json", ignoredJson)],
            perFileMetadata: new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal)
            {
                ["/proj/Resources/Sample.en.json"] = new(StringComparer.Ordinal)
                {
                    ["build_metadata.AdditionalFiles.HeadlessResource"] = "true",
                },
            }
        );

        diagnostics.Should().BeEmpty();
        compilation.GetDiagnostics(AbortToken).Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        driver.GetRunResult().Results.Single().GeneratedSources.Should().ContainSingle();
    }
}
