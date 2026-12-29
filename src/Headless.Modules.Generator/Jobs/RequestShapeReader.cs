// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.Generator.Jobs;

/// <summary>
/// Reads the wire shape of a request type the way <c>System.Text.Json</c> reads it under the general defaults: CLR member
/// names unless <c>[JsonPropertyName]</c> renames them, numbers as numbers, and enums as numbers unless a string enum
/// converter is declared. A type whose shape cannot be told exactly ends the read with the rule that says why.
/// </summary>
internal sealed class RequestShapeReader
{
    private const string _JsonNamespace = "System.Text.Json.Serialization";
    private const string _DataAnnotations = "System.ComponentModel.DataAnnotations";

    // A shape this large is no longer a form anybody fills in, and bounds a type graph that fans out.
    private const int _MaxNodes = 2000;

    private readonly Dictionary<ITypeSymbol, string> _keys = [with(SymbolEqualityComparer.Default)];
    private readonly HashSet<ITypeSymbol> _open = [with(SymbolEqualityComparer.Default)];
    private readonly HashSet<ITypeSymbol> _recursive = [with(SymbolEqualityComparer.Default)];
    private readonly SortedDictionary<string, RequestShape> _definitions = [with(StringComparer.Ordinal)];
    private readonly CancellationToken _cancellationToken;
    private int _nodes;

    private RequestShapeReader(CancellationToken cancellationToken) => _cancellationToken = cancellationToken;

    /// <summary>
    /// Returns the shape of <paramref name="type"/>, or <see langword="null"/> with the type that has none and whether a
    /// custom converter is the reason.
    /// </summary>
    public static RequestShapeDocument? Read(
        ITypeSymbol type,
        out (bool IsConverter, string TypeName) refusal,
        CancellationToken cancellationToken
    )
    {
        var reader = new RequestShapeReader(cancellationToken);
        refusal = default;

        try
        {
            var root = reader._Read(type, NullableAnnotation.NotAnnotated);

            return new RequestShapeDocument(root, reader._definitions);
        }
        catch (Refusal refused)
        {
            refusal = (refused.IsConverter, refused.TypeName);

            return null;
        }
    }

    private RequestShape _Read(ITypeSymbol type, NullableAnnotation annotation)
    {
        _cancellationToken.ThrowIfCancellationRequested();

        if (++_nodes > _MaxNodes)
        {
            throw new Refusal(isConverter: false, type);
        }

        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            var underlying = _Read(nullable.TypeArguments[0], NullableAnnotation.NotAnnotated);
            underlying.Nullable = true;

            return underlying;
        }

        var shape = _ReadNonNullable(type);
        // An oblivious reference accepts null, as the serializer does.
        shape.Nullable = type.IsReferenceType && annotation != NullableAnnotation.NotAnnotated;

