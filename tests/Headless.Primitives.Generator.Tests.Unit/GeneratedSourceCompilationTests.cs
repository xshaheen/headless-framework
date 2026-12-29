// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using System.Data;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Serialization;
using Headless.Primitives.Generator;
using Headless.Primitives.Generator.Models;
using Headless.Testing.Tests;
using MessagePack;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using NSubstitute;
using Tests.Helpers;

namespace Tests;

/// <summary>
/// Compiles what the generator emits, with every converter turned on, so a syntax or binding error in a generated file
/// fails here instead of in a consumer's build. Snapshot tests compare text only and cannot catch that.
/// </summary>
public sealed class GeneratedSourceCompilationTests : TestBase
{
    private static readonly PrimitiveGlobalOptions _AllConverters = new()
    {
        GenerateJsonConverters = true,
        GenerateTypeConverters = true,
        GenerateXmlConverters = true,
        GenerateEntityFrameworkValueConverters = true,
        GenerateDapperConverters = true,
        GenerateMessagePackFormatters = true,
    };

    public static TheoryData<string> UnderlyingTypes =>
        new(
            "string",
            "Guid",
            "bool",
            "byte",
            "sbyte",
            "short",
            "ushort",
            "int",
            "uint",
            "long",
            "ulong",
            "decimal",
            "float",
            "double",
            "char",
            "DateTime",
            "DateTimeOffset",
            "DateOnly",
            "TimeOnly",
            "TimeSpan"
        );

