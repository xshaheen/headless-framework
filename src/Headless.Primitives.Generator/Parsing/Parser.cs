// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Generators;
using Headless.Primitives.Generator.Diagnostics;
using Headless.Primitives.Generator.Extensions;
using Headless.Primitives.Generator.Helpers;
using Headless.Primitives.Generator.Models;
using Headless.Primitives.Generator.Shared;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Headless.Primitives.Generator;

internal static class Parser
{
    // Names emitted into source: a keyword segment such as `@event` keeps its escape, and no global:: prefix is
    // added so the name also serves as a hint name.
    private static readonly SymbolDisplayFormat _SourceNameFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.WithGlobalNamespaceStyle(SymbolDisplayGlobalNamespaceStyle.Omitted);

    /// <summary>Determines if a given syntax node is a valid target for code generation.</summary>
    /// <param name="syntaxNode">The syntax node to be evaluated.</param>
    /// <param name="ct">CancellationToken</param>
    /// <returns><see langword="true"/> if the syntax node is a valid target for code generation; otherwise, <see langword="false"/>.</returns>
    /// <remarks>
    /// This method checks if the provided syntax node represents a class, struct, or record declaration that has a
    /// non-null base list. Such declarations are considered valid targets for code generation as they can be extended
    /// with additional members.
    /// </remarks>
    /// <seealso cref="PrimitiveGenerator"/>
    internal static bool IsSyntaxTargetForGeneration(SyntaxNode syntaxNode, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        return syntaxNode
            is ClassDeclarationSyntax { BaseList: not null }
                or StructDeclarationSyntax { BaseList: not null }
                or RecordDeclarationSyntax { BaseList: not null };
    }

    /// <summary>Determines if a given syntax node represents a semantic target for code generation.</summary>
    /// <param name="ctx">The generator syntax context.</param>
    /// <param name="ct">CancellationToken</param>
    /// <returns>
    /// The parsed primitive with its diagnostics if the syntax node is a semantic target; otherwise,
    /// <see langword="null"/>.
    /// </returns>
    /// <remarks>
    /// This method analyzes a <see cref="TypeDeclarationSyntax"/> node to determine if it represents a semantic target
    /// for code generation. A semantic target is typically a class, struct, or record declaration that is not abstract
    /// and implements one or more interfaces marked as domain value types.
    /// All data needed for emission is extracted here to enable proper incremental caching.
    /// </remarks>
    /// <seealso cref="PrimitiveGenerator"/>
    internal static PrimitiveParseResult? GetSemanticTargetForGeneration(
        GeneratorSyntaxContext ctx,
        CancellationToken ct
    )
    {
        ct.ThrowIfCancellationRequested();

        var typeSyntax = (TypeDeclarationSyntax)ctx.Node;

        var symbol = ctx.SemanticModel.GetDeclaredSymbol(typeSyntax, ct);

        if (symbol?.IsAbstract != false)
        {
            return null;
        }

        var primitiveInterface = symbol.AllInterfaces.FirstOrDefault(x => x.IsImplementIPrimitive());

        if (primitiveInterface is null)
        {
            return null;
        }

        var location = typeSyntax.Identifier.GetLocation();
        var typeKey = symbol.ToDisplayString(_SourceNameFormat);
        var diagnostics = new List<DiagnosticInfo>(2);

        // The generator emits each primitive as a top-level partial type named by its simple name, so a nested or
        // generic declaration would get an unrelated sibling type instead of its members. Report it and emit nothing.
        if (symbol.ContainingType is not null)
        {
            diagnostics.Add(
                DiagnosticInfo.Create(DiagnosticDescriptors.PrimitiveMustNotBeNested, location, symbol.Name)
            );

            return new PrimitiveParseResult(typeKey, Info: null, diagnostics.ToEquatableArray());
        }

        if (symbol.IsGenericType)
        {
            diagnostics.Add(
                DiagnosticInfo.Create(DiagnosticDescriptors.PrimitiveMustNotBeGeneric, location, symbol.Name)
            );

            return new PrimitiveParseResult(typeKey, Info: null, diagnostics.ToEquatableArray());
        }

        // Extract all data needed for emission
        var info = _ExtractPrimitiveTypeInfo(
            symbol,
            primitiveInterface,
            location,
            diagnostics,
            out var idPrefixLocation,
            ct
        );

        if (info is not null)
        {
            _AddDeclarationDiagnostics(info.Value, location, diagnostics);
        }
        else if (diagnostics.Count == 0)
        {
            return null;
        }

        var idPrefix = info?.IdPrefix is { } prefix
            ? new IdPrefixDeclaration(info.Value.FullyQualifiedName, prefix, LocationInfo.From(idPrefixLocation))
            : null;

        return new PrimitiveParseResult(typeKey, info, diagnostics.ToEquatableArray(), idPrefix);
    }

