// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Tests.Helpers;

namespace Tests;

public sealed class ErrorCodeLiteralAnalyzerTests : TestBase
{
    [Fact]
    public async Task should_report_HRESX100_on_raw_string_literals_and_allow_constants()
    {
        const string source = """
            using Headless.Primitives;

            namespace Demo;

            public static class SampleErrorCodes
            {
                public const string Duplicate = "sample:duplicate";
            }

            public static class Usage
            {
                public static void Examples()
                {
                    _ = new ErrorDescriptor("sample:raw_1", "Raw description");
                    _ = new ConflictError("sample:raw_2", "Raw conflict");
                    _ = Error.Conflict("sample:raw_3", "Raw conflict");
                    _ = Error.Unauthenticated("Raw unauthenticated", "sample:raw_4");
                    _ = Error.PreconditionFailed("Raw precondition", "sample:raw_5");

                    // Valid: constant references, default code arguments, and lookups by code should not be flagged.
                    _ = new ErrorDescriptor(SampleErrorCodes.Duplicate, "Ok");
                    _ = Error.Conflict(SampleErrorCodes.Duplicate, "Ok");
                    _ = Error.Conflict(new ErrorDescriptor(SampleErrorCodes.Duplicate, "Ok"));
                    _ = Error.Unauthenticated("Default unauthenticated code");
                    _ = Error.Conflict("Taken.").FindDescriptor("sample:lookup");
                }
            }
            """;

        var diagnostics = await ResourceGeneratorTestHarness.RunAnalyzerAsync(
            [("/proj/Usage.cs", source)],
            cancellationToken: AbortToken
        );

        var hresx100 = diagnostics.Where(d => string.Equals(d.Id, "HRESX100", StringComparison.Ordinal)).ToList();
        hresx100.Should().HaveCount(5);
        hresx100
            .Select(d => d.GetMessage())
            .Should()
            .Contain(m => m.Contains("sample:raw_1", StringComparison.Ordinal));
        hresx100
            .Select(d => d.GetMessage())
            .Should()
            .Contain(m => m.Contains("sample:raw_5", StringComparison.Ordinal));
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
                    _ = new ErrorDescriptor("order:" + "cancelled", "Concatenated literals");
                    _ = Error.Conflict("order:" + "payment:" + "dup", "Multi-part concatenation");
                    _ = Error.Conflict("order:" + dynamicSuffix, "Literal plus variable");
                    _ = Error.Conflict(SampleErrorCodes.Prefix + "raw", "Constant plus literal");

                    // Valid: pure constant concatenation contains no raw literal.
                    _ = new ErrorDescriptor(SampleErrorCodes.Prefix + SampleErrorCodes.Suffix, "Ok");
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
