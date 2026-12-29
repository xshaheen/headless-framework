// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generators;
using Headless.Primitives.Generator.Extensions;
using Headless.Primitives.Generator.Shared;
using Microsoft.CodeAnalysis.CSharp;

namespace Headless.Primitives.Generator.Models;

/// <summary>Represents data used by the code generator for generating Primitive types.</summary>
internal sealed class GeneratorData
{
    /// <summary>The field name for the underlying value.</summary>
    public required string FieldName { get; init; }

    /// <summary>Whether to generate GetHashCode method.</summary>
    public required bool GenerateHashCode { get; init; }

    /// <summary>The friendly name of the underlying primitive type (e.g., "int", "string").</summary>
    public required string PrimitiveTypeFriendlyName { get; init; }

    /// <summary>The underlying primitive type enum.</summary>
    public required PrimitiveUnderlyingType UnderlyingType { get; init; }

    /// <summary>Whether the underlying primitive type is a value type.</summary>
    public required bool PrimitiveTypeIsValueType { get; init; }

    /// <summary>The namespace of the underlying primitive type.</summary>
    public required string PrimitiveTypeNamespace { get; init; }

    /// <summary>
    /// Parent primitive info for nested primitives, the directly wrapped primitive first. A nested primitive stores the
    /// innermost value (<see cref="PrimitiveTypeFriendlyName"/>) but implements <c>IPrimitive&lt;T&gt;</c> over its
    /// direct parent.
    /// </summary>
    public required EquatableArray<ParentPrimitiveInfo> ParentPrimitives { get; init; }

    /// <summary>
    /// The <c>T</c> of the type's <c>IPrimitive&lt;T&gt;</c>: the directly wrapped primitive for a nested primitive,
    /// else the underlying type. <c>Validate</c>, <c>TryCreate</c>, and <c>GetUnderlyingPrimitiveValue</c> use it.
    /// </summary>
    public string WrappedTypeName =>
        ParentPrimitives.Count == 0 ? PrimitiveTypeFriendlyName : $"global::{ParentPrimitives[0].FullyQualifiedName}";

    /// <summary>Whether <see cref="WrappedTypeName"/> is a value type.</summary>
    public bool WrappedTypeIsValueType =>
        ParentPrimitives.Count == 0 ? PrimitiveTypeIsValueType : ParentPrimitives[0].IsValueType;

    /// <summary>
    /// An expression that turns <paramref name="expression"/>, of type <see cref="WrappedTypeName"/>, into the stored
    /// value. A nested primitive goes through its parent's explicit conversion.
    /// </summary>
    public string UnwrapParent(string expression) =>
        ParentPrimitives.Count == 0 ? expression : $"({PrimitiveTypeFriendlyName}){expression}";

    /// <summary>
    /// An expression that turns <paramref name="expression"/>, of the stored type, into <see cref="WrappedTypeName"/>. A
    /// nested primitive goes through its parent's constructor, which validates the value as the parent. The parent's
    /// conversion would not do for a class: it turns null into null without validating it.
    /// </summary>
    public string WrapInParent(string expression) =>
        ParentPrimitives.Count == 0 ? expression : $"new {WrappedTypeName}({expression})";

    /// <summary>The namespace containing the type; empty for the global namespace.</summary>
    public required string Namespace { get; init; }

    /// <summary>The type's full name without the <c>global::</c> alias, such as <c>Billing.OrderId</c>.</summary>
    public required string FullyQualifiedName { get; init; }

    /// <summary>The namespace the converters for this type are generated in.</summary>
    public string ConvertersNamespace => Namespace.Length == 0 ? "Converters" : Namespace + ".Converters";

    /// <summary>
    /// The hint name of a generated file, from the full name of the type it declares, so primitives that share a simple
    /// name in different namespaces do not collide. Keyword escapes are dropped because a hint name may not contain
    /// <c>@</c>.
    /// </summary>
    public static string HintName(string generatedTypeFullName) =>
        generatedTypeFullName.Replace("@", string.Empty) + ".g.cs";

    /// <summary>The type's name as source must write it: a C# keyword is escaped with <c>@</c>.</summary>
    public required string ClassName { get; init; }

    /// <summary>
    /// The type's name without a keyword escape, for text and for the names of generated types that start with it, such as
    /// <c>eventJsonConverter</c>.
    /// </summary>
    public required string UnescapedClassName { get; init; }

    /// <summary>Whether the type is a value type (struct).</summary>
    public required bool IsValueType { get; init; }

    /// <summary>Whether the type is a record or record struct.</summary>
    public required bool IsRecord { get; init; }

    /// <summary>Whether the type is sealed (always true for structs).</summary>
    public required bool IsSealed { get; init; }

    /// <summary>Whether the type has public accessibility.</summary>
    public required bool IsPublic { get; init; }

