// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;

namespace Headless.ConfigurationSchema.Generator;

internal sealed class SchemaEmitter(DefaultValueExtractor defaultValues)
{
    private const string _Draft07SchemaUri = "http://json-schema.org/draft-07/schema#";

    private const string _TimeSpanPattern =
        @"^-?(\d{1,8}|(\d{1,8}\.)?([01]?\d|2[0-3]):[0-5]?\d(:[0-5]?\d(\.\d{1,7})?)?)$";

    private readonly HashSet<ITypeSymbol> _visitingTypes = [with(SymbolEqualityComparer.Default)];
    private readonly JsonObject _definitions = [];

    public JsonObject Emit(IReadOnlyList<ConfigurationSchemaDeclaration> declarations)
    {
        var rootProperties = new JsonObject();

        foreach (var declaration in declarations)
        {
            var segments = declaration.SectionPath.Split(':', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
            {
                throw new InvalidOperationException(
                    $"Configuration schema section path '{declaration.SectionPath}' must contain at least one segment."
                );
            }

            var currentProperties = rootProperties;
            for (var i = 0; i < segments.Length - 1; i++)
            {
                var segment = segments[i];
                if (currentProperties[segment] is not JsonObject containerNode)
                {
                    containerNode = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
                    currentProperties[segment] = containerNode;
                }

                if (containerNode["properties"] is not JsonObject nextProperties)
                {
                    nextProperties = [];
                    containerNode["properties"] = nextProperties;
                }

                currentProperties = nextProperties;
            }

            var leafSegment = segments[^1];
            var sectionNode = _BuildRootSectionNode(declaration);
            currentProperties[leafSegment] = sectionNode;
        }

        var root = new JsonObject { ["$schema"] = _Draft07SchemaUri };

        if (_definitions.Count > 0)
        {
            root["definitions"] = _definitions;
        }

        root["type"] = "object";
        root["properties"] = rootProperties;

        return root;
    }

    private JsonObject _BuildRootSectionNode(ConfigurationSchemaDeclaration declaration)
    {
        var optionsType = declaration.OptionsType;
        var strictObjectNode = _BuildObjectNode(optionsType, declaration.ExclusionPaths, currentRelativePath: "");

        if (!declaration.AllowNamedSections)
        {
            strictObjectNode["additionalProperties"] = false;
            return strictObjectNode;
        }

        strictObjectNode["additionalProperties"] = false;
        var definitionKey = _RegisterDefinition(optionsType, declaration.SectionPath, strictObjectNode);

        var sectionNode = new JsonObject { ["type"] = "object" };

        if (strictObjectNode["description"] is JsonNode description)
        {
            sectionNode["description"] = description.DeepClone();
        }

        if (strictObjectNode["properties"] is JsonNode properties)
        {
            sectionNode["properties"] = properties.DeepClone();
        }

        sectionNode["additionalProperties"] = new JsonObject
        {
            ["$ref"] = $"#/definitions/{_EscapeJsonPointerSegment(definitionKey)}",
        };

        return sectionNode;
    }

    private JsonObject _BuildObjectNode(
        INamedTypeSymbol typeSymbol,
        IReadOnlySet<string> exclusionPaths,
        string currentRelativePath
    )
    {
        var node = new JsonObject { ["type"] = "object" };

        var typeDescription = XmlDocFormatter.GetSummary(typeSymbol);
        if (typeDescription is not null)
        {
            node["description"] = typeDescription;
        }

        if (!_visitingTypes.Add(typeSymbol))
        {
            return node;
        }

        try
        {
            var properties = _CollectBindableProperties(typeSymbol);
            var constructorBoundPropertyNames = _GetConstructorBoundPropertyNames(typeSymbol);
            var defaults = _GetDefaultsForHierarchy(typeSymbol);
            var propertiesNode = new JsonObject();

            foreach (var property in properties)
            {
                var relativePath =
                    currentRelativePath.Length == 0 ? property.Name : $"{currentRelativePath}:{property.Name}";

                if (exclusionPaths.Contains(relativePath))
                {
                    continue;
                }

                if (_ShouldSkipProperty(property))
                {
                    continue;
                }

                var propertySchema = _BuildPropertyNode(
                    property,
                    exclusionPaths,
                    relativePath,
                    defaults,
                    constructorBoundPropertyNames
                );
                if (propertySchema is not null)
                {
                    propertiesNode[property.Name] = propertySchema;
                }
            }

            if (propertiesNode.Count > 0)
            {
                node["properties"] = propertiesNode;
                node["additionalProperties"] = false;
            }

            return node;
        }
        finally
        {
            _visitingTypes.Remove(typeSymbol);
        }
    }

    private JsonObject? _BuildPropertyNode(
        IPropertySymbol property,
        IReadOnlySet<string> exclusionPaths,
        string relativePath,
        IReadOnlyDictionary<string, object?> defaults,
        HashSet<string> constructorBoundPropertyNames
    )
    {
        var isReadable = property.GetMethod is { DeclaredAccessibility: Accessibility.Public };
        if (!isReadable)
        {
            return null;
        }

        var isSettable = property.SetMethod is { DeclaredAccessibility: Accessibility.Public };
        var isConstructorBound = constructorBoundPropertyNames.Contains(property.Name);
        var isNullable = _IsNullable(property.Type);
        var unwrappedType = _UnwrapNullable(property.Type);

        // Computed or getter-only scalar/enum properties cannot be bound by ConfigurationBinder
        // unless a public parameterized constructor binds them by name.
        if (!isSettable && !isConstructorBound && !_CanBindWithoutSetter(unwrappedType))
        {
            return null;
        }

        var propertyNode = _BuildTypeNode(unwrappedType, isNullable, exclusionPaths, relativePath);
        if (propertyNode is null)
        {
            return null;
        }

        var description = XmlDocFormatter.GetSummary(property);
        if (description is not null)
        {
            propertyNode["description"] = description;
        }

        // A required option has no default, because the application must set it. The defaults are read from an instance
        // that never set it, so they hold the type's zero value, which startup can refuse.
        if (
            !property.IsRequired
            && defaults.TryGetValue(property.Name, out var defaultValue)
            && defaultValue is not null
        )
        {
            var defaultJson = _ToDefaultJsonNode(unwrappedType, defaultValue);
            if (defaultJson is not null)
            {
                propertyNode["default"] = defaultJson;
            }
        }

        return propertyNode;
    }

    private JsonObject? _BuildTypeNode(
        ITypeSymbol typeSymbol,
        bool isNullable,
        IReadOnlySet<string> exclusionPaths,
        string relativePath
    )
    {
        if (typeSymbol.TypeKind == TypeKind.Enum)
        {
            return _BuildEnumNode((INamedTypeSymbol)typeSymbol, isNullable);
        }

        if (_TryGetScalarSchema(typeSymbol, isNullable, out var scalarNode))
        {
            return scalarNode;
        }

        if (_TryGetDictionaryTypes(typeSymbol, out var dictionaryKeyType, out var dictionaryValueType))
        {
            if (!_IsBindableDictionaryKeyType(dictionaryKeyType))
            {
                return null;
            }

            var valueIsNullable = _IsNullable(dictionaryValueType);
            var unwrappedValueType = _UnwrapNullable(dictionaryValueType);
            var valueSchema = _BuildTypeNode(unwrappedValueType, valueIsNullable, exclusionPaths, relativePath);
            if (valueSchema is null)
            {
                return null;
            }

            return new JsonObject
            {
                ["type"] = _TypeKeyword("object", isNullable),
                ["additionalProperties"] = valueSchema,
            };
        }

        if (_TryGetCollectionElementType(typeSymbol, out var elementType))
        {
            var elementIsNullable = _IsNullable(elementType);
            var unwrappedElementType = _UnwrapNullable(elementType);
            var itemSchema = _BuildTypeNode(unwrappedElementType, elementIsNullable, exclusionPaths, relativePath);
            if (itemSchema is null)
            {
                return null;
            }

            return new JsonObject { ["type"] = _TypeKeyword("array", isNullable), ["items"] = itemSchema };
        }

        if (typeSymbol is INamedTypeSymbol namedType && _IsBindableComplexObject(namedType))
        {
            var objectNode = _BuildObjectNode(namedType, exclusionPaths, relativePath);
            if (isNullable)
            {
                objectNode["type"] = _TypeKeyword("object", isNullable: true);
            }

            return objectNode;
        }

        return null;
    }

    private static JsonObject _BuildEnumNode(INamedTypeSymbol enumSymbol, bool isNullable)
    {
        var members = _GetVisibleEnumMembers(enumSymbol);
        var isFlags = _IsFlagsEnum(enumSymbol);

        if (isFlags && members.Count > 0)
        {
            var memberPattern = string.Join('|', members.Select(System.Text.RegularExpressions.Regex.Escape));
            var flagsPattern = $"^({memberPattern})(,\\s*({memberPattern}))*$";
            var enumArray = new JsonArray();
            foreach (var member in members)
            {
                enumArray.Add(member);
            }

            var anyOf = new JsonArray
            {
                new JsonObject { ["type"] = "string", ["enum"] = enumArray },
                new JsonObject { ["type"] = "string", ["pattern"] = flagsPattern },
            };

            if (isNullable)
            {
                anyOf.Add(new JsonObject { ["type"] = "null" });
            }

            return new JsonObject { ["type"] = _TypeKeyword("string", isNullable), ["anyOf"] = anyOf };
        }

        var node = new JsonObject { ["type"] = _TypeKeyword("string", isNullable) };
        if (members.Count > 0)
        {
            var values = new JsonArray();
            foreach (var member in members)
            {
                values.Add(member);
            }

            if (isNullable)
            {
                values.Add((JsonNode?)null);
            }

            node["enum"] = values;
        }

        return node;
    }

    private static bool _TryGetScalarSchema(ITypeSymbol typeSymbol, bool isNullable, out JsonObject node)
    {
        switch (typeSymbol.SpecialType)
        {
            case SpecialType.System_Boolean:
                node = new JsonObject { ["type"] = _TypeKeyword("boolean", isNullable) };
                return true;

            case SpecialType.System_Byte:
            case SpecialType.System_SByte:
            case SpecialType.System_Int16:
            case SpecialType.System_UInt16:
            case SpecialType.System_Int32:
            case SpecialType.System_UInt32:
            case SpecialType.System_Int64:
            case SpecialType.System_UInt64:
                node = new JsonObject { ["type"] = _TypeKeyword("integer", isNullable) };
                return true;

            case SpecialType.System_Single:
            case SpecialType.System_Double:
            case SpecialType.System_Decimal:
                node = new JsonObject { ["type"] = _TypeKeyword("number", isNullable) };
                return true;

            case SpecialType.System_String:
            case SpecialType.System_Char:
            case SpecialType.System_DateTime:
                node = new JsonObject { ["type"] = _TypeKeyword("string", isNullable) };
                return true;
        }

        if (typeSymbol is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Byte })
        {
            node = new JsonObject { ["type"] = _TypeKeyword("string", isNullable) };
            return true;
        }

        var fullName = _GetFullMetadataName(typeSymbol);
        switch (fullName)
        {
            case "System.TimeSpan":
                node = new JsonObject { ["type"] = _TypeKeyword("string", isNullable), ["pattern"] = _TimeSpanPattern };
                return true;

            case "System.Int128":
            case "System.UInt128":
                node = new JsonObject { ["type"] = _TypeKeyword("integer", isNullable) };
                return true;

            case "System.Half":
                node = new JsonObject { ["type"] = _TypeKeyword("number", isNullable) };
                return true;

            case "System.Uri":
            case "System.Guid":
            case "System.Version":
            case "System.DateTimeOffset":
            case "System.DateOnly":
            case "System.TimeOnly":
            case "System.Globalization.CultureInfo":
                node = new JsonObject { ["type"] = _TypeKeyword("string", isNullable) };
                return true;

            default:
                node = [];
                return false;
        }
    }