        return shape;
    }

    private RequestShape _ReadNonNullable(ITypeSymbol type)
    {
        // A primitive value object is written as its underlying value by the converter its own generator adds, which
        // this generator cannot see on a type of the same project.
        if (_PrimitiveValueType(type) is { } valueType)
        {
            var value = _ReadNonNullable(valueType);

            if (_Attribute(type, "Headless.Primitives.Generator", "SerializationFormatAttribute") is { } format)
            {
                _ApplySerializationFormat(value, valueType, _Argument(format) as string, type);
            }

            return value;
        }

        if (_ConverterAttribute(type) is { } converter)
        {
            return type is INamedTypeSymbol { TypeKind: TypeKind.Enum } named && _IsStringEnumConverter(converter)
                ? _StringEnum(named)
                : throw new Refusal(isConverter: true, type);
        }

        if (type is IArrayTypeSymbol array)
        {
            if (array.Rank != 1)
            {
                throw new Refusal(isConverter: false, type);
            }

            return array.ElementType.SpecialType == SpecialType.System_Byte
                ? _Base64()
                : _ArrayOf(array.ElementType, array.ElementNullableAnnotation);
        }

        if (type is not INamedTypeSymbol symbol)
        {
            throw new Refusal(isConverter: false, type);
        }

        if (_Scalar(symbol) is { } scalar)
        {
            return scalar;
        }

        if (symbol.TypeKind == TypeKind.Enum)
        {
            return _NumberEnum(symbol);
        }

        if (_Collection(symbol) is { } collection)
        {
            return collection;
        }

        if (
            symbol.TypeKind is not (TypeKind.Class or TypeKind.Struct)
            || symbol.IsAbstract
            || symbol.IsTupleType
            || symbol.IsUnboundGenericType
            || _IsFrameworkType(symbol)
            || _Attribute(symbol, _JsonNamespace, "JsonPolymorphicAttribute") is not null
            || _DerivableAttribute(symbol, "JsonDerivedTypeAttribute") is not null
        )
        {
            throw new Refusal(isConverter: false, symbol);
        }

        return _Object(symbol);
    }

    // A declared format replaces the standard one, so the standard format and pattern would refuse what is accepted.
    private static void _ApplySerializationFormat(
        RequestShape shape,
        ITypeSymbol valueType,
        string? format,
        ITypeSymbol declaring
    )
    {
        IFormattable sample = valueType.Name switch
        {
            "DateOnly" or "DateTime" => new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            "DateTimeOffset" => new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            "TimeOnly" => new DateTime(2026, 1, 1, 0, 1, 0, DateTimeKind.Utc),
            "TimeSpan" => TimeSpan.FromMinutes(1),
            _ => throw new Refusal(isConverter: false, declaring),
        };

        try
        {
            var written = sample.ToString(_SampleFormat(valueType.Name, format), CultureInfo.InvariantCulture);
            shape.Example = JsonText.String(written);
        }
        catch (FormatException)
        {
            throw new Refusal(isConverter: false, declaring);
        }

        shape.Format = null;
        shape.Pattern = null;
    }

    // DateOnly and TimeOnly do not exist for this generator, and a DateTime standing in for one reads some standard
    // formats differently.
    private static string? _SampleFormat(string typeName, string? format)
    {
        return (typeName, format) switch
        {
            ("DateOnly", null or "") => "d",
            ("DateOnly", "O" or "o") => "yyyy-MM-dd",
            ("DateOnly", "R" or "r") => "ddd, dd MMM yyyy",
            ("TimeOnly", null or "") => "t",
            ("TimeOnly", "O" or "o") => "HH:mm:ss.fffffff",
            ("TimeOnly", "R" or "r") => "HH:mm:ss",
            _ => format,
        };
    }

    private RequestShape _Object(INamedTypeSymbol type)
    {
        _RefuseNamingPolicy(type, type);

        if (_open.Contains(type))
        {
            _recursive.Add(type);

            return _ReferenceTo(type);
        }

        if (_keys.TryGetValue(type, out var known) && _definitions.ContainsKey(known))
        {
            return _ReferenceTo(type);
        }

        _open.Add(type);
        var shape = new RequestShape(RequestShapeKind.Object);
        _ReadMembers(type, shape);
        _open.Remove(type);

        if (!_recursive.Contains(type))
        {
            return shape;
        }

        var reference = _ReferenceTo(type);
        _definitions[reference.Reference!] = shape;

        return reference;
    }

    private RequestShape _ReferenceTo(INamedTypeSymbol type)
    {
        if (!_keys.TryGetValue(type, out var key))
        {
            var name = new string([
                .. type.WithNullableAnnotation(NullableAnnotation.None)
                    .ToDisplayString()
                    .Select(static c => char.IsLetterOrDigit(c) || c == '.' ? c : '_'),
            ]);
            key = name;

            for (var suffix = 2; _keys.ContainsValue(key); suffix++)
            {
                key = name + "_" + suffix.ToString(CultureInfo.InvariantCulture);
            }

            _keys[type] = key;
        }

        return new RequestShape(RequestShapeKind.Reference) { Reference = key };
    }

    private void _ReadMembers(INamedTypeSymbol type, RequestShape shape)
    {
        var constructor = _DeserializationConstructor(type);
        var parameters = constructor?.Parameters ?? [];
        var setsRequired =
            constructor is not null
            && _Attribute(constructor, "System.Diagnostics.CodeAnalysis", "SetsRequiredMembersAttribute") is not null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var bound = new HashSet<IParameterSymbol>(SymbolEqualityComparer.Default);
        var members = new SortedDictionary<string, RequestShapeProperty>(StringComparer.Ordinal);

        // Most derived first, so a member a type hides is read from the type that hides it.
        for (
            var current = type;
            current is { SpecialType: not (SpecialType.System_Object or SpecialType.System_ValueType) };
            current = current.BaseType
        )
        {
            foreach (var member in current.GetMembers())
            {
                ITypeSymbol memberType;
                NullableAnnotation annotation;
                bool isSettable;
                bool isRequiredMember;
                var included = _Attribute(member, _JsonNamespace, "JsonIncludeAttribute") is not null;

                switch (member)
                {
                    case IPropertySymbol { IsStatic: false, IsIndexer: false } property
                        when included || property.DeclaredAccessibility == Accessibility.Public:
                        memberType = property.Type;
                        annotation = property.NullableAnnotation;
                        isSettable =
                            property.SetMethod is { } setter
                            && (included || setter.DeclaredAccessibility == Accessibility.Public);
                        isRequiredMember = property.IsRequired;
                        break;
                    case IFieldSymbol { IsStatic: false, IsConst: false } field when included:
                        memberType = field.Type;
                        annotation = field.NullableAnnotation;
                        isSettable = !field.IsReadOnly;
                        isRequiredMember = field.IsRequired;
                        break;
                    default:
                        continue;
                }

                if (!seen.Add(member.Name))
                {
                    continue;
                }

                var parameter = parameters.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, member.Name, StringComparison.OrdinalIgnoreCase)
                );

                // An ignored member still answers to its constructor parameter.
                if (parameter is not null)
                {
                    bound.Add(parameter);
                }

                if (_IsNeverRead(member))
                {
                    continue;
                }

                if (_Attribute(member, _JsonNamespace, "JsonExtensionDataAttribute") is not null)
                {
                    continue;
                }

                if (parameter is null && !isSettable)
                {
                    // A referenced assembly hides private setters, so an included member may or may not be read.
                    if (included && member is IPropertySymbol { SetMethod: null, DeclaringSyntaxReferences.Length: 0 })
                    {
                        throw new Refusal(isConverter: false, type);
                    }

                    continue;
                }

                var declaredName = _Argument(_Attribute(member, _JsonNamespace, "JsonPropertyNameAttribute")) as string;

                if (declaredName is null)
                {
                    _RefuseNamingPolicy(member, type);
                }

                var name = declaredName ?? member.Name;
                var memberShape = _MemberShape(member, memberType, annotation);
                _ApplyAnnotations(memberShape, member);

                if (parameter is not null)
                {
                    _ApplyAnnotations(memberShape, parameter);
                    memberShape.Default = _DefaultOf(parameter, memberShape);
                }

                var isRequired =
                    (isRequiredMember && !setsRequired)
                    || _Attribute(member, _JsonNamespace, "JsonRequiredAttribute") is not null;

                if (members.ContainsKey(name))
                {
                    throw new Refusal(isConverter: false, type);
                }

                members.Add(name, new RequestShapeProperty(name, memberShape, isRequired));
            }
        }

        // The serializer throws for a constructor parameter no member answers to.
        if (bound.Count != parameters.Length)
        {
            throw new Refusal(isConverter: false, type);
        }

        shape.Properties.AddRange(members.Values);
    }

    private RequestShape _MemberShape(ISymbol member, ITypeSymbol type, NullableAnnotation annotation)
    {
        if (_ConverterAttribute(member) is not { } converter)
        {
            return _Read(type, annotation);
        }

        var underlying = type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } n
            ? n.TypeArguments[0]
            : type;

        if (underlying is not INamedTypeSymbol { TypeKind: TypeKind.Enum } named || !_IsStringEnumConverter(converter))
        {
            throw new Refusal(isConverter: true, type);
        }

        var shape = _StringEnum(named);
        shape.Nullable = !SymbolEqualityComparer.Default.Equals(underlying, type);

        return shape;
    }

    private static IMethodSymbol? _DeserializationConstructor(INamedTypeSymbol type)
    {
        var declared = type.InstanceConstructors;
        var marked = declared.FirstOrDefault(c =>
            _Attribute(c, _JsonNamespace, "JsonConstructorAttribute") is not null
        );

        if (marked is not null)
        {
            return marked;
        }

        // A struct without a marked constructor is created empty and filled through its setters.
        if (type.TypeKind == TypeKind.Struct)
        {
            return null;
        }

        var open = declared.Where(static c => c.DeclaredAccessibility == Accessibility.Public).ToList();

        return open.Find(static c => c.Parameters.Length == 0)
            ?? (open.Count == 1 ? open[0] : throw new Refusal(isConverter: false, type));
    }

    private static bool _IsNeverRead(ISymbol member)
    {
        if (_Attribute(member, _JsonNamespace, "JsonIgnoreAttribute") is not { } ignore)
        {
            return false;
        }

        var condition = ignore
            .NamedArguments.FirstOrDefault(static a => string.Equals(a.Key, "Condition", StringComparison.Ordinal))
            .Value.Value;

        // Always is the default, and WhenReading (5) skips the member when a request is read. The other conditions
        // only change what is written.
        return condition is null or 1 or 5;
    }

    // A declared naming policy renames members in ways this reader does not reproduce.
    private static void _RefuseNamingPolicy(ISymbol symbol, ITypeSymbol owner)
    {
        if (_DerivableAttribute(symbol, "JsonNamingPolicyAttribute") is not null)
        {
            throw new Refusal(isConverter: false, owner);
        }
    }

    private static AttributeData? _ConverterAttribute(ISymbol symbol) =>
        _DerivableAttribute(symbol, "JsonConverterAttribute");

    // The serializer also honors an attribute derived from one of its own unsealed ones.
    private static AttributeData? _DerivableAttribute(ISymbol symbol, string name) =>
        symbol
            .GetAttributes()
            .FirstOrDefault(a =>
            {
                for (var current = a.AttributeClass; current is not null; current = current.BaseType)
                {
                    if (
                        string.Equals(current.Name, name, StringComparison.Ordinal)
                        && string.Equals(
                            current.ContainingNamespace.ToDisplayString(),
                            _JsonNamespace,
                            StringComparison.Ordinal
                        )
                    )
                    {
                        return true;
                    }
                }

                return false;
            });

    private RequestShape _ArrayOf(ITypeSymbol element, NullableAnnotation annotation) =>
        new(RequestShapeKind.Array) { Item = _Read(element, annotation) };

    private RequestShape? _Collection(INamedTypeSymbol type)
    {
        if (type.SpecialType == SpecialType.System_String)
        {
            return null;
        }

        var interfaces = type.TypeKind == TypeKind.Interface ? type.AllInterfaces.Add(type) : type.AllInterfaces;
        var dictionary = interfaces.FirstOrDefault(static i =>
            i.Name is "IDictionary" or "IReadOnlyDictionary" && i.TypeArguments.Length == 2 && _IsGenericCollection(i)
        );

        if (dictionary is not null)
        {
            return dictionary.TypeArguments[0].SpecialType == SpecialType.System_String
                ? new RequestShape(RequestShapeKind.Map)
                {
                    Item = _Read(dictionary.TypeArguments[1], dictionary.TypeArgumentNullableAnnotations[1]),
                }
                : throw new Refusal(isConverter: false, type);
        }

        var sequences = interfaces
            .Where(static i => i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)
            .ToList();

        if (sequences.Count == 1)
        {
            return _ArrayOf(sequences[0].TypeArguments[0], sequences[0].TypeArgumentNullableAnnotations[0]);
        }

        if (
            string.Equals(type.ContainingNamespace.ToDisplayString(), "System", StringComparison.Ordinal)
            && type.Name is "Memory" or "ReadOnlyMemory"
            && type.TypeArguments.Length == 1
        )
        {
            return type.TypeArguments[0].SpecialType == SpecialType.System_Byte
                ? _Base64()
                : _ArrayOf(type.TypeArguments[0], type.TypeArgumentNullableAnnotations[0]);
        }

        return interfaces.Any(static i => i.SpecialType == SpecialType.System_Collections_IEnumerable)
            ? throw new Refusal(isConverter: false, type)
            : null;
    }

    private static bool _IsGenericCollection(INamedTypeSymbol type) =>
        string.Equals(
            type.ContainingNamespace.ToDisplayString(),
            "System.Collections.Generic",
            StringComparison.Ordinal
        );

    private static RequestShape? _Scalar(INamedTypeSymbol type)
    {
        switch (type.SpecialType)
        {
            case SpecialType.System_String:
                return new RequestShape(RequestShapeKind.String);
            case SpecialType.System_Char:
                return new RequestShape(RequestShapeKind.String) { MinLength = 1, MaxLength = 1 };
            case SpecialType.System_Boolean:
                return new RequestShape(RequestShapeKind.Boolean);
            case SpecialType.System_SByte:
                return _Integer("-128", "127");
            case SpecialType.System_Byte:
                return _Integer("0", "255");
            case SpecialType.System_Int16:
                return _Integer("-32768", "32767");
            case SpecialType.System_UInt16:
                return _Integer("0", "65535");
            case SpecialType.System_Int32:
            case SpecialType.System_Int64:
                return _Integer(minimum: null, maximum: null);
            case SpecialType.System_UInt32:
            case SpecialType.System_UInt64:
                return _Integer("0", maximum: null);
            case SpecialType.System_Single:
            case SpecialType.System_Double:
            case SpecialType.System_Decimal:
                return new RequestShape(RequestShapeKind.Number);
            case SpecialType.System_DateTime:
                return _Text("date-time", "2026-01-01T00:00:00Z");
        }

        if (
            !string.Equals(type.ContainingNamespace.ToDisplayString(), "System", StringComparison.Ordinal)
            || type.Arity != 0
        )
        {
            return null;
        }

        return type.Name switch
        {
            "Guid" => _Text("uuid", "00000000-0000-0000-0000-000000000000"),
            "DateTimeOffset" => _Text("date-time", "2026-01-01T00:00:00+00:00"),
            "DateOnly" => _Text("date", "2026-01-01"),
            "TimeOnly" => _Text("time", "00:00:00"),
            "TimeSpan" => new RequestShape(RequestShapeKind.String)
            {
                // The serializer reads the constant format, which is not an ISO 8601 duration.
                Pattern = @"^-?(\d+\.)?\d{2}:\d{2}:\d{2}(\.\d{1,7})?$",
                Example = "\"00:01:00\"",
            },
            "Uri" => _Text("uri-reference", "https://example.com/"),
            "Version" => new RequestShape(RequestShapeKind.String) { Example = "\"1.0\"" },
            "Int128" => _Integer(minimum: null, maximum: null),
            "UInt128" => _Integer("0", maximum: null),
            "Half" => new RequestShape(RequestShapeKind.Number),
            _ => null,
        };
    }

    private static RequestShape _Integer(string? minimum, string? maximum) =>
        new(RequestShapeKind.Integer) { Minimum = minimum, Maximum = maximum };

    private static RequestShape _Text(string format, string example) =>
        new(RequestShapeKind.String) { Format = format, Example = JsonText.String(example) };

    private static RequestShape _Base64() =>
        new(RequestShapeKind.String) { ContentEncoding = "base64", Example = "\"aGVsbG8=\"" };

    // The framework's own object types hold state that their public members do not describe.
    private static bool _IsFrameworkType(INamedTypeSymbol type)
    {
        var ns = type.ContainingNamespace.ToDisplayString();

        return string.Equals(ns, "System", StringComparison.Ordinal)
            || ns.StartsWith("System.", StringComparison.Ordinal)
            || ns.StartsWith("Microsoft.", StringComparison.Ordinal);
    }

    private static ITypeSymbol? _PrimitiveValueType(ITypeSymbol type) =>
        type
            .AllInterfaces.FirstOrDefault(static i =>
                string.Equals(i.Name, "IPrimitive", StringComparison.Ordinal)
                && i.TypeArguments.Length == 1
                && string.Equals(
                    i.ContainingNamespace.ToDisplayString(),
                    "Headless.Primitives.Generator",
                    StringComparison.Ordinal
                )
            )
            ?.TypeArguments[0];

    private static bool _IsStringEnumConverter(AttributeData attribute) =>
        _Argument(attribute) is INamedTypeSymbol converter
        && string.Equals(converter.Name, "JsonStringEnumConverter", StringComparison.Ordinal)
        && string.Equals(converter.ContainingNamespace.ToDisplayString(), _JsonNamespace, StringComparison.Ordinal);

    private static RequestShape _StringEnum(INamedTypeSymbol type)
    {
        // A flags value is written as a comma-separated list of names, which no enumeration of names describes.
        if (_Attribute(type, "System", "FlagsAttribute") is not null)
        {
            var first = _EnumMembers(type).FirstOrDefault();

            return new RequestShape(RequestShapeKind.String)
            {
                Example = JsonText.String(first is null ? "0" : _EnumMemberName(first)),
            };
        }

        var shape = new RequestShape(RequestShapeKind.Enum);

        foreach (var field in _EnumMembers(type))
        {
            shape.EnumValues.Add(new(JsonText.String(_EnumMemberName(field)), field.Name));
        }

        return shape;
    }

    private static string _EnumMemberName(IFieldSymbol field) =>
        _Argument(_Attribute(field, _JsonNamespace, "JsonStringEnumMemberNameAttribute")) as string ?? field.Name;

    private static RequestShape _NumberEnum(INamedTypeSymbol type)
    {
        // A flags enum combines its members, so no list of single values describes it.
        if (_Attribute(type, "System", "FlagsAttribute") is not null)
        {
            return _Integer(minimum: null, maximum: null);
        }

        var shape = new RequestShape(RequestShapeKind.Enum);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var field in _EnumMembers(type))
        {
            var value = Convert.ToString(field.ConstantValue, CultureInfo.InvariantCulture)!;

            // An alias repeats a value, and a value listed twice would match no single choice.
            if (seen.Add(value))
            {
                shape.EnumValues.Add(new(value, field.Name));
            }
        }

        return shape;
    }

    private static IEnumerable<IFieldSymbol> _EnumMembers(INamedTypeSymbol type) =>
        type.GetMembers().OfType<IFieldSymbol>().Where(static field => field.HasConstantValue);

    private static void _ApplyAnnotations(RequestShape shape, ISymbol symbol)
    {
        foreach (var attribute in symbol.GetAttributes())
        {
            if (
                !string.Equals(
                    attribute.AttributeClass?.ContainingNamespace.ToDisplayString(),
                    _DataAnnotations,
                    StringComparison.Ordinal
                )
            )
            {
                continue;
            }

            var arguments = attribute.ConstructorArguments;

            switch (attribute.AttributeClass!.Name)
            {
                case "RangeAttribute" when shape.Kind is RequestShapeKind.Integer or RequestShapeKind.Number:
                    var bounds =
                        arguments.Length == 3 ? (arguments[1].Value, arguments[2].Value)
                        : arguments.Length == 2 ? (arguments[0].Value, arguments[1].Value)
                        : default;
                    shape.Minimum = _NumberLiteral(bounds.Item1) ?? shape.Minimum;
                    shape.Maximum = _NumberLiteral(bounds.Item2) ?? shape.Maximum;
                    break;
                case "StringLengthAttribute" when shape.Kind == RequestShapeKind.String:
                    shape.MaxLength = _Argument(attribute) is int longest and >= 0 ? longest : shape.MaxLength;
                    shape.MinLength = _Named(attribute, "MinimumLength") is int length and > 0
                        ? length
                        : shape.MinLength;
                    break;
                case "MinLengthAttribute"
                    when shape.ContentEncoding is null && _Argument(attribute) is int minimum and >= 0:
                    _SetMinimumSize(shape, minimum);
                    break;
                // -1 stands for the longest a store allows, and a byte count says nothing about its base64 text.
                case "MaxLengthAttribute"
                    when shape.ContentEncoding is null && _Argument(attribute) is int maximum and >= 0:
                    _SetMaximumSize(shape, maximum);
                    break;
                case "RegularExpressionAttribute"
                    when shape.Kind == RequestShapeKind.String && _Argument(attribute) is string pattern:
                    shape.Pattern = pattern;
                    break;
            }
        }
    }

    private static void _SetMinimumSize(RequestShape shape, int value)
    {
        switch (shape.Kind)
        {
            case RequestShapeKind.String:
                shape.MinLength = value;
                break;
            case RequestShapeKind.Array:
                shape.MinItems = value;
                break;
            case RequestShapeKind.Map:
                shape.MinProperties = value;
                break;
        }
    }

    private static void _SetMaximumSize(RequestShape shape, int value)
    {
        switch (shape.Kind)
        {
            case RequestShapeKind.String:
                shape.MaxLength = value;
                break;
            case RequestShapeKind.Array:
                shape.MaxItems = value;
                break;
            case RequestShapeKind.Map:
                shape.MaxProperties = value;
                break;
        }
    }

    private static object? _Named(AttributeData attribute, string name) =>
        attribute.NamedArguments.FirstOrDefault(a => string.Equals(a.Key, name, StringComparison.Ordinal)).Value.Value;

    private static string? _NumberLiteral(object? value)
    {
        if (
            value is null
            || !decimal.TryParse(
                Convert.ToString(value, CultureInfo.InvariantCulture),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var number
            )
        )
        {
            return null;
        }

        return number.ToString(CultureInfo.InvariantCulture);
    }

    private static string? _DefaultOf(IParameterSymbol parameter, RequestShape shape)
    {
        if (!parameter.HasExplicitDefaultValue || parameter.ExplicitDefaultValue is not { } value)
        {
            return null;
        }

        if (shape.Kind == RequestShapeKind.Enum)
        {
            var number = Convert.ToString(value, CultureInfo.InvariantCulture)!;

            // A name-written enum has no literal for the number the parameter holds.
            var type = (INamedTypeSymbol)(
                parameter.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } n
                    ? n.TypeArguments[0]
                    : parameter.Type
            );
            var member = _EnumMembers(type)
                .FirstOrDefault(f =>
                    string.Equals(
                        Convert.ToString(f.ConstantValue, CultureInfo.InvariantCulture),
                        number,
                        StringComparison.Ordinal
                    )
                );

            return member is null
                ? null
                : shape.EnumValues.Find(v => string.Equals(v.Value, member.Name, StringComparison.Ordinal)).Key;
        }

        return value switch
        {
            string text when shape.Kind == RequestShapeKind.String => JsonText.String(text),
            bool flag when shape.Kind == RequestShapeKind.Boolean => flag ? "true" : "false",
            string or bool or char => null,
            _ when shape.Kind is RequestShapeKind.Integer or RequestShapeKind.Number => _NumberLiteral(value),
            _ => null,
        };
    }

    private static object? _Argument(AttributeData? attribute) =>
        attribute is { ConstructorArguments.Length: 1 } ? attribute.ConstructorArguments[0].Value : null;

    private static AttributeData? _Attribute(ISymbol symbol, string containingNamespace, string name) =>
        symbol
            .GetAttributes()
            .FirstOrDefault(a =>
                string.Equals(a.AttributeClass?.Name, name, StringComparison.Ordinal)
                && string.Equals(
                    a.AttributeClass!.ContainingNamespace.ToDisplayString(),
                    containingNamespace,
                    StringComparison.Ordinal
                )
            );

#pragma warning disable CA1064 // Unwinds the walk and is caught by Read, so it never leaves this class.
    private sealed class Refusal(bool isConverter, ITypeSymbol type) : Exception
    {
        public bool IsConverter { get; } = isConverter;

        public string TypeName { get; } = type.ToDisplayString();
    }
#pragma warning restore CA1064
}
