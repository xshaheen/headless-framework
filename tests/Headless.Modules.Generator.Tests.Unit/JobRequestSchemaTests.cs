// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Text.Json;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Tests;

/// <summary>The request schema and example the generator writes into each typed job's registration.</summary>
public sealed class JobRequestSchemaTests : TestBase
{
    [Fact]
    public void should_write_the_wire_shape_of_a_positional_record()
    {
        var generated = _Generate("public sealed record Request(string Name, int Count = 3);");

        generated.Diagnostics.Should().BeEmpty();
        generated
            .Schema.Should()
            .Be(
                """{"$schema":"https://json-schema.org/draft/2020-12/schema","type":"object","properties":{"Count":{"type":"integer","default":3},"Name":{"type":"string"}}}"""
            );
        generated.Example.Should().Be("""{"Count":3,"Name":"string"}""");
    }

    [Fact]
    public void should_write_an_example_the_serializer_reads_for_every_supported_shape()
    {
        var generated = _Generate(
            """
            public enum Color { Red, Green }
            [JsonConverter(typeof(JsonStringEnumConverter<Size>))]
            public enum Size { Small, [JsonStringEnumMemberName("x-large")] ExtraLarge }
            [System.Flags]
            public enum Access { None = 0, Read = 1 }

            public readonly struct Money : Headless.Primitives.Generator.IPrimitive<decimal>;

            public sealed class Line
            {
                public required string Sku { get; init; }
                [Range(1, 10)] public int Quantity { get; set; }
            }

            public sealed class Request
            {
                public char Letter { get; set; }
                public bool Flag { get; set; }
                public byte Small { get; set; }
                public uint Unsigned { get; set; }
                public double Ratio { get; set; }
                public System.Guid Id { get; set; }
                public System.DateTime At { get; set; }
                public System.DateTimeOffset AtOffset { get; set; }
                public System.DateOnly Day { get; set; }
                public System.TimeOnly Time { get; set; }
                public System.TimeSpan Duration { get; set; }
                public System.Uri? Link { get; set; }
                public byte[] Payload { get; set; } = [];
                public Color Color { get; set; }
                public Size Size { get; set; }
                public Access Access { get; set; }
                public int? Optional { get; set; }
                public Line[] Lines { get; set; } = [];
                public List<string?> Tags { get; set; } = [];
                public Dictionary<string, int> Totals { get; set; } = [];
                [JsonPropertyName("renamed_value")] public string? Renamed { get; set; }
                [JsonRequired, StringLength(5, MinimumLength = 2)] public string Code { get; set; } = "";
                [RegularExpression("^[a-z]+$")] public string Slug { get; set; } = "";
                [JsonIgnore] public string Hidden { get; set; } = "";
                public string Computed => "x";
                [JsonInclude] public int Field;
            }
            """
        );

        generated.Diagnostics.Should().BeEmpty();
        using var schema = JsonDocument.Parse(generated.Schema!);
        var properties = schema.RootElement.GetProperty("properties");

        properties
            .EnumerateObject()
            .Select(property => property.Name)
            .Should()
            .BeInAscendingOrder(StringComparer.Ordinal)
            .And.Contain(["renamed_value", "Field"])
            .And.NotContain(["Renamed", "Hidden", "Computed"]);
        schema.RootElement.GetProperty("required").EnumerateArray().Select(x => x.GetString()).Should().Equal("Code");
        _Raw(properties, "Letter").Should().Be("""{"type":"string","minLength":1,"maxLength":1}""");
        _Raw(properties, "Small").Should().Be("""{"type":"integer","minimum":0,"maximum":255}""");
        _Raw(properties, "Unsigned").Should().Be("""{"type":"integer","minimum":0}""");
        _Raw(properties, "Ratio").Should().Be("""{"type":"number"}""");
        _Raw(properties, "Id").Should().Be("""{"type":"string","format":"uuid"}""");
        _Raw(properties, "Day").Should().Be("""{"type":"string","format":"date"}""");
        _Raw(properties, "Payload").Should().Be("""{"type":"string","contentEncoding":"base64"}""");
        _Raw(properties, "Color")
            .Should()
            .Be("""{"type":"integer","oneOf":[{"const":0,"title":"Red"},{"const":1,"title":"Green"}]}""");
        _Raw(properties, "Size").Should().Be("""{"type":"string","enum":["Small","x-large"]}""");
        _Raw(properties, "Access").Should().Be("""{"type":"integer"}""");
        _Raw(properties, "Optional").Should().Be("""{"type":["integer","null"]}""");
        _Raw(properties, "Code").Should().Be("""{"type":"string","minLength":2,"maxLength":5}""");
        _Raw(properties, "Slug").Should().Be("""{"type":"string","pattern":"^[a-z]+$"}""");
        properties
            .GetProperty("Lines")
            .GetProperty("items")
            .GetProperty("required")
            .GetRawText()
            .Should()
            .Be("""["Sku"]""");
        properties
            .GetProperty("Lines")
            .GetProperty("items")
            .GetProperty("properties")
            .GetProperty("Quantity")
            .GetRawText()
            .Should()
            .Be("""{"type":"integer","minimum":1,"maximum":10}""");
        properties.GetProperty("Tags").GetProperty("items").GetRawText().Should().Be("""{"type":["string","null"]}""");
        properties
            .GetProperty("Totals")
            .GetProperty("additionalProperties")
            .GetRawText()
            .Should()
            .Be("""{"type":"integer"}""");

        var act = () => JsonSerializer.Deserialize(generated.Example!, generated.RequestType);
        act.Should().NotThrow(generated.Example);
    }