    private static JsonNode _TypeKeyword(string primitiveType, bool isNullable)
    {
        return isNullable ? new JsonArray(primitiveType, "null") : JsonValue.Create(primitiveType)!;
    }

    private static List<string> _GetVisibleEnumMembers(INamedTypeSymbol enumSymbol)
    {
        var members = new List<string>();
        foreach (var member in enumSymbol.GetMembers().OfType<IFieldSymbol>())
        {
            if (member.HasConstantValue && member.DeclaredAccessibility == Accessibility.Public && !_IsHidden(member))
            {
                members.Add(member.Name);
            }
        }

        return members;
    }

    private static bool _IsFlagsEnum(INamedTypeSymbol enumSymbol)
    {
        return enumSymbol
            .GetAttributes()
            .Any(static a =>
                string.Equals(a.AttributeClass?.ToDisplayString(), "System.FlagsAttribute", StringComparison.Ordinal)
            );
    }

    private static bool _TryGetDictionaryTypes(
        ITypeSymbol typeSymbol,
        out ITypeSymbol keyType,
        out ITypeSymbol valueType
    )
    {
        if (typeSymbol is INamedTypeSymbol namedType)
        {
            if (_IsGenericDictionary(namedType, out keyType!, out valueType!))
            {
                return true;
            }

            foreach (var iface in namedType.AllInterfaces)
            {
                if (_IsGenericDictionary(iface, out keyType!, out valueType!))
                {
                    return true;
                }
            }
        }

        keyType = null!;
        valueType = null!;
        return false;
    }

