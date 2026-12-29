// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;
using Headless.SourceGenerators;

namespace Headless.Generator.Primitives.Models;

/// <summary>
/// Equatable data extracted from INamedTypeSymbol for incremental generation caching.
/// This struct captures all data needed for code emission so that the generator pipeline
/// can properly compare values and skip regeneration when nothing has changed.
/// </summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct PrimitiveTypeInfo(
    string FullyQualifiedName,
    string Namespace,
    string ClassName,
    bool IsValueType,
    bool IsRecord,
    bool IsSealed,
    bool IsPublic,
    string Modifiers,
    PrimitiveUnderlyingType UnderlyingType,
    string UnderlyingTypeFriendlyName,
    bool UnderlyingTypeIsValueType,
    string UnderlyingTypeNamespace,
    bool HasOverriddenHashCode,
    bool HasExplicitToStringMethod,
    EquatableArray<ParentPrimitiveInfo> ParentPrimitives,
    SupportedOperationsAttributeData? SupportedOperations,
    string? SerializationFormat,
    StringLengthInfo? StringLengthValidation,
    string? IdPrefix,
    bool DeclaresValidate,
    bool ImplementsIParsable,
    bool ImplementsIAdditionOperators,
    bool ImplementsISubtractionOperators,
    bool ImplementsIDivisionOperators,
    bool ImplementsIMultiplyOperators,
    bool ImplementsIModulusOperators,
    bool ImplementsIComparisonOperators,
    bool ImplementsISpanFormattable,
    bool ImplementsIUtf8SpanFormattable,
    bool UnderlyingImplementsIUtf8SpanFormattable,
    string? XmlDocumentation
);

/// <summary>
/// What parsing one primitive declaration produced: the data to emit, when the declaration can be generated,
/// and the diagnostics
/// found while reading it. Diagnostics travel beside the model so reporting them never forces source to be re-emitted.
/// </summary>
internal sealed record PrimitiveParseResult(
    string TypeKey,
    PrimitiveTypeInfo? Info,
    EquatableArray<DiagnosticInfo> Diagnostics,
    IdPrefixDeclaration? IdPrefix = null
);

/// <summary>
/// A declared ID prefix and where it is declared, kept beside the model because comparing the prefixes of an assembly
/// needs locations that must not force source to be re-emitted.
/// </summary>
internal sealed record IdPrefixDeclaration(string TypeName, string Prefix, LocationInfo? Location);

/// <summary>
/// Info about a parent primitive type in the inheritance chain. The name and namespace are escaped, so both can be
/// written into source.
/// </summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct ParentPrimitiveInfo(string Name, string Namespace, bool IsValueType)
{
    /// <summary>The parent's full name without the <c>global::</c> alias.</summary>
    public string FullyQualifiedName => Namespace.Length == 0 ? Name : $"{Namespace}.{Name}";
}

/// <summary>String length validation info.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct StringLengthInfo(int MinLength, int MaxLength, bool ShouldValidate);
