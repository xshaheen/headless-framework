// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Generator.Primitives;
using Headless.Generator.Primitives.Models;
using Microsoft.CodeAnalysis;
using Tests.Helpers;

namespace Tests;

public sealed class PrimitiveGeneratorTests
{
    private const int _GenerateAllFileCounts = 7;

    private static readonly PrimitiveGlobalOptions _MessagePackOnlyOptions = new()
    {
        GenerateJsonConverters = false,
        GenerateTypeConverters = false,
        GenerateMessagePackFormatters = true,
    };

    private readonly PrimitiveGlobalOptions _generateAllOptions = new()
    {
        GenerateJsonConverters = true, // generate 1 files
        GenerateTypeConverters = true, // generate 1 files
        GenerateXmlConverters = true, // generate methods for XML serialization
        GenerateEntityFrameworkValueConverters = true, // generate 2 files
        GenerateDapperConverters = true, // generate 2 files
    };

    [Fact]
    public void should_use_unique_headless_framework_diagnostic_ids()
    {
        var catalog = typeof(PrimitiveGenerator).Assembly.GetType(
            "Headless.Generator.Primitives.Diagnostics.DiagnosticDescriptors"
        );

        catalog.Should().NotBeNull();
        var ids = catalog!
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.FieldType == typeof(DiagnosticDescriptor))
            .Select(field => ((DiagnosticDescriptor)field.GetValue(null)!).Id)
            .ToArray();