    private static bool _IsGenericDictionary(
        INamedTypeSymbol candidate,
        out ITypeSymbol keyType,
        out ITypeSymbol valueType
    )
    {
        if (candidate.TypeArguments.Length == 2)
        {
            var defName = _GetFullMetadataName(candidate.OriginalDefinition);
            if (
                string.Equals(defName, "System.Collections.Generic.IDictionary`2", StringComparison.Ordinal)
                || string.Equals(defName, "System.Collections.Generic.IReadOnlyDictionary`2", StringComparison.Ordinal)
                || string.Equals(defName, "System.Collections.Generic.Dictionary`2", StringComparison.Ordinal)
            )
            {
                keyType = candidate.TypeArguments[0];
                valueType = candidate.TypeArguments[1];
                return true;
            }
        }

        keyType = null!;
        valueType = null!;
        return false;
    }

    private static bool _IsBindableDictionaryKeyType(ITypeSymbol keyType)
    {
        var unwrapped = _UnwrapNullable(keyType);
        if (unwrapped.TypeKind == TypeKind.Enum)
        {
            return true;
        }

        return unwrapped is not IArrayTypeSymbol && _TryGetScalarSchema(unwrapped, isNullable: false, out _);
    }

    private static bool _TryGetCollectionElementType(ITypeSymbol typeSymbol, out ITypeSymbol elementType)
    {
        if (typeSymbol.SpecialType == SpecialType.System_String)
        {
            elementType = null!;
            return false;
        }

        if (typeSymbol is IArrayTypeSymbol arrayType)
        {
            if (arrayType.ElementType.SpecialType == SpecialType.System_Byte)
            {
                elementType = null!;
                return false;
            }

            elementType = arrayType.ElementType;
            return true;
        }

        if (typeSymbol is INamedTypeSymbol namedType)
        {
            if (_IsSupportedGenericCollection(namedType, out elementType!))
            {
                return true;
            }

            foreach (var iface in namedType.AllInterfaces)
            {
                if (_IsSupportedGenericCollection(iface, out elementType!))
                {
                    return true;
                }
            }
        }

        elementType = null!;
        return false;
    }

