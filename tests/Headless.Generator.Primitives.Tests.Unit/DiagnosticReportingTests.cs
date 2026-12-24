// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generator.Primitives;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Tests.Helpers;

namespace Tests;

/// <summary>
/// Proves each reported rule lands on the construct that caused it, and that a rejected attribute is dropped rather
/// than emitted into code that does not compile.
/// </summary>
public sealed class DiagnosticReportingTests : TestBase
{
    [Fact]
    public void should_report_unsupported_underlying_type_at_the_type_name()
    {
        const string source = """
            using System;
            using Headless.Generator.Primitives;

            namespace Demo;

            public readonly partial struct Stamp : IPrimitive<Uri>
            {
                public static PrimitiveValidationResult Validate(Uri value) => PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, generated, _) = _Run(source);

        diagnostics.Should().ContainSingle().Which.Id.Should().Be("HF1001");
        _Text(source, diagnostics[0]).Should().Be("Stamp");
        diagnostics[0].GetMessage(CultureInfo.InvariantCulture).Should().Contain("System.Uri");
        generated.Should().BeEmpty();
    }

    [Fact]
    public void should_report_serialization_format_on_a_non_date_primitive_at_the_attribute()
    {
        const string source = """
            using Headless.Generator.Primitives;

            namespace Demo;

            [SerializationFormat("N2")]
            public readonly partial struct Quantity : IPrimitive<int>
            {
                public static PrimitiveValidationResult Validate(int value) => PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, generated, compilationErrors) = _Run(source);

        diagnostics.Should().ContainSingle().Which.Id.Should().Be("HF1012");
        _Text(source, diagnostics[0]).Should().Be("SerializationFormat(\"N2\")");
        // The format is dropped, so the generated primitive still compiles instead of calling int.ParseExact.
        generated.Should().NotBeEmpty();
        compilationErrors.Should().BeEmpty();
    }

    [Fact]
    public void should_accept_serialization_format_on_a_date_primitive()
    {
        const string source = """
            using System;
            using Headless.Generator.Primitives;

            namespace Demo;

            [SerializationFormat("yyyy-MM-dd")]
            public readonly partial struct BirthDate : IPrimitive<DateOnly>
            {
                public static PrimitiveValidationResult Validate(DateOnly value) => PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, generated, compilationErrors) = _Run(source);

        diagnostics.Should().BeEmpty();
        generated.Should().Contain(text => text.Contains("yyyy-MM-dd", StringComparison.Ordinal));
        compilationErrors.Should().BeEmpty();
    }

    [Fact]
    public void should_report_supported_operations_on_a_non_numeric_primitive_at_the_attribute()
    {
        const string source = """
            using Headless.Generator.Primitives;

            namespace Demo;

            [SupportedOperations(Addition = true)]
            public sealed partial class Code : IPrimitive<string>
            {
                public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, generated, compilationErrors) = _Run(source);

        diagnostics.Should().ContainSingle().Which.Id.Should().Be("HF1013");
        _Text(source, diagnostics[0]).Should().Be("SupportedOperations(Addition = true)");
        generated.Should().NotBeEmpty();
        compilationErrors.Should().BeEmpty();
    }

    [Fact]
    public void should_report_a_nested_primitive_at_the_type_name_and_generate_nothing()
    {
        const string source = """
            using Headless.Generator.Primitives;

            namespace Demo;

            public static partial class Outer
            {
                public readonly partial struct Inner : IPrimitive<int>
                {
                    public static PrimitiveValidationResult Validate(int value) => PrimitiveValidationResult.Ok;
                }
            }
            """;

        var (diagnostics, generated, _) = _Run(source);

        diagnostics.Should().ContainSingle().Which.Id.Should().Be("HF1004");
        _Text(source, diagnostics[0]).Should().Be("Inner");
        generated.Should().BeEmpty();
    }

    [Fact]
    public void should_report_a_generic_primitive_at_the_type_name_and_generate_nothing()
    {
        const string source = """
            using Headless.Generator.Primitives;

            namespace Demo;

            public readonly partial struct Tagged<TTag> : IPrimitive<int>
            {
                public static PrimitiveValidationResult Validate(int value) => PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, generated, _) = _Run(source);

        diagnostics.Should().ContainSingle().Which.Id.Should().Be("HF1005");
        _Text(source, diagnostics[0]).Should().Be("Tagged");
        generated.Should().BeEmpty();
    }

    [Fact]
    public void should_report_an_id_prefix_on_a_primitive_that_does_not_wrap_string_at_the_attribute()
    {
        const string source = """
            using Headless.Generator.Primitives;

            namespace Demo;

            [IdPrefix("cnt-")]
            public sealed partial class Count : IPrimitive<int>
            {
                public static PrimitiveValidationResult Validate(int value) => PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, _, compilationErrors) = _Run(source);

        var error = diagnostics.Should().ContainSingle(d => d.Severity == DiagnosticSeverity.Error).Which;
        error.Id.Should().Be("HF1006");
        _Text(source, error).Should().Be("IdPrefix(\"cnt-\")");
        compilationErrors.Should().BeEmpty();
    }