    [Fact]
    public void should_reference_a_self_referencing_type_through_definitions()
    {
        var generated = _Generate(
            """
            public sealed class Request
            {
                public Request? Parent { get; set; }
                public List<Request> Children { get; set; } = [];
            }
            """
        );

        generated.Diagnostics.Should().BeEmpty();
        generated
            .Schema.Should()
            .Be(
                """{"$schema":"https://json-schema.org/draft/2020-12/schema","$ref":"#/$defs/App.Request","$defs":{"App.Request":{"type":"object","properties":{"Children":{"type":"array","items":{"$ref":"#/$defs/App.Request"}},"Parent":{"anyOf":[{"$ref":"#/$defs/App.Request"},{"type":"null"}]}}}}}"""
            );
        generated.Example.Should().Be("""{"Children":[],"Parent":null}""");
    }

    [Theory]
    [InlineData(
        "[JsonConverter(typeof(Odd))] public sealed class Request; public sealed class Odd : JsonConverterAttribute;"
    )]
    [InlineData("public sealed class Request { [JsonConverter(typeof(string))] public int Value { get; set; } }")]
    public void should_warn_and_omit_the_schema_for_a_custom_converter(string declarations)
    {
        var generated = _Generate(declarations);

        generated.Diagnostics.Should().ContainSingle();
        generated.Diagnostics[0].Id.Should().Be("HF026");
        generated.Diagnostics[0].Severity.Should().Be(DiagnosticSeverity.Warning);
        generated.Registration.Should().Contain("JobType = typeof(").And.NotContain("RequestJsonSchema");
        generated.Registration.Should().NotContain("RequestExampleJson");
    }

    [Theory]
    [InlineData("public sealed record Request(object Value);")]
    [InlineData("public sealed record Request(System.Text.Json.JsonElement Value);")]
    [InlineData("public sealed record Request(System.IComparable Value);")]
    [InlineData("public sealed record Request(Dictionary<int, string> Value);")]
    [InlineData("public abstract record Shape; public sealed record Request(Shape Value);")]
    [InlineData("[JsonDerivedType(typeof(Request))] public class Request;")]
    [InlineData("public sealed class Request { public Request(int missing) { } }")]
    public void should_warn_and_omit_the_schema_for_a_shape_it_cannot_tell(string declarations)
    {
        var generated = _Generate(declarations);

        generated.Diagnostics.Should().ContainSingle().Which.Id.Should().Be("HF027");
        generated.Registration.Should().Contain("JobType = typeof(").And.NotContain("RequestJsonSchema");
    }

    [Theory]
    [InlineData("[MinLength(2), MaxLength(5)] public int[] Value { get; set; } = [];", "[0,0]")]
    [InlineData("[MinLength(2)] public int[] Value { get; set; } = [];", "[0,0]")]
    [InlineData("[MaxLength(-1)] public string Value { get; set; } = \"\";", "\"string\"")]
    [InlineData("[MaxLength(1)] public byte[] Value { get; set; } = [];", "\"aGVsbG8=\"")]
    [InlineData("[JsonConverter(typeof(JsonStringEnumConverter))] public Access Value { get; set; }", "\"Read\"")]
    public void should_write_an_example_within_the_declared_bounds(string member, string expected)
    {
        var generated = _Generate(
            "[System.Flags] public enum Access { Read = 1, Write = 2 } public sealed class Request { " + member + " }"
        );

        generated.Diagnostics.Should().BeEmpty();
        using var example = JsonDocument.Parse(generated.Example!);
        example.RootElement.GetProperty("Value").GetRawText().Should().Be(expected);
    }