    private static bool _IsSupportedGenericCollection(INamedTypeSymbol candidate, out ITypeSymbol elementType)
    {
        if (candidate.TypeArguments.Length == 1)
        {
            var defName = _GetFullMetadataName(candidate.OriginalDefinition);
            if (
                string.Equals(defName, "System.Collections.Generic.IEnumerable`1", StringComparison.Ordinal)
                || string.Equals(defName, "System.Collections.Generic.ICollection`1", StringComparison.Ordinal)
                || string.Equals(defName, "System.Collections.Generic.IList`1", StringComparison.Ordinal)
                || string.Equals(defName, "System.Collections.Generic.IReadOnlyCollection`1", StringComparison.Ordinal)
                || string.Equals(defName, "System.Collections.Generic.IReadOnlyList`1", StringComparison.Ordinal)
                || string.Equals(defName, "System.Collections.Generic.ISet`1", StringComparison.Ordinal)
                || string.Equals(defName, "System.Collections.Generic.IReadOnlySet`1", StringComparison.Ordinal)
                || string.Equals(defName, "System.Collections.Generic.List`1", StringComparison.Ordinal)
                || string.Equals(defName, "System.Collections.Generic.HashSet`1", StringComparison.Ordinal)
            )
            {
                elementType = candidate.TypeArguments[0];
                return true;
            }
        }

        elementType = null!;
        return false;
    }