    /// <summary>The accessibility modifier for generated converters matching the primitive's accessibility.</summary>
    public string ConverterAccessibility => IsPublic ? "public" : "internal";

    /// <summary>The modifiers of the type (e.g., "public partial").</summary>
    public required string Modifiers { get; init; }

    /// <summary>Whether to generate subtraction operators.</summary>
    public required bool GenerateSubtractionOperators { get; init; }

    /// <summary>Whether to generate addition operators.</summary>
    public required bool GenerateAdditionOperators { get; init; }

    /// <summary>Whether to generate division operators.</summary>
    public required bool GenerateDivisionOperators { get; init; }

    /// <summary>Whether to generate multiplication operators.</summary>
    public required bool GenerateMultiplyOperators { get; init; }

    /// <summary>Whether to generate modulus operator.</summary>
    public required bool GenerateModulusOperator { get; init; }

    /// <summary>Whether to generate comparison methods.</summary>
    public required bool GenerateComparison { get; init; }

    /// <summary>Whether to generate IParsable methods.</summary>
    public required bool GenerateParsable { get; init; }

    /// <summary>The serialization format (if applicable).</summary>
    public required string? SerializationFormat { get; init; }

    /// <summary>The serialization format as a C# string literal; only valid when there is one.</summary>
    public string SerializationFormatLiteral => SymbolDisplay.FormatLiteral(SerializationFormat!, quote: true);

    /// <summary>
    /// The styles argument of <c>ParseExact</c> and <c>TryParseExact</c>. <c>DateTime</c> keeps the kind the text states,
    /// as its JSON converter does; without the flag a UTC value reads back as a local time.
    /// </summary>
    public string ParseStyles =>
        UnderlyingType switch
        {
            PrimitiveUnderlyingType.DateTime => $"{TypeNames.DateTimeStyles}.RoundtripKind",
            PrimitiveUnderlyingType.TimeSpan => $"{TypeNames.TimeSpanStyles}.None",
            _ => $"{TypeNames.DateTimeStyles}.None",
        };

    /// <summary>
    /// An expression that parses <paramref name="text"/> with the serialization format into the stored type. A nested
    /// primitive does the same, because the wrapped primitive has no <c>ParseExact</c>.
    /// </summary>
    public string ParseExact(string text, string provider) =>
        $"{PrimitiveTypeFriendlyName}.ParseExact({text}, {SerializationFormatLiteral}, {provider}, {ParseStyles})";

    /// <summary>Whether to generate ISpanFormattable methods.</summary>
    public required bool GenerateSpanFormattable { get; init; }

    /// <summary>Whether to generate IConvertible methods.</summary>
    public required bool GenerateConvertibles { get; init; }

    /// <summary>Whether to generate IUtf8SpanFormattable methods.</summary>
    public required bool GenerateUtf8SpanFormattable { get; init; }

    /// <summary>Whether to generate IXmlSerializable methods.</summary>
    public required bool GenerateXmlSerializableMethods { get; init; }

    /// <summary>Whether there's an explicit ToString method.</summary>
    public required bool HasExplicitToStringMethod { get; init; }

    /// <summary>String length validation info.</summary>
    public (int minLength, int maxLength)? StringLengthAttributeValidation { get; set; }

    /// <summary>The prefix every value of this ID starts with, from <c>[IdPrefix]</c>.</summary>
    public required string? IdPrefix { get; init; }

    /// <summary>Whether the declaration has its own <c>Validate</c>; a prefixed ID may leave it to the generator.</summary>
    public required bool DeclaresValidate { get; init; }

    /// <summary>
    /// The method the constructor and <c>TryCreate</c> validate through: the type's own <c>Validate</c>, or the generated
    /// method that checks the prefix before calling it.
    /// </summary>
    public string ValidationMethodName => IdPrefix is not null && DeclaresValidate ? "_ValidateWithPrefix" : "Validate";

    /// <summary>XML documentation comment for Swagger.</summary>
    public required string? XmlDocumentation { get; init; }

    public bool HasMathOperators()
    {
        return GenerateAdditionOperators
            || GenerateSubtractionOperators
            || GenerateMultiplyOperators
            || GenerateDivisionOperators
            || GenerateModulusOperator;
    }

    public bool IsPrimitiveUnderlyingTypString()
    {
        return ParentPrimitives.Count == 0 && UnderlyingType is PrimitiveUnderlyingType.String;
    }

    public bool IsPrimitiveUnderlyingTypeChar()
    {
        return ParentPrimitives.Count == 0 && UnderlyingType is PrimitiveUnderlyingType.Char;
    }

    public bool IsPrimitiveUnderlyingTypeBool()
    {
        return ParentPrimitives.Count == 0 && UnderlyingType is PrimitiveUnderlyingType.Boolean;
    }

