// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Headless.AppMap.Generator;

/// <summary>
/// Reads the facts that the module generator wrote into an assembly, from its metadata alone. No code of the application
/// is loaded.
/// </summary>
/// <remarks>
/// The host checks of the module generator read the same facts with the compiler. Both follow one rule: an assembly states
/// facts when it has a manifest, and a manifest with another format makes the facts unreadable.
/// </remarks>
internal static class FactReader
{
    /// <summary>The format of the facts this tool reads: <c>ModuleSource.FactFormat</c> of the module generator.</summary>
    public const int FactFormat = 1;

    /// <summary>The kind of a fact that says the project adds the module that is the subject.</summary>
    public const string ModuleAdded = "module-added";

    private const string _AttributeAssembly = "Headless.Checks";
    private const string _AttributeNamespace = "Headless.Hosting";

    /// <summary>What the assembly at <paramref name="path"/> declares, or <see langword="null"/> when it states no facts.</summary>
    public static DeclaringProject? Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var file = new PEReader(stream);

        return file.HasMetadata ? Read(file.GetMetadataReader()) : null;
    }

    public static DeclaringProject? Read(MetadataReader assembly)
    {
        // The attributes of a fact come from one assembly, so nearly every reference is left out here.
        if (!assembly.IsAssembly || !_CanStateFacts(assembly))
        {
            return null;
        }

        CustomAttribute? manifest = null;
        var stated =
            new List<(
                CustomAttribute Attribute,
                Func<CustomAttributeValue<TypeName?>, IEnumerable<DeclaredFact>> Read
            )>();

        foreach (var handle in assembly.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = assembly.GetCustomAttribute(handle);

            switch (_NameOf(assembly, attribute))
            {
                case "ModuleManifestAttribute":
                    manifest ??= attribute;
                    break;
                case "ModuleFactAttribute":
                    stated.Add((attribute, _ToFact));
                    break;
                case "ModuleFactsAttribute":
                    stated.Add((attribute, _ToFacts));
                    break;
                case "ModuleFactPairsAttribute":
                    stated.Add((attribute, _ToPairs));
                    break;
            }
        }

        if (manifest is not { } head)
        {
            return null;
        }

        var name = assembly.GetString(assembly.GetAssemblyDefinition().Name);
        var values = _Decode(head);
        var format = values is { FixedArguments: [{ Value: int stamp }] } ? (int?)stamp : null;

        if (format is not FactFormat)
        {
            return new DeclaringProject(name, Module: null, [])
            {
                UnreadableFormat = format?.ToString(CultureInfo.InvariantCulture) ?? "unknown",
            };
        }

        return new DeclaringProject(
            name,
            _ValueOf(values!.Value, "Module") as TypeName,
            [.. stated.SelectMany(fact => _Decode(fact.Attribute) is { } decoded ? fact.Read(decoded) : [])]
        );
    }

    private static bool _CanStateFacts(MetadataReader assembly) =>
        assembly.AssemblyReferences.Any(handle =>
            assembly.StringComparer.Equals(assembly.GetAssemblyReference(handle).Name, _AttributeAssembly)
        );

    // The simple name of a class in the namespace of the fact attributes, or null.
    private static string? _NameOf(MetadataReader assembly, CustomAttribute attribute)
    {
        if (
            attribute.Constructor.Kind is not HandleKind.MemberReference
            || assembly.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent
                is not { Kind: HandleKind.TypeReference } parent
        )
        {
            return null;
        }

        var type = assembly.GetTypeReference((TypeReferenceHandle)parent);

        return assembly.StringComparer.Equals(type.Namespace, _AttributeNamespace)
            ? assembly.GetString(type.Name)
            : null;
    }

    private static CustomAttributeValue<TypeName?>? _Decode(CustomAttribute attribute)
    {
        try
        {
            return attribute.DecodeValue(AttributeTypes.Instance);
        }
        catch (BadImageFormatException)
        {
            // A value of a shape this tool does not know, which only a newer package writes.
            return null;
        }
    }

    // Anything about a fact but its kind and its subject may be missing.
    private static IEnumerable<DeclaredFact> _ToFact(CustomAttributeValue<TypeName?> fact) =>
        fact.FixedArguments is [{ Value: string kind }, { Value: TypeName subject }]
            ?
            [
                new DeclaredFact(
                    kind,
                    subject,
                    _ValueOf(fact, "Identity") as string,
                    _ValueOf(fact, "Related") as TypeName,
                    [
                        .. fact
                            .NamedArguments.Where(argument =>
                                argument is { Name: not (null or "Identity" or "Related"), Value: not null }
                            )
                            .OrderBy(argument => argument.Name, StringComparer.Ordinal)
                            .Select(argument => KeyValuePair.Create(argument.Name!, argument.Value!)),
                    ]
                ),
            ]
            : [];

    private static IEnumerable<DeclaredFact> _ToFacts(CustomAttributeValue<TypeName?> facts) =>
        _TypesOf(facts, out var kind)
            .OfType<TypeName>()
            .Select(subject => new DeclaredFact(kind, subject, Identity: null, Related: null, []));

    private static IEnumerable<DeclaredFact> _ToPairs(CustomAttributeValue<TypeName?> facts) =>
        _TypesOf(facts, out var kind)
            .Chunk(2)
            .Where(pair => pair is [not null, _])
            .Select(pair => new DeclaredFact(kind, pair[0]!, Identity: null, pair[1], []));

    private static IEnumerable<TypeName?> _TypesOf(CustomAttributeValue<TypeName?> facts, out string kind)
    {
        if (
            facts.FixedArguments
            is [{ Value: string stated }, { Value: ImmutableArray<CustomAttributeTypedArgument<TypeName?>> types }]
        )
        {
            kind = stated;
            return types.Select(type => type.Value as TypeName);
        }

        kind = "";
        return [];
    }

    private static object? _ValueOf(CustomAttributeValue<TypeName?> attribute, string name) =>
        attribute
            .NamedArguments.FirstOrDefault(argument => string.Equals(argument.Name, name, StringComparison.Ordinal))
            .Value;

    /// <summary>
    /// Tells the decoder what the type of a value is. A <see langword="typeof"/> is the only type that matters here, and it
    /// comes as a name.
    /// </summary>
    private sealed class AttributeTypes : ICustomAttributeTypeProvider<TypeName?>
    {
        private static readonly TypeName _SystemType = TypeName.Parse("System.Type");

        // The default refuses a type with more than 20 parts, which protects a server. Here the compiler wrote the name.
        private static readonly TypeNameParseOptions _AnyLength = new() { MaxNodes = int.MaxValue };

        public static AttributeTypes Instance { get; } = new();

        // A name that is skipped here is a change that the map does not show, so it stops the tool.
        public TypeName? GetTypeFromSerializedName(string? name) =>
            name is null ? null
            : TypeName.TryParse(name, out var type, _AnyLength) ? type
            : throw new InvalidDataException($"A fact names the type '{name}', which is no type name.");

        public TypeName? GetSystemType() => _SystemType;

        public bool IsSystemType(TypeName? type) =>
            string.Equals(type?.FullName, _SystemType.FullName, StringComparison.Ordinal);

        // The constructor of an attribute names System.Type through a reference.
        public TypeName? GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var type = reader.GetTypeReference(handle);

            return TypeName.Parse($"{reader.GetString(type.Namespace)}.{reader.GetString(type.Name)}");
        }

        public TypeName? GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
            null;

        public TypeName? GetPrimitiveType(PrimitiveTypeCode typeCode) => null;

        public TypeName? GetSZArrayType(TypeName? elementType) => elementType?.MakeSZArrayTypeName();

        // The attribute does not say how wide an enum is, and nearly every enum is an int.
        public PrimitiveTypeCode GetUnderlyingEnumType(TypeName? type) => PrimitiveTypeCode.Int32;
    }
}