    /// <summary>
    /// Finds IDs whose prefix equals or starts with another ID's prefix. The shorter prefix would accept the other ID's
    /// values, which is the mix-up a prefix exists to refuse.
    /// </summary>
    internal static EquatableArray<DiagnosticInfo> FindOverlappingIdPrefixes(
        ImmutableArray<PrimitiveParseResult> results
    )
    {
        // A partial primitive whose parts each carry a base list is discovered once per part.
        var declarations = results
            .Where(x => x.IdPrefix is not null)
            .Select(x => x.IdPrefix!)
            .GroupBy(x => x.TypeName, StringComparer.Ordinal)
            .Select(x => x.First())
            .OrderBy(x => x.Prefix, StringComparer.Ordinal)
            .ThenBy(x => x.TypeName, StringComparer.Ordinal)
            .ToArray();

        var diagnostics = new List<DiagnosticInfo>();

        for (var i = 1; i < declarations.Length; i++)
        {
            var current = declarations[i];

            // The order is ordinal, so every prefix the current one starts with comes before it.
            var overlapped = declarations
                .Take(i)
                .FirstOrDefault(x => current.Prefix.StartsWith(x.Prefix, StringComparison.Ordinal));

            if (overlapped is not null)
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.IdPrefixOverlaps,
                        current.Location,
                        new[]
                        {
                            current.TypeName,
                            current.Prefix,
                            overlapped.TypeName,
                            overlapped.Prefix,
                        }.ToEquatableArray()
                    )
                );
            }
        }

        return diagnostics.ToEquatableArray();
    }

    /// <summary>
    /// Finds the declaration problems the generator reports, anchored at the type's identifier so they point at the
    /// offending declaration and honor <c>#pragma</c> suppression.
    /// </summary>
    private static void _AddDeclarationDiagnostics(
        PrimitiveTypeInfo info,
        Location location,
        List<DiagnosticInfo> diagnostics
    )
    {
        if (info is { UnderlyingTypeIsValueType: true, IsValueType: false })
        {
            diagnostics.Add(
                DiagnosticInfo.Create(
                    DiagnosticDescriptors.TypeShouldBeValueType,
                    location,
                    info.ClassName,
                    info.UnderlyingTypeFriendlyName
                )
            );
        }
        else if (info is { UnderlyingTypeIsValueType: false, IsValueType: true })
        {
            diagnostics.Add(
                DiagnosticInfo.Create(
                    DiagnosticDescriptors.TypeShouldBeReferenceType,
                    location,
                    info.ClassName,
                    info.UnderlyingTypeFriendlyName
                )
            );
        }

        if (!info.Modifiers.Contains("partial"))
        {
            diagnostics.Add(
                DiagnosticInfo.Create(DiagnosticDescriptors.PrimitiveMustBePartial, location, info.ClassName)
            );
        }
    }

    /// <summary>Extracts all data from the symbol into an equatable PrimitiveTypeInfo struct.</summary>
    private static PrimitiveTypeInfo? _ExtractPrimitiveTypeInfo(
        INamedTypeSymbol typeSymbol,
        INamedTypeSymbol primitiveInterface,
        Location location,
        List<DiagnosticInfo> diagnostics,
        out Location? idPrefixLocation,
        CancellationToken ct
    )
    {
        ct.ThrowIfCancellationRequested();

        idPrefixLocation = null;

        var wrappedType = primitiveInterface.TypeArguments[0];

        if (wrappedType is not INamedTypeSymbol primitiveType)
        {
            diagnostics.Add(_UnsupportedUnderlyingType(typeSymbol, wrappedType, location));
            return null;
        }

        var parentSymbols = new List<INamedTypeSymbol>(4);
        var (underlyingType, underlyingTypeSymbol) = primitiveType.GetUnderlyingPrimitiveType(parentSymbols);

        if (underlyingType == PrimitiveUnderlyingType.Other)
        {
            diagnostics.Add(_UnsupportedUnderlyingType(typeSymbol, underlyingTypeSymbol, location));
            return null;
        }

        // Extract modifiers
        var modifiers = typeSymbol.GetModifiers() ?? "public partial";

        // Check for overridden GetHashCode
        var hasOverriddenHashCode = typeSymbol
            .GetMembersOfType<IMethodSymbol>()
            .Any(x => string.Equals(x.OverriddenMethod?.Name, "GetHashCode", StringComparison.Ordinal));

        // Check for explicit ToString method
        var baseType = parentSymbols.Count == 0 ? underlyingTypeSymbol : parentSymbols[0];
        var hasExplicitToStringMethod = typeSymbol
            .GetMembersOfType<IMethodSymbol>()
            .Any(x =>
                string.Equals(x.Name, "ToString", StringComparison.Ordinal)
                && x is { IsStatic: true, Parameters.Length: 1 }
                && x.Parameters[0].Type.Equals(baseType, SymbolEqualityComparer.Default)
            );

        // Extract parent primitives info
        var parentPrimitives = parentSymbols
            .Select(p => new ParentPrimitiveInfo(p.Name.EscapeIdentifier(), _NamespaceOf(p), p.IsValueType))
            .ToEquatableArray();

        // Extract all needed attributes in single pass using cheap Name property
        AttributeData? supportedOpsAttr = null;
        AttributeData? serializationAttr = null;
        AttributeData? stringLengthAttr = null;
        AttributeData? idPrefixAttr = null;

        foreach (var attr in typeSymbol.GetAttributes())
        {
            if (!attr.AttributeClass.IsInPrimitivesGeneratorNamespace())
            {
                continue;
            }

            switch (attr.AttributeClass?.Name)
            {
                case AbstractionConstants.SupportedOperationsAttribute:
                    supportedOpsAttr = attr;
                    break;
                case AbstractionConstants.SerializationFormatAttribute:
                    serializationAttr = attr;
                    break;
                case AbstractionConstants.PrimitiveLengthAttribute:
                    stringLengthAttr = attr;
                    break;
                case AbstractionConstants.IdPrefixAttribute:
                    idPrefixAttr = attr;
                    break;
            }
        }

        // SupportedOperationsAttribute
        SupportedOperationsAttributeData? supportedOps = null;
        var isNumeric = underlyingType.IsNumeric();

        if (isNumeric)
        {
            supportedOps = _GetCombinedSupportedOperations(typeSymbol, underlyingType, parentSymbols, supportedOpsAttr);
        }
        else if (supportedOpsAttr is not null)
        {
            // Operators are generated only for numeric primitives, so the attribute would otherwise be ignored.
            diagnostics.Add(
                DiagnosticInfo.Create(
                    DiagnosticDescriptors.SupportedOperationsRequiresNumeric,
                    _AttributeLocation(supportedOpsAttr, location),
                    typeSymbol.Name,
                    underlyingTypeSymbol.GetFriendlyName()
                )
            );
        }

        // SerializationFormatAttribute
        string? serializationFormat = null;

        if (serializationAttr is not null && !underlyingType.IsDateOrTime())
        {
            // The format is emitted into ParseExact/TryParseExact calls, which only the date and time types provide,
            // so it is dropped here rather than generating code that does not compile.
            diagnostics.Add(
                DiagnosticInfo.Create(
                    DiagnosticDescriptors.SerializationFormatRequiresDateOrTime,
                    _AttributeLocation(serializationAttr, location),
                    typeSymbol.Name,
                    underlyingTypeSymbol.GetFriendlyName()
                )
            );
        }
        else if (serializationAttr is not null && serializationAttr.ConstructorArguments.Length != 0)
        {
            serializationFormat = serializationAttr.ConstructorArguments[0].Value?.ToString();
        }

        // PrimitiveLengthAttribute
        StringLengthInfo? stringLengthInfo = null;

        if (
            underlyingType == PrimitiveUnderlyingType.String
            && stringLengthAttr?.ConstructorArguments.Length >= 3
            && stringLengthAttr.ConstructorArguments[0].Value is int minValue
            && stringLengthAttr.ConstructorArguments[1].Value is int maxValue
            && stringLengthAttr.ConstructorArguments[2].Value is bool validate
        )
        {
            stringLengthInfo = new StringLengthInfo(minValue, maxValue, validate);
        }

        // IdPrefixAttribute
        string? idPrefix = null;

        if (idPrefixAttr is not null)
        {
            idPrefixLocation = _AttributeLocation(idPrefixAttr, location);
            var declared = idPrefixAttr.ConstructorArguments.FirstOrDefault().Value as string;

            if (underlyingType != PrimitiveUnderlyingType.String || parentSymbols.Count != 0)
            {
                diagnostics.Add(
                    DiagnosticInfo.Create(
                        DiagnosticDescriptors.IdPrefixRequiresString,
                        idPrefixLocation,
                        typeSymbol.Name,
                        wrappedType.ToDisplayString()
                    )
                );
            }
            else if (string.IsNullOrEmpty(declared) || declared!.Any(char.IsWhiteSpace))
            {
                diagnostics.Add(
                    DiagnosticInfo.Create(DiagnosticDescriptors.IdPrefixIsInvalid, idPrefixLocation, typeSymbol.Name)
                );
            }
            else
            {
                idPrefix = declared;
            }
        }

        // An explicit implementation counts as declared, so the generated call to Validate fails to compile, as it does
        // for a primitive without a prefix, instead of the generator adding a Validate that never runs the declared one.
        var declaresValidate = typeSymbol
            .GetMembers()
            .OfType<IMethodSymbol>()
            .Any(x =>
                x is { IsStatic: true, Parameters.Length: 1 }
                && (
                    string.Equals(x.Name, "Validate", StringComparison.Ordinal)
                    || x.ExplicitInterfaceImplementations.Any(m =>
                        string.Equals(m.Name, "Validate", StringComparison.Ordinal)
                    )
                )
                && x.Parameters[0].Type.Equals(wrappedType, SymbolEqualityComparer.Default)
            );

        // Check interface implementations in single pass; inspect the resolved underlying type (not the directly
        // wrapped primitive, whose generated interfaces are not yet present in the same compilation).
        var (
            implementsIParsable,
            implementsIAdditionOperators,
            implementsISubtractionOperators,
            implementsIDivisionOperators,
            implementsIMultiplyOperators,
            implementsIModulusOperators,
            implementsIComparisonOperators,
            implementsISpanFormattable,
            implementsIUtf8SpanFormattable,
            underlyingImplementsIUtf8SpanFormattable
        ) = _ExtractInterfaceFlags(typeSymbol, underlyingTypeSymbol);

        // Get XML documentation for Swagger
        string? xmlDocumentation = null;
        try
        {
            xmlDocumentation = typeSymbol.GetDocumentationCommentXml(cancellationToken: ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
#pragma warning disable ERP022 // Documentation is optional; failing to read it for an external type must not fail the generator.
        catch
        {
            // Documentation extraction can fail for external types - acceptable
        }
#pragma warning restore ERP022

        var typeNamespace = _NamespaceOf(typeSymbol);
        var escapedName = typeSymbol.Name.EscapeIdentifier();

        return new PrimitiveTypeInfo(
            // The display format escapes only reserved keywords, and a member that returns a type written as "partial"
            // reads as a partial member.
            FullyQualifiedName: typeNamespace.Length == 0 ? escapedName : $"{typeNamespace}.{escapedName}",
            Namespace: typeNamespace,
            ClassName: typeSymbol.Name,
            IsValueType: typeSymbol.IsValueType,
            IsRecord: typeSymbol.IsRecord,
            IsSealed: typeSymbol.IsSealed,
            IsPublic: typeSymbol.IsPublic(),
            Modifiers: modifiers,
            UnderlyingType: underlyingType,
            UnderlyingTypeFriendlyName: underlyingTypeSymbol.GetFriendlyName(),
            UnderlyingTypeIsValueType: underlyingTypeSymbol.IsValueType,
            UnderlyingTypeNamespace: _NamespaceOf(underlyingTypeSymbol),
            HasOverriddenHashCode: hasOverriddenHashCode,
            HasExplicitToStringMethod: hasExplicitToStringMethod,
            ParentPrimitives: parentPrimitives,
            SupportedOperations: supportedOps,
            SerializationFormat: serializationFormat,
            StringLengthValidation: stringLengthInfo,
            IdPrefix: idPrefix,
            DeclaresValidate: declaresValidate,
            ImplementsIParsable: implementsIParsable,
            ImplementsIAdditionOperators: implementsIAdditionOperators,
            ImplementsISubtractionOperators: implementsISubtractionOperators,
            ImplementsIDivisionOperators: implementsIDivisionOperators,
            ImplementsIMultiplyOperators: implementsIMultiplyOperators,
            ImplementsIModulusOperators: implementsIModulusOperators,
            ImplementsIComparisonOperators: implementsIComparisonOperators,
            ImplementsISpanFormattable: implementsISpanFormattable,
            ImplementsIUtf8SpanFormattable: implementsIUtf8SpanFormattable,
            UnderlyingImplementsIUtf8SpanFormattable: underlyingImplementsIUtf8SpanFormattable,
            XmlDocumentation: xmlDocumentation
        );
    }

    /// <summary>
    /// The containing namespace's name, or empty for the global namespace, whose display string
    /// (<c>&lt;global namespace&gt;</c>) is not valid in source.
    /// </summary>
    private static string _NamespaceOf(ISymbol symbol)
    {
        return symbol.ContainingNamespace is { IsGlobalNamespace: false } ns
            ? ns.ToDisplayString(_SourceNameFormat)
            : string.Empty;
    }

    private static DiagnosticInfo _UnsupportedUnderlyingType(
        INamedTypeSymbol typeSymbol,
        ITypeSymbol wrappedType,
        Location location
    ) =>
        DiagnosticInfo.Create(
            DiagnosticDescriptors.UnsupportedUnderlyingType,
            location,
            typeSymbol.Name,
            wrappedType.ToDisplayString()
        );

    private static Location _AttributeLocation(AttributeData attribute, Location fallback)
    {
        var syntaxReference = attribute.ApplicationSyntaxReference;
        return syntaxReference?.SyntaxTree.GetLocation(syntaxReference.Span) ?? fallback;
    }

    /// <summary>
    /// Retrieves the combined SupportedOperationsAttributeData for a type, considering inheritance.
    /// </summary>
    private static SupportedOperationsAttributeData _GetCombinedSupportedOperations(
        INamedTypeSymbol typeSymbol,
        PrimitiveUnderlyingType underlyingType,
        List<INamedTypeSymbol> parentSymbols,
        AttributeData? preExtractedAttr
    )
    {
        var cache = new Dictionary<INamedTypeSymbol, SupportedOperationsAttributeData>(SymbolEqualityComparer.Default);

        return createCombinedAttribute(typeSymbol, underlyingType, parentSymbols, 0, preExtractedAttr, cache);

        static SupportedOperationsAttributeData createCombinedAttribute(
            INamedTypeSymbol @class,
            PrimitiveUnderlyingType underlyingType,
            List<INamedTypeSymbol> parentSymbols,
            int parentIndex,
            AttributeData? attrData,
            Dictionary<INamedTypeSymbol, SupportedOperationsAttributeData> cache
        )
        {
            if (cache.TryGetValue(@class, out var cachedAttribute))
            {
                return cachedAttribute;
            }

            var attribute = attrData is null ? null : _GetAttributeFromData(attrData);

            if (parentIndex >= parentSymbols.Count)
            {
                attribute ??= _GetDefaultAttributeData(underlyingType);
                cache[@class] = attribute;

                return attribute;
            }

            var parentSymbol = parentSymbols[parentIndex];

            // Extract SupportedOperationsAttribute from parent using cheap Name property
            AttributeData? parentAttrData = null;

            foreach (var a in parentSymbol.GetAttributes())
            {
                if (
                    a.AttributeClass.IsInPrimitivesGeneratorNamespace()
                    && string.Equals(
                        a.AttributeClass?.Name,
                        AbstractionConstants.SupportedOperationsAttribute,
                        StringComparison.Ordinal
                    )
                )
                {
                    parentAttrData = a;
                    break;
                }
            }

            var combined = combineAttribute(
                attribute,
                createCombinedAttribute(
                    parentSymbol,
                    underlyingType,
                    parentSymbols,
                    parentIndex + 1,
                    parentAttrData,
                    cache
                )
            );

            cache[@class] = combined;

            return combined;
        }

        static SupportedOperationsAttributeData combineAttribute(
            SupportedOperationsAttributeData? attribute,
            SupportedOperationsAttributeData parentAttribute
        )
        {
            if (attribute is null)
            {
                return parentAttribute;
            }

            return new SupportedOperationsAttributeData
            {
                Addition = attribute.Addition && parentAttribute.Addition,
                Subtraction = attribute.Subtraction && parentAttribute.Subtraction,
                Multiplication = attribute.Multiplication && parentAttribute.Multiplication,
                Division = attribute.Division && parentAttribute.Division,
                Modulus = attribute.Modulus && parentAttribute.Modulus,
            };
        }
    }

    /// <summary>
    /// Gets the default SupportedOperationsAttributeData based on the given NumericType.
    /// </summary>
    private static SupportedOperationsAttributeData _GetDefaultAttributeData(PrimitiveUnderlyingType underlyingType)
    {
        var @default = underlyingType switch
        {
            PrimitiveUnderlyingType.Byte => false,
            PrimitiveUnderlyingType.SByte => false,
            PrimitiveUnderlyingType.Int16 => false,
            PrimitiveUnderlyingType.UInt16 => false,
            PrimitiveUnderlyingType.Int32 => true,
            PrimitiveUnderlyingType.UInt32 => true,
            PrimitiveUnderlyingType.Int64 => true,
            PrimitiveUnderlyingType.UInt64 => true,
            PrimitiveUnderlyingType.Decimal => true,
            PrimitiveUnderlyingType.Double => true,
            PrimitiveUnderlyingType.Single => true,
            _ => true,
        };

        return new SupportedOperationsAttributeData
        {
            Addition = @default,
            Subtraction = @default,
            Multiplication = @default,
            Division = @default,
            Modulus = @default,
        };
    }

    /// <summary>
    /// Creates a SupportedOperationsAttributeData from the provided AttributeData.
    /// </summary>
    private static SupportedOperationsAttributeData _GetAttributeFromData(AttributeData attributeData)
    {
        return new SupportedOperationsAttributeData
        {
            Addition = createAttributeValue(attributeData, nameof(SupportedOperationsAttributeData.Addition)),
            Subtraction = createAttributeValue(attributeData, nameof(SupportedOperationsAttributeData.Subtraction)),
            Multiplication = createAttributeValue(
                attributeData,
                nameof(SupportedOperationsAttributeData.Multiplication)
            ),
            Division = createAttributeValue(attributeData, nameof(SupportedOperationsAttributeData.Division)),
            Modulus = createAttributeValue(attributeData, nameof(SupportedOperationsAttributeData.Modulus)),
        };

        static bool createAttributeValue(AttributeData? parentAttributeData, string property)
        {
            return parentAttributeData!
                .NamedArguments.FirstOrDefault(x => string.Equals(x.Key, property, StringComparison.Ordinal))
                .Value.Value
                is true;
        }
    }

    /// <summary>Gets the global options for the PrimitiveGenerator generator.</summary>
    /// <param name="provider">The AnalyzerConfigOptionsProvider to access analyzer options.</param>
    /// <param name="ct">CancellationToken</param>
    /// <returns>The PrimitiveGlobalOptions for the generator.</returns>
    internal static PrimitiveGlobalOptions ParseGlobalOptions(
        AnalyzerConfigOptionsProvider provider,
        CancellationToken ct
    )
    {
        ct.ThrowIfCancellationRequested();

        return new PrimitiveGlobalOptions
        {
            GenerateJsonConverters = parseBool(provider, "PrimitiveJsonConverters", defaultValue: true),
            GenerateTypeConverters = parseBool(provider, "PrimitiveTypeConverters"),
            GenerateXmlConverters = parseBool(provider, "PrimitiveXmlConverters"),
            GenerateEntityFrameworkValueConverters = parseBool(provider, "PrimitiveEntityFrameworkValueConverters"),
            GenerateDapperConverters = parseBool(provider, "PrimitiveDapperConverters"),
            GenerateMessagePackFormatters = parseBool(provider, "PrimitiveMessagePackFormatters"),
        };

        // A property the project leaves unset arrives as an empty string, or not at all.
        static bool parseBool(AnalyzerConfigOptionsProvider p, string key, bool defaultValue = false)
        {
            return
                p.GlobalOptions.TryGetValue($"build_property.{key}", out var value)
                && bool.TryParse(value, out var result)
                ? result
                : defaultValue;
        }
    }

    /// <summary>Extracts interface flags in single pass over AllInterfaces.</summary>
    private static (
        bool IParsable,
        bool IAdditionOperators,
        bool ISubtractionOperators,
        bool IDivisionOperators,
        bool IMultiplyOperators,
        bool IModulusOperators,
        bool IComparisonOperators,
        bool ISpanFormattable,
        bool IUtf8SpanFormattable,
        bool UnderlyingIUtf8SpanFormattable
    ) _ExtractInterfaceFlags(INamedTypeSymbol type, INamedTypeSymbol underlyingType)
    {
        var flags = (false, false, false, false, false, false, false, false, false, false);

        foreach (var iface in type.AllInterfaces)
        {
            var name = iface.Name;
            var ns = iface.ContainingNamespace;

            if (_IsSystemNamespace(ns))
            {
                if (
                    string.Equals(name, "IParsable", StringComparison.Ordinal)
                    && iface.TypeArguments.Length == 1
                    && iface.TypeArguments[0].Equals(type, SymbolEqualityComparer.Default)
                )
                {
                    flags.Item1 = true;
                }
                else if (string.Equals(name, "ISpanFormattable", StringComparison.Ordinal))
                {
                    flags.Item8 = true;
                }
                else if (string.Equals(name, "IUtf8SpanFormattable", StringComparison.Ordinal))
                {
                    flags.Item9 = true;
                }
            }
            else if (_IsSystemNumericsNamespace(ns) && iface.TypeArguments.Length == 3)
            {
                var sameSelfOperands =
                    iface.TypeArguments[0].Equals(type, SymbolEqualityComparer.Default)
                    && iface.TypeArguments[1].Equals(type, SymbolEqualityComparer.Default);

                if (!sameSelfOperands)
                {
                    continue;
                }

                if (
                    string.Equals(name, "IComparisonOperators", StringComparison.Ordinal)
                    && iface.TypeArguments[2].SpecialType == SpecialType.System_Boolean
                )
                {
                    flags.Item7 = true;
                    continue;
                }

                if (!iface.TypeArguments[2].Equals(type, SymbolEqualityComparer.Default))
                {
                    continue;
                }

                switch (name)
                {
                    case "IAdditionOperators":
                        flags.Item2 = true;
                        break;
                    case "ISubtractionOperators":
                        flags.Item3 = true;
                        break;
                    case "IDivisionOperators":
                        flags.Item4 = true;
                        break;
                    case "IMultiplyOperators":
                        flags.Item5 = true;
                        break;
                    case "IModulusOperators":
                        flags.Item6 = true;
                        break;
                }
            }
        }

        // Check underlyingType for IUtf8SpanFormattable
        foreach (var iface in underlyingType.AllInterfaces)
        {
            if (
                string.Equals(iface.Name, "IUtf8SpanFormattable", StringComparison.Ordinal)
                && _IsSystemNamespace(iface.ContainingNamespace)
            )
            {
                flags.Item10 = true;
                break;
            }
        }

        return flags;
    }

    private static bool _IsSystemNamespace(INamespaceSymbol ns)
    {
        return ns is { Name: "System", ContainingNamespace.IsGlobalNamespace: true };
    }

    private static bool _IsSystemNumericsNamespace(INamespaceSymbol ns)
    {
        return ns
            is {
                Name: "Numerics",
                ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true },
            };
    }
}
