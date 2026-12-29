// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Generator.Primitives.Extensions;
using Headless.Generator.Primitives.Models;
using Headless.Generator.Primitives.Shared;
using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;

namespace Headless.Generator.Primitives.Helpers;

internal static class PrimitiveSourceFilesGeneratorEmitter
{
    /// <summary>Processes the generator data and generates code for a specified class.</summary>
    /// <param name="context">The SourceProductionContext for reporting diagnostics.</param>
    /// <param name="data">The GeneratorData for the class.</param>
    /// <param name="ctorCode">The constructor code for the class.</param>
    /// <param name="options">The PrimitiveGlobalOptions for the generator.</param>
    internal static void AddPrimateImplementation(
        this SourceProductionContext context,
        GeneratorData data,
        string ctorCode,
        PrimitiveGlobalOptions options
    )
    {
        var modifiers = data.Modifiers;
        var builder = new SourceCodeBuilder();

        List<string> usings =
        [
            "System",
            "System.Numerics",
            "System.Diagnostics",
            "System.Runtime.CompilerServices",
            AbstractionConstants.Namespace,
            "System.Diagnostics.CodeAnalysis",
        ];

        if (options.GenerateJsonConverters)
        {
            usings.Add("System.Text.Json.Serialization");
        }

        if (options.GenerateTypeConverters)
        {
            usings.Add("System.ComponentModel");
        }

        if (options.GenerateXmlConverters)
        {
            usings.Add("System.Xml");
            usings.Add("System.Xml.Schema");
            usings.Add("System.Xml.Serialization");
        }

        var needsMathOperators = data.HasMathOperators();

        // byte and short arithmetic yields int, so the math operators need a range-checked int constructor, nested or not.
        var isByteOrShort = data.UnderlyingType.IsByteOrShort();

        builder.AppendSourceHeader("Primitives Generator");
        builder.AppendUsings(usings);
        builder.AppendNamespace(data.Namespace);
        builder.Append("[UnderlyingPrimitiveType(typeof(").Append(data.PrimitiveTypeFriendlyName).AppendLine("))]");
        builder.AppendDebuggerDisplay("{_value}");

        if (!data.GenerateComparison)
        {
            builder.AppendComparableWithoutOperatorsSuppression();
        }

        if (options.GenerateJsonConverters)
        {
            builder.AppendJsonConverterAttribute(
                $"global::{data.ConvertersNamespace}.{data.UnescapedClassName}JsonConverter"
            );
        }

        if (options.GenerateTypeConverters)
        {
            builder.AppendTypeConverterAttribute(
                $"global::{data.ConvertersNamespace}.{TypeConverterSourceFilesGeneratorEmitter.CreateClassName(data.UnescapedClassName)}"
            );
        }

        // The attribute is what lets the standard and contractless resolvers find the formatter with no resolver
        // composition by the consumer: their chain includes AttributeFormatterResolver.
        if (options.GenerateMessagePackFormatters)
        {
            builder.AppendMessagePackFormatterAttribute(
                $"global::{data.ConvertersNamespace}.{MessagePackFormatterSourceFilesGeneratorEmitter.CreateClassName(data.UnescapedClassName)}"
            );
        }

        if (!data.IsValueType)
        {
            builder.AppendClass(
                isRecord: false,
                modifiers,
                data.ClassName,
                createInheritedInterfaces(data, data.ClassName)
            );
        }
        else
        {
            builder.AppendStruct(modifiers, data.ClassName, createInheritedInterfaces(data, data.ClassName));
        }

        builder
            .AppendInheritDoc()
            .Append("public global::System.Type GetUnderlyingPrimitiveType() => typeof(")
            .Append(data.PrimitiveTypeFriendlyName)
            .AppendLine(");")
            .NewLine();

        // A nested primitive stores the innermost value but implements IPrimitive<TParent>, so it converts the stored
        // value up to the parent through the parent's constructor, which validates it as the parent.
        builder
            .AppendInheritDoc()
            .AppendLine(
                $"public {data.WrappedTypeName} GetUnderlyingPrimitiveValue() => {data.WrapInParent(data.FieldName)};"
            )
            .NewLine();

        builder.AppendLines(ctorCode);

        if (needsMathOperators && isByteOrShort)
        {
            // Add int constructor
            builder.AppendComment("Private constructor with 'int' value");

            builder
                .AppendLine($"private {data.ClassName}(int value)")
                .OpenBracket()
                .AppendLine(
                    $"if (value is < {data.PrimitiveTypeFriendlyName}.MinValue or > {data.PrimitiveTypeFriendlyName}.MaxValue)"
                )
                .OpenBracket()
                .AppendLine(
                    $"throw new InvalidPrimitiveValueException(\"The value has exceeded a {data.PrimitiveTypeFriendlyName} limit\", this);"
                )
                .CloseBracket()
                .NewLine()
                .AppendLine($"var typed = ({data.PrimitiveTypeFriendlyName})value;")
                .AppendLine($"ValidateOrThrow({data.WrapInParent("typed")});")
                .AppendLine("_value = typed;")
                .AppendLine("_isInitialized = true;")
                .CloseBracket()
                .NewLine();
        }

        if (data.IdPrefix is not null)
        {
            builder.GenerateIdPrefixMembers(data, data.IdPrefix);
        }

        builder.GenerateMandatoryMethods(data);

        if (string.Equals(data.PrimitiveTypeFriendlyName, "string", StringComparison.Ordinal))
        {
            builder.NewLine();
            builder.GenerateStringMethods(data.FieldName);
        }

        builder.NewLine();
        builder.AppendRegion("IEquatable Implementation");
        builder.GenerateEquatableOperators(data.ClassName, data.IsValueType, data.IsRecord, data.IsSealed);
        builder.NewLine();
        builder.AppendEndRegion();

        builder.NewLine();
        builder.AppendRegion("IComparable Implementation");
        builder.GenerateComparableCode(data);
        builder.NewLine();
        builder.AppendEndRegion();

        if (data.GenerateParsable)
        {
            builder.NewLine();
            builder.AppendRegion("IParsable Implementation");
            builder.GenerateParsable(data);
            builder.NewLine();
            builder.AppendEndRegion();
        }

        if (data.GenerateSpanFormattable)
        {
            builder.NewLine();
            builder.AppendRegion("IFormattable Implementation");
            builder.GenerateSpanFormattable(data);
            builder.NewLine();
            builder.AppendEndRegion();
        }

        if (data.GenerateUtf8SpanFormattable)
        {
            builder.NewLine();
            builder.AppendRegion("IUtf8SpanFormattable Implementation");
            builder.GenerateUtf8Formattable(data);
            builder.NewLine();
            builder.AppendEndRegion();
        }

        if (data.GenerateConvertibles)
        {
            builder.NewLine();
            builder.AppendRegion("IConvertible Implementation");
            builder.GenerateConvertibles(data);
            builder.NewLine();
            builder.AppendEndRegion();
        }

        if (data.GenerateXmlSerializableMethods)
        {
            builder.NewLine();
            builder.AppendRegion("IXmlSerializable Implementation");
            builder.GenerateIXmlSerializableMethods(data);
            builder.NewLine();
            builder.AppendEndRegion();
        }

        builder.NewLine();
        builder.AppendRegion("Conversion Operators");
        builder.GenerateConversionOperators(data);
        builder.AppendEndRegion();

        if (needsMathOperators)
        {
            builder.NewLine();
            builder.AppendRegion("Math Operators");

            if (data.GenerateAdditionOperators)
            {
                builder.GenerateAdditionCode(data.ClassName, data.FieldName);
                builder.NewLine();
            }

            if (data.GenerateSubtractionOperators)
            {
                builder.GenerateSubtractionCode(data.ClassName, data.FieldName);
                builder.NewLine();
            }

            if (data.GenerateMultiplyOperators)
            {
                builder.GenerateMultiplyCode(data.ClassName, data.FieldName);
                builder.NewLine();
            }

            if (data.GenerateDivisionOperators)
            {
                builder.GenerateDivisionCode(data.ClassName, data.FieldName);
                builder.NewLine();
            }

            if (data.GenerateModulusOperator)
            {
                builder.GenerateModulusCode(data.ClassName, data.FieldName);
                builder.NewLine();
            }

            builder.AppendEndRegion();
        }

        if (data.GenerateComparison)
        {
            builder.NewLine();
            builder.AppendRegion("Comparison Operators");
            builder.GenerateComparisonCode(data.ClassName, data.FieldName);
            builder.NewLine();
            builder.AppendEndRegion();
        }

        // HasExplicitToStringMethod is now pre-computed in PrimitiveTypeInfo
        var hasExplicitToStringMethod = data.HasExplicitToStringMethod;

        builder.NewLine();
        builder.AppendInheritDoc();
        builder.AppendMethodAggressiveInliningAttribute();

        builder.AppendLine(
            hasExplicitToStringMethod
                ? $"public override string ToString() => ToString({data.WrapInParent(data.FieldName)});"
                : $"public override string ToString() => {data.FieldName}.ToString();"
        );

        if (data.GenerateHashCode)
        {
            builder.NewLine();
            builder.AppendInheritDoc();
            builder.AppendMethodAggressiveInliningAttribute();

            // Hash the raw field guarded by the initialization flag so default(T).GetHashCode() returns 0
            // instead of throwing (consistent with Equals/CompareTo, which tolerate uninitialized values).
            builder.AppendLine(
                data.UnderlyingType == PrimitiveUnderlyingType.String
                    ? $"public override int GetHashCode() => _isInitialized ? _value.GetHashCode({StaticValues.OrdinalStringComparison}) : 0;"
                    : "public override int GetHashCode() => _isInitialized ? _value.GetHashCode() : 0;"
            );
        }

        builder.CloseBracket();

        context.AddSource(GeneratorData.HintName(data.FullyQualifiedName), builder.ToString());

        return;

        static string createInheritedInterfaces(GeneratorData data, string className)
        {
            var sb = new StringBuilder(512);

            sb.Append(TypeNames.IEquatable).Append('<').Append(className).Append('>');
            appendInterface(sb, TypeNames.IComparable);
            appendInterface(sb, TypeNames.IComparable).Append('<').Append(className).Append('>');

            if (data.GenerateAdditionOperators)
            {
                appendInterface(sb, TypeNames.IAdditionOperators)
                    .Append('<')
                    .Append(className)
                    .Append(", ")
                    .Append(className)
                    .Append(", ")
                    .Append(className)
                    .Append('>');
            }

            if (data.GenerateSubtractionOperators)
            {
                appendInterface(sb, TypeNames.ISubtractionOperators)
                    .Append('<')
                    .Append(className)
                    .Append(", ")
                    .Append(className)
                    .Append(", ")
                    .Append(className)
                    .Append('>');
            }

            if (data.GenerateMultiplyOperators)
            {
                appendInterface(sb, TypeNames.IMultiplyOperators)
                    .Append('<')
                    .Append(className)
                    .Append(", ")
                    .Append(className)
                    .Append(", ")
                    .Append(className)
                    .Append('>');
            }

            if (data.GenerateDivisionOperators)
            {
                appendInterface(sb, TypeNames.IDivisionOperators)
                    .Append('<')
                    .Append(className)
                    .Append(", ")
                    .Append(className)
                    .Append(", ")
                    .Append(className)
                    .Append('>');
            }

            if (data.GenerateModulusOperator)
            {
                appendInterface(sb, TypeNames.IModulusOperators)
                    .Append('<')
                    .Append(className)
                    .Append(", ")
                    .Append(className)
                    .Append(", ")
                    .Append(className)
                    .Append('>');
            }

            if (data.GenerateComparison)
            {
                appendInterface(sb, TypeNames.IComparisonOperators)
                    .Append('<')
                    .Append(className)
                    .Append(", ")
                    .Append(className)
                    .Append(", ")
                    .Append("bool>");
            }

            if (data.GenerateSpanFormattable)
            {
                appendInterface(sb, TypeNames.ISpanFormattable);
            }

            if (data.GenerateParsable)
            {
                appendInterface(sb, TypeNames.ISpanParsable).Append('<').Append(className).Append('>');
            }

            if (data.GenerateConvertibles)
            {
                appendInterface(sb, TypeNames.IConvertible);
            }

            if (data.GenerateXmlSerializableMethods)
            {
                appendInterface(sb, TypeNames.IXmlSerializable);
            }

            if (data.GenerateUtf8SpanFormattable)
            {
                sb.AppendLine().Append("#if NET8_0_OR_GREATER");
                appendInterface(sb, TypeNames.IUtf8SpanFormattable);
                sb.AppendLine().Append("#endif");
            }

            return sb.ToString();

            static StringBuilder appendInterface(StringBuilder sb, string interfaceName) =>
                sb.AppendLine().Append(SourceCodeBuilder.GetIndentation(2)).Append(", ").Append(interfaceName);
        }
    }