    [Theory]
    [InlineData("System.DateOnly", @"dd/MM/yyyy", "01/01/2026")]
    [InlineData("System.TimeSpan", @"hh\-mm", "00-01")]
    [InlineData("System.TimeOnly", "HH:mm", "00:01")]
    [InlineData("System.TimeOnly", "t", "00:01")]
    [InlineData("System.TimeOnly", "O", "00:01:00.0000000")]
    [InlineData("System.TimeOnly", "R", "00:01:00")]
    [InlineData("System.DateOnly", "O", "2026-01-01")]
    [InlineData("System.DateOnly", "R", "Thu, 01 Jan 2026")]
    public void should_write_the_example_of_a_value_object_in_its_declared_format(
        string valueType,
        string format,
        string expected
    )
    {
        var generated = _Generate(
            $$"""
            [Headless.Primitives.Generator.SerializationFormat(@"{{format}}")]
            public readonly struct Value : Headless.Primitives.Generator.IPrimitive<{{valueType}}>;

            public sealed record Request(Value Moment);
            """
        );

        generated.Diagnostics.Should().BeEmpty();
        generated.Schema.Should().NotContain("\"format\"").And.NotContain("\"pattern\"");
        using var example = JsonDocument.Parse(generated.Example!);
        example.RootElement.GetProperty("Moment").GetString().Should().Be(expected);
    }

    [Fact]
    public void should_bind_a_constructor_parameter_whose_member_is_never_read()
    {
        var generated = _Generate("public sealed record Request(int A, [property: JsonIgnore] int B = 3);");

        generated.Diagnostics.Should().BeEmpty();
        generated.Example.Should().Be("""{"A":0}""");
    }

    [Theory]
    [InlineData(
        "public sealed class Odd : JsonConverterAttribute; public sealed class Request { [Odd] public int Value { get; set; } }",
        "HF026"
    )]
    [InlineData(
        "public sealed class Request { [JsonNamingPolicy(JsonKnownNamingPolicy.SnakeCaseLower)] public int TheValue { get; set; } }",
        "HF027"
    )]
    [InlineData(
        "[JsonNamingPolicy(JsonKnownNamingPolicy.SnakeCaseLower)] public sealed class Request { public int TheValue { get; set; } }",
        "HF027"
    )]
    [InlineData(
        "public sealed class Snake : JsonNamingPolicyAttribute { public Snake() : base(JsonKnownNamingPolicy.SnakeCaseLower) { } } public sealed class Request { [Snake] public int TheValue { get; set; } }",
        "HF027"
    )]
    [InlineData(
        "public sealed class Kind : JsonDerivedTypeAttribute { public Kind() : base(typeof(Request)) { } } [Kind] public class Request;",
        "HF027"
    )]
    public void should_omit_the_schema_when_an_attribute_changes_the_wire_shape(string declarations, string id)
    {
        var generated = _Generate(declarations);

        generated.Diagnostics.Should().ContainSingle().Which.Id.Should().Be(id);
        generated.Registration.Should().NotContain("RequestJsonSchema");
    }

    private static string _Raw(JsonElement properties, string name) => properties.GetProperty(name).GetRawText();

    private static Generated _Generate(string declarations)
    {
        var source = $$"""
            using Headless.Primitives;
            using System.Collections.Generic;
            using System.ComponentModel.DataAnnotations;
            using System.Text.Json.Serialization;
            using System.Threading;
            using System.Threading.Tasks;
            using Headless.Jobs;

            #nullable enable

            namespace Headless.Primitives.Generator
            {
                public interface IPrimitive<T>;

                public sealed class SerializationFormatAttribute(string format) : System.Attribute
                {
                    public string Format => format;
                }
            }

            namespace App
            {
                {{declarations}}

                [Job("app.run")]
                public sealed class Run : IJob<Request>
                {
                    public ValueTask<Result> ExecuteAsync(JobContext<Request> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
            }
            """;
        var compilation = JobGeneratorTestHelper.CreateCompilation("Request.Shapes", [("Request.cs", source)], []);
        var driver = JobGeneratorTestHelper.Run(compilation, out var output, out var diagnostics);
        var registration = JobGeneratorTestHelper.JobsSource(driver);
        var literals = CSharpSyntaxTree
            .ParseText(registration)
            .GetRoot()
            .DescendantNodes()
            .OfType<AssignmentExpressionSyntax>()
            .Where(assignment => assignment.Right is LiteralExpressionSyntax)
            .ToDictionary(
                assignment => assignment.Left.ToString(),
                assignment => ((LiteralExpressionSyntax)assignment.Right).Token.ValueText,
                StringComparer.Ordinal
            );

        return new(
            literals.GetValueOrDefault("RequestJsonSchema"),
            literals.GetValueOrDefault("RequestExampleJson"),
            registration,
            [.. diagnostics.Where(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning)],
            output
        );
    }

    private sealed record Generated(
        string? Schema,
        string? Example,
        string Registration,
        ImmutableArray<Diagnostic> Diagnostics,
        Compilation Output
    )
    {
        // Loaded on demand: only the deserialization proof needs the compiled request type.
        public Type RequestType
        {
            get
            {
                using var stream = new MemoryStream();
                var result = Output.Emit(stream);
                result.Success.Should().BeTrue(string.Join(Environment.NewLine, result.Diagnostics));

                return Assembly.Load(stream.ToArray()).GetType("App.Request", throwOnError: true)!;
            }
        }
    }
}
