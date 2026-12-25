// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using System.Data;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Serialization;
using Headless.Generator.Primitives;
using Headless.Generator.Primitives.Models;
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
            using Headless.Generator.Primitives;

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
            using Headless.Generator.Primitives;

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
            using Headless.Generator.Primitives;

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
            using Headless.Generator.Primitives;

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
            using Headless.Generator.Primitives;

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
            using Headless.Generator.Primitives;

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
            using Headless.Generator.Primitives;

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
            using Headless.Generator.Primitives;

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
            using Headless.Generator.Primitives;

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
            using Headless.Generator.Primitives;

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
            using Headless.Generator.Primitives;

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

    private static string _ConversionSource(string statement) => $$"""
        #nullable enable
        using Headless.Generator.Primitives;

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
            using Headless.Generator.Primitives;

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
            using Headless.Generator.Primitives;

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
                using Headless.Generator.Primitives;

                namespace {{@namespace}};

                {{body}}
                """
            : $$"""
                namespace {{@namespace}}
                {
                    using System;
                    using Headless.Generator.Primitives;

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
                using Headless.Generator.Primitives;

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
                using Headless.Generator.Primitives;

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
        PrimitiveGlobalOptions? options = null
    )
    {
        var compilation = GeneratorCompilation.Create(assemblyName, [("primitives.cs", source)], _References.Value);

        CSharpGeneratorDriver
            .Create(new PrimitiveGenerator())
            .WithUpdatedParseOptions(GeneratorCompilation.ParseOptions)
            .WithUpdatedAnalyzerConfigOptions(new TestHelpers.PrimitiveConfigOptionsProvider(options ?? _AllConverters))
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var generatorDiagnostics);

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
