// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using System.Globalization;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Tests.Helpers;

namespace Tests;

public sealed class ErrorCodeLiteralAnalyzerTests : TestBase
{
    [Theory]
    [InlineData("new InvalidRequestError(\"sample:raw\", \"Raw.\")")]
    [InlineData("new ValidationError(\"sample:raw\", \"Raw.\")")]
    [InlineData("new UnauthenticatedError(\"sample:raw\", \"Raw.\")")]
    [InlineData("new ForbiddenError(\"sample:raw\", \"Raw.\")")]
    [InlineData("new NotFoundError(\"sample:raw\", \"Raw.\")")]
    [InlineData("new ConflictError(\"sample:raw\", \"Raw.\")")]
    [InlineData("new PreconditionFailedError(\"sample:raw\", \"Raw.\")")]
    [InlineData("new RateLimitedError(\"sample:raw\", \"Raw.\", default)")]
    [InlineData("new UnavailableError(\"sample:raw\", \"Raw.\")")]
    [InlineData("Error.InvalidRequest(\"sample:raw\", \"Raw.\")")]
    [InlineData("Error.NotFound(\"sample:raw\", \"Raw.\")")]
    [InlineData("Error.Conflict(\"sample:raw\", \"Raw.\")")]
    [InlineData("Error.Forbidden(\"sample:raw\", \"Raw.\")")]
    [InlineData("Error.Unauthenticated(\"sample:raw\", \"Raw.\")")]
    [InlineData("Error.PreconditionFailed(\"sample:raw\", \"Raw.\")")]
    [InlineData("Error.RateLimited(\"sample:raw\", \"Raw.\", default)")]
    [InlineData("Error.Unavailable(\"sample:raw\", \"Raw.\")")]
    [InlineData("new ConflictError(SampleErrorCodes.Known, \"Raw.\") { Code = \"sample:raw\" }")]
    [InlineData("Error.Unavailable() with { Code = \"sample:raw\" }")]
    [InlineData("Error.NotFound(nameof(Usage), \"Raw.\")")]
    [InlineData("Error.Conflict($\"sample:{1}\", \"Raw.\")")]
    [InlineData("new Declined(\"sample:raw\")")]
    public async Task should_report_HRESX100_for_a_raw_code_of_any_error(string expression)
    {
        var diagnostics = await _AnalyzeAsync(expression);

        diagnostics.Should().ContainSingle(d => d.Id == "HRESX100");
    }

