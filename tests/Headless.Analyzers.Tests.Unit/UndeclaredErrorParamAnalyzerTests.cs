// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Analyzers;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Tests;

public sealed class UndeclaredErrorParamAnalyzerTests : TestBase
{
    // The shape the catalog generator writes. Closed has a wrapper written by hand, so its generated method is private.
    private const string _Catalog = """
        [System.CodeDom.Compiler.GeneratedCode("Headless.Resources.Generator", "1.0.0")]
        public static partial class OrderErrors
        {
            public static ConflictError LimitReached(int limit, string owner) =>
                new("order:limit_reached", "The limit is reached.", ("limit", limit), ("owner", owner));

            public static ConflictError Locked() => new("order:locked", "The order is locked.");

            public static ConflictError Unknown() => new("order:unknown", "Built by an older generator.");

            private static ConflictError _Closed() => new("order:closed", "The order is closed.");

            public static class Coupon
            {
                public static ValidationError Expired() => new("order:coupon_expired", "The coupon expired.");
            }

            public static class Codes
            {
                [ResourceCatalogParams("limit", "owner")]
                public const string LimitReached = "order:limit_reached";

                [ResourceCatalogParams]
                public const string Locked = "order:locked";

                public const string Unknown = "order:unknown";

                [ResourceCatalogParams]
                public const string Closed = "order:closed";

                public static class Coupon
                {
                    [ResourceCatalogParams]
                    public const string Expired = "order:coupon_expired";
                }
            }
        }

        """;

    private const string _Wrapper = """
        public static partial class OrderErrors
        {
            public static ConflictError Closed() => _Closed();

            public static ConflictError Merged() => new("order:merged", "Written by hand.");
        }

        """;

    [Theory]
    [InlineData("""OrderErrors.Locked().WithParam("at", 1)""", "order:locked", "at")]
    [InlineData("""OrderErrors.LimitReached(1, "x").WithParam("at", 1)""", "order:limit_reached", "at")]
    [InlineData("""OrderErrors.Coupon.Expired().WithParam("at", 1)""", "order:coupon_expired", "at")]
    [InlineData("""OrderErrors.Closed().WithParam("at", 1)""", "order:closed", "at")]
    [InlineData(
        """OrderErrors.LimitReached(1, "x").WithParam("limit", 2).WithParam("at", 1)""",
        "order:limit_reached",
        "at"
    )]
    [InlineData(
        """OrderErrors.LimitReached(1, "x").WithParam("at", 1).WithParam("limit", 2)""",
        "order:limit_reached",
        "at"
    )]
    [InlineData("""(OrderErrors.Locked() with { Message = "Later." }).WithParam("at", 1)""", "order:locked", "at")]
    [InlineData("""((Error)OrderErrors.Locked()).WithParam("at", 1)""", "order:locked", "at")]
    [InlineData(
        """ErrorExtensions.WithParam(value: 1, key: "at", error: OrderErrors.Locked())""",
        "order:locked",
        "at"
    )]
    [InlineData(
        """(late ? OrderErrors.LimitReached(1, "x") : OrderErrors.Locked()).WithParam("limit", 1)""",
        "order:locked",
        "limit"
    )]
    [InlineData(
        """(late ? OrderErrors.Locked() : OrderErrors.LimitReached(1, "x")).WithParam("limit", 1)""",
        "order:locked",
        "limit"
    )]
    [InlineData("""(held ?? OrderErrors.Locked()).WithParam("at", 1)""", "order:locked", "at")]
    [InlineData(
        """(late switch { true => OrderErrors.Locked(), _ => Error.Conflict("Taken.") }).WithParam("at", 1)""",
        "order:locked",
        "at"
    )]
    [InlineData(
        """OrderErrors.LimitReached(1, "x").WithParams(new Dictionary<string, object?> { ["limit"] = 1, ["at"] = 2 })""",
        "order:limit_reached",
        "at"
    )]
    [InlineData(
        """OrderErrors.LimitReached(1, "x").WithParams(new Dictionary<string, object?> { { "limit", 1 }, { "at", 2 } })""",
        "order:limit_reached",
        "at"
    )]
    [InlineData("""(late ? OrderErrors.Locked() : null)?.WithParam("at", 1)""", "order:locked", "at")]
    [InlineData(
        """(late switch { true => OrderErrors.Locked(), _ => null })?.WithParam("at", 1)""",
        "order:locked",
        "at"
    )]
    [InlineData(
        """(late ? OrderErrors.LimitReached(1, "x") : null)?.WithParam("limit", 2)?.WithParam("at", 1)""",
        "order:limit_reached",
        "at"
    )]
    [InlineData(
        """((late ? OrderErrors.LimitReached(1, "x") : null)?.WithParam("limit", 2))?.WithParam("at", 1)""",
        "order:limit_reached",
        "at"
    )]
    [InlineData(
        """(late ? OrderErrors.LimitReached(1, "x") : OrderErrors.LimitReached(2, "y")).WithParam("at", 1)""",
        "order:limit_reached",
        "at"
    )]
    [InlineData(
        """(late switch { true => OrderErrors.Locked(), _ => held ?? OrderErrors.Locked() }).WithParam("at", 1)""",
        "order:locked",
        "at"
    )]
    public async Task should_report_a_literal_key_the_entry_does_not_declare(string expression, string code, string key)
    {
        var diagnostic = (await _AnalyzeAsync(expression)).Should().ContainSingle().Subject;

        diagnostic.Id.Should().Be("HF3008");
        diagnostic
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .StartWith($"The catalog entry of '{code}' does not declare the param '{key}'")
            .And.Contain($"""add "@{key}": "<type>" to the "params" of that entry""");
        diagnostic
            .Location.SourceTree!.GetText(AbortToken)
            .ToString(diagnostic.Location.SourceSpan)
            .Should()
            .Be($"\"{key}\"");
    }