        ids.Should().OnlyHaveUniqueItems();
        ids.Should()
            .BeEquivalentTo(
                "HF1000",
                "HF1001",
                "HF1002",
                "HF1004",
                "HF1005",
                "HF1006",
                "HF1007",
                "HF1008",
                "HF1012",
                "HF1013",
                "HF1015",
                "HF1016"
            );
    }

    [Fact]
    public Task should_generate_all_converters_when_string_primitive()
    {
        return _VerifyAllConverters(_PrimitiveSource("StringPrimitive", "string", isClass: true));
    }

    [Fact]
    public Task should_generate_all_converters_when_guid_primitive()
    {
        return _VerifyAllConverters(_PrimitiveSource("GuidPrimitive", "Guid"));
    }

    [Fact]
    public Task should_generate_all_converters_when_bool_primitive()
    {
        return _VerifyAllConverters(_PrimitiveSource("BoolPrimitive", "bool"));
    }

    [Fact]
    public Task should_generate_all_converters_when_sbyte_primitive()
    {
        return _VerifyAllConverters(_PrimitiveSource("SBytePrimitive", "SByte"));
    }

    [Fact]
    public Task should_generate_all_converters_when_byte_primitive()
    {
        return _VerifyAllConverters(_PrimitiveSource("BytePrimitive", "byte"));
    }

    [Fact]
    public Task should_generate_all_converters_when_short_primitive()
    {
        return _VerifyAllConverters(_PrimitiveSource("ShortPrimitive", "short"));
    }

    [Fact]
    public Task should_generate_all_converters_when_ushort_primitive()
    {
        return _VerifyAllConverters(_PrimitiveSource("UShortPrimitive", "ushort"));
    }

    [Fact]
    public Task should_generate_all_converters_when_int_primitive()
    {
        return _VerifyAllConverters(_PrimitiveSource("IntPrimitive", "int"));
    }

    [Fact]
    public Task should_generate_all_converters_when_uint_primitive()
    {
        return _VerifyAllConverters(_PrimitiveSource("IntPrimitive", "uint"));
    }

    [Fact]
    public Task should_generate_all_converters_when_long_primitive()
    {
        return _VerifyAllConverters(_PrimitiveSource("LongPrimitive", "long"));
    }

    [Fact]
    public Task should_generate_all_converters_when_ulong_primitive()
    {
        return _VerifyAllConverters(_PrimitiveSource("LongValue", "ulong"));
    }

    [Fact]
    public Task should_generate_all_converters_when_decimal_primitive()
    {
        return _VerifyAllConverters(_PrimitiveSource("DecimalPrimitive", "decimal"));
    }

    [Fact]
    public Task should_generate_all_converters_when_float_primitive()
    {
        return _VerifyAllConverters(_PrimitiveSource("FloatPrimitive", "float"));
    }

    [Fact]
    public Task should_generate_all_converters_when_double_primitive()
    {
        return _VerifyAllConverters(_PrimitiveSource("DoublePrimitive", "double"));
    }

    [Fact]
    public Task should_generate_all_converters_when_time_span_primitive()
    {
        return _VerifyAllConverters(_PrimitiveSource("TimeSpanPrimitive", "TimeSpan"));
    }

    [Fact]
    public Task should_generate_all_converters_when_date_only_primitive()
    {
        return _VerifyAllConverters(_PrimitiveSource("DateOnlyPrimitive", "DateOnly"));
    }

    [Fact]
    public Task should_generate_all_converters_when_time_only_primitive()
    {
        return _VerifyAllConverters(_PrimitiveSource("TimeOnlyPrimitive", "TimeOnly"));
    }

    [Fact]
    public Task should_generate_all_converters_when_date_time_primitive()
    {
        return _VerifyAllConverters(_PrimitiveSource("DateTimePrimitive", "DateTime"));
    }

    [Fact]
    public Task should_generate_all_converters_when_date_time_offset_primitive()
    {
        return _VerifyAllConverters(_PrimitiveSource("DateTimeOffsetPrimitive", "DateTimeOffset"));
    }

    [Fact]
    public Task should_generate_all_converters_when_char_primitive()
    {
        return _VerifyAllConverters(_PrimitiveSource("CharPrimitive", "char"));
    }

    [Fact]
    public Task should_generate_all_converters_when_nested_namespace_primitive()
    {
        const string source = """
            using System;
            using Headless.Generator.Primitives;

            namespace Headless.Primitives
            {
                namespace Outer
                {
                    namespace Nested
                    {
                        public readonly partial struct IntPrimitive : IPrimitive<int>
                        {
                            public static PrimitiveValidationResult Validate(int value)
                            {
                                return value < 10 || value > 20 ? "Invalid Value" : PrimitiveValidationResult.Ok;
                            }
                        }
                    }
                }
            }
            """;

        return _VerifyAllConverters(source);
    }

    [Fact]
    public Task should_generate_all_converters_when_primitive_wraps_another_primitive()
    {
        const string source = """
            using System;
            using Headless.Generator.Primitives;

            namespace Billing.Money
            {
                public readonly partial struct Amount : IPrimitive<decimal>
                {
                    public static PrimitiveValidationResult Validate(decimal value) => PrimitiveValidationResult.Ok;
                }
            }

            namespace Billing.Catalog
            {
                using Billing.Money;

                public readonly partial struct Price : IPrimitive<Amount>
                {
                    public static PrimitiveValidationResult Validate(Amount value) =>
                        (decimal)value < 0m ? "Price must not be negative" : PrimitiveValidationResult.Ok;
                }
            }
            """;

        return _VerifyAllConverters(source, _GenerateAllFileCounts + 5);
    }

    [Fact]
    public Task should_report_unsupported_underlying_type_when_wrapping_a_custom_type()
    {
        const string source = """
            using System;
            using Headless.Generator.Primitives;

            namespace Test;

            public class CustomType : IEquatable<CustomType>, IComparable, IComparable<CustomType>
            {
                public bool Equals(CustomType? other) => true;
                public int CompareTo(object? obj) => 0;
                public int CompareTo(CustomType? other) => 0;
            }

            public readonly partial struct InvalidPrimitive : IPrimitive<CustomType>
            {
                public static PrimitiveValidationResult Validate(CustomType value) => PrimitiveValidationResult.Ok;
            }
            """;

        return _VerifyDiagnostic(source, "HF1001", static generated => generated.Files.Should().BeEmpty());
    }

    [Fact]
    public Task should_report_diagnostic_for_non_partial_class()
    {
        const string source = """
            using System;
            using Headless.Generator.Primitives;

            namespace Test;

            public struct NonPartialPrimitive : IPrimitive<int>
            {
                public static PrimitiveValidationResult Validate(int value) => PrimitiveValidationResult.Ok;
            }
            """;

        return _VerifyDiagnostic(source, "HF1002");
    }

    [Fact]
    public Task should_report_unsupported_underlying_type_when_wrapping_a_nullable_value_type()
    {
        const string source = """
            using System;
            using Headless.Generator.Primitives;

            namespace Test;

            public readonly partial struct NullableIntPrimitive : IPrimitive<int?>
            {
                public static PrimitiveValidationResult Validate(int? value)
                {
                    return value is null or < 0 ? "Invalid Value" : PrimitiveValidationResult.Ok;
                }
            }
            """;

        return _VerifyDiagnostic(source, "HF1001", static generated => generated.Files.Should().BeEmpty());
    }

    [Fact]
    public Task should_generate_messagepack_formatter_when_struct_primitive()
    {
        return _Verify(
            _PrimitiveSource("OrderId", "Guid"),
            static generated =>
            {
                generated.Files.Should().HaveCount(2);
                generated
                    .Files.Should()
                    .Contain(static file =>
                        file.Contains(
                            "[global::MessagePack.MessagePackFormatter(typeof(global::Headless.Primitives.Converters.OrderIdMessagePackFormatter))]",
                            StringComparison.Ordinal
                        )
                    );
            },
            _MessagePackOnlyOptions
        );
    }

    [Fact]
    public Task should_generate_messagepack_formatter_with_nil_handling_when_class_primitive()
    {
        return _Verify(
            _PrimitiveSource("Email", "string", isClass: true),
            static generated => generated.Files.Should().HaveCount(2),
            _MessagePackOnlyOptions
        );
    }

    [Fact]
    public void should_not_generate_messagepack_formatter_when_switch_is_off()
    {
        // when
        var generated = TestHelpers.GetGeneratedOutput<PrimitiveGenerator>(
            _PrimitiveSource("OrderId", "Guid"),
            _generateAllOptions
        );

        // then
        generated.Diagnostics.Where(static x => x.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        generated.Files.Should().NotBeEmpty();
        generated.Files.Should().NotContain(static file => file.Contains("MessagePack", StringComparison.Ordinal));
    }

    private static string _PrimitiveSource(string typeName, string underlyingType, bool isClass = false)
    {
        var declaration = isClass ? "sealed partial class" : "readonly partial struct";

        return $$"""
            using System;
            using Headless.Generator.Primitives;

            namespace Headless.Primitives;

            public {{declaration}} {{typeName}} : IPrimitive<{{underlyingType}}>
            {
                public static PrimitiveValidationResult Validate({{underlyingType}} value) => PrimitiveValidationResult.Ok;
            }
            """;
    }

    private Task _VerifyAllConverters(string source, int expectedFileCount = _GenerateAllFileCounts)
    {
        return _Verify(source, generated => generated.Files.Should().HaveCount(expectedFileCount), _generateAllOptions);
    }

    private static Task _Verify(
        string source,
        Action<GeneratedOutput>? additionalChecks = null,
        PrimitiveGlobalOptions? options = null
    )
    {
        var generatedOutput = TestHelpers.GetGeneratedOutput<PrimitiveGenerator>(source, options);

        generatedOutput.Diagnostics.Where(static x => x.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        additionalChecks?.Invoke(generatedOutput);

        return Verifier.Verify(generatedOutput.Driver).UseDirectory("Snapshots");
    }

    private static Task _VerifyDiagnostic(
        string source,
        string expectedDiagnosticId,
        Action<GeneratedOutput>? additionalChecks = null,
        PrimitiveGlobalOptions? options = null
    )
    {
        var generatedOutput = TestHelpers.GetGeneratedOutput<PrimitiveGenerator>(source, options);

        generatedOutput
            .Diagnostics.Should()
            .Contain(d => string.Equals(d.Id, expectedDiagnosticId, StringComparison.Ordinal));
        additionalChecks?.Invoke(generatedOutput);

        return Verifier.Verify(generatedOutput.Driver).UseDirectory("Snapshots");
    }
}