    private static bool _IsBindableComplexObject(INamedTypeSymbol typeSymbol)
    {
        if (
            typeSymbol.TypeKind is not (TypeKind.Class or TypeKind.Struct)
            || typeSymbol.IsAbstract
            || typeSymbol.SpecialType == SpecialType.System_Object
            || typeSymbol.IsStatic
        )
        {
            return false;
        }

        var fullName = _GetFullMetadataName(typeSymbol);
        if (
            string.Equals(fullName, "System.Type", StringComparison.Ordinal)
            || string.Equals(fullName, "System.IO.Stream", StringComparison.Ordinal)
            || string.Equals(fullName, "System.Threading.CancellationToken", StringComparison.Ordinal)
        )
        {
            return false;
        }

        return _CollectBindableProperties(typeSymbol).Count > 0;
    }

    private static bool _CanBindWithoutSetter(ITypeSymbol typeSymbol)
    {
        if (typeSymbol.TypeKind == TypeKind.Enum || _TryGetScalarSchema(typeSymbol, isNullable: false, out _))
        {
            return false;
        }

        if (_TryGetDictionaryTypes(typeSymbol, out var dictionaryKeyType, out _))
        {
            return _IsBindableDictionaryKeyType(dictionaryKeyType);
        }

        if (_TryGetCollectionElementType(typeSymbol, out _))
        {
            return true;
        }

        return typeSymbol is INamedTypeSymbol namedType && _IsBindableComplexObject(namedType);
    }

    private static List<IPropertySymbol> _CollectBindableProperties(INamedTypeSymbol typeSymbol)
    {
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        var properties = new List<IPropertySymbol>();
        var current = typeSymbol;

        while (current is not null && current.SpecialType != SpecialType.System_Object)
        {
            foreach (var member in current.GetMembers().OfType<IPropertySymbol>())
            {
                if (member.IsStatic || member.IsIndexer || member.DeclaredAccessibility != Accessibility.Public)
                {
                    continue;
                }

                if (seenNames.Add(member.Name))
                {
                    properties.Add(member);
                }
            }

            current = current.BaseType;
        }

        return properties;
    }

    private static HashSet<string> _GetConstructorBoundPropertyNames(INamedTypeSymbol typeSymbol)
    {
        var publicConstructors = typeSymbol
            .InstanceConstructors.Where(static ctor => ctor.DeclaredAccessibility == Accessibility.Public)
            .ToList();

        if (publicConstructors.Exists(static ctor => ctor.Parameters.Length == 0))
        {
            return _EmptyPropertyNames;
        }

        // Exclude single-parameter copy constructors (e.g. record copy constructors) so only
        // ConfigurationBinder-eligible parameterized constructors contribute bindable parameter names.
        var parameterized = publicConstructors
            .Where(ctor =>
                ctor.Parameters.Length > 0
                && !(
                    ctor.Parameters.Length == 1
                    && SymbolEqualityComparer.Default.Equals(ctor.Parameters[0].Type, typeSymbol)
                )
            )
            .ToList();

        if (parameterized.Count != 1)
        {
            return _EmptyPropertyNames;
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in parameterized[0].Parameters)
        {
            names.Add(parameter.Name);
        }

        return names;
    }