    [Fact]
    public async Task should_report_each_undeclared_key_when_one_call_adds_several()
    {
        var diagnostics = await _AnalyzeAsync(
            """OrderErrors.Locked().WithParams(new Dictionary<string, object?> { ["at"] = 1, ["by"] = 2 })"""
        );

        diagnostics.Should().HaveCount(2).And.OnlyContain(diagnostic => diagnostic.Id == "HF3008");
    }

    [Fact]
    public async Task should_report_each_entry_when_the_arms_create_different_errors()
    {
        var diagnostics = await _AnalyzeAsync(
            """(late ? OrderErrors.Locked() : OrderErrors.LimitReached(1, "x")).WithParam("at", 1)"""
        );

        diagnostics
            .Select(diagnostic => diagnostic.GetMessage(CultureInfo.InvariantCulture))
            .Should()
            .HaveCount(2)
            .And.ContainSingle(message => message.Contains("'order:locked'", StringComparison.Ordinal))
            .And.ContainSingle(message => message.Contains("'order:limit_reached'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_report_inside_the_wrapper_of_a_generated_method()
    {
        var diagnostics = await _AnalyzeAsync(
            "OrderErrors.Closed(1)",
            """
            public static partial class OrderErrors
            {
                public static ConflictError Closed(int at) => _Closed().WithParam("at", at);
            }

            """
        );

        var diagnostic = diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("HF3008");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain("'order:closed'");
    }

    [Fact]
    public async Task should_take_a_wrapper_to_return_the_entry_it_is_named_after()
    {
        // A compiled wrapper has no body to read, so its name is all the rule has. The guide says when to suppress.
        var diagnostics = await _AnalyzeAsync(
            """OrderErrors.Closed().WithParam("limit", 1)""",
            """
            public static partial class OrderErrors
            {
                public static ConflictError Closed() => LimitReached(1, "x");
            }

            """
        );

        diagnostics.Should().ContainSingle().Which.Id.Should().Be("HF3008");
    }

    [Theory]
    [InlineData("""OrderErrors.LimitReached(1, "x").WithParam("limit", 2)""")]
    [InlineData("""OrderErrors.LimitReached(1, "x").WithParam("Owner", "y")""")]
    [InlineData("""OrderErrors.LimitReached(1, "x").WithParams(new Dictionary<string, object?> { ["limit"] = 1 })""")]
    public async Task should_accept_a_declared_key(string expression)
    {
        (await _AnalyzeAsync(expression)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("OrderErrors.Locked().WithParam(key, 1)")]
    [InlineData("OrderErrors.Locked().WithParam(Key, 1)")]
    [InlineData("OrderErrors.Locked().WithParam(nameof(late), 1)")]
    [InlineData("""OrderErrors.Locked().WithParam($"at{key}", 1)""")]
    [InlineData("OrderErrors.Locked().WithParams(new Dictionary<string, object?> { [key] = 1 })")]
    [InlineData("OrderErrors.Locked().WithParams(values)")]
    public async Task should_not_check_a_key_that_is_not_a_literal(string expression)
    {
        (await _AnalyzeAsync(expression)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("""Error.Conflict("Taken.").WithParam("at", 1)""")]
    [InlineData("""new ConflictError(OrderErrors.Codes.Locked, "Locked.").WithParam("at", 1)""")]
    [InlineData("""OrderErrors.Unknown().WithParam("at", 1)""")]
    [InlineData("""OrderErrors.Merged().WithParam("at", 1)""")]
    [InlineData("""(OrderErrors.Locked() with { Code = key }).WithParam("at", 1)""")]
    // Not followed: the guide says so.
    [InlineData("""held!.WithParam("at", 1)""")]
    public async Task should_say_nothing_when_the_declared_params_are_unknown(string expression)
    {
        (await _AnalyzeAsync(expression)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("""OrderErrors.Locked().WithParam("at", 1)""", 1)]
    [InlineData("""OrderErrors.Closed().WithParam("at", 1)""", 1)]
    [InlineData("""OrderErrors.Coupon.Expired().WithParam("at", 1)""", 1)]
    [InlineData("""OrderErrors.LimitReached(1, "x").WithParam("limit", 2)""", 0)]
    public async Task should_read_the_declared_params_of_a_compiled_catalog(string expression, int expected)
    {
        using var assembly = new MemoryStream();
        AnalyzerHarness.Compile(_Catalog + _Wrapper, AbortToken).Emit(assembly, cancellationToken: AbortToken);

        var host = GeneratorCompilation.Create(
            "Tests.Host",
            [
                (
                    "Host.cs",
                    $"using Headless.Primitives;\npublic static class Host {{ public static Error M() => {expression}; }}"
                ),
            ],
            [.. AnalyzerHarness.References, MetadataReference.CreateFromImage(assembly.ToArray())]
        );

        host.GetDiagnostics(AbortToken).Where(item => item.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        var diagnostics = await host.WithAnalyzers([new UndeclaredErrorParamAnalyzer()])
            .GetAnalyzerDiagnosticsAsync(AbortToken);

        diagnostics.Should().HaveCount(expected).And.OnlyContain(diagnostic => diagnostic.Id == "HF3008");
    }

    private Task<ImmutableArray<Diagnostic>> _AnalyzeAsync(string expression, string wrapper = _Wrapper)
    {
        return AnalyzerHarness.AnalyzeAsync(
            $$"""
            {{_Catalog}}
            {{wrapper}}
            public sealed class Sample
            {
                private const string Key = "at";

                public Error M(bool late, string key, ConflictError? held, Dictionary<string, object?> values) =>
                    {{expression}};
            }
            """,
            AbortToken,
            new UndeclaredErrorParamAnalyzer()
        );
    }
}