    [Fact]
    public async Task should_report_HRESX100_for_a_raw_code_passed_to_the_base_of_an_application_error()
    {
        const string types = """
            public sealed record Primary() : ConflictError("sample:raw_1", "Raw.");

            public sealed record Body : UnavailableError
            {
                public Body() : base("sample:raw_2", "Raw.") { }
            }
            """;

        var diagnostics = await _AnalyzeAsync("new Primary()", types);

        diagnostics
            .Where(d => string.Equals(d.Id, "HRESX100", StringComparison.Ordinal))
            .Select(d => d.GetMessage(CultureInfo.InvariantCulture))
            .Should()
            .HaveCount(2)
            .And.Contain(message => message.Contains("sample:raw_1", StringComparison.Ordinal))
            .And.Contain(message => message.Contains("sample:raw_2", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("new ConflictError(SampleErrorCodes.Known, \"Ok.\")")]
    [InlineData("Error.NotFound(SampleErrorCodes.Known, \"Ok.\")")]
    [InlineData("Error.Conflict(\"Taken.\")")]
    [InlineData("Error.Unavailable() with { Message = \"Later.\" }")]
    [InlineData("Error.Conflict(\"Taken.\").Find(\"sample:lookup\")")]
    [InlineData("Error.Validation((\"email\", \"Required.\"))")]
    public async Task should_accept_a_declared_code_and_a_lookup(string expression)
    {
        (await _AnalyzeAsync(expression)).Should().BeEmpty();
    }

    private Task<ImmutableArray<Diagnostic>> _AnalyzeAsync(string expression, string types = "")
    {
        var source = $$"""
            using Headless.Primitives;

            namespace Demo;

            public static class SampleErrorCodes
            {
                public const string Known = "sample:known";
            }

            public sealed record Declined(string code) : ConflictError(code, "Declined.");

            {{types}}

            public static class Usage
            {
                public static object? Example() => {{expression}};
            }
            """;

        return ResourceGeneratorTestHarness.RunAnalyzerAsync(
            [("/proj/Usage.cs", source)],
            cancellationToken: AbortToken
        );
    }

    [Fact]
    public async Task should_report_HRESX010_when_handwritten_error_codes_duplicates_generated_catalog()
    {
        const string catalogJson = """
            {
              "name": "Order",
              "prefix": "order",
              "namespace": "Demo",
              "errors": {
                "conflict": {
                  "already_cancelled": "Order is already cancelled."
                }
              }
            }
            """;

        const string handwrittenCodes = """
            namespace Demo;

            public static class LegacyOrderErrorCodes
            {
                public const string AlreadyCancelled = "order:already_cancelled";
            }
            """;

        var diagnostics = await ResourceGeneratorTestHarness.RunAnalyzerAsync(
            csharpSources: [("/proj/LegacyOrderErrorCodes.cs", handwrittenCodes)],
            additionalFiles: [("/proj/Order.res.json", catalogJson)],
            cancellationToken: AbortToken
        );

        diagnostics.Should().ContainSingle(d => d.Id == "HRESX010");
    }

    [Fact]
    public async Task should_report_HRESX010_for_duplicate_wire_code_in_internal_nested_error_codes_class()
    {
        const string catalogJson = """
            {
              "name": "Order",
              "prefix": "order",
              "namespace": "Demo",
              "errors": {
                "conflict": {
                  "already_cancelled": "Order is already cancelled."
                }
              }
            }
            """;

        const string handwrittenCodes = """
            namespace Demo;

            internal static class LegacyOrderErrorCodes
            {
                internal static class Payment
                {
                    internal const string AlreadyCancelled = "order:already_cancelled";
                }
            }
            """;

        var diagnostics = await ResourceGeneratorTestHarness.RunAnalyzerAsync(
            csharpSources: [("/proj/LegacyOrderErrorCodes.cs", handwrittenCodes)],
            additionalFiles: [("/proj/Order.res.json", catalogJson)],
            cancellationToken: AbortToken
        );

        diagnostics.Should().ContainSingle(d => d.Id == "HRESX010");
    }

    [Fact]
    public async Task should_report_HRESX100_on_concatenated_string_literals_and_allow_constant_expressions()
    {
        const string source = """
            using Headless.Primitives;

            namespace Demo;

            public static class SampleErrorCodes
            {
                public const string Prefix = "sample:";
                public const string Suffix = "dup";
            }

            public static class Usage
            {
                public static void Examples(string dynamicSuffix)
                {
                    _ = new ConflictError("order:" + "cancelled", "Concatenated literals");
                    _ = Error.Conflict("order:" + "payment:" + "dup", "Multi-part concatenation");
                    _ = Error.Conflict("order:" + dynamicSuffix, "Literal plus variable");
                    _ = Error.Conflict(SampleErrorCodes.Prefix + "raw", "Constant plus literal");

                    // Valid: pure constant concatenation contains no raw literal.
                    _ = new ConflictError(SampleErrorCodes.Prefix + SampleErrorCodes.Suffix, "Ok");
                }
            }
            """;

        var diagnostics = await ResourceGeneratorTestHarness.RunAnalyzerAsync(
            [("/proj/Usage.cs", source)],
            cancellationToken: AbortToken
        );

        var hresx100 = diagnostics.Where(d => string.Equals(d.Id, "HRESX100", StringComparison.Ordinal)).ToList();
        hresx100.Should().HaveCount(4);
        hresx100
            .Select(d => d.GetMessage())
            .Should()
            .Contain(m => m.Contains("order:cancelled", StringComparison.Ordinal));
        hresx100
            .Select(d => d.GetMessage())
            .Should()
            .Contain(m => m.Contains("order:payment:dup", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_report_HRESX100_for_conditional_coalesced_switch_and_interpolated_addition_error_codes()
    {
        const string source = """
            using Headless.Primitives;

            namespace Demo;

            public static class SampleErrorCodes
            {
                public const string Known = "sample:known";
                public const string Other = "sample:other";
            }

            public static class Usage
            {
                public static void Examples(bool flag, string? dynamicCode, int kind)
                {
                    _ = new ConflictError(flag ? "sample:raw_true" : SampleErrorCodes.Known, "Raw.");
                    _ = new ConflictError(flag ? SampleErrorCodes.Known : "sample:raw_false", "Raw.");
                    _ = Error.Conflict(dynamicCode ?? "sample:raw_coalesce", "Raw.");
                    _ = Error.Conflict(kind switch { 1 => "sample:raw_switch", _ => SampleErrorCodes.Known }, "Raw.");
                    _ = Error.Conflict($"sample:{kind}" + $"_{flag}", "Raw.");

                    // Valid: all branches resolve to declared constants or variables.
                    _ = new ConflictError(flag ? SampleErrorCodes.Known : SampleErrorCodes.Other, "Ok.");
                    _ = Error.Conflict(dynamicCode ?? SampleErrorCodes.Known, "Ok.");
                    _ = Error.Conflict(kind switch { 1 => SampleErrorCodes.Known, _ => SampleErrorCodes.Other }, "Ok.");
                }
            }
            """;

        var diagnostics = await ResourceGeneratorTestHarness.RunAnalyzerAsync(
            [("/proj/Usage.cs", source)],
            cancellationToken: AbortToken
        );

        var hresx100 = diagnostics.Where(d => string.Equals(d.Id, "HRESX100", StringComparison.Ordinal)).ToList();
        hresx100.Should().HaveCount(5);
    }

    [Fact]
    public async Task should_ignore_Headless_SqlErrorCodes_when_checking_HRESX010()
    {
        const string sqlCodes = """
            namespace Headless;

            public static class SqlErrorCodes
            {
                public static class PostgreSql
                {
                    public const string UniqueViolation = "23505";
                }
            }
            """;

        const string wireCodes = """
            namespace Demo;

            public static class CustomErrorCodes
            {
                public const string Duplicate = "23505";
            }
            """;

        var diagnostics = await ResourceGeneratorTestHarness.RunAnalyzerAsync(
            csharpSources: [("/proj/SqlErrorCodes.cs", sqlCodes), ("/proj/CustomErrorCodes.cs", wireCodes)],
            cancellationToken: AbortToken
        );

        diagnostics.Should().NotContain(d => d.Id == "HRESX010");
    }
}
