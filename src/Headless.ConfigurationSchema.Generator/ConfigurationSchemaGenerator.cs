// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Headless.ConfigurationSchema.Generator;

internal static class ConfigurationSchemaGenerator
{
    internal const string ConfigurationSchemaAttributeMetadataName =
        "Headless.ConfigurationSchema.ConfigurationSchemaAttribute";

    public static void GenerateFile(
        string inputAssemblyPath,
        IReadOnlyList<string> referencePaths,
        IReadOnlyList<string> runtimeReferencePaths,
        string outputPath
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputAssemblyPath);
        ArgumentNullException.ThrowIfNull(referencePaths);
        ArgumentNullException.ThrowIfNull(runtimeReferencePaths);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        var schemaJson = Generate(inputAssemblyPath, referencePaths, runtimeReferencePaths);
        if (schemaJson is null)
        {
            if (File.Exists(outputPath))
            {
                File.Delete(outputPath);
            }

            return;
        }

        var outputDirectory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(outputDirectory))
        {
            Directory.CreateDirectory(outputDirectory);
        }

        if (File.Exists(outputPath))
        {
            var existing = File.ReadAllText(outputPath, Encoding.UTF8);
            if (string.Equals(existing, schemaJson, StringComparison.Ordinal))
            {
                return;
            }
        }

        File.WriteAllText(outputPath, schemaJson, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public static string? Generate(
        string inputAssemblyPath,
        IReadOnlyList<string> referencePaths,
        IReadOnlyList<string> runtimeReferencePaths
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputAssemblyPath);
        ArgumentNullException.ThrowIfNull(referencePaths);
        ArgumentNullException.ThrowIfNull(runtimeReferencePaths);

        if (!File.Exists(inputAssemblyPath))
        {
            throw new FileNotFoundException($"Input assembly not found: '{inputAssemblyPath}'.", inputAssemblyPath);
        }

        var inputReference = _CreateMetadataReference(inputAssemblyPath);
        var metadataReferences = new List<MetadataReference>(referencePaths.Count + 1) { inputReference };

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(inputAssemblyPath) };

        foreach (var referencePath in referencePaths)
        {
            if (string.IsNullOrWhiteSpace(referencePath) || !File.Exists(referencePath))
            {
                continue;
            }

            var fullPath = Path.GetFullPath(referencePath);
            if (seenPaths.Add(fullPath))
            {
                metadataReferences.Add(_CreateMetadataReference(fullPath));
            }
        }

        var compilation = CSharpCompilation.Create(
            assemblyName: "HeadlessConfigurationSchemaGenerator",
            references: metadataReferences
        );

        if (compilation.GetAssemblyOrModuleSymbol(inputReference) is not IAssemblySymbol assemblySymbol)
        {
            throw new InvalidOperationException($"Could not resolve assembly symbol for '{inputAssemblyPath}'.");
        }

        var declarations = _ReadDeclarations(assemblySymbol);
        if (declarations.Count == 0)
        {
            return null;
        }

        using var defaultValues = new DefaultValueExtractor(inputAssemblyPath, runtimeReferencePaths, referencePaths);
        var emitter = new SchemaEmitter(defaultValues);
        var root = emitter.Emit(declarations);

        return _SerializeDeterministically(root);
    }

    private static PortableExecutableReference _CreateMetadataReference(string assemblyPath)
    {
        var xmlDocPath = Path.ChangeExtension(assemblyPath, ".xml");
        DocumentationProvider? docProvider = File.Exists(xmlDocPath)
            ? FileXmlDocumentationProvider.TryLoad(xmlDocPath)
            : null;

        return MetadataReference.CreateFromFile(assemblyPath, documentation: docProvider);
    }

    private sealed class FileXmlDocumentationProvider : DocumentationProvider
    {
        private readonly string _xmlPath;
        private readonly Dictionary<string, string> _members;

        private FileXmlDocumentationProvider(string xmlPath, Dictionary<string, string> members)
        {
            _xmlPath = xmlPath;
            _members = members;
        }

        public static FileXmlDocumentationProvider? TryLoad(string xmlPath)
        {
            try
            {
                var doc = XDocument.Load(xmlPath, LoadOptions.None);
                var membersElement = doc.Root?.Element("members");
                if (membersElement is null)
                {
                    return null;
                }

                var members = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var member in membersElement.Elements("member"))
                {
                    var name = member.Attribute("name")?.Value;
                    if (!string.IsNullOrEmpty(name))
                    {
                        members[name] = member.ToString(SaveOptions.DisableFormatting);
                    }
                }

                return new FileXmlDocumentationProvider(xmlPath, members);
            }
#pragma warning disable ERP022 // Malformed third-party XML doc files must not fail schema generation; omit docs instead.
            catch (Exception)
            {
                return null;
            }
#pragma warning restore ERP022
        }

        protected override string GetDocumentationForSymbol(
            string documentationMemberID,
            CultureInfo preferredCulture,
            CancellationToken cancellationToken = default
        )
        {
            return _members.TryGetValue(documentationMemberID, out var xml) ? xml : string.Empty;
        }

        public override bool Equals(object? obj) =>
            obj is FileXmlDocumentationProvider other
            && string.Equals(_xmlPath, other._xmlPath, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(_xmlPath);
    }

    private static List<ConfigurationSchemaDeclaration> _ReadDeclarations(IAssemblySymbol assemblySymbol)
    {
        var declarations = new List<ConfigurationSchemaDeclaration>();

        foreach (var attribute in assemblySymbol.GetAttributes())
        {
            if (!_IsConfigurationSchemaAttribute(attribute))
            {
                continue;
            }

            if (
                attribute.ConstructorArguments.Length != 2
                || attribute.ConstructorArguments[0].Value is not string sectionPath
                || attribute.ConstructorArguments[1].Value is not INamedTypeSymbol optionsType
            )
            {
                throw new InvalidOperationException(
                    $"Assembly-level '{ConfigurationSchemaAttributeMetadataName}' must provide a section path and an options type."
                );
            }

            declarations.Add(_CreateDeclaration(sectionPath, optionsType, attribute));
        }

        _CollectTypeDeclarations(assemblySymbol.GlobalNamespace, declarations);

        declarations.Sort(
            static (a, b) =>
            {
                var pathCmp = StringComparer.Ordinal.Compare(a.SectionPath, b.SectionPath);
                return pathCmp != 0
                    ? pathCmp
                    : StringComparer.Ordinal.Compare(a.OptionsType.ToDisplayString(), b.OptionsType.ToDisplayString());
            }
        );

        return declarations;
    }

    private static void _CollectTypeDeclarations(
        INamespaceSymbol namespaceSymbol,
        List<ConfigurationSchemaDeclaration> declarations
    )
    {
        foreach (var type in namespaceSymbol.GetTypeMembers())
        {
            _CollectNestedTypeDeclarations(type, declarations);
        }

        foreach (var childNamespace in namespaceSymbol.GetNamespaceMembers())
        {
            _CollectTypeDeclarations(childNamespace, declarations);
        }
    }

    private static void _CollectNestedTypeDeclarations(
        INamedTypeSymbol typeSymbol,
        List<ConfigurationSchemaDeclaration> declarations
    )
    {
        foreach (var attribute in typeSymbol.GetAttributes())
        {
            if (!_IsConfigurationSchemaAttribute(attribute))
            {
                continue;
            }

            string? sectionPath;
            INamedTypeSymbol optionsType;

            if (attribute.ConstructorArguments.Length == 1)
            {
                sectionPath = attribute.ConstructorArguments[0].Value as string;
                optionsType = typeSymbol;
            }
            else if (
                attribute.ConstructorArguments.Length == 2
                && attribute.ConstructorArguments[1].Value is INamedTypeSymbol explicitType
            )
            {
                sectionPath = attribute.ConstructorArguments[0].Value as string;
                optionsType = explicitType;
            }
            else
            {
                throw new InvalidOperationException(
                    $"Attribute '{ConfigurationSchemaAttributeMetadataName}' on '{typeSymbol.ToDisplayString()}' must provide a section path."
                );
            }

            declarations.Add(_CreateDeclaration(sectionPath, optionsType, attribute));
        }

        foreach (var nestedType in typeSymbol.GetTypeMembers())
        {
            _CollectNestedTypeDeclarations(nestedType, declarations);
        }
    }

    private static bool _IsConfigurationSchemaAttribute(AttributeData attribute)
    {
        var attributeName = attribute.AttributeClass?.ToDisplayString();
        return string.Equals(attributeName, ConfigurationSchemaAttributeMetadataName, StringComparison.Ordinal);
    }

    private static ConfigurationSchemaDeclaration _CreateDeclaration(
        string? sectionPath,
        INamedTypeSymbol optionsType,
        AttributeData attribute
    )
    {
        if (string.IsNullOrWhiteSpace(sectionPath))
        {
            throw new InvalidOperationException(
                $"Configuration schema section path for '{optionsType.ToDisplayString()}' must not be empty."
            );
        }

        var allowNamedSections = false;
        var exclusions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var namedArg in attribute.NamedArguments)
        {
            if (
                string.Equals(namedArg.Key, "AllowNamedSections", StringComparison.Ordinal)
                && namedArg.Value.Value is bool allowNamed
            )
            {
                allowNamedSections = allowNamed;
            }
            else if (string.Equals(namedArg.Key, "ExclusionPaths", StringComparison.Ordinal) && !namedArg.Value.IsNull)
            {
                foreach (var item in namedArg.Value.Values)
                {
                    if (item.Value is string excluded && !string.IsNullOrWhiteSpace(excluded))
                    {
                        exclusions.Add(excluded.Trim());
                    }
                }
            }
        }

        return new ConfigurationSchemaDeclaration(sectionPath.Trim(), optionsType, exclusions, allowNamedSections);
    }

    private static string _SerializeDeterministically(JsonObject root)
    {
        using var stream = new MemoryStream();
        using (
            var writer = new Utf8JsonWriter(
                stream,
                new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }
            )
        )
        {
            _WriteNode(writer, root, sortObjectKeys: false);
        }

        var json = Encoding.UTF8.GetString(stream.ToArray()).ReplaceLineEndings("\n");
        return json.EndsWith('\n') ? json : json + "\n";
    }

    private static void _WriteNode(Utf8JsonWriter writer, JsonNode? node, bool sortObjectKeys)
    {
        switch (node)
        {
            case null:
                writer.WriteNullValue();
                break;

            case JsonObject obj:
                writer.WriteStartObject();

                IEnumerable<KeyValuePair<string, JsonNode?>> entries = sortObjectKeys
                    ? obj.OrderBy(static pair => pair.Key, StringComparer.Ordinal)
                    : obj;

                foreach (var (key, value) in entries)
                {
                    writer.WritePropertyName(key);
                    var sortChild =
                        string.Equals(key, "properties", StringComparison.Ordinal)
                        || string.Equals(key, "definitions", StringComparison.Ordinal);
                    _WriteNode(writer, value, sortChild);
                }

                writer.WriteEndObject();
                break;

            case JsonArray array:
                writer.WriteStartArray();
                foreach (var item in array)
                {
                    _WriteNode(writer, item, sortObjectKeys: false);
                }

                writer.WriteEndArray();
                break;

            default:
                node.WriteTo(writer);
                break;
        }
    }
}

internal sealed record ConfigurationSchemaDeclaration(
    string SectionPath,
    INamedTypeSymbol OptionsType,
    IReadOnlySet<string> ExclusionPaths,
    bool AllowNamedSections
);
