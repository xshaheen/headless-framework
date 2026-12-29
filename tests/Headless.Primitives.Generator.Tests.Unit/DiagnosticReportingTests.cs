// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives.Generator;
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
            using Headless.Primitives.Generator;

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
            using Headless.Primitives.Generator;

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
            using Headless.Primitives.Generator;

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
            using Headless.Primitives.Generator;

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
            using Headless.Primitives.Generator;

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
            using Headless.Primitives.Generator;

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
            using Headless.Primitives.Generator;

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
            using Headless.Primitives.Generator;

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
            using Headless.Primitives.Generator;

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
            using Headless.Primitives.Generator;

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
            using Headless.Primitives.Generator;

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

    [Fact]
    public void should_report_hf1001_without_hanging_on_cyclic_primitives()
    {
        const string source = """
            using Headless.Primitives.Generator;

            namespace Demo;

            public sealed partial class Alpha : IPrimitive<Beta>
            {
                public static PrimitiveValidationResult Validate(Beta value) => PrimitiveValidationResult.Ok;
            }

            public sealed partial class Beta : IPrimitive<Alpha>
            {
                public static PrimitiveValidationResult Validate(Alpha value) => PrimitiveValidationResult.Ok;
            }

            public sealed partial class Self : IPrimitive<Self>
            {
                public static PrimitiveValidationResult Validate(Self value) => PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, generated, _) = _Run(source);

        diagnostics.Where(d => string.Equals(d.Id, "HF1001", StringComparison.Ordinal)).Should().HaveCount(3);
        generated.Should().BeEmpty();
    }

    [Fact]
    public void should_report_hf1001_without_crashing_when_nested_parent_wraps_non_named_type()
    {
        const string source = """
            using Headless.Primitives.Generator;

            namespace Demo;

            public sealed partial class Bad : IPrimitive<int[]>
            {
                public static PrimitiveValidationResult Validate(int[] value) => PrimitiveValidationResult.Ok;
            }

            public sealed partial class Wrapper : IPrimitive<Bad>
            {
                public static PrimitiveValidationResult Validate(Bad value) => PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, generated, _) = _Run(source);

        diagnostics.Should().NotContain(d => string.Equals(d.Id, "HF1000", StringComparison.Ordinal));
        diagnostics.Where(d => string.Equals(d.Id, "HF1001", StringComparison.Ordinal)).Should().HaveCount(2);
        generated.Should().BeEmpty();
    }

    [Fact]
    public void should_support_primitives_implementing_iprimitive_through_an_intermediate_interface()
    {
        const string source = """
            using Headless.Primitives.Generator;

            namespace Demo;

            public interface IMyInt : IPrimitive<int>;

            public readonly partial struct Parent : IMyInt
            {
                public static PrimitiveValidationResult Validate(int value) => PrimitiveValidationResult.Ok;
            }

            public readonly partial struct Child : IPrimitive<Parent>
            {
                public static PrimitiveValidationResult Validate(Parent value) => PrimitiveValidationResult.Ok;
            }

            public interface IMyChild : IPrimitive<Parent>;

            public readonly partial struct IndirectChild : IMyChild
            {
                public static PrimitiveValidationResult Validate(Parent value) => PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, generated, compilationErrors) = _Run(source);

        diagnostics.Should().BeEmpty();
        generated.Should().NotBeEmpty();
        compilationErrors.Should().BeEmpty();
    }

    [Fact]
    public void should_isolate_emitter_failure_so_remaining_primitives_and_helpers_still_generate()
    {
        const string source = """
            using Headless.Primitives.Generator;

            namespace Demo;

            public sealed partial class OrderId : IPrimitive<string>
            {
                public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
            }

            public sealed partial class orderId : IPrimitive<string>
            {
                public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
            }

            public sealed partial class CustomerId : IPrimitive<string>
            {
                public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
            }
            """;

        var compilation = GeneratorCompilation.Create(
            "Diagnostics.Primitives",
            [("primitives.cs", source)],
            TestHelpers.References.Value
        );

        var options = new Headless.Primitives.Generator.Models.PrimitiveGlobalOptions
        {
            GenerateJsonConverters = true,
            GenerateEntityFrameworkValueConverters = true,
            GenerateDapperConverters = true,
        };

        CSharpGeneratorDriver
            .Create(new PrimitiveGenerator())
            .WithUpdatedParseOptions(GeneratorCompilation.ParseOptions)
            .WithUpdatedAnalyzerConfigOptions(new TestHelpers.PrimitiveConfigOptionsProvider(options))
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics, AbortToken);

        var hintNames = output.SyntaxTrees.Skip(1).Select(t => Path.GetFileName(t.FilePath)).ToArray();

        diagnostics.Should().ContainSingle(d => string.Equals(d.Id, "HF1000", StringComparison.Ordinal));
        hintNames.Should().Contain("Demo.OrderId.g.cs");
        hintNames.Should().Contain("Demo.CustomerId.g.cs");
        hintNames.Should().Contain("AddPrimitivesValueConvertersExtensions.g.cs");
        hintNames.Should().Contain("AddPrimitivesDapperTypeHandlersHelper.g.cs");
    }

    [Fact]
    public void should_not_emit_duplicate_diagnostics_for_partial_primitives_with_multiple_base_lists()
    {
        const string source = """
            using System;
            using Headless.Primitives.Generator;

            namespace Demo;

            [SerializationFormat("N2")]
            public sealed partial class Count : IPrimitive<int>
            {
                public static PrimitiveValidationResult Validate(int value) => PrimitiveValidationResult.Ok;
            }

            public sealed partial class Count : IEquatable<Count>;
            """;

        var (diagnostics, _, compilationErrors) = _Run(source);

        diagnostics.Where(d => string.Equals(d.Id, "HF1012", StringComparison.Ordinal)).Should().ContainSingle();
        diagnostics.Where(d => string.Equals(d.Id, "HF1015", StringComparison.Ordinal)).Should().ContainSingle();
        compilationErrors.Should().BeEmpty();
    }

    [Fact]
    public void should_not_crash_when_primitive_length_attribute_has_unbound_argument()
    {
        const string source = """
            using Headless.Primitives.Generator;

            namespace Demo;

            public static class Bounds
            {
                public static readonly int Min = 1;
            }

            [PrimitiveLength(Bounds.Min, 50)]
            public sealed partial class NonConstNote : IPrimitive<string>
            {
                public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
            }

            [PrimitiveLength(MissingConst, 50)]
            public sealed partial class BrokenNote : IPrimitive<string>
            {
                public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
            }

            public sealed partial class OrderId : IPrimitive<string>
            {
                public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, generated, _) = _Run(source);

        diagnostics.Should().BeEmpty();
        generated.Should().Contain(text => text.Contains("partial class OrderId", StringComparison.Ordinal));
        generated.Should().Contain(text => text.Contains("partial class NonConstNote", StringComparison.Ordinal));
        generated.Should().Contain(text => text.Contains("partial class BrokenNote", StringComparison.Ordinal));
    }

    [Fact]
    public void should_ignore_foreign_attributes_with_same_simple_names_as_primitive_attributes()
    {
        const string source = """
            using System;
            using Headless.Primitives.Generator;

            namespace Other.Attributes
            {
                [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
                public sealed class SerializationFormatAttribute(string format) : Attribute
                {
                    public string Format { get; } = format;
                }

                [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
                public sealed class SupportedOperationsAttribute : Attribute
                {
                    public bool Addition { get; set; }
                }

                [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
                public sealed class PrimitiveLengthAttribute(string a, string b, string c) : Attribute
                {
                    public string A { get; } = a;
                    public string B { get; } = b;
                    public string C { get; } = c;
                }

                [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
                public sealed class IdPrefixAttribute(string prefix) : Attribute
                {
                    public string Prefix { get; } = prefix;
                }
            }

            namespace Demo
            {
                [Other.Attributes.SerializationFormat("N2")]
                [Other.Attributes.SupportedOperations(Addition = true)]
                [Other.Attributes.PrimitiveLength("a", "b", "c")]
                public sealed partial class Label : IPrimitive<string>
                {
                    public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
                }

                [Other.Attributes.IdPrefix("cnt-")]
                [Other.Attributes.SupportedOperations(Addition = false)]
                public readonly partial struct BaseCount : IPrimitive<int>
                {
                    public static PrimitiveValidationResult Validate(int value) => PrimitiveValidationResult.Ok;
                }

                public readonly partial struct ChildCount : IPrimitive<BaseCount>
                {
                    public static PrimitiveValidationResult Validate(BaseCount value) => PrimitiveValidationResult.Ok;
                }
            }
            """;

        var (diagnostics, generated, compilationErrors) = _Run(source);

        diagnostics.Should().BeEmpty();
        compilationErrors.Should().BeEmpty();
        generated
            .Should()
            .Contain(text =>
                text.Contains("partial struct ChildCount", StringComparison.Ordinal)
                && text.Contains("operator +", StringComparison.Ordinal)
            );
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