    private static readonly HashSet<string> _EmptyPropertyNames = [with(StringComparer.OrdinalIgnoreCase)];

    private IReadOnlyDictionary<string, object?> _GetDefaultsForHierarchy(INamedTypeSymbol typeSymbol)
    {
        var metadataName = _GetReflectionMetadataName(typeSymbol);
        var assemblyName = typeSymbol.ContainingAssembly?.Name ?? string.Empty;
        return defaultValues.GetPropertyDefaults(metadataName, assemblyName);
    }

    private static bool _ShouldSkipProperty(IPropertySymbol property)
    {
        return _IsHidden(property);
    }

    private static bool _IsHidden(ISymbol symbol)
    {
        foreach (var attribute in symbol.GetAttributes())
        {
            var name = attribute.AttributeClass?.ToDisplayString();
            if (
                string.Equals(name, "System.ObsoleteAttribute", StringComparison.Ordinal)
                || string.Equals(
                    name,
                    "Microsoft.Extensions.Configuration.ConfigurationIgnoreAttribute",
                    StringComparison.Ordinal
                )
            )
            {
                return true;
            }

            if (
                string.Equals(name, "System.ComponentModel.EditorBrowsableAttribute", StringComparison.Ordinal)
                && attribute.ConstructorArguments.Length == 1
                && attribute.ConstructorArguments[0].Value is int browsableState
                && browsableState == 1 // EditorBrowsableState.Never
            )
            {
                return true;
            }
        }

        return false;
    }

    private static JsonValue? _ToDefaultJsonNode(ITypeSymbol typeSymbol, object value)
    {
        if (typeSymbol is INamedTypeSymbol { TypeKind: TypeKind.Enum } enumSymbol)
        {
            if (!value.GetType().IsEnum)
            {
                return null;
            }

            var visibleMembers = _GetVisibleEnumMembers(enumSymbol);
            if (visibleMembers.Count == 0)
            {
                return null;
            }

            var visibleSet = new HashSet<string>(visibleMembers, StringComparer.Ordinal);
            var formatted = Enum.Format(value.GetType(), value, "G");

            if (_IsFlagsEnum(enumSymbol))
            {
                var tokens = formatted.Split(',');
                if (tokens.Length == 0)
                {
                    return null;
                }

                foreach (var token in tokens)
                {
                    if (!visibleSet.Contains(token.Trim()))
                    {
                        return null;
                    }
                }

                return JsonValue.Create(formatted);
            }

            return visibleSet.Contains(formatted) ? JsonValue.Create(formatted) : null;
        }

        return value switch
        {
            bool b => JsonValue.Create(b),
            byte n => JsonValue.Create(n),
            sbyte n => JsonValue.Create(n),
            short n => JsonValue.Create(n),
            ushort n => JsonValue.Create(n),
            int n => JsonValue.Create(n),
            uint n => JsonValue.Create(n),
            long n => JsonValue.Create(n),
            ulong n => JsonValue.Create(n),
            float n => float.IsFinite(n) ? JsonValue.Create(n) : null,
            double n => double.IsFinite(n) ? JsonValue.Create(n) : null,
            decimal n => JsonValue.Create(n),
            string s => JsonValue.Create(s),
            char c => JsonValue.Create(c.ToString()),
            TimeSpan ts => JsonValue.Create(ts.ToString("c", CultureInfo.InvariantCulture)),
            Guid guid => JsonValue.Create(guid.ToString("D", CultureInfo.InvariantCulture)),
            Uri uri => JsonValue.Create(uri.ToString()),
            Version version => JsonValue.Create(version.ToString()),
            DateOnly dateOnly => JsonValue.Create(dateOnly.ToString("O", CultureInfo.InvariantCulture)),
            TimeOnly timeOnly => JsonValue.Create(timeOnly.ToString("O", CultureInfo.InvariantCulture)),
            DateTime dateTime => JsonValue.Create(dateTime.ToString("O", CultureInfo.InvariantCulture)),
            DateTimeOffset dateTimeOffset => JsonValue.Create(
                dateTimeOffset.ToString("O", CultureInfo.InvariantCulture)
            ),
            CultureInfo cultureInfo => JsonValue.Create(cultureInfo.Name),
            _ => null,
        };
    }