    /// <summary>Creates GeneratorData from PrimitiveTypeInfo and global options.</summary>
    public static GeneratorData FromTypeInfo(PrimitiveTypeInfo info, PrimitiveGlobalOptions globalOptions)
    {
        var isNumeric = info.UnderlyingType.IsNumeric();
        var isDateOrTime = info.UnderlyingType.IsDateOrTime();

        // Determine generation flags based on info and supported operations
        var supportedOps = info.SupportedOperations;

        var generateAddition = isNumeric && supportedOps?.Addition == true && !info.ImplementsIAdditionOperators;

        var generateSubtraction =
            isNumeric && supportedOps?.Subtraction == true && !info.ImplementsISubtractionOperators;

        var generateDivision = isNumeric && supportedOps?.Division == true && !info.ImplementsIDivisionOperators;

        var generateMultiply = isNumeric && supportedOps?.Multiplication == true && !info.ImplementsIMultiplyOperators;

        var generateModulus = isNumeric && supportedOps?.Modulus == true && !info.ImplementsIModulusOperators;

        var generateParsable = !info.ImplementsIParsable;

        var generateComparison =
            (isNumeric || info.UnderlyingType == PrimitiveUnderlyingType.Char || isDateOrTime)
            && !info.ImplementsIComparisonOperators;

        // Interpolated strings prefer ISpanFormattable and IUtf8SpanFormattable over ToString(), so a primitive that
        // declares its own text (such as a mask) must not emit them. Date/time types keep ISpanFormattable because
        // SerializationFormat converters call ToString(format, provider).
        var generateSpanFormattable =
            (
                (isNumeric && !info.HasExplicitToStringMethod)
                || info.UnderlyingType == PrimitiveUnderlyingType.Guid
                || isDateOrTime
            ) && !info.ImplementsISpanFormattable;

        var generateUtf8SpanFormattable =
            info.UnderlyingImplementsIUtf8SpanFormattable
            && !info.HasExplicitToStringMethod
            && !info.ImplementsIUtf8SpanFormattable;

        // Guid, DateTimeOffset, and TimeSpan do not implement IConvertible, so there is nothing to forward to.
        var generateConvertibles =
            info.UnderlyingType
            is not (
                PrimitiveUnderlyingType.Guid
                or PrimitiveUnderlyingType.DateTimeOffset
                or PrimitiveUnderlyingType.TimeSpan
            );

        // Extract string length validation if present
        (int, int)? stringLengthValidation = null;
        if (info.StringLengthValidation is { } strLen && strLen.ShouldValidate)
        {
            var hasMinValue = strLen.MinLength >= 0;
            var hasMaxValue = strLen.MaxLength != int.MaxValue;

            if (hasMinValue || hasMaxValue)
            {
                stringLengthValidation = (strLen.MinLength, strLen.MaxLength);
            }
        }

        return new GeneratorData
        {
            FieldName = "_valueOrThrow",
            GenerateHashCode = !info.HasOverriddenHashCode,
            PrimitiveTypeFriendlyName = info.UnderlyingTypeFriendlyName,
            UnderlyingType = info.UnderlyingType,
            PrimitiveTypeIsValueType = info.UnderlyingTypeIsValueType,
            PrimitiveTypeNamespace = info.UnderlyingTypeNamespace,
            ParentPrimitives = info.ParentPrimitives,
            Namespace = info.Namespace,
            FullyQualifiedName = info.FullyQualifiedName,
            ClassName = info.ClassName.EscapeIdentifier(),
            UnescapedClassName = info.ClassName,
            IsValueType = info.IsValueType,
            IsRecord = info.IsRecord,
            IsSealed = info.IsSealed,
            IsPublic = info.IsPublic,
            Modifiers = info.Modifiers,
            GenerateSubtractionOperators = generateSubtraction,
            GenerateAdditionOperators = generateAddition,
            GenerateDivisionOperators = generateDivision,
            GenerateMultiplyOperators = generateMultiply,
            GenerateModulusOperator = generateModulus,
            GenerateComparison = generateComparison,
            GenerateParsable = generateParsable,
            SerializationFormat = info.SerializationFormat,
            GenerateSpanFormattable = generateSpanFormattable,
            GenerateConvertibles = generateConvertibles,
            GenerateUtf8SpanFormattable = generateUtf8SpanFormattable,
            GenerateXmlSerializableMethods = globalOptions.GenerateXmlConverters,
            HasExplicitToStringMethod = info.HasExplicitToStringMethod,
            StringLengthAttributeValidation = stringLengthValidation,
            IdPrefix = info.IdPrefix,
            DeclaresValidate = info.DeclaresValidate,
            XmlDocumentation = info.XmlDocumentation,
        };
    }
}