    /// <summary>Generates code for a JsonConverter for the specified type.</summary>
    /// <param name="context">The source production context.</param>
    /// <param name="data">The generator data containing type information.</param>
    internal static void AddJsonConverter(this SourceProductionContext context, GeneratorData data)
    {
        var builder = new SourceCodeBuilder();

        builder.AppendSourceHeader("Primitives Generator");

        builder.AppendUsings([
            "System",
            "System.Text.Json",
            "System.Text.Json.Serialization",
            "System.Globalization",
            "System.Text.Json.Serialization.Metadata",
            AbstractionConstants.Namespace,
        ]);

        // JsonInternalConverters names the float converter after the C# keyword, not the CLR type.
        var converterName =
            data.UnderlyingType == PrimitiveUnderlyingType.Single ? "Float" : data.UnderlyingType.ToString();
        var primitiveTypeIsValueType = data.PrimitiveTypeIsValueType;
        var primitiveName = $"global::{data.FullyQualifiedName}";

        builder.AppendNamespace(data.ConvertersNamespace);
        builder.AppendSummary($"JsonConverter for <see cref = \"{primitiveName}\"/>");

        builder.AppendClass(
            isRecord: false,
            $"{data.ConverterAccessibility} sealed",
            data.UnescapedClassName + "JsonConverter",
            $"JsonConverter<{primitiveName}>"
        );

        builder
            .AppendInheritDoc()
            .Append("public override ")
            .Append(primitiveName)
            .AppendLine(
                " Read(ref Utf8JsonReader reader, global::System.Type typeToConvert, JsonSerializerOptions options)"
            )
            .OpenBracket();

        if (data.SerializationFormat is null)
        {
            builder
                .AppendLine("try")
                .OpenBracket()
                .AppendLine(
                    $"return ({primitiveName})JsonInternalConverters.{converterName}Converter.Read(ref reader, typeToConvert, options){(primitiveTypeIsValueType ? "" : "!")};"
                )
                .CloseBracket();
        }
        else
        {
            appendFormattedRead("String");
        }

        appendCatchInvalidValue();

        builder
            .AppendInheritDoc()
            .AppendLine(
                $"public override void Write(Utf8JsonWriter writer, {primitiveName} value, JsonSerializerOptions options)"
            )
            .OpenBracket()
            .AppendLine(
                data.SerializationFormat is null
                    ? $"JsonInternalConverters.{converterName}Converter.Write(writer, ({data.PrimitiveTypeFriendlyName})value, options);"
                    : $"writer.WriteStringValue(value.ToString({data.SerializationFormatLiteral}, {StaticValues.InvariantCulture}));"
            )
            .CloseBracket()
            .NewLine();

        builder
            .AppendInheritDoc()
            .Append("public override ")
            .Append(primitiveName)
            .AppendLine(
                " ReadAsPropertyName(ref Utf8JsonReader reader, global::System.Type typeToConvert, JsonSerializerOptions options)"
            )
            .OpenBracket();

        if (data.SerializationFormat is null)
        {
            builder
                .AppendLine("try")
                .OpenBracket()
                .AppendLine(
                    $"return ({primitiveName})JsonInternalConverters.{converterName}Converter.ReadAsPropertyName(ref reader, typeToConvert, options){(primitiveTypeIsValueType ? "" : "!")};"
                )
                .CloseBracket();
        }
        else
        {
            appendFormattedRead("PropertyName");
        }

        appendCatchInvalidValue();

        builder
            .AppendInheritDoc()
            .Append("public override void WriteAsPropertyName(Utf8JsonWriter writer, ")
            .Append(primitiveName)
            .AppendLine(" value, JsonSerializerOptions options)")
            .OpenBracket()
            .AppendLine(
                data.SerializationFormat is null
                    ? $"JsonInternalConverters.{converterName}Converter.WriteAsPropertyName(writer, ({data.PrimitiveTypeFriendlyName})value, options);"
                    : $"writer.WritePropertyName(value.ToString({data.SerializationFormatLiteral}, {StaticValues.InvariantCulture}));"
            )
            .CloseBracket();

        builder.CloseBracket();

        context.AddSource(
            GeneratorData.HintName($"{data.ConvertersNamespace}.{data.UnescapedClassName}JsonConverter"),
            builder.ToString()
        );

        return;

        void appendFormattedRead(string tokenType)
        {
            builder
                .AppendLine($"if (reader.TokenType != JsonTokenType.{tokenType})")
                .AppendIndentation()
                .AppendLine(
                    $"throw new JsonException(\"Expected a string value to deserialize {data.UnescapedClassName}\");"
                )
                .NewLine()
                .AppendLine(
                    $"var str = reader.GetString() ?? throw new JsonException(\"Expected a non-null string value to deserialize {data.UnescapedClassName}\");"
                )
                .AppendLine("try")
                .OpenBracket()
                .AppendLine($"return {primitiveName}.Parse(str, {StaticValues.InvariantCulture});")
                .CloseBracket()
                // TimeSpan throws OverflowException for a part out of range. The serializer wraps only its own exceptions. A JsonException without a message gets the same
                // text, with the JSON path, as a badly formatted value of a primitive that has no format.
                .AppendLine(
                    "catch (global::System.Exception ex) when (ex is global::System.FormatException or global::System.OverflowException)"
                )
                .OpenBracket()
                .AppendLine("throw new JsonException(message: null, ex);")
                .CloseBracket();
        }

        void appendCatchInvalidValue()
        {
            builder
                .AppendLine("catch (InvalidPrimitiveValueException ex)")
                .OpenBracket()
                .AppendLine("throw new JsonException(ex.Message);")
                .CloseBracket()
                .CloseBracket()
                .NewLine();
        }
    }
}