    private static bool _IsNullable(ITypeSymbol typeSymbol)
    {
        if (typeSymbol.NullableAnnotation == NullableAnnotation.Annotated)
        {
            return true;
        }

        return typeSymbol is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };
    }

    private static ITypeSymbol _UnwrapNullable(ITypeSymbol typeSymbol)
    {
        if (typeSymbol is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            return nullable.TypeArguments[0];
        }

        return typeSymbol.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
    }

    private string _RegisterDefinition(INamedTypeSymbol typeSymbol, string sectionPath, JsonObject strictObjectNode)
    {
        var baseKey = _GetDefinitionKey(typeSymbol);
        if (!_definitions.TryGetPropertyValue(baseKey, out var existing))
        {
            _definitions[baseKey] = strictObjectNode;
            return baseKey;
        }

        if (JsonNode.DeepEquals(existing, strictObjectNode))
        {
            return baseKey;
        }

        var scopedBase = $"{baseKey}.{_SanitizeDefinitionSuffix(sectionPath)}";
        var candidate = scopedBase;
        var suffix = 2;

        while (_definitions.TryGetPropertyValue(candidate, out var existingCandidate))
        {
            if (JsonNode.DeepEquals(existingCandidate, strictObjectNode))
            {
                return candidate;
            }

            candidate = $"{scopedBase}_{suffix.ToString(CultureInfo.InvariantCulture)}";
            suffix++;
        }

        _definitions[candidate] = strictObjectNode;
        return candidate;
    }

    private static string _GetDefinitionKey(ITypeSymbol typeSymbol)
    {
        if (typeSymbol is IArrayTypeSymbol arrayType)
        {
            var rankSuffix =
                arrayType.Rank == 1 ? "Array" : $"Array{arrayType.Rank.ToString(CultureInfo.InvariantCulture)}";
            return $"{_GetDefinitionKey(arrayType.ElementType)}.{rankSuffix}";
        }

        if (typeSymbol is not INamedTypeSymbol namedType)
        {
            return typeSymbol.ToDisplayString();
        }

        var segments = new Stack<string>();
        var current = namedType;
        while (current is not null)
        {
            if (current.TypeArguments.Length == 0)
            {
                segments.Push(current.MetadataName);
            }
            else
            {
                var argKeys = string.Join(',', current.TypeArguments.Select(_GetDefinitionKey));
                segments.Push($"{current.Name}({argKeys})");
            }

            current = current.ContainingType;
        }

        var typePath = string.Join('.', segments);
        var ns = namedType.ContainingNamespace;
        if (ns is null || ns.IsGlobalNamespace)
        {
            return typePath;
        }

        return $"{ns.ToDisplayString()}.{typePath}";
    }

    private static string _GetFullMetadataName(ITypeSymbol typeSymbol)
    {
        if (typeSymbol is not INamedTypeSymbol namedType)
        {
            return typeSymbol.ToDisplayString();
        }

        return _GetReflectionMetadataName(namedType);
    }

    private static string _GetReflectionMetadataName(INamedTypeSymbol typeSymbol)
    {
        var names = new Stack<string>();
        var current = typeSymbol;
        while (current is not null)
        {
            names.Push(current.MetadataName);
            current = current.ContainingType;
        }

        var typePath = string.Join('+', names);
        var ns = typeSymbol.ContainingNamespace;
        if (ns is null || ns.IsGlobalNamespace)
        {
            return typePath;
        }

        return $"{ns.ToDisplayString()}.{typePath}";
    }

    private static string _SanitizeDefinitionSuffix(string sectionPath)
    {
        var sb = new StringBuilder(sectionPath.Length);
        foreach (var ch in sectionPath)
        {
            if (ch == ':')
            {
                sb.Append('.');
            }
            else if (ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '_' or '-')
            {
                sb.Append(ch);
            }
            else
            {
                sb.Append('_');
            }
        }

        return sb.ToString();
    }

    private static string _EscapeJsonPointerSegment(string segment)
    {
        return segment.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
    }
}