    [Theory]
    [MemberData(nameof(UnderlyingTypes))]
    public void should_compile_every_generated_file_for_the_underlying_type(string underlyingType)
    {
        // given
        var source = _PrimitiveSource("Billing", "Amount", underlyingType);

        // when
        var (diagnostics, _) = _Compile("Billing.Domain", source);

        // then
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(UnderlyingTypes))]
    public void should_compile_every_generated_file_for_a_primitive_wrapping_another_primitive(string underlyingType)
    {
        // given
        var source = _NestedPrimitiveSource(underlyingType);

        // when
        var (diagnostics, _) = _Compile("Billing.Domain", source);

        // then
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact]
    public void should_compile_a_nested_primitive_with_math_operators_or_a_length_bound()
    {
        // given
        const string source = """
            using Headless.Primitives.Generator;

            namespace Billing
            {
                [SupportedOperations(Addition = true, Subtraction = true, Multiplication = true, Division = true, Modulus = true)]
                public readonly partial struct Count : IPrimitive<int>
                {
                    public static PrimitiveValidationResult Validate(int value) => PrimitiveValidationResult.Ok;
                }

                [SupportedOperations(Addition = true, Subtraction = true, Multiplication = true, Division = true, Modulus = true)]
                public readonly partial struct Quantity : IPrimitive<Count>
                {
                    public static PrimitiveValidationResult Validate(Count value) => PrimitiveValidationResult.Ok;
                }

                public sealed partial class Code : IPrimitive<string>
                {
                    public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
                }

                [PrimitiveLength(2, 8)]
                public sealed partial class Sku : IPrimitive<Code>
                {
                    public static PrimitiveValidationResult Validate(Code value) => PrimitiveValidationResult.Ok;
                }
            }
            """;

        // when
        var (diagnostics, _) = _Compile("Billing.Domain", source);

        // then
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Theory]
    [InlineData("a", false)]
    [InlineData("ab", true)]
    [InlineData("abcdefgh", true)]
    [InlineData("abcdefghi", false)]
    public void should_enforce_the_declared_length_bounds_when_a_string_primitive_is_created(string text, bool accepted)
    {
        // given
        const string source = """
            using Headless.Primitives.Generator;

            namespace Billing;

            [PrimitiveLength(2, 8)]
            public sealed partial class Sku : IPrimitive<string>
            {
                public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, compilation) = _Compile("Billing.Domain", source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var type = _Load(compilation).GetType("Billing.Sku", throwOnError: true)!;

        // when
        var create = () => Activator.CreateInstance(type, text)!;

        // then
        _TryCreate(type, text).Created.Should().Be(accepted);

        if (accepted)
        {
            create().ToString().Should().Be(text);
        }
        else
        {
            create
                .Should()
                .Throw<TargetInvocationException>()
                .WithInnerExceptionExactly<InvalidPrimitiveValueException>()
                .WithMessage("*String length is out of range 2..8");
        }
    }

    [Fact]
    public void should_accept_a_value_past_the_declared_maximum_when_the_length_check_is_off()
    {
        // given
        const string source = """
            using Headless.Primitives.Generator;

            namespace Billing;

            [PrimitiveLength(2, 8, validate: false)]
            public sealed partial class Sku : IPrimitive<string>
            {
                public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
            }
            """;

        // when
        var (diagnostics, compilation) = _Compile("Billing.Domain", source);

        // then
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var type = _Load(compilation).GetType("Billing.Sku", throwOnError: true)!;
        _TryCreate(type, "abcdefghi").Created.Should().BeTrue();
    }

    [Fact]
    public void should_resolve_string_length_to_data_annotations_when_both_namespaces_are_imported()
    {
        // given
        const string source = """
            using System.ComponentModel.DataAnnotations;
            using Headless.Primitives.Generator;

            namespace Billing;

            [PrimitiveLength(2, 8)]
            public sealed partial class Sku : IPrimitive<string>
            {
                public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
            }

            public sealed class CreateProductRequest
            {
                [StringLength(50)]
                public string? Name { get; init; }
            }
            """;

        // when
        var (diagnostics, _) = _Compile("Billing.Domain", source);

        // then
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact]
    public void should_compile_when_two_primitives_share_a_name_in_different_namespaces()
    {
        // given
        var source =
            _PrimitiveSource("Billing", "Id", "int", fileScoped: false)
            + Environment.NewLine
            + _PrimitiveSource("Shipping", "Id", "long", fileScoped: false);

        // when
        var (diagnostics, compilation) = _Compile("Shop", source);

        // then
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        compilation.GetTypeByMetadataName("Billing.Converters.IdDapperTypeHandler").Should().NotBeNull();
        compilation.GetTypeByMetadataName("Shipping.Converters.IdDapperTypeHandler").Should().NotBeNull();
    }

    [Fact]
    public void should_generate_a_partial_primitive_once_when_each_part_has_a_base_list()
    {
        // given
        const string source = """
            using System;
            using Headless.Primitives.Generator;

            namespace Billing;

            public readonly partial struct Amount : IPrimitive<int>
            {
                public static PrimitiveValidationResult Validate(int value) => PrimitiveValidationResult.Ok;
            }

            public readonly partial struct Amount : IEquatable<Amount>;
            """;

        // when
        var (diagnostics, _) = _Compile("Billing.Domain", source);

        // then
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact]
    public void should_compile_a_primitive_whose_namespace_has_a_keyword_segment()
    {
        // given
        var source = _PrimitiveSource("Orders.@event", "Amount", "int");

        // when
        var (diagnostics, compilation) = _Compile("Shop", source);

        // then
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        compilation.GetTypeByMetadataName("Orders.event.Converters.AmountDapperTypeHandler").Should().NotBeNull();
    }

    [Theory]
    [InlineData("event", "public sealed partial class", "string", "\"abcd\"")]
    [InlineData("event", "public readonly partial struct", "int", "12")]
    [InlineData("record", "public sealed partial class", "string", "\"abcd\"")]
    [InlineData("partial", "public readonly partial struct", "int", "12")]
    public void should_round_trip_a_primitive_named_after_a_keyword_and_one_wrapping_it(
        string keyword,
        string declaration,
        string underlyingType,
        string json
    )
    {
        // given
        var source = $$"""
            using Headless.Primitives.Generator;

            namespace Orders
            {
                {{declaration}} @{{keyword}} : IPrimitive<{{underlyingType}}>
                {
                    public static PrimitiveValidationResult Validate({{underlyingType}} value) => PrimitiveValidationResult.Ok;
                }

                {{declaration}} @class : IPrimitive<@{{keyword}}>
                {
                    public static PrimitiveValidationResult Validate(@{{keyword}} value) => PrimitiveValidationResult.Ok;
                }
            }
            """;

        // when
        var (diagnostics, compilation) = _Compile("Shop", source);

        // then
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        var assembly = _Load(compilation);

        foreach (var name in new[] { keyword, "class" })
        {
            var type = assembly.GetType($"Orders.{name}", throwOnError: true)!;
            var primitive = JsonSerializer.Deserialize(json, type)!;
            JsonSerializer.Serialize(primitive, type).Should().Be(json);
            _XmlRoundTrip(type, primitive).Should().Be(primitive);

            // Generated type names and messages carry the name without the escape.
            foreach (
                var converter in new[]
                {
                    "JsonConverter",
                    "TypeConverter",
                    "ValueConverter",
                    "DapperTypeHandler",
                    "MessagePackFormatter",
                }
            )
            {
                assembly.GetType($"Orders.Converters.{name}{converter}").Should().NotBeNull();
            }

            FluentActions
                .Invoking(() => ((IComparable)primitive).CompareTo(new object()))
                .Should()
                .Throw<ArgumentException>()
                .WithMessage($"Object is not a {name} *");
        }
    }

    [Theory]
    [InlineData("Amount")]
    [InlineData("@event")]
    public void should_keep_the_declared_accessibility_when_no_converter_is_generated(string name)
    {
        // given: a generated part that says public would conflict with the declaration
        var source = $$"""
            using Headless.Primitives.Generator;

            namespace Orders;

            internal readonly partial struct {{name}} : IPrimitive<int>
            {
                public static PrimitiveValidationResult Validate(int value) => PrimitiveValidationResult.Ok;
            }
            """;

        // when
        var (diagnostics, _) = _Compile("Shop", source, new PrimitiveGlobalOptions { GenerateJsonConverters = false });

        // then
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    public static TheoryData<string, string, string, object> SerializationFormats =>
        new()
        {
            // underlying type, format, formatted text, value
            { "DateTime", "dd/MM/yyyy HH:mm", "31/01/2026 14:05", new DateTime(2026, 1, 31, 14, 5, 0) },
            { "DateTime", "o", "2026-01-31T14:05:00.0000000Z", new DateTime(2026, 1, 31, 14, 5, 0, DateTimeKind.Utc) },
            {
                "DateTimeOffset",
                "dd/MM/yyyy HH:mm zzz",
                "31/01/2026 14:05 +03:00",
                new DateTimeOffset(2026, 1, 31, 14, 5, 0, TimeSpan.FromHours(3))
            },
            { "DateOnly", "dd/MM/yyyy", "31/01/2026", new DateOnly(2026, 1, 31) },
            { "TimeOnly", "HH:mm", "14:05", new TimeOnly(14, 5) },
            { "TimeSpan", @"d\.hh\:mm", "2.14:05", new TimeSpan(2, 14, 5, 0) },
        };

    [Theory]
    [MemberData(nameof(SerializationFormats))]
    public void should_round_trip_and_reject_text_through_the_serialization_format(
        string underlyingType,
        string format,
        string text,
        object value
    )
    {
        // given
        var (diagnostics, compilation) = _Compile("Billing.Domain", _FormattedSource(underlyingType, format));
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var assembly = _Load(compilation);

        foreach (var name in new[] { "Stamp", "NestedStamp", "DeepStamp" })
        {
            var type = assembly.GetType($"Billing.{name}", throwOnError: true)!;
            var converterType = assembly.GetType($"Billing.Converters.{name}TypeConverter", throwOnError: true)!;
            var typeConverter = (TypeConverter)Activator.CreateInstance(converterType)!;
            var dictionaryType = typeof(Dictionary<,>).MakeGenericType(type, typeof(int));
            var json = $"\"{text}\"";
            var expected = Activator.CreateInstance(type, value)!;

            // then: every reader accepts what every writer produces
            _Parse(type, text).Should().Be(expected, name);
            _TryParse(type, text, CultureInfo.InvariantCulture).Should().Be((true, expected), name);
            JsonSerializer.Serialize(expected, type).Should().Be(JsonSerializer.Serialize(text), name);
            JsonSerializer.Deserialize(json, type).Should().Be(expected, name);
            typeConverter.ConvertFromInvariantString(text).Should().Be(expected, name);
            _XmlRoundTrip(type, expected).Should().Be(expected, name);

            var dictionary = JsonSerializer.Deserialize($"{{{json}:1}}", dictionaryType)!;
            ((System.Collections.IDictionary)dictionary).Contains(expected).Should().BeTrue(name);

            // Equality ignores a DateTime's kind, so write the values back to prove the readers kept it.
            JsonSerializer.Serialize(_Parse(type, text), type).Should().Be(JsonSerializer.Serialize(text), name);
            JsonSerializer
                .Serialize(_TryParse(type, text, CultureInfo.InvariantCulture).Result, type)
                .Should()
                .Be(JsonSerializer.Serialize(text), name);

            // then: text in another format is rejected, by TryParse without throwing
            _TryParse(type, "not-a-value", CultureInfo.InvariantCulture).Created.Should().BeFalse(name);
            FluentActions
                .Invoking(() => _Parse(type, "not-a-value"))
                .Should()
                .Throw<TargetInvocationException>(name)
                .WithInnerExceptionExactly<FormatException>(name);
            FluentActions
                .Invoking(() => JsonSerializer.Deserialize("\"not-a-value\"", type))
                .Should()
                .Throw<JsonException>(name)
                .WithMessage("The JSON value could not be converted to *Path: $*", name);
            FluentActions
                .Invoking(() => JsonSerializer.Deserialize("{\"not-a-value\":1}", dictionaryType))
                .Should()
                .Throw<JsonException>(name);
        }
    }

    [Fact]
    public void should_report_an_out_of_range_time_span_as_a_json_error()
    {
        // given: TimeSpan.ParseExact throws OverflowException, not FormatException, for an hour above 23
        var (diagnostics, compilation) = _Compile("Billing.Domain", _FormattedSource("TimeSpan", @"d\.hh\:mm"));
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var type = _Load(compilation).GetType("Billing.Stamp", throwOnError: true)!;
        var dictionaryType = typeof(Dictionary<,>).MakeGenericType(type, typeof(int));

        // then
        FluentActions.Invoking(() => JsonSerializer.Deserialize("\"1.25:00\"", type)).Should().Throw<JsonException>();
        FluentActions
            .Invoking(() => JsonSerializer.Deserialize("{\"1.25:00\":1}", dictionaryType))
            .Should()
            .Throw<JsonException>();
        _TryParse(type, "1.25:00", CultureInfo.InvariantCulture).Created.Should().BeFalse();
    }

    [Theory]
    [InlineData("readonly partial struct", "Billing")]
    [InlineData("sealed partial class", "")]
    public void should_reject_a_formatted_value_that_a_wrapped_primitive_refuses(string kind, string @namespace)
    {
        // given
        var source = _FormattedSource(
            "DateOnly",
            "dd/MM/yyyy",
            "new DateOnly(2026, 1, 1)",
            "new DateOnly(2026, 1, 2)",
            kind,
            @namespace
        );
        var (diagnostics, compilation) = _Compile("Billing.Domain", source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var type = _Load(compilation).GetType($"{@namespace}.DeepStamp".TrimStart('.'), throwOnError: true)!;

        // then: the innermost Stamp refuses the first date and NestedStamp the second
        foreach (var refused in new[] { "01/01/2026", "02/01/2026" })
        {
            _TryParse(type, refused, CultureInfo.InvariantCulture).Created.Should().BeFalse(refused);
            FluentActions
                .Invoking(() => JsonSerializer.Deserialize($"\"{refused}\"", type))
                .Should()
                .Throw<JsonException>(refused)
                .WithMessage("*Rejected*");
        }

        _TryParse(type, "03/01/2026", CultureInfo.InvariantCulture).Created.Should().BeTrue();
    }

    [Fact]
    public void should_use_the_caller_culture_to_parse_and_the_invariant_culture_to_write_xml()
    {
        // given: the culture replaces the date separator that "/" stands for
        var (diagnostics, compilation) = _Compile("Billing.Domain", _FormattedSource("DateOnly", "dd/MM/yyyy"));
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var type = _Load(compilation).GetType("Billing.Stamp", throwOnError: true)!;
        var stamp = Activator.CreateInstance(type, new DateOnly(2026, 1, 31))!;
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.DateTimeFormat.DateSeparator = ".";

        // then
        _TryParse(type, "31.01.2026", culture).Should().Be((true, stamp));
        _TryParse(type, "31.01.2026", CultureInfo.InvariantCulture).Created.Should().BeFalse();

        var previous = CultureInfo.CurrentCulture;

        try
        {
            CultureInfo.CurrentCulture = culture;
            _WriteXml(stamp).Should().Contain("31/01/2026");
            _XmlRoundTrip(type, stamp).Should().Be(stamp);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void should_compile_a_primitive_declared_in_the_global_namespace()
    {
        // given
        const string source = """
            using System;
            using Headless.Primitives.Generator;

            public readonly partial struct GlobalId : IPrimitive<int>
            {
                public static PrimitiveValidationResult Validate(int value) => PrimitiveValidationResult.Ok;
            }
            """;

        // when
        var (diagnostics, compilation) = _Compile("Shop", source);

        // then
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        compilation.GetTypeByMetadataName("Converters.GlobalIdDapperTypeHandler").Should().NotBeNull();
    }

    [Theory]
    [InlineData("my-app")]
    [InlineData("2024.Billing")]
    [InlineData("Orders.class")]
    [InlineData("Orders..Api")]
    public void should_compile_the_helpers_when_the_assembly_name_is_not_a_valid_namespace(string assemblyName)
    {
        // given
        var source = _PrimitiveSource("Billing", "Amount", "int");

        // when
        var (diagnostics, _) = _Compile(assemblyName, source);

        // then
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    public static TheoryData<string, object> DapperBoundaryValues =>
        new()
        {
            { "byte", (short)byte.MinValue },
            { "byte", (short)byte.MaxValue },
            { "byte", (int)byte.MaxValue },
            { "byte", (long)byte.MinValue },
            { "short", (int)short.MinValue },
            { "short", (long)short.MaxValue },
            { "short", (decimal)short.MaxValue },
            { "int", (long)int.MaxValue },
            { "int", (long)int.MinValue },
            { "int", (decimal)int.MaxValue },
            { "long", (decimal)long.MaxValue },
            { "long", (decimal)long.MinValue },
            { "float", (double)float.MaxValue },
            { "float", (double)float.MinValue },
            { "long", "-42" },
            { "sbyte", (short)sbyte.MinValue },
            { "sbyte", (int)sbyte.MaxValue },
            { "sbyte", (long)sbyte.MaxValue },
            { "sbyte", "-12" },
            { "ushort", (byte)10 },
            { "ushort", (short)100 },
            { "ushort", (int)ushort.MaxValue },
            { "ushort", (long)ushort.MaxValue },
            { "ushort", "65535" },
            { "uint", (short)100 },
            { "uint", (int)100 },
            { "uint", (long)uint.MaxValue },
            { "uint", "4294967295" },
            { "ulong", (int)100 },
            { "ulong", (long)long.MaxValue },
            { "ulong", (decimal)ulong.MaxValue },
            { "ulong", "18446744073709551615" },
            { "decimal", 42 },
            { "decimal", 42L },
            { "decimal", 12.5d },
            { "decimal", 12.5f },
            { "decimal", "123.45" },
        };

    [Theory]
    [MemberData(nameof(DapperBoundaryValues))]
    public void should_read_boundary_values_through_the_dapper_type_handler(string underlyingType, object value)
    {
        // given
        var source = _PrimitiveSource("Billing", "Amount", underlyingType);
        var (diagnostics, compilation) = _Compile("Billing.Domain", source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        var assembly = _Load(compilation);
        var handlerType = assembly.GetType("Billing.Converters.AmountDapperTypeHandler", throwOnError: true)!;
        var handler = Activator.CreateInstance(handlerType)!;
        var parse = handlerType.GetMethod("Parse", [typeof(object)])!;

        // when
        var primitive = parse.Invoke(handler, [value])!;

        // then
        var primitiveType = assembly.GetType("Billing.Amount", throwOnError: true)!;
        var underlying = primitiveType.GetMethod("GetUnderlyingPrimitiveValue")!.Invoke(primitive, null);
        underlying.Should().Be(Convert.ChangeType(value, underlying!.GetType(), CultureInfo.InvariantCulture));
    }

    [Fact]
    public void should_write_the_underlying_value_through_the_dapper_type_handler()
    {
        // given
        const string source = """
            using Headless.Primitives.Generator;

            namespace Billing
            {
                public readonly partial struct Price : IPrimitive<int>
                {
                    public static PrimitiveValidationResult Validate(int value) => PrimitiveValidationResult.Ok;
                }
            }
            """;

        var (diagnostics, compilation) = _Compile("Billing.Domain", source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        var assembly = _Load(compilation);
        var priceType = assembly.GetType("Billing.Price", throwOnError: true)!;
        var handlerType = assembly.GetType("Billing.Converters.PriceDapperTypeHandler", throwOnError: true)!;
        var handler = Activator.CreateInstance(handlerType)!;
        var price = handlerType.GetMethod("Parse", [typeof(object)])!.Invoke(handler, [42])!;
        var parameter = Substitute.For<IDbDataParameter>();

        // when
        handlerType.GetMethod("SetValue", [typeof(IDbDataParameter), priceType])!.Invoke(handler, [parameter, price]);

        // then
        parameter.Value.Should().Be(42);
    }

    public static TheoryData<string, string, object, string, string> NestedRoundTrips =>
        new()
        {
            // underlying type, valid text, valid value, text Amount rejects, text Price rejects
            { "decimal", "12.5", 12.5m, "13", "14" },
            { "string", "abcd", "abcd", "bad-amount", "bad-price" },
        };

    [Theory]
    [MemberData(nameof(NestedRoundTrips))]
    public void should_round_trip_a_primitive_wrapping_another_primitive_through_every_converter(
        string underlyingType,
        string text,
        object value,
        string rejectedByAmount,
        string rejectedByPrice
    )
    {
        // given
        var isString = string.Equals(underlyingType, "string", StringComparison.Ordinal);
        var json = isString ? $"\"{text}\"" : text;
        var source = _NestedPrimitiveSource(
            underlyingType,
            isString ? $"\"{rejectedByAmount}\"" : $"{rejectedByAmount}m",
            isString ? $"\"{rejectedByPrice}\"" : $"{rejectedByPrice}m"
        );
        var (diagnostics, compilation) = _Compile("Billing.Domain", source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        var assembly = _Load(compilation);
        var amountType = assembly.GetType("Billing.Money.Amount", throwOnError: true)!;
        var priceType = assembly.GetType("Billing.Catalog.Price", throwOnError: true)!;
        var feeType = assembly.GetType("Billing.Catalog.Fee", throwOnError: true)!;
        var price = _Parse(priceType, text);

        // then: IPrimitive<Amount> hands back the wrapped Amount, whose own value is the stored value
        var amount = priceType.GetMethod("GetUnderlyingPrimitiveValue")!.Invoke(price, null)!;
        amount.GetType().Should().Be(amountType);
        amountType.GetMethod("GetUnderlyingPrimitiveValue")!.Invoke(amount, null).Should().Be(value);
        ((IPrimitive)price).GetUnderlyingPrimitiveType().Should().Be(value.GetType());

        // then: parse, format, equality
        // ToString formats the stored value the way the value type does, in the current culture.
        price.ToString().Should().Be(value.ToString());
        price.Should().Be(_Parse(priceType, text));
        price.GetHashCode().Should().Be(_Parse(priceType, text).GetHashCode());

        // then: the Amount to Price conversion
        _ConvertFromParent(priceType, amountType, amount).Should().Be(price);

        // then: JSON reads and writes the innermost value and enforces both primitives' validation
        JsonSerializer.Serialize(price, priceType).Should().Be(json);
        JsonSerializer.Deserialize(json, priceType).Should().Be(price);
        var readRejectedByAmount = () => JsonSerializer.Deserialize(_Json(isString, rejectedByAmount), priceType);
        readRejectedByAmount.Should().Throw<JsonException>();
        var readRejectedByPrice = () => JsonSerializer.Deserialize(_Json(isString, rejectedByPrice), priceType);
        readRejectedByPrice.Should().Throw<JsonException>();

        // then: a primitive two levels deep serializes the same way
        var fee = JsonSerializer.Deserialize(json, feeType)!;
        JsonSerializer.Serialize(fee, feeType).Should().Be(json);
        feeType.GetMethod("GetUnderlyingPrimitiveValue")!.Invoke(fee, null).Should().Be(price);

        // then: TypeConverter
        var typeConverter = (TypeConverter)
            Activator.CreateInstance(assembly.GetType("Billing.Catalog.Converters.PriceTypeConverter", true)!)!;
        typeConverter.ConvertFromInvariantString(text).Should().Be(price);

        // then: EF Core value converter stores the innermost value
        var efConverter = (ValueConverter)
            Activator.CreateInstance(assembly.GetType("Billing.Catalog.Converters.PriceValueConverter", true)!)!;
        efConverter.ProviderClrType.Should().Be(value.GetType());
        efConverter.ConvertToProvider(price).Should().Be(value);
        efConverter.ConvertFromProvider(value).Should().Be(price);

        // then: Dapper
        var handlerType = assembly.GetType("Billing.Catalog.Converters.PriceDapperTypeHandler", throwOnError: true)!;
        var handler = Activator.CreateInstance(handlerType)!;
        handlerType.GetMethod("Parse", [typeof(object)])!.Invoke(handler, [value]).Should().Be(price);
        var parameter = Substitute.For<IDbDataParameter>();
        handlerType.GetMethod("SetValue", [typeof(IDbDataParameter), priceType])!.Invoke(handler, [parameter, price]);
        parameter.Value.Should().Be(value);

        // then: MessagePack
        var packed = MessagePackSerializer.Serialize(priceType, price, cancellationToken: AbortToken);
        MessagePackSerializer.Deserialize(priceType, packed, cancellationToken: AbortToken).Should().Be(price);

        // then: XML
        _XmlRoundTrip(priceType, price).Should().Be(price);
    }

    [Fact]
    public void should_validate_null_as_the_wrapped_primitive_when_a_nested_primitive_is_constructed()
    {
        // given: only the wrapped OrderId refuses null
        const string source = """
            using Headless.Primitives.Generator;

            namespace Billing;

            [IdPrefix("ord-")]
            public sealed partial class OrderId : IPrimitive<string>;

            public sealed partial class PriorityOrderId : IPrimitive<OrderId>
            {
                public static PrimitiveValidationResult Validate(OrderId value) => PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, compilation) = _Compile("Billing.Domain", source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var type = _Load(compilation).GetType("Billing.PriorityOrderId", throwOnError: true)!;

        // then
        foreach (var refused in new[] { null, "inv-1" })
        {
            FluentActions
                .Invoking(() => Activator.CreateInstance(type, refused))
                .Should()
                .Throw<TargetInvocationException>()
                .WithInnerExceptionExactly<InvalidPrimitiveValueException>();
        }
    }

    [Theory]
    [InlineData("UserId id = \"usr-1\";", "CS0266")]
    [InlineData("string text = account;", "CS0266")]
    [InlineData("Lookup(account);", "CS1503")]
    [InlineData("_ = account == user;", "CS0019")]
    [InlineData("_ = user == \"usr-1\";", "CS0019")]
    [InlineData("UserId id = account;", "CS0029")]
    [InlineData("_ = (UserId)account;", "CS0030")]
    [InlineData("Quantity quantity = 1;", "CS0266")]
    [InlineData("int number = new Quantity(1);", "CS0266")]
    public void should_not_compile_when_a_raw_value_or_another_primitive_stands_in_for_a_primitive(
        string statement,
        string expectedError
    )
    {
        // when
        var (diagnostics, _) = _Compile("Billing.Domain", _ConversionSource(statement));

        // then
        diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.Id)
            .Should()
            .Equal([expectedError]);
    }

    [Theory]
    [InlineData("var id = (UserId)\"usr-1\"; Lookup((string)id);")]
    [InlineData("Lookup(user.GetUnderlyingPrimitiveValue());")]
    [InlineData("string? none = null; var id = (UserId?)none; string? text = (string?)id;")]
    [InlineData("var quantity = (Quantity)1; int number = (int)quantity;")]
    [InlineData("_ = user == new UserId(\"usr-1\");")]
    public void should_compile_when_the_conversion_is_written_out(string statement)
    {
        // when
        var (diagnostics, _) = _Compile("Billing.Domain", _ConversionSource(statement));

        // then
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact]
    public void should_create_a_prefixed_id_from_a_guid_and_refuse_a_value_without_the_prefix()
    {
        // given
        var assembly = _LoadPrefixedIds();
        var orderId = assembly.GetType("Billing.OrderId", throwOnError: true)!;
        var guid = new Guid("0f8fad5b-d9cb-469f-a165-70867728950e");

        // when
        var created = orderId.GetMethod("New", [typeof(Guid)])!.Invoke(null, [guid])!;

        // then
        orderId.GetField("Prefix")!.GetRawConstantValue().Should().Be("ord-");
        created.ToString().Should().Be("ord-0f8fad5bd9cb469fa16570867728950e");
        _TryCreate(orderId, "ord-1").Should().Be((true, null));

        foreach (var refused in new[] { "inv-1", "ORD-1", "ord-", "", "1", null })
        {
            _TryCreate(orderId, refused).Should().Be((false, "Must start with 'ord-' followed by a value."));

            FluentActions
                .Invoking(() => Activator.CreateInstance(orderId, refused))
                .Should()
                .Throw<TargetInvocationException>()
                .WithInnerExceptionExactly<InvalidPrimitiveValueException>();
        }

        FluentActions
            .Invoking(() => JsonSerializer.Deserialize("\"inv-1\"", orderId))
            .Should()
            .Throw<JsonException>()
            .WithMessage("*Must start with 'ord-'*");
    }

    [Fact]
    public void should_check_the_prefix_and_the_declared_rules_when_a_prefixed_id_declares_validate()
    {
        // given
        var assembly = _LoadPrefixedIds();
        var invoiceId = assembly.GetType("Billing.InvoiceId", throwOnError: true)!;

        // then
        _TryCreate(invoiceId, "inv-1").Should().Be((true, null));
        _TryCreate(invoiceId, "ord-1").Should().Be((false, "Must start with 'inv-' followed by a value."));
        _TryCreate(invoiceId, "inv-0").Should().Be((false, "Zero is reserved"));
    }

    [Fact]
    public void should_refuse_a_value_without_the_prefix_through_every_reader()
    {
        // given
        var assembly = _LoadPrefixedIds();
        var orderId = assembly.GetType("Billing.OrderId", throwOnError: true)!;
        var dictionary = typeof(Dictionary<,>).MakeGenericType(orderId, typeof(int));
        object create(string name) =>
            Activator.CreateInstance(assembly.GetType($"Billing.Converters.OrderId{name}", throwOnError: true)!)!;
        var typeConverter = (TypeConverter)create("TypeConverter");
        var efConverter = (ValueConverter)create("ValueConverter");
        var dapperHandler = create("DapperTypeHandler");
        var dapperParse = dapperHandler.GetType().GetMethod("Parse", [typeof(object)])!;
        var packed = MessagePackSerializer.Serialize("inv-1", cancellationToken: AbortToken);

        var readers = new Dictionary<string, Action>(StringComparer.Ordinal)
        {
            ["parse"] = () => _Parse(orderId, "inv-1"),
            ["json property name"] = () => JsonSerializer.Deserialize("{\"inv-1\":1}", dictionary),
            ["type converter"] = () => typeConverter.ConvertFromInvariantString("inv-1"),
            ["ef core"] = () => efConverter.ConvertFromProvider("inv-1"),
            ["dapper"] = () => dapperParse.Invoke(dapperHandler, ["inv-1"]),
            ["message pack"] = () => MessagePackSerializer.Deserialize(orderId, packed, cancellationToken: AbortToken),
        };

        // then
        foreach (var (name, read) in readers)
        {
            var error = read.Should().Throw<Exception>(name).Which;

            while (error.InnerException is { } inner)
            {
                error = inner;
            }

            error.Message.Should().Contain("Must start with 'ord-'", name);
        }
    }

    [Fact]
    public void should_not_compile_when_a_prefixed_id_implements_validate_explicitly()
    {
        // given: generating a second Validate would silently skip this one
        const string source = """
            using Headless.Primitives.Generator;

            namespace Billing;

            [IdPrefix("inv-")]
            public sealed partial class InvoiceId : IPrimitive<string>
            {
                static PrimitiveValidationResult IPrimitive<string>.Validate(string value) => "Always refused";
            }
            """;

        // when
        var (diagnostics, _) = _Compile("Billing.Domain", source);

        // then
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id).Should().Equal(["CS0103"]);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void should_generate_the_json_converter_unless_the_project_turns_it_off(string? property, bool expected)
    {
        // given
        var compilation = GeneratorCompilation.Create(
            "Billing.Domain",
            [("primitives.cs", _PrimitiveSource("Billing", "Amount", "int"))],
            _References.Value
        );

        // when
        CSharpGeneratorDriver
            .Create(new PrimitiveGenerator())
            .WithUpdatedParseOptions(GeneratorCompilation.ParseOptions)
            .WithUpdatedAnalyzerConfigOptions(new TestHelpers.JsonPropertyOptionsProvider(property))
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _, AbortToken);

        // then
        (output.GetTypeByMetadataName("Billing.Converters.AmountJsonConverter") is not null).Should().Be(expected);
        (output.GetTypeByMetadataName("Billing.Converters.AmountTypeConverter") is not null).Should().BeFalse();
    }

    [Fact]
    public void should_round_trip_unformatted_date_time_time_only_and_time_span_through_xml_losslessly()
    {
        // given
        const string source = """
            using System;
            using Headless.Primitives.Generator;

            namespace Billing;

            public readonly partial struct UtcStamp : IPrimitive<DateTime>
            {
                public static PrimitiveValidationResult Validate(DateTime value) => PrimitiveValidationResult.Ok;
            }

            public readonly partial struct ShiftTime : IPrimitive<TimeOnly>
            {
                public static PrimitiveValidationResult Validate(TimeOnly value) => PrimitiveValidationResult.Ok;
            }

            public readonly partial struct Duration : IPrimitive<TimeSpan>
            {
                public static PrimitiveValidationResult Validate(TimeSpan value) => PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, compilation) = _Compile("Billing.Domain", source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var assembly = _Load(compilation);

        var utcDateTime = new DateTime(2026, 1, 31, 14, 5, 30, 123, 456, DateTimeKind.Utc);
        var utcStampType = assembly.GetType("Billing.UtcStamp", throwOnError: true)!;
        var utcStamp = Activator.CreateInstance(utcStampType, utcDateTime)!;
        var roundTrippedStamp = _XmlRoundTrip(utcStampType, utcStamp);
        var roundTrippedDateTime = (DateTime)
            utcStampType.GetMethod("GetUnderlyingPrimitiveValue")!.Invoke(roundTrippedStamp, null)!;
        roundTrippedDateTime.Should().Be(utcDateTime);
        roundTrippedDateTime.Kind.Should().Be(DateTimeKind.Utc);

        var timeOnly = new TimeOnly(14, 5, 30, 123, 456);
        var shiftTimeType = assembly.GetType("Billing.ShiftTime", throwOnError: true)!;
        var shiftTime = Activator.CreateInstance(shiftTimeType, timeOnly)!;
        _XmlRoundTrip(shiftTimeType, shiftTime).Should().Be(shiftTime);

        var timeSpan = new TimeSpan(2, 14, 30, 45, 123);
        var durationType = assembly.GetType("Billing.Duration", throwOnError: true)!;
        var duration = Activator.CreateInstance(durationType, timeSpan)!;
        _XmlRoundTrip(durationType, duration).Should().Be(duration);
    }

    [Fact]
    public void should_hide_read_xml_from_public_api_reject_reinitialization_and_compile_under_system_shadow()
    {
        // given
        const string source = """
            using Headless.Primitives.Generator;

            namespace Billing;

            public static class System { }

            public sealed partial class Label : IPrimitive<string>
            {
                public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, compilation) = _Compile("Billing.Domain", source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var assembly = _Load(compilation);
        var labelType = assembly.GetType("Billing.Label", throwOnError: true)!;

        // then: ReadXml is implemented explicitly, not as a public mutator
        labelType.GetMethod("ReadXml", BindingFlags.Public | BindingFlags.Instance).Should().BeNull();

        // and: calling IXmlSerializable.ReadXml on an already-initialized instance throws and preserves the original value
        var label = Activator.CreateInstance(labelType, "original")!;
        using var reader = XmlReader.Create(new StringReader("<value>mutated</value>"));
        reader.MoveToContent();

        FluentActions
            .Invoking(() => ((IXmlSerializable)label).ReadXml(reader))
            .Should()
            .Throw<InvalidOperationException>();
        label.ToString().Should().Be("original");
    }

    [Theory]
    [InlineData("a")]
    [InlineData("123456789")]
    public void should_enforce_primitive_length_in_read_xml_and_validate_or_throw(string outOfRange)
    {
        // given
        const string source = """
            using Headless.Primitives.Generator;

            namespace Billing;

            [PrimitiveLength(2, 8)]
            public sealed partial class Sku : IPrimitive<string>
            {
                public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, compilation) = _Compile("Billing.Domain", source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var skuType = _Load(compilation).GetType("Billing.Sku", throwOnError: true)!;

        // when/then: ValidateOrThrow enforces [PrimitiveLength]
        var valid = Activator.CreateInstance(skuType, "valid")!;
        var validateOrThrow = skuType.GetMethod("ValidateOrThrow", [typeof(string)])!;
        FluentActions
            .Invoking(() => validateOrThrow.Invoke(valid, [outOfRange]))
            .Should()
            .Throw<TargetInvocationException>()
            .WithInnerExceptionExactly<InvalidPrimitiveValueException>()
            .WithMessage("*String length is out of range 2..8");

        // and: ReadXml enforces [PrimitiveLength]
        var uninitialized = Activator.CreateInstance(skuType)!;
        using var reader = XmlReader.Create(new StringReader($"<value>{outOfRange}</value>"));
        reader.MoveToContent();
        FluentActions
            .Invoking(() => ((IXmlSerializable)uninitialized).ReadXml(reader))
            .Should()
            .Throw<InvalidPrimitiveValueException>()
            .WithMessage("*String length is out of range 2..8");
    }

    [Fact]
    public void should_reject_null_without_null_reference_exception_on_primitive_length_primitives()
    {
        // given
        const string source = """
            using Headless.Primitives.Generator;

            namespace Billing;

            [PrimitiveLength(2, 8)]
            public sealed partial class Sku : IPrimitive<string>
            {
                public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, compilation) = _Compile("Billing.Domain", source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var assembly = _Load(compilation);
        var skuType = assembly.GetType("Billing.Sku", throwOnError: true)!;

        // then: TryCreate(null) returns false without NRE
        var (created, error) = _TryCreate(skuType, null);
        created.Should().BeFalse();
        error.Should().NotBeNullOrWhiteSpace();

        // and: ctor(null) throws InvalidPrimitiveValueException, not NullReferenceException
        FluentActions
            .Invoking(() => Activator.CreateInstance(skuType, [null]))
            .Should()
            .Throw<TargetInvocationException>()
            .WithInnerExceptionExactly<InvalidPrimitiveValueException>();
    }

    [Fact]
    public void should_allow_empty_string_in_try_parse_when_valid_and_reject_null_in_parse()
    {
        // given
        const string source = """
            using Headless.Primitives.Generator;

            namespace Billing;

            [PrimitiveLength(0, 50)]
            public sealed partial class OptionalNote : IPrimitive<string>
            {
                public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, compilation) = _Compile("Billing.Domain", source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var noteType = _Load(compilation).GetType("Billing.OptionalNote", throwOnError: true)!;

        // then: TryParse(string) and TryParse(ReadOnlySpan<char>) accept "" when Validate allows it
        var (parsedString, resultString) = _TryParse(noteType, "", CultureInfo.InvariantCulture);
        parsedString.Should().BeTrue();
        resultString!.ToString().Should().BeEmpty();

        var spanTryParseCaller = typeof(GeneratedSourceCompilationTests)
            .GetMethod(nameof(_InvokeSpanTryParse), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(noteType);
        var (parsedSpan, resultSpan) = ((bool, object?))spanTryParseCaller.Invoke(null, [""])!;
        parsedSpan.Should().BeTrue();
        resultSpan!.ToString().Should().BeEmpty();

        // and: TryParse(null) returns false
        _TryParse(noteType, null!, CultureInfo.InvariantCulture).Created.Should().BeFalse();

        // and: Parse(null) throws ArgumentNullException instead of coercing to ""
        FluentActions
            .Invoking(() => _Parse(noteType, null!))
            .Should()
            .Throw<TargetInvocationException>()
            .WithInnerExceptionExactly<ArgumentNullException>();
    }

    [Fact]
    public void should_reject_null_in_parse_and_try_parse_for_nested_string_and_non_string_primitives()
    {
        // given
        const string source = """
            using Headless.Primitives.Generator;

            namespace Billing;

            [PrimitiveLength(0, 50)]
            public sealed partial class OptionalNote : IPrimitive<string>
            {
                public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
            }

            public sealed partial class Tag : IPrimitive<OptionalNote>
            {
                public static PrimitiveValidationResult Validate(OptionalNote value) => PrimitiveValidationResult.Ok;
            }

            public readonly partial struct Quantity : IPrimitive<int>
            {
                public static PrimitiveValidationResult Validate(int value) => PrimitiveValidationResult.Ok;
            }

            public readonly partial struct Flag : IPrimitive<bool>
            {
                public static PrimitiveValidationResult Validate(bool value) => PrimitiveValidationResult.Ok;
            }

            public readonly partial struct Letter : IPrimitive<char>
            {
                public static PrimitiveValidationResult Validate(char value) => PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, compilation) = _Compile("Billing.Domain", source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        var assembly = _Load(compilation);
        var tagType = assembly.GetType("Billing.Tag", throwOnError: true)!;
        var quantityType = assembly.GetType("Billing.Quantity", throwOnError: true)!;
        var flagType = assembly.GetType("Billing.Flag", throwOnError: true)!;
        var letterType = assembly.GetType("Billing.Letter", throwOnError: true)!;

        // then: nested string primitive accepts "" when parent allows it, but rejects null in both TryParse and Parse
        var (parsedEmpty, emptyTag) = _TryParse(tagType, "", CultureInfo.InvariantCulture);
        parsedEmpty.Should().BeTrue();
        emptyTag!.ToString().Should().BeEmpty();

        var (parsedNullTag, nullTagResult) = _TryParse(tagType, null!, CultureInfo.InvariantCulture);
        parsedNullTag.Should().BeFalse();
        nullTagResult.Should().BeNull();

        foreach (var type in new[] { tagType, quantityType, flagType, letterType })
        {
            _TryParse(type, null!, CultureInfo.InvariantCulture).Created.Should().BeFalse();

            FluentActions
                .Invoking(() => _Parse(type, null!))
                .Should()
                .Throw<TargetInvocationException>()
                .WithInnerExceptionExactly<ArgumentNullException>();
        }

        // and: valid inputs still parse for non-string primitives
        _Parse(quantityType, "42").ToString().Should().Be("42");
        _Parse(flagType, "true").ToString().Should().Be("True");
        _Parse(letterType, "a").ToString().Should().Be("a");
    }

    [Fact]
    public void should_omit_utf8_span_formattable_when_primitive_declares_custom_to_string()
    {
        // given
        const string source = """
            using System;
            using System.Text;
            using System.Text.Unicode;
            using Headless.Primitives.Generator;

            namespace Billing;

            public readonly partial struct Pin : IPrimitive<int>
            {
                public static PrimitiveValidationResult Validate(int value) => PrimitiveValidationResult.Ok;
                public static string ToString(int value) => "****";
            }

            public readonly partial struct PlainNumber : IPrimitive<int>
            {
                public static PrimitiveValidationResult Validate(int value) => PrimitiveValidationResult.Ok;
            }

            public static class Utf8FormattingProbe
            {
                public static string FormatPin(int value)
                {
                    var pin = new Pin(value);
                    Span<byte> buffer = stackalloc byte[32];
                    Utf8.TryWrite(buffer, $"{pin}", out var written);
                    return Encoding.UTF8.GetString(buffer[..written]);
                }

                public static string FormatPlain(int value)
                {
                    var plain = new PlainNumber(value);
                    Span<byte> buffer = stackalloc byte[32];
                    Utf8.TryWrite(buffer, $"{plain}", out var written);
                    return Encoding.UTF8.GetString(buffer[..written]);
                }
            }
            """;

        var (diagnostics, compilation) = _Compile("Billing.Domain", source, preprocessorSymbols: ["NET8_0_OR_GREATER"]);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        var assembly = _Load(compilation);
        var pinType = assembly.GetType("Billing.Pin", throwOnError: true)!;
        var plainType = assembly.GetType("Billing.PlainNumber", throwOnError: true)!;
        var probeType = assembly.GetType("Billing.Utf8FormattingProbe", throwOnError: true)!;

        // then: masked primitive omits IUtf8SpanFormattable and formats using custom ToString in UTF-8 interpolation
        typeof(IUtf8SpanFormattable).IsAssignableFrom(pinType).Should().BeFalse();
        typeof(ISpanFormattable).IsAssignableFrom(pinType).Should().BeFalse();
        probeType.GetMethod("FormatPin")!.Invoke(null, [1234]).Should().Be("****");

        // and: numeric primitive without custom ToString still implements IUtf8SpanFormattable
        typeof(IUtf8SpanFormattable).IsAssignableFrom(plainType).Should().BeTrue();
        probeType.GetMethod("FormatPlain")!.Invoke(null, [1234]).Should().Be("1234");
    }

    [Fact]
    public void should_reject_messagepack_nil_for_struct_string_primitive()
    {
        // given
        const string source = """
            using Headless.Primitives.Generator;

            namespace Billing;

            #pragma warning disable HF1016
            public readonly partial struct StructCode : IPrimitive<string>
            {
                public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
            }
            #pragma warning restore HF1016

            public sealed partial class ClassCode : IPrimitive<string>
            {
                public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, compilation) = _Compile("Billing.Domain", source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        var assembly = _Load(compilation);
        var structCodeType = assembly.GetType("Billing.StructCode", throwOnError: true)!;
        var nullableStructCodeType = typeof(Nullable<>).MakeGenericType(structCodeType);
        var classCodeType = assembly.GetType("Billing.ClassCode", throwOnError: true)!;
        var nilPayload = MessagePackSerializer.Serialize<string?>(null, cancellationToken: AbortToken);

        // then: non-nullable struct string primitive rejects nil instead of creating an initialized null-backed struct
        FluentActions
            .Invoking(() =>
                MessagePackSerializer.Deserialize(structCodeType, nilPayload, cancellationToken: AbortToken)
            )
            .Should()
            .Throw<MessagePackSerializationException>();

        // and: nullable struct and reference-type string primitives still deserialize nil as null
        MessagePackSerializer
            .Deserialize(nullableStructCodeType, nilPayload, cancellationToken: AbortToken)
            .Should()
            .BeNull();
        MessagePackSerializer.Deserialize(classCodeType, nilPayload, cancellationToken: AbortToken).Should().BeNull();

        // and: non-nil string round-trips through the struct formatter
        var valid = Activator.CreateInstance(structCodeType, ["ABC-1"])!;
        var packed = MessagePackSerializer.Serialize(structCodeType, valid, cancellationToken: AbortToken);
        MessagePackSerializer.Deserialize(structCodeType, packed, cancellationToken: AbortToken).Should().Be(valid);
    }

    [Fact]
    public void should_throw_invalid_primitive_value_exception_from_string_helpers_on_default_struct_primitive()
    {
        // given
        const string source = """
            using System;
            using Headless.Primitives.Generator;

            namespace Billing;

            #pragma warning disable HF1016
            public readonly partial struct StructCode : IPrimitive<string>
            {
                public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
            }
            #pragma warning restore HF1016
            """;

        var (diagnostics, compilation) = _Compile("Billing.Domain", source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var codeType = _Load(compilation).GetType("Billing.StructCode", throwOnError: true)!;
        var uninitialized = Activator.CreateInstance(codeType)!;

        // then: every string helper reads _valueOrThrow instead of _value
        var calls = new Action[]
        {
            () => codeType.GetProperty("Length")!.GetValue(uninitialized),
            () => codeType.GetProperty("Item", [typeof(int)])!.GetValue(uninitialized, [0]),
            () => codeType.GetProperty("Item", [typeof(Index)])!.GetValue(uninitialized, [Index.Start]),
            () => codeType.GetProperty("Item", [typeof(Range)])!.GetValue(uninitialized, [Range.All]),
            () => codeType.GetMethod("Substring", [typeof(int)])!.Invoke(uninitialized, [0]),
            () => codeType.GetMethod("Substring", [typeof(int), typeof(int)])!.Invoke(uninitialized, [0, 0]),
            () => codeType.GetMethod("ToCharArray", Type.EmptyTypes)!.Invoke(uninitialized, null),
        };

        foreach (var call in calls)
        {
            call.Should()
                .Throw<TargetInvocationException>()
                .WithInnerExceptionExactly<InvalidPrimitiveValueException>()
                .WithMessage("*has not been initialized*");
        }
    }

    [Fact]
    public void should_compare_string_primitives_ordinally_regardless_of_current_culture()
    {
        // given
        const string source = """
            using Headless.Primitives.Generator;

            namespace Billing;

            public sealed partial class Code : IPrimitive<string>
            {
                public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, compilation) = _Compile("Billing.Domain", source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var codeType = _Load(compilation).GetType("Billing.Code", throwOnError: true)!;

        var left = (IComparable)Activator.CreateInstance(codeType, "a\u00ADb")!;
        var right = (IComparable)Activator.CreateInstance(codeType, "ab")!;

        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");

            // then: Equals is ordinal (false), so CompareTo must also be non-zero
            left.Equals(right).Should().BeFalse();
            left.CompareTo(right).Should().NotBe(0);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void should_reject_null_reference_parent_and_default_struct_parent_in_nested_try_create()
    {
        // given
        const string source = """
            using Headless.Primitives.Generator;

            namespace Billing;

            [IdPrefix("ord-")]
            public sealed partial class OrderId : IPrimitive<string>;

            public sealed partial class PriorityOrderId : IPrimitive<OrderId>
            {
                public static PrimitiveValidationResult Validate(OrderId value) => PrimitiveValidationResult.Ok;
            }

            public readonly partial struct Amount : IPrimitive<decimal>
            {
                public static PrimitiveValidationResult Validate(decimal value) => PrimitiveValidationResult.Ok;
            }

            public readonly partial struct Price : IPrimitive<Amount>
            {
                public static PrimitiveValidationResult Validate(Amount value) => PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, compilation) = _Compile("Billing.Domain", source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var assembly = _Load(compilation);
        var priorityOrderIdType = assembly.GetType("Billing.PriorityOrderId", throwOnError: true)!;
        var amountType = assembly.GetType("Billing.Amount", throwOnError: true)!;
        var priceType = assembly.GetType("Billing.Price", throwOnError: true)!;

        // when/then: null reference parent returns false without creating an unvalidated instance
        var tryCreateRef = priorityOrderIdType
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name is "TryCreate" && m.GetParameters().Length == 3);
        object?[] refArgs = [null, null, null];
        ((bool)tryCreateRef.Invoke(null, refArgs)!).Should().BeFalse();
        refArgs[1].Should().BeNull();
        refArgs[2].Should().NotBeNull();

        // and: default struct parent returns false without throwing InvalidPrimitiveValueException
        var tryCreateStruct = priceType
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name is "TryCreate" && m.GetParameters().Length == 3);
        var defaultAmount = Activator.CreateInstance(amountType)!;
        object?[] structArgs = [defaultAmount, null, null];
        ((bool)tryCreateStruct.Invoke(null, structArgs)!).Should().BeFalse();
        structArgs[1].Should().BeNull();
        structArgs[2].Should().NotBeNull();
    }

    private static (bool Parsed, object? Result) _InvokeSpanTryParse<T>(string text)
        where T : ISpanParsable<T>
    {
        var ok = T.TryParse(text.AsSpan(), CultureInfo.InvariantCulture, out var result);
        return (ok, result);
    }

    [Fact]
    public void should_read_time_span_through_time_only_dapper_type_handler_and_reject_out_of_range()
    {
        // given
        var source = _PrimitiveSource("Billing", "ShiftTime", "TimeOnly");
        var (diagnostics, compilation) = _Compile("Billing.Domain", source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        var assembly = _Load(compilation);
        var handlerType = assembly.GetType("Billing.Converters.ShiftTimeDapperTypeHandler", throwOnError: true)!;
        var handler = Activator.CreateInstance(handlerType)!;
        var parse = handlerType.GetMethod("Parse", [typeof(object)])!;
        var primitiveType = assembly.GetType("Billing.ShiftTime", throwOnError: true)!;

        // when: SQL Server returns TimeSpan for time columns
        var result = parse.Invoke(handler, [new TimeSpan(14, 30, 15)])!;

        // then
        primitiveType
            .GetMethod("GetUnderlyingPrimitiveValue")!
            .Invoke(result, null)
            .Should()
            .Be(new TimeOnly(14, 30, 15));

        // and: out-of-range TimeSpan throws InvalidCastException
        FluentActions
            .Invoking(() => parse.Invoke(handler, [TimeSpan.FromHours(25)]))
            .Should()
            .Throw<TargetInvocationException>()
            .WithInnerExceptionExactly<InvalidCastException>();
    }

    [Fact]
    public void should_reject_out_of_range_floating_point_values_in_decimal_dapper_type_handler()
    {
        // given
        var source = _PrimitiveSource("Billing", "Amount", "decimal");
        var (diagnostics, compilation) = _Compile("Billing.Domain", source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        var assembly = _Load(compilation);
        var handlerType = assembly.GetType("Billing.Converters.AmountDapperTypeHandler", throwOnError: true)!;
        var handler = Activator.CreateInstance(handlerType)!;
        var parse = handlerType.GetMethod("Parse", [typeof(object)])!;

        foreach (
            var bad in new object[] { double.NaN, double.PositiveInfinity, double.MaxValue, (double)decimal.MaxValue }
        )
        {
            FluentActions
                .Invoking(() => parse.Invoke(handler, [bad]))
                .Should()
                .Throw<TargetInvocationException>()
                .WithInnerExceptionExactly<InvalidCastException>();
        }
    }

    [Theory]
    [InlineData("byte")]
    [InlineData("sbyte")]
    [InlineData("short")]
    [InlineData("ushort")]
    [InlineData("int")]
    [InlineData("uint")]
    [InlineData("long")]
    [InlineData("ulong")]
    public void should_reject_fractional_decimals_and_accept_whole_decimals_in_integer_dapper_type_handlers(
        string underlyingType
    )
    {
        // given
        var source = _PrimitiveSource("Billing", "Count", underlyingType);
        var (diagnostics, compilation) = _Compile("Billing.Domain", source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        var assembly = _Load(compilation);
        var handlerType = assembly.GetType("Billing.Converters.CountDapperTypeHandler", throwOnError: true)!;
        var handler = Activator.CreateInstance(handlerType)!;
        var parse = handlerType.GetMethod("Parse", [typeof(object)])!;
        var primitiveType = assembly.GetType("Billing.Count", throwOnError: true)!;

        // when/then: whole decimal converts cleanly
        var whole = parse.Invoke(handler, [12.0m])!;
        var underlying = primitiveType.GetMethod("GetUnderlyingPrimitiveValue")!.Invoke(whole, null)!;
        underlying.Should().Be(Convert.ChangeType(12, underlying.GetType(), CultureInfo.InvariantCulture));

        // and: fractional decimal is rejected instead of silently truncated
        FluentActions
            .Invoking(() => parse.Invoke(handler, [12.5m]))
            .Should()
            .Throw<TargetInvocationException>()
            .WithInnerExceptionExactly<InvalidCastException>();
    }

    [Fact]
    public void should_preserve_utc_kind_when_dapper_parses_round_trip_date_time_and_date_time_offset_strings()
    {
        // given
        const string source = """
            using System;
            using Headless.Primitives.Generator;

            namespace Billing;

            public readonly partial struct UtcStamp : IPrimitive<DateTime>
            {
                public static PrimitiveValidationResult Validate(DateTime value) => PrimitiveValidationResult.Ok;
            }

            public readonly partial struct OffsetStamp : IPrimitive<DateTimeOffset>
            {
                public static PrimitiveValidationResult Validate(DateTimeOffset value) => PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, compilation) = _Compile("Billing.Domain", source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var assembly = _Load(compilation);

        var dtHandlerType = assembly.GetType("Billing.Converters.UtcStampDapperTypeHandler", throwOnError: true)!;
        var dtHandler = Activator.CreateInstance(dtHandlerType)!;
        var dtPrimitive = dtHandlerType
            .GetMethod("Parse", [typeof(object)])!
            .Invoke(dtHandler, ["2026-01-31T14:05:00.1234567Z"])!;
        var dtType = assembly.GetType("Billing.UtcStamp", throwOnError: true)!;
        var dt = (DateTime)dtType.GetMethod("GetUnderlyingPrimitiveValue")!.Invoke(dtPrimitive, null)!;
        dt.Kind.Should().Be(DateTimeKind.Utc);
        dt.Should().Be(new DateTime(2026, 1, 31, 14, 5, 0, DateTimeKind.Utc).AddTicks(1234567));

        var dtoHandlerType = assembly.GetType("Billing.Converters.OffsetStampDapperTypeHandler", throwOnError: true)!;
        var dtoHandler = Activator.CreateInstance(dtoHandlerType)!;
        var dtoPrimitive = dtoHandlerType
            .GetMethod("Parse", [typeof(object)])!
            .Invoke(dtoHandler, ["2026-01-31T14:05:00.1234567Z"])!;
        var dtoType = assembly.GetType("Billing.OffsetStamp", throwOnError: true)!;
        var dto = (DateTimeOffset)dtoType.GetMethod("GetUnderlyingPrimitiveValue")!.Invoke(dtoPrimitive, null)!;
        dto.Offset.Should().Be(TimeSpan.Zero);
        dto.UtcDateTime.Should().Be(new DateTime(2026, 1, 31, 14, 5, 0, DateTimeKind.Utc).AddTicks(1234567));
    }

    [Fact]
    public void should_wrap_and_validate_non_string_values_in_formatted_type_converter_convert_from()
    {
        // given
        const string source = """
            using System;
            using Headless.Primitives.Generator;

            namespace Billing;

            [SerializationFormat("dd/MM/yyyy")]
            public readonly partial struct BirthDate : IPrimitive<DateOnly>
            {
                public static PrimitiveValidationResult Validate(DateOnly value) =>
                    value.Year < 2000 ? "Too old" : PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, compilation) = _Compile("Billing.Domain", source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var assembly = _Load(compilation);
        var type = assembly.GetType("Billing.BirthDate", throwOnError: true)!;
        var converterType = assembly.GetType("Billing.Converters.BirthDateTypeConverter", throwOnError: true)!;
        var converter = (TypeConverter)Activator.CreateInstance(converterType)!;
        var dateOnlyCtor = typeof(DateOnly).GetConstructor([typeof(int), typeof(int), typeof(int)])!;

        // when: base TypeConverter converts an InstanceDescriptor to DateOnly
        var validDescriptor = new System.ComponentModel.Design.Serialization.InstanceDescriptor(
            dateOnlyCtor,
            new object[] { 2026, 1, 31 }
        );
        var converted = converter.ConvertFrom(null, CultureInfo.InvariantCulture, validDescriptor);

        // then: wrapped as BirthDate, not raw DateOnly
        converted.Should().BeOfType(type);
        converted.Should().Be(Activator.CreateInstance(type, new DateOnly(2026, 1, 31)));

        // and: invalid value via InstanceDescriptor is rejected with FormatException
        var invalidDescriptor = new System.ComponentModel.Design.Serialization.InstanceDescriptor(
            dateOnlyCtor,
            new object[] { 1990, 1, 1 }
        );
        FluentActions
            .Invoking(() => converter.ConvertFrom(null, CultureInfo.InvariantCulture, invalidDescriptor))
            .Should()
            .Throw<FormatException>()
            .WithInnerExceptionExactly<InvalidPrimitiveValueException>();
    }

    [Fact]
    public void should_format_with_serialization_format_and_culture_in_type_converter_convert_to()
    {
        // given
        const string source = """
            using System;
            using Headless.Primitives.Generator;

            namespace Billing;

            [SerializationFormat("dd/MM/yyyy")]
            public readonly partial struct Stamp : IPrimitive<DateOnly>
            {
                public static PrimitiveValidationResult Validate(DateOnly value) => PrimitiveValidationResult.Ok;
            }

            public readonly partial struct Amount : IPrimitive<decimal>
            {
                public static PrimitiveValidationResult Validate(decimal value) => PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, compilation) = _Compile("Billing.Domain", source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var assembly = _Load(compilation);

        var stampType = assembly.GetType("Billing.Stamp", throwOnError: true)!;
        var stampConverter = (TypeConverter)
            Activator.CreateInstance(assembly.GetType("Billing.Converters.StampTypeConverter", throwOnError: true)!)!;
        var stamp = Activator.CreateInstance(stampType, new DateOnly(2026, 1, 31))!;
        var dotCulture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        dotCulture.DateTimeFormat.DateSeparator = ".";

        // then: ConvertTo uses [SerializationFormat] and requested culture
        stampConverter.ConvertToInvariantString(stamp).Should().Be("31/01/2026");
        stampConverter.ConvertTo(null, dotCulture, stamp, typeof(string)).Should().Be("31.01.2026");

        // and: unformatted numeric primitive uses caller culture in ConvertTo
        var amountType = assembly.GetType("Billing.Amount", throwOnError: true)!;
        var amountConverter = (TypeConverter)
            Activator.CreateInstance(assembly.GetType("Billing.Converters.AmountTypeConverter", throwOnError: true)!)!;
        var amount = Activator.CreateInstance(amountType, 12.5m)!;
        var deCulture = CultureInfo.GetCultureInfo("de-DE");
        amountConverter.ConvertTo(null, deCulture, amount, typeof(string)).Should().Be("12,5");
        amountConverter.ConvertToInvariantString(amount).Should().Be("12.5");
    }

    [Theory]
    [InlineData("byte", "(byte)10", "(byte)20", "(byte)30", "(byte)200", "(byte)100")]
    [InlineData("sbyte", "(sbyte)10", "(sbyte)20", "(sbyte)30", "(sbyte)100", "(sbyte)50")]
    [InlineData("short", "(short)10", "(short)20", "(short)30", "(short)30000", "(short)10000")]
    [InlineData("ushort", "(ushort)10", "(ushort)20", "(ushort)30", "(ushort)60000", "(ushort)10000")]
    public void should_compile_and_execute_math_operators_on_small_integer_primitives(
        string underlyingType,
        string a,
        string b,
        string expectedSum,
        string overflowA,
        string overflowB
    )
    {
        // given
        var source = $$"""
            using Headless.Primitives.Generator;

            namespace Billing;

            [SupportedOperations(Addition = true, Subtraction = true)]
            public readonly partial struct SmallNum : IPrimitive<{{underlyingType}}>
            {
                public static PrimitiveValidationResult Validate({{underlyingType}} value) => PrimitiveValidationResult.Ok;
            }

            public static class Runner
            {
                public static {{underlyingType}} AddValid() => ({{underlyingType}})(new SmallNum({{a}}) + new SmallNum({{b}}));
                public static {{underlyingType}} AddOverflow() => ({{underlyingType}})(new SmallNum({{overflowA}}) + new SmallNum({{overflowB}}));
            }
            """;

        var (diagnostics, compilation) = _Compile("Billing.Domain", source);

        // then
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var assembly = _Load(compilation);
        var runner = assembly.GetType("Billing.Runner", throwOnError: true)!;
        var expected = Convert.ChangeType(
            expectedSum.Split(')')[1],
            runner.GetMethod("AddValid")!.ReturnType,
            CultureInfo.InvariantCulture
        );
        runner.GetMethod("AddValid")!.Invoke(null, null).Should().Be(expected);
        FluentActions
            .Invoking(() => runner.GetMethod("AddOverflow")!.Invoke(null, null))
            .Should()
            .Throw<TargetInvocationException>()
            .WithInnerExceptionExactly<InvalidPrimitiveValueException>();
    }

    [Fact]
    public void should_compile_and_run_all_converters_for_internal_primitives()
    {
        // given
        const string source = """
            using Headless.Primitives.Generator;

            namespace Orders;

            internal readonly partial struct InternalCode : IPrimitive<int>
            {
                public static PrimitiveValidationResult Validate(int value) => PrimitiveValidationResult.Ok;
            }

            internal sealed partial class InternalLabel : IPrimitive<string>
            {
                public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
            }
            """;

        // when: all converters (including default-on JSON, EF Core, Dapper, MessagePack, TypeConverter, XML) are enabled
        var (diagnostics, compilation) = _Compile("Shop", source);

        // then
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var assembly = _Load(compilation);
        var codeType = assembly.GetType("Orders.InternalCode", throwOnError: true)!;
        var code = JsonSerializer.Deserialize("42", codeType)!;
        JsonSerializer.Serialize(code, codeType).Should().Be("42");

        var labelType = assembly.GetType("Orders.InternalLabel", throwOnError: true)!;
        var label = JsonSerializer.Deserialize("\"hi\"", labelType)!;
        JsonSerializer.Serialize(label, labelType).Should().Be("\"hi\"");
        var labelConverter = (TypeConverter)
            Activator.CreateInstance(
                assembly.GetType("Orders.Converters.InternalLabelTypeConverter", throwOnError: true)!
            )!;
        labelConverter.ConvertFromInvariantString("hi").Should().Be(label);
    }

    [Fact]
    public void should_compile_primitives_colliding_with_system_types_and_same_named_nested_parents()
    {
        // given
        const string source = """
            namespace MyApp
            {
                using Headless.Primitives.Generator;

                public sealed partial class Version : IPrimitive<string>
                {
                    public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
                }

                public sealed partial class Type : IPrimitive<string>
                {
                    public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
                }

                public readonly partial struct Range : IPrimitive<int>
                {
                    public static PrimitiveValidationResult Validate(int value) => PrimitiveValidationResult.Ok;
                }

                public readonly partial struct Index : IPrimitive<int>
                {
                    public static PrimitiveValidationResult Validate(int value) => PrimitiveValidationResult.Ok;
                }

                public sealed partial class Uri : IPrimitive<string>
                {
                    public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
                }
            }

            namespace Billing.Money
            {
                using Headless.Primitives.Generator;

                public readonly partial struct Amount : IPrimitive<decimal>
                {
                    public static PrimitiveValidationResult Validate(decimal value) => PrimitiveValidationResult.Ok;
                }
            }

            namespace Billing.Catalog
            {
                using Headless.Primitives.Generator;

                public readonly partial struct Amount : IPrimitive<Billing.Money.Amount>
                {
                    public static PrimitiveValidationResult Validate(Billing.Money.Amount value) => PrimitiveValidationResult.Ok;
                }
            }
            """;

        // when
        var (diagnostics, compilation) = _Compile("Collisions.Domain", source);

        // then
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var assembly = _Load(compilation);
        var versionType = assembly.GetType("MyApp.Version", throwOnError: true)!;
        JsonSerializer
            .Serialize(JsonSerializer.Deserialize("\"1.0\"", versionType), versionType)
            .Should()
            .Be("\"1.0\"");

        var catalogAmountType = assembly.GetType("Billing.Catalog.Amount", throwOnError: true)!;
        var catalogAmount = JsonSerializer.Deserialize("12.5", catalogAmountType)!;
        JsonSerializer.Serialize(catalogAmount, catalogAmountType).Should().Be("12.5");
    }

    [Fact]
    public void should_compile_and_run_record_and_record_struct_primitives()
    {
        // given
        const string source = """
            using Headless.Primitives.Generator;

            namespace Billing;

            public sealed partial record OrderId : IPrimitive<string>
            {
                public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
            }

            public partial record Tag : IPrimitive<string>
            {
                public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
            }

            public readonly partial record struct Amount : IPrimitive<int>
            {
                public static PrimitiveValidationResult Validate(int value) => PrimitiveValidationResult.Ok;
            }
            """;

        // when
        var (diagnostics, compilation) = _Compile("Billing.Domain", source);

        // then
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var assembly = _Load(compilation);

        foreach (var (name, json) in new[] { ("OrderId", "\"ord-1\""), ("Tag", "\"vip\""), ("Amount", "42") })
        {
            var type = assembly.GetType($"Billing.{name}", throwOnError: true)!;
            var a = JsonSerializer.Deserialize(json, type)!;
            var b = JsonSerializer.Deserialize(json, type)!;
            a.Should().Be(b, name);
            a.GetHashCode().Should().Be(b.GetHashCode(), name);
            JsonSerializer.Serialize(a, type).Should().Be(json, name);
        }
    }

    [Fact]
    public void should_implement_utf8_span_formattable_on_same_assembly_nested_primitives_and_keep_self_operators()
    {
        // given
        const string source = """
            using System;
            using System.Numerics;
            using Headless.Primitives.Generator;

            namespace Billing;

            public readonly partial struct Amount : IPrimitive<decimal>
            {
                public static PrimitiveValidationResult Validate(decimal value) => PrimitiveValidationResult.Ok;
            }

            public readonly partial struct Price : IPrimitive<Amount>
            {
                public static PrimitiveValidationResult Validate(Amount value) => PrimitiveValidationResult.Ok;
            }

            public readonly partial struct Money : IPrimitive<decimal>, IAdditionOperators<Money, decimal, Money>
            {
                public static PrimitiveValidationResult Validate(decimal value) => PrimitiveValidationResult.Ok;
                public static Money operator +(Money left, decimal right) => new((decimal)left + right);
            }

            public static class Runner
            {
                public static decimal AddTwoMoney() => (decimal)(new Money(10m) + new Money(5m));
            }
            """;

        // when: compile with NET8_0_OR_GREATER defined so #if NET8_0_OR_GREATER interfaces compile
        var (diagnostics, compilation) = _Compile("Billing.Domain", source, preprocessorSymbols: ["NET8_0_OR_GREATER"]);

        // then
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var assembly = _Load(compilation);
        var priceType = assembly.GetType("Billing.Price", throwOnError: true)!;
        typeof(IUtf8SpanFormattable).IsAssignableFrom(priceType).Should().BeTrue();

        var price = (IUtf8SpanFormattable)Activator.CreateInstance(priceType, 12.5m)!;
        Span<byte> buffer = stackalloc byte[32];
        price.TryFormat(buffer, out var written, default, CultureInfo.InvariantCulture).Should().BeTrue();
        Encoding.UTF8.GetString(buffer[..written]).Should().Be("12.5");

        var runner = assembly.GetType("Billing.Runner", throwOnError: true)!;
        runner.GetMethod("AddTwoMoney")!.Invoke(null, null).Should().Be(15m);
    }

    private static string _ConversionSource(string statement) => $$"""
        #nullable enable
        using Headless.Primitives.Generator;

        namespace Billing;

        public sealed partial class UserId : IPrimitive<string>
        {
            public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
        }

        public sealed partial class AccountId : IPrimitive<string>
        {
            public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;
        }

        public readonly partial struct Quantity : IPrimitive<int>
        {
            public static PrimitiveValidationResult Validate(int value) => PrimitiveValidationResult.Ok;
        }

        public static class Caller
        {
            private static void Lookup(string text) { }

            public static void Run(UserId user, AccountId account)
            {
                {{statement}}
            }
        }
        """;

    private static Assembly _LoadPrefixedIds()
    {
        const string source = """
            using Headless.Primitives.Generator;

            namespace Billing;

            [IdPrefix("ord-")]
            public sealed partial class OrderId : IPrimitive<string>;

            [IdPrefix("inv-")]
            public sealed partial class InvoiceId : IPrimitive<string>
            {
                public static PrimitiveValidationResult Validate(string value) =>
                    value == "inv-0" ? "Zero is reserved" : PrimitiveValidationResult.Ok;
            }
            """;

        var (diagnostics, compilation) = _Compile("Billing.Domain", source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        return _Load(compilation);
    }

    private static (bool Created, string? Error) _TryCreate(Type primitiveType, string? value)
    {
        var method = primitiveType.GetMethods().Single(m => m.Name is "TryCreate" && m.GetParameters().Length == 3);
        object?[] arguments = [value, null, null];
        var created = (bool)method.Invoke(null, arguments)!;

        return (created, (string?)arguments[2]);
    }

    private static object _Parse(Type primitiveType, string text) =>
        primitiveType
            .GetMethod("Parse", BindingFlags.Public | BindingFlags.Static, [typeof(string), typeof(IFormatProvider)])!
            .Invoke(null, [text, CultureInfo.InvariantCulture])!;

    private static string _Json(bool isString, string text) => isString ? $"\"{text}\"" : text;

    // The nullable form is the one a reference-type primitive gets, and the one that used to call itself.
    private static object? _ConvertFromParent(Type primitiveType, Type parentType, object parent)
    {
        var nullableParent = parentType.IsValueType ? typeof(Nullable<>).MakeGenericType(parentType) : parentType;

        var conversion = primitiveType
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m =>
                string.Equals(m.Name, "op_Explicit", StringComparison.Ordinal)
                && m.GetParameters()[0].ParameterType == nullableParent
            );

        return conversion.Invoke(null, [parent]);
    }

    private static object _XmlRoundTrip(Type primitiveType, object primitive)
    {
        // The parameterless constructor is obsolete as an error for callers, but reflection still reaches it, which is
        // how XmlSerializer creates the instance it reads into.
        var read = Activator.CreateInstance(primitiveType)!;

        using var reader = XmlReader.Create(new StringReader(_WriteXml(primitive)));
        reader.MoveToContent();
        ((IXmlSerializable)read).ReadXml(reader);

        return read;
    }

    private static string _WriteXml(object primitive)
    {
        var xml = new StringBuilder();

        using (var writer = XmlWriter.Create(xml))
        {
            writer.WriteStartElement("value");
            ((IXmlSerializable)primitive).WriteXml(writer);
            writer.WriteEndElement();
        }

        return xml.ToString();
    }

    private static (bool Created, object? Result) _TryParse(Type primitiveType, string text, CultureInfo culture)
    {
        var method = primitiveType
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name is "TryParse" && m.GetParameters()[0].ParameterType == typeof(string));
        object?[] arguments = [text, culture, null];
        var created = (bool)method.Invoke(null, arguments)!;

        return (created, arguments[2]);
    }

    // NestedStamp wraps Stamp and DeepStamp wraps NestedStamp, each with the same format.
    private static string _FormattedSource(
        string underlyingType,
        string format,
        string rejectedByStamp = "default",
        string rejectedByNestedStamp = "default",
        string kind = "readonly partial struct",
        string @namespace = "Billing"
    )
    {
        var attribute = $"[SerializationFormat({SymbolDisplay.FormatLiteral(format, quote: true)})]";

        return $$"""
            using System;
            using Headless.Primitives.Generator;

            {{(@namespace.Length == 0 ? "" : $"namespace {@namespace};")}}

            {{attribute}}
            public {{kind}} Stamp : IPrimitive<{{underlyingType}}>
            {
                public static PrimitiveValidationResult Validate({{underlyingType}} value) =>
                    value == {{rejectedByStamp}} ? "Rejected stamp" : PrimitiveValidationResult.Ok;
            }

            {{attribute}}
            public {{kind}} NestedStamp : IPrimitive<Stamp>
            {
                public static PrimitiveValidationResult Validate(Stamp value) =>
                    value.GetUnderlyingPrimitiveValue() == {{rejectedByNestedStamp}}
                        ? "Rejected nested stamp"
                        : PrimitiveValidationResult.Ok;
            }

            {{attribute}}
            public {{kind}} DeepStamp : IPrimitive<NestedStamp>
            {
                public static PrimitiveValidationResult Validate(NestedStamp value) => PrimitiveValidationResult.Ok;
            }
            """;
    }

    private static string _PrimitiveSource(
        string @namespace,
        string name,
        string underlyingType,
        bool fileScoped = true
    )
    {
        var kind = string.Equals(underlyingType, "string", StringComparison.Ordinal)
            ? "sealed partial class"
            : "readonly partial struct";

        var body = $$"""
            public {{kind}} {{name}} : IPrimitive<{{underlyingType}}>
            {
                public static PrimitiveValidationResult Validate({{underlyingType}} value) => PrimitiveValidationResult.Ok;
            }
            """;

        return fileScoped
            ? $$"""
                using System;
                using Headless.Primitives.Generator;

                namespace {{@namespace}};

                {{body}}
                """
            : $$"""
                namespace {{@namespace}}
                {
                    using System;
                    using Headless.Primitives.Generator;

                {{body}}
                }
                """;
    }

    // Price wraps Amount, which wraps the underlying type, and Fee wraps Price. Price lives in another namespace than
    // Amount so the generated files must name Amount's namespace themselves.
    private static string _NestedPrimitiveSource(
        string underlyingType,
        string rejectedByAmount = "default",
        string rejectedByPrice = "default"
    )
    {
        var kind = string.Equals(underlyingType, "string", StringComparison.Ordinal)
            ? "sealed partial class"
            : "readonly partial struct";

        return $$"""
            namespace Billing.Money
            {
                using System;
                using Headless.Primitives.Generator;

                public {{kind}} Amount : IPrimitive<{{underlyingType}}>
                {
                    public static PrimitiveValidationResult Validate({{underlyingType}} value) =>
                        Equals(value, ({{underlyingType}}){{rejectedByAmount}}) ? "Rejected amount" : PrimitiveValidationResult.Ok;
                }
            }

            namespace Billing.Catalog
            {
                using System;
                using Billing.Money;
                using Headless.Primitives.Generator;

                public {{kind}} Price : IPrimitive<Amount>
                {
                    public static PrimitiveValidationResult Validate(Amount value) =>
                        Equals(value.GetUnderlyingPrimitiveValue(), ({{underlyingType}}){{rejectedByPrice}}) ? "Rejected price" : PrimitiveValidationResult.Ok;
                }

                public {{kind}} Fee : IPrimitive<Price>
                {
                    public static PrimitiveValidationResult Validate(Price value) => PrimitiveValidationResult.Ok;
                }
            }
            """;
    }

    private static (ImmutableArray<Diagnostic> Diagnostics, Compilation Compilation) _Compile(
        string assemblyName,
        string source,
        PrimitiveGlobalOptions? options = null,
        string[]? preprocessorSymbols = null
    )
    {
        var parseOptions = preprocessorSymbols is null
            ? GeneratorCompilation.ParseOptions
            : GeneratorCompilation.ParseOptions.WithPreprocessorSymbols(preprocessorSymbols);
        var compilation = preprocessorSymbols is null
            ? GeneratorCompilation.Create(assemblyName, [("primitives.cs", source)], _References.Value)
            : CSharpCompilation.Create(
                assemblyName,
                [CSharpSyntaxTree.ParseText(source, parseOptions, "primitives.cs", cancellationToken: AbortToken)],
                _References.Value,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            );

        CSharpGeneratorDriver
            .Create(new PrimitiveGenerator())
            .WithUpdatedParseOptions(parseOptions)
            .WithUpdatedAnalyzerConfigOptions(new TestHelpers.PrimitiveConfigOptionsProvider(options ?? _AllConverters))
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var generatorDiagnostics, AbortToken);

        return (output.GetDiagnostics(AbortToken).AddRange(generatorDiagnostics), output);
    }

    private static Assembly _Load(Compilation compilation)
    {
        using var stream = new MemoryStream();
        var result = compilation.Emit(stream, cancellationToken: AbortToken);
        result.Success.Should().BeTrue();
        stream.Position = 0;

        // A collectible context per test keeps each emitted copy of the same type names apart.
        return new AssemblyLoadContext(name: null, isCollectible: true).LoadFromStream(stream);
    }

    // Every assembly the test host can load: the whole shared framework plus Dapper, EF Core, and MessagePack, which is
    // what a consumer app that turns these converters on compiles against.
    private static readonly Lazy<ImmutableArray<MetadataReference>> _References = new(() =>
        [
            .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)),
        ]
    );
}