    [Fact]
    public void should_report_an_id_prefix_on_a_primitive_that_wraps_another_primitive()
    {
        const string source = """
            using Headless.Generator.Primitives;

            namespace Demo;

            public sealed partial class OrderId : IPrimitive<string>
            {
                public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
            }

            [IdPrefix("pri-")]
            public sealed partial class PriorityOrderId : IPrimitive<OrderId>
            {
                public static PrimitiveValidationResult Validate(OrderId value) => PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, _, compilationErrors) = _Run(source);

        diagnostics.Should().ContainSingle(d => d.Severity == DiagnosticSeverity.Error).Which.Id.Should().Be("HF1006");
        compilationErrors.Should().BeEmpty();
    }

    [Fact]
    public void should_not_report_a_prefixed_id_as_overlapping_itself_when_each_part_has_a_base_list()
    {
        const string source = """
            using Headless.Generator.Primitives;

            namespace Demo;

            [IdPrefix("ord-")]
            public sealed partial class OrderId : IPrimitive<string>;

            public sealed partial class OrderId : IPrimitive;
            """;

        var (diagnostics, _, compilationErrors) = _Run(source);

        diagnostics.Should().BeEmpty();
        compilationErrors.Should().BeEmpty();
    }

    [Theory]
    [InlineData("\"\"")]
    [InlineData("\"ord -\"")]
    [InlineData("null!")]
    public void should_report_an_id_prefix_that_is_empty_or_has_whitespace_at_the_attribute(string prefix)
    {
        var source = $$"""
            using Headless.Generator.Primitives;

            namespace Demo;

            [IdPrefix({{prefix}})]
            public sealed partial class OrderId : IPrimitive<string>
            {
                public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, _, compilationErrors) = _Run(source);

        diagnostics.Should().ContainSingle().Which.Id.Should().Be("HF1007");
        _Text(source, diagnostics[0]).Should().Be($"IdPrefix({prefix})");
        compilationErrors.Should().BeEmpty();
    }

    [Theory]
    [InlineData("ord-", "ord-")]
    [InlineData("ord-", "ord-item-")]
    public void should_report_an_id_prefix_that_another_id_would_accept(string shorter, string longer)
    {
        var source = $$"""
            using Headless.Generator.Primitives;

            namespace Demo;

            [IdPrefix("{{longer}}")]
            public sealed partial class OrderItemId : IPrimitive<string>;

            [IdPrefix("{{shorter}}")]
            public sealed partial class OrderId : IPrimitive<string>;

            [IdPrefix("inv-")]
            public sealed partial class InvoiceId : IPrimitive<string>;
            """;

        var (diagnostics, _, compilationErrors) = _Run(source);

        diagnostics.Should().ContainSingle().Which.Id.Should().Be("HF1008");
        _Text(source, diagnostics[0]).Should().Be($"IdPrefix(\"{longer}\")");
        diagnostics[0]
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("Demo.OrderId")
            .And.Contain("Demo.OrderItemId");
        compilationErrors.Should().BeEmpty();
    }

    private static (ImmutableArray<Diagnostic> Diagnostics, string[] Generated, Diagnostic[] CompilationErrors) _Run(
        string source
    )
    {
        var compilation = GeneratorCompilation.Create(
            "Diagnostics.Primitives",
            [("primitives.cs", source)],
            TestHelpers.References.Value
        );

        CSharpGeneratorDriver
            .Create(new PrimitiveGenerator())
            .WithUpdatedParseOptions(GeneratorCompilation.ParseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics, AbortToken);

        var generated = output.SyntaxTrees.Skip(1).Select(tree => tree.ToString()).ToArray();
        var errors = output
            .GetDiagnostics(AbortToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray();

        return (diagnostics, generated, errors);
    }

    private static string _Text(string source, Diagnostic diagnostic) =>
        source[diagnostic.Location.SourceSpan.Start..diagnostic.Location.SourceSpan.End];
}
