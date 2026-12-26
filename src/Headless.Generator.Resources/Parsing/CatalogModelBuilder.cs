// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Generator.Resources.Diagnostics;
using Headless.SourceGenerators;
using Microsoft.CodeAnalysis.CSharp;

namespace Headless.Generator.Resources.Parsing;

internal static class CatalogModelBuilder
{
    private static readonly HashSet<string> _ValidPluralCategories =
    [
        with(StringComparer.Ordinal),
        "zero",
        "one",
        "two",
        "few",
        "many",
        "other",
    ];

    private static readonly string[] _PluralCategoryOrder = ["zero", "one", "two", "few", "many", "other"];

    private static readonly HashSet<string> _MetadataKeys =
    [
        with(StringComparer.Ordinal),
        "$schema",
        "name",
        "prefix",
        "namespace",
        "visibility",
        "separator",
    ];

    private static readonly HashSet<string> _SectionKeys = [with(StringComparer.Ordinal), "errors", "messages", "text"];

    // Reserved as the last level above an errors entry. An entry may still carry one of these names.
    private static readonly Dictionary<string, CatalogErrorKind> _ErrorKinds = new(StringComparer.Ordinal)
    {
        ["invalid_request"] = CatalogErrorKind.InvalidRequest,
        ["validation"] = CatalogErrorKind.Validation,
        ["unauthenticated"] = CatalogErrorKind.Unauthenticated,
        ["forbidden"] = CatalogErrorKind.Forbidden,
        ["not_found"] = CatalogErrorKind.NotFound,
        ["conflict"] = CatalogErrorKind.Conflict,
        ["precondition_failed"] = CatalogErrorKind.PreconditionFailed,
        ["rate_limited"] = CatalogErrorKind.RateLimited,
        ["unavailable"] = CatalogErrorKind.Unavailable,
    };

    public static CatalogBuildResult Build(
        EquatableArray<CatalogFileInput> files,
        ResourceCatalogGlobalOptions globalOptions,
        CompilationEnvironment environment
    )
    {
        var diagnostics = new List<DiagnosticInfo>();
        var catalogs = new List<CatalogEmitModel>();
        var allWireCodes = new List<CatalogWireCodeRegistration>();
        var wireCodeOwners = new Dictionary<string, CatalogWireCodeRegistration>(StringComparer.Ordinal);
        var usedHintNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Group files by (normalized directory, stem).
        var groups = new Dictionary<(string Directory, string Stem), List<ParsedFileEntry>>(GroupKeyComparer.Instance);

        foreach (var file in files)
        {
            if (file.SkipFile)
            {
                continue;
            }

            if (file.Text is null)
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.InvalidJson,
                        Location: null,
                        new[] { Path.GetFileName(file.Path), "File text could not be read." }.ToEquatableArray()
                    )
                );
                continue;
            }

            var effectiveNeutral = string.IsNullOrWhiteSpace(file.NeutralCulture)
                ? globalOptions.NeutralCulture
                : file.NeutralCulture!.Trim();

            var (directory, stem, culture) = SplitFilePath(file.Path, effectiveNeutral);
            var parseResult = JsonCatalogParser.Parse(file.Path, file.Text);
            if (parseResult.Root is null)
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.InvalidJson,
                        parseResult.ErrorLocation,
                        new[]
                        {
                            Path.GetFileName(file.Path),
                            parseResult.ErrorMessage ?? "Invalid JSON.",
                        }.ToEquatableArray()
                    )
                );
                continue;
            }

            var groupKey = (directory, stem);
            if (!groups.TryGetValue(groupKey, out var list))
            {
                list = [];
                groups.Add(groupKey, list);
            }

            list.Add(new ParsedFileEntry(file, culture, parseResult.Root));
        }

        // Process groups in deterministic order.
        foreach (
            var entry in groups
                .OrderBy(g => g.Key.Directory, StringComparer.OrdinalIgnoreCase)
                .ThenBy(g => g.Key.Stem, StringComparer.OrdinalIgnoreCase)
        )
        {
            var groupStem = entry.Key.Stem;
            var groupFiles = entry.Value;

            var neutralCultureSetting = groupFiles
                .Select(f => f.Input.NeutralCulture)
                .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))
                ?.Trim()
                ?? globalOptions.NeutralCulture;

            var neutralFile = groupFiles.Find(f => f.Culture.Length == 0)
                ?? groupFiles.Find(f =>
                    string.Equals(f.Culture, neutralCultureSetting, StringComparison.OrdinalIgnoreCase)
                );

            if (neutralFile is null)
            {
                var firstFile = groupFiles[0];
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.MissingNeutralLocale,
                        firstFile.Root.Location,
                        new[] { groupStem, neutralCultureSetting }.ToEquatableArray()
                    )
                );
                continue;
            }

            var siblings = groupFiles
                .Where(f => !ReferenceEquals(f, neutralFile))
                .OrderByDescending(f => f.Culture.Length)
                .ThenBy(f => f.Culture, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var catalog = _BuildCatalog(
                groupStem,
                neutralFile,
                siblings,
                globalOptions,
                environment,
                usedHintNames,
                allWireCodes,
                wireCodeOwners,
                diagnostics
            );

            if (catalog is not null)
            {
                catalogs.Add(catalog);
            }
        }

        return new CatalogBuildResult(
            catalogs.ToEquatableArray(),
            allWireCodes.ToEquatableArray(),
            diagnostics.ToEquatableArray()
        );
    }

    private static CatalogEmitModel? _BuildCatalog(
        string stem,
        ParsedFileEntry neutralFile,
        List<ParsedFileEntry> siblings,
        ResourceCatalogGlobalOptions globalOptions,
        CompilationEnvironment environment,
        HashSet<string> usedHintNames,
        List<CatalogWireCodeRegistration> allWireCodes,
        Dictionary<string, CatalogWireCodeRegistration> wireCodeOwners,
        List<DiagnosticInfo> diagnostics
    )
    {
        // Check metadata consistency across siblings (learned from Meziantou MFRG0004).
        _CheckSiblingMetadataConsistency(neutralFile, siblings, diagnostics);

        // Read catalog settings from neutral JSON, then MSBuild item metadata, then project defaults.
        var jsonName = _ReadOptionalStringProperty(neutralFile.Root, "name", neutralFile.Input.Path, diagnostics);
        var jsonPrefix = _ReadOptionalStringProperty(neutralFile.Root, "prefix", neutralFile.Input.Path, diagnostics);
        var jsonNamespace = _ReadOptionalStringProperty(
            neutralFile.Root,
            "namespace",
            neutralFile.Input.Path,
            diagnostics
        );
        var jsonVisibility = _ReadOptionalStringProperty(
            neutralFile.Root,
            "visibility",
            neutralFile.Input.Path,
            diagnostics
        );
        var jsonSeparator = _ReadOptionalStringProperty(
            neutralFile.Root,
            "separator",
            neutralFile.Input.Path,
            diagnostics
        );

        _ValidateRootProperties(neutralFile, isNeutral: true, diagnostics);
        foreach (var sibling in siblings)
        {
            _ValidateRootProperties(sibling, isNeutral: false, diagnostics);
        }

        var rawBaseName =
            !string.IsNullOrWhiteSpace(jsonName) ? jsonName!.Trim()
            : !string.IsNullOrWhiteSpace(neutralFile.Input.ClassName) ? neutralFile.Input.ClassName!.Trim()
            : stem;

        var baseName = TemplateParser.ToPascalCase(rawBaseName);
        if (string.IsNullOrEmpty(baseName))
        {
            diagnostics.Add(
                new DiagnosticInfo(
                    DiagnosticDescriptors.CollidingMemberName,
                    neutralFile.Root.Location,
                    new[] { stem, rawBaseName, "Catalog base name produces an empty C# identifier." }.ToEquatableArray()
                )
            );
            return null;
        }

        var prefix =
            jsonPrefix is not null ? jsonPrefix.Trim()
            : neutralFile.Input.Prefix is not null ? neutralFile.Input.Prefix.Trim()
            : TemplateParser.ToSnakeCase(baseName);

        var separator =
            !string.IsNullOrEmpty(jsonSeparator) ? jsonSeparator!
            : !string.IsNullOrEmpty(neutralFile.Input.CodeSeparator) ? neutralFile.Input.CodeSeparator!
            : globalOptions.CodeSeparator;

        var visibilityRaw =
            !string.IsNullOrWhiteSpace(jsonVisibility) ? jsonVisibility!.Trim()
            : !string.IsNullOrWhiteSpace(neutralFile.Input.Visibility) ? neutralFile.Input.Visibility!.Trim()
            : globalOptions.Visibility;

        var visibility = string.Equals(visibilityRaw, "internal", StringComparison.OrdinalIgnoreCase)
            ? "internal"
            : "public";

        var ns = _ComputeNamespace(jsonNamespace, neutralFile.Input, globalOptions, environment.AssemblyName);

        var siblingCultureSet = new HashSet<string>(siblings.Select(s => s.Culture), StringComparer.OrdinalIgnoreCase);

        var errorsSection = _BuildSection(
            CatalogSectionKind.Errors,
            "errors",
            baseName + "Errors",
            ns,
            prefix,
            separator,
            neutralFile,
            siblings,
            siblingCultureSet,
            environment,
            allWireCodes,
            wireCodeOwners,
            diagnostics
        );

        var messagesSection = _BuildSection(
            CatalogSectionKind.Messages,
            "messages",
            baseName + "Messages",
            ns,
            prefix,
            separator,
            neutralFile,
            siblings,
            siblingCultureSet,
            environment,
            allWireCodes,
            wireCodeOwners,
            diagnostics
        );

        var textSection = _BuildSection(
            CatalogSectionKind.Text,
            "text",
            baseName + "Text",
            ns,
            prefix,
            separator,
            neutralFile,
            siblings,
            siblingCultureSet,
            environment,
            allWireCodes,
            wireCodeOwners,
            diagnostics
        );

        if (errorsSection is null && messagesSection is null && textSection is null)
        {
            return null;
        }

        var hintNameBase = _GetUniqueHintName(usedHintNames, ns, baseName);

        return new CatalogEmitModel(
            hintNameBase,
            ns,
            baseName,
            visibility,
            neutralFile.Culture,
            siblings.Select(s => s.Culture).ToEquatableArray(),
            errorsSection,
            messagesSection,
            textSection
        );
    }

    private static CatalogSectionModel? _BuildSection(
        CatalogSectionKind kind,
        string sectionKey,
        string rootClassName,
        string ns,
        string prefix,
        string separator,
        ParsedFileEntry neutralFile,
        List<ParsedFileEntry> siblings,
        HashSet<string> siblingCultureSet,
        CompilationEnvironment environment,
        List<CatalogWireCodeRegistration> allWireCodes,
        Dictionary<string, CatalogWireCodeRegistration> wireCodeOwners,
        List<DiagnosticInfo> diagnostics
    )
    {
        var neutralSection = _GetProperty(neutralFile.Root, sectionKey);
        if (neutralSection is null)
        {
            // Check for orphan section in sibling files.
            foreach (var sibling in siblings)
            {
                var orphan = _GetProperty(sibling.Root, sectionKey);
                if (orphan is not null)
                {
                    diagnostics.Add(
                        new DiagnosticInfo(
                            DiagnosticDescriptors.OrphanLocaleKey,
                            orphan.NameLocation,
                            new[] { sibling.Culture, rootClassName, sectionKey }.ToEquatableArray()
                        )
                    );
                }
            }

            return null;
        }

        if (neutralSection.Value.Kind != JsonNodeKind.Object)
        {
            diagnostics.Add(
                new DiagnosticInfo(
                    DiagnosticDescriptors.InvalidJson,
                    neutralSection.Value.Location,
                    new[]
                    {
                        Path.GetFileName(neutralFile.Input.Path),
                        $"Section '{sectionKey}' must be a JSON object.",
                    }.ToEquatableArray()
                )
            );
            return null;
        }

        if (kind is CatalogSectionKind.Errors or CatalogSectionKind.Messages && !environment.HasHeadlessPrimitives)
        {
            diagnostics.Add(
                new DiagnosticInfo(
                    DiagnosticDescriptors.MissingPrimitivesReference,
                    neutralSection.NameLocation,
                    new[] { rootClassName, sectionKey }.ToEquatableArray()
                )
            );
            return null;
        }

        var siblingSections = new List<(ParsedFileEntry File, JsonNode? Node, bool IsRegionalOverride)>();
        foreach (var sibling in siblings)
        {
            var isRegionalOverride = _IsRegionalOverride(sibling.Culture, siblingCultureSet);
            var prop = _GetProperty(sibling.Root, sectionKey);

            if (prop is not null && prop.Value.Kind != JsonNodeKind.Object)
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.InvalidJson,
                        prop.Value.Location,
                        new[]
                        {
                            Path.GetFileName(sibling.Input.Path),
                            $"Section '{sectionKey}' must be a JSON object.",
                        }.ToEquatableArray()
                    )
                );
                siblingSections.Add((sibling, null, isRegionalOverride));
            }
            else
            {
                siblingSections.Add((sibling, prop?.Value, isRegionalOverride));
            }
        }

        var fullRootCodesType = string.IsNullOrEmpty(ns) ? $"{rootClassName}.Codes" : $"{ns}.{rootClassName}.Codes";
        var firstWireCode = allWireCodes.Count;

        var rootNode = _BuildNode(
            kind,
            rootClassName,
            enclosingClassName: rootClassName,
            codesTypePath: fullRootCodesType,
            keyPathPrefix: sectionKey,
            wireCodePrefix: prefix,
            separator: separator,
            neutralCulture: neutralFile.Culture,
            neutralObject: neutralSection.Value,
            siblingObjects: siblingSections,
            allWireCodes: allWireCodes,
            wireCodeOwners: wireCodeOwners,
            diagnostics: diagnostics,
            isRoot: true
        );

        // Every code this section registered lives under fullRootCodesType; its group drops the namespace and the
        // Codes class so a client can name it after the catalog (OrderErrors, OrderErrors.Payment).
        for (var i = firstWireCode; i < allWireCodes.Count; i++)
        {
            var registration = allWireCodes[i];
            allWireCodes[i] = registration with
            {
                Group = rootClassName + registration.TypeFullName.Substring(fullRootCodesType.Length),
            };
        }

        if (rootNode.Entries.Count == 0 && rootNode.Children.Count == 0)
        {
            return null;
        }

        return new CatalogSectionModel(kind, rootClassName, rootNode);
    }

    private static CatalogNodeModel _BuildNode(
        CatalogSectionKind kind,
        string catalogDisplayName,
        string enclosingClassName,
        string codesTypePath,
        string keyPathPrefix,
        string wireCodePrefix,
        string separator,
        string neutralCulture,
        JsonNode neutralObject,
        List<(ParsedFileEntry File, JsonNode? Node, bool IsRegionalOverride)> siblingObjects,
        List<CatalogWireCodeRegistration> allWireCodes,
        Dictionary<string, CatalogWireCodeRegistration> wireCodeOwners,
        List<DiagnosticInfo> diagnostics,
        bool isRoot
    )
    {
        var entries = new List<CatalogEntryModel>();
        var children = new List<CatalogNodeModel>();
        var usedMembers = new Dictionary<string, string>(StringComparer.Ordinal);
        var neutralKeys = new HashSet<string>(StringComparer.Ordinal);
        var neutralMembers = _ReadNeutralMembers(kind, keyPathPrefix, neutralObject, neutralKeys, diagnostics);

        if (kind == CatalogSectionKind.Errors)
        {
            siblingObjects = _RemoveSiblingKinds(
                keyPathPrefix,
                siblingObjects,
                neutralMembers,
                neutralKeys,
                diagnostics
            );
        }

        foreach (var (prop, neutralPath, errorKind) in neutralMembers)
        {
            // The path every language file shares: a translation has no kind level.
            var keyPath = $"{keyPathPrefix}.{prop.Name}";
            var memberName = TemplateParser.ToPascalCase(prop.Name);

            if (string.IsNullOrEmpty(memberName))
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.CollidingMemberName,
                        prop.NameLocation,
                        new[]
                        {
                            catalogDisplayName,
                            prop.Name,
                            "Key does not produce a valid C# identifier.",
                        }.ToEquatableArray()
                    )
                );
                continue;
            }

            if (
                isRoot
                && kind is CatalogSectionKind.Errors or CatalogSectionKind.Messages
                && string.Equals(memberName, "Codes", StringComparison.Ordinal)
            )
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.CollidingMemberName,
                        prop.NameLocation,
                        new[]
                        {
                            catalogDisplayName,
                            memberName,
                            "'Codes' is reserved for the generated wire-code constants class.",
                        }.ToEquatableArray()
                    )
                );
                continue;
            }

            if (string.Equals(memberName, enclosingClassName, StringComparison.Ordinal))
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.CollidingMemberName,
                        prop.NameLocation,
                        new[]
                        {
                            catalogDisplayName,
                            memberName,
                            $"Member name cannot match its enclosing class '{enclosingClassName}'.",
                        }.ToEquatableArray()
                    )
                );
                continue;
            }

            if (usedMembers.TryGetValue(memberName, out var priorKey))
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.CollidingMemberName,
                        prop.NameLocation,
                        new[] { catalogDisplayName, memberName, $"Conflicts with key '{priorKey}'." }.ToEquatableArray()
                    )
                );
                continue;
            }

            usedMembers.Add(memberName, neutralPath);

            var nextWireCode = string.IsNullOrEmpty(wireCodePrefix)
                ? prop.Name
                : wireCodePrefix + separator + prop.Name;

            if (prop.Value.Kind == JsonNodeKind.String)
            {
                var entry = _BuildStringEntry(
                    kind,
                    catalogDisplayName,
                    memberName,
                    kind == CatalogSectionKind.Text ? null : nextWireCode,
                    codesTypePath,
                    keyPath,
                    neutralCulture,
                    prop,
                    siblingObjects,
                    allWireCodes,
                    wireCodeOwners,
                    diagnostics
                );

                if (entry is not null)
                {
                    entries.Add(entry with { ErrorKind = errorKind });
                }
            }
            else if (prop.Value.Kind == JsonNodeKind.Object && _IsPluralObject(prop.Value))
            {
                var entry = _BuildPluralEntry(
                    kind,
                    catalogDisplayName,
                    memberName,
                    kind == CatalogSectionKind.Text ? null : nextWireCode,
                    codesTypePath,
                    keyPath,
                    neutralCulture,
                    prop,
                    siblingObjects,
                    allWireCodes,
                    wireCodeOwners,
                    diagnostics
                );

                if (entry is not null)
                {
                    entries.Add(entry with { ErrorKind = errorKind });
                }
            }
            else if (prop.Value.Kind == JsonNodeKind.Object)
            {
                var childSiblings = new List<(ParsedFileEntry File, JsonNode? Node, bool IsRegionalOverride)>();
                foreach (var (sibFile, sibNode, isRegional) in siblingObjects)
                {
                    var sibProp = sibNode is null ? null : _GetProperty(sibNode, prop.Name);
                    if (sibProp is not null && sibProp.Value.Kind != JsonNodeKind.Object)
                    {
                        diagnostics.Add(
                            new DiagnosticInfo(
                                DiagnosticDescriptors.InvalidJson,
                                sibProp.Value.Location,
                                new[]
                                {
                                    Path.GetFileName(sibFile.Input.Path),
                                    $"Key '{keyPath}' must be a JSON object matching the neutral catalog.",
                                }.ToEquatableArray()
                            )
                        );
                        childSiblings.Add((sibFile, null, isRegional));
                    }
                    else
                    {
                        childSiblings.Add((sibFile, sibProp?.Value, isRegional));
                    }
                }

                var childNode = _BuildNode(
                    kind,
                    catalogDisplayName,
                    enclosingClassName: memberName,
                    codesTypePath: $"{codesTypePath}.{memberName}",
                    keyPathPrefix: keyPath,
                    wireCodePrefix: nextWireCode,
                    separator: separator,
                    neutralCulture: neutralCulture,
                    neutralObject: prop.Value,
                    siblingObjects: childSiblings,
                    allWireCodes: allWireCodes,
                    wireCodeOwners: wireCodeOwners,
                    diagnostics: diagnostics,
                    isRoot: false
                );

                if (childNode.Entries.Count > 0 || childNode.Children.Count > 0)
                {
                    children.Add(childNode);
                }
            }
            else
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.InvalidJson,
                        prop.Value.Location,
                        new[]
                        {
                            catalogDisplayName,
                            (kind, errorKind) switch
                            {
                                (_, not null) => $"Key '{neutralPath}' must be a string or plural object.",
                                (CatalogSectionKind.Errors, _) =>
                                    $"Key '{neutralPath}' must be a JSON object: an error kind or a group.",
                                _ => $"Key '{neutralPath}' must be a string, plural object, or nested object.",
                            },
                        }.ToEquatableArray()
                    )
                );
            }
        }

        // Report orphan keys in sibling files.
        foreach (var (sibFile, sibNode, _) in siblingObjects)
        {
            if (sibNode?.Properties is null)
            {
                continue;
            }

            foreach (var sibProp in sibNode.Properties)
            {
                if (!neutralKeys.Contains(sibProp.Name))
                {
                    diagnostics.Add(
                        new DiagnosticInfo(
                            DiagnosticDescriptors.OrphanLocaleKey,
                            sibProp.NameLocation,
                            new[]
                            {
                                sibFile.Culture,
                                catalogDisplayName,
                                $"{keyPathPrefix}.{sibProp.Name}",
                            }.ToEquatableArray()
                        )
                    );
                }
            }
        }

        return new CatalogNodeModel(enclosingClassName, entries.ToEquatableArray(), children.ToEquatableArray());
    }

    /// <summary>
    /// Lists the entries and groups one neutral object declares. In <c>errors</c> an entry sits one level deeper, under
    /// its kind, so the kind reaches neither the generated member nor the wire code.
    /// </summary>
    /// <param name="neutralKeys">Receives every declared name, rejected ones included, so a translation of a rejected
    /// entry is not also reported as an orphan.</param>
    private static List<(JsonProperty Property, string Path, CatalogErrorKind? ErrorKind)> _ReadNeutralMembers(
        CatalogSectionKind kind,
        string keyPathPrefix,
        JsonNode neutralObject,
        HashSet<string> neutralKeys,
        List<DiagnosticInfo> diagnostics
    )
    {
        var members = new List<(JsonProperty Property, string Path, CatalogErrorKind? ErrorKind)>();

        foreach (var prop in neutralObject.Properties ?? [])
        {
            var path = $"{keyPathPrefix}.{prop.Name}";

            if (kind == CatalogSectionKind.Errors && _IsEntry(prop.Value))
            {
                neutralKeys.Add(prop.Name);
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.MissingErrorKind,
                        prop.NameLocation,
                        new[] { path, string.Join(", ", _ErrorKinds.Keys) }.ToEquatableArray()
                    )
                );
                continue;
            }

            if (
                kind != CatalogSectionKind.Errors
                || prop.Value.Kind != JsonNodeKind.Object
                || !_ErrorKinds.TryGetValue(prop.Name, out var errorKind)
            )
            {
                neutralKeys.Add(prop.Name);
                members.Add((prop, path, ErrorKind: null));

                if (kind == CatalogSectionKind.Errors)
                {
                    // An entry directly in a group usually means the group is a misspelled kind, and a correct
                    // translation then holds that entry at this level.
                    neutralKeys.UnionWith(
                        (prop.Value.Properties ?? []).Where(p => _IsEntry(p.Value)).Select(p => p.Name)
                    );
                }

                continue;
            }

            foreach (var entry in prop.Value.Properties ?? [])
            {
                neutralKeys.Add(entry.Name);
                var entryPath = $"{path}.{entry.Name}";

                if (entry.Value.Kind == JsonNodeKind.Object && !_IsPluralObject(entry.Value))
                {
                    diagnostics.Add(
                        new DiagnosticInfo(
                            DiagnosticDescriptors.ErrorKindUsedAsGroup,
                            entry.NameLocation,
                            new[] { prop.Name, entryPath }.ToEquatableArray()
                        )
                    );

                    // A correct translation of a kind inside a kind holds the entries at this level.
                    neutralKeys.UnionWith((entry.Value.Properties ?? []).Select(p => p.Name));
                    continue;
                }

                members.Add((entry, entryPath, errorKind));
            }
        }

        return members;
    }

    /// <summary>
    /// Reports each kind level in a translation and lifts what it holds, so the author gets one error that names the
    /// fix instead of a missing key and an orphan key per entry.
    /// </summary>
    private static List<(ParsedFileEntry File, JsonNode? Node, bool IsRegionalOverride)> _RemoveSiblingKinds(
        string keyPathPrefix,
        List<(ParsedFileEntry File, JsonNode? Node, bool IsRegionalOverride)> siblingObjects,
        List<(JsonProperty Property, string Path, CatalogErrorKind? ErrorKind)> neutralMembers,
        HashSet<string> neutralKeys,
        List<DiagnosticInfo> diagnostics
    )
    {
        // A translated plural entry may omit "$plural", so a plural entry named like a kind is told from a kind level by
        // the neutral catalog and by what it holds: a kind level holds a declared entry or an object. Anything else is
        // left to the plural check, which names a misspelled or missing category.
        bool isKindLevel(JsonProperty prop) =>
            _ErrorKinds.ContainsKey(prop.Name)
            && prop.Value.Kind == JsonNodeKind.Object
            && !_IsPluralObject(prop.Value)
            && !neutralMembers.Exists(m =>
                string.Equals(m.Property.Name, prop.Name, StringComparison.Ordinal)
                && _IsPluralObject(m.Property.Value)
                && prop.Value.Properties?.Exists(child =>
                    child.Value.Kind == JsonNodeKind.Object
                    || (neutralKeys.Contains(child.Name) && !_ValidPluralCategories.Contains(child.Name))
                )
                    is not true
            );

        var result = new List<(ParsedFileEntry File, JsonNode? Node, bool IsRegionalOverride)>(siblingObjects.Count);

        foreach (var sibling in siblingObjects)
        {
            var (file, node, isRegionalOverride) = sibling;
            if (node?.Properties is null || !node.Properties.Exists(isKindLevel))
            {
                result.Add(sibling);
                continue;
            }

            var lifted = new List<JsonProperty>();
            foreach (var prop in node.Properties)
            {
                if (!isKindLevel(prop))
                {
                    lifted.Add(prop);
                    continue;
                }

                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.ErrorKindInTranslation,
                        prop.NameLocation,
                        new[] { file.Culture, $"{keyPathPrefix}.{prop.Name}", keyPathPrefix }.ToEquatableArray()
                    )
                );
                lifted.AddRange(prop.Value.Properties ?? []);
            }

            result.Add(
                (file, new JsonNode(JsonNodeKind.Object, node.Location, properties: lifted), isRegionalOverride)
            );
        }

        return result;
    }

    private static CatalogEntryModel? _BuildStringEntry(
        CatalogSectionKind kind,
        string catalogDisplayName,
        string memberName,
        string? wireCode,
        string codesTypePath,
        string keyPath,
        string neutralCulture,
        JsonProperty neutralProp,
        List<(ParsedFileEntry File, JsonNode? Node, bool IsRegionalOverride)> siblingObjects,
        List<CatalogWireCodeRegistration> allWireCodes,
        Dictionary<string, CatalogWireCodeRegistration> wireCodeOwners,
        List<DiagnosticInfo> diagnostics
    )
    {
        var neutralText = neutralProp.Value.StringValue ?? string.Empty;
        var neutralLocaleLabel = neutralCulture.Length == 0 ? "neutral" : neutralCulture;

        if (string.IsNullOrWhiteSpace(neutralText))
        {
            diagnostics.Add(
                new DiagnosticInfo(
                    DiagnosticDescriptors.EmptyTranslationValue,
                    neutralProp.Value.Location,
                    new[] { keyPath, neutralLocaleLabel }.ToEquatableArray()
                )
            );
        }

        var allowParamCapture = kind == CatalogSectionKind.Errors;
        var neutralParsed = TemplateParser.Parse(neutralText, allowParamCapture);
        if (neutralParsed.InvalidParamOutsideErrors is not null)
        {
            diagnostics.Add(
                new DiagnosticInfo(
                    DiagnosticDescriptors.ParamPlaceholderOutsideErrors,
                    neutralProp.Value.Location,
                    new[] { neutralParsed.InvalidParamOutsideErrors, keyPath, neutralLocaleLabel }.ToEquatableArray()
                )
            );
            return null;
        }

        if (neutralParsed.Template is null)
        {
            diagnostics.Add(
                new DiagnosticInfo(
                    DiagnosticDescriptors.InvalidPlaceholder,
                    neutralProp.Value.Location,
                    new[]
                    {
                        keyPath,
                        neutralLocaleLabel,
                        neutralParsed.ErrorMessage ?? "Invalid placeholder.",
                    }.ToEquatableArray()
                )
            );
            return null;
        }

        if (wireCode is not null)
        {
            _RegisterWireCode(
                wireCode,
                kind,
                codesTypePath,
                memberName,
                neutralProp.NameLocation,
                allWireCodes,
                wireCodeOwners,
                diagnostics
            );
        }

        var localeTemplates = new List<LocaleTemplateModel>();
        var neutralParams = neutralParsed.Template.Parameters;

        foreach (var (sibFile, sibNode, isRegionalOverride) in siblingObjects)
        {
            var sibProp = sibNode is null ? null : _GetProperty(sibNode, neutralProp.Name);
            if (sibProp is null)
            {
                if (!isRegionalOverride)
                {
                    diagnostics.Add(
                        new DiagnosticInfo(
                            DiagnosticDescriptors.MissingLocaleKey,
                            sibNode?.Location ?? sibFile.Root.Location,
                            new[] { sibFile.Culture, catalogDisplayName, keyPath }.ToEquatableArray()
                        )
                    );
                }

                continue;
            }

            if (sibProp.Value.Kind != JsonNodeKind.String)
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.InvalidJson,
                        sibProp.Value.Location,
                        new[]
                        {
                            Path.GetFileName(sibFile.Input.Path),
                            $"Key '{keyPath}' must be a string matching the neutral catalog.",
                        }.ToEquatableArray()
                    )
                );
                continue;
            }

            var sibText = sibProp.Value.StringValue ?? string.Empty;
            if (string.IsNullOrWhiteSpace(sibText))
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.EmptyTranslationValue,
                        sibProp.Value.Location,
                        new[] { keyPath, sibFile.Culture }.ToEquatableArray()
                    )
                );
            }

            var sibParsed = TemplateParser.Parse(sibText, allowParamCapture);
            if (sibParsed.InvalidParamOutsideErrors is not null)
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.ParamPlaceholderOutsideErrors,
                        sibProp.Value.Location,
                        new[] { sibParsed.InvalidParamOutsideErrors, keyPath, sibFile.Culture }.ToEquatableArray()
                    )
                );
                continue;
            }

            if (sibParsed.Template is null)
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.InvalidPlaceholder,
                        sibProp.Value.Location,
                        new[]
                        {
                            keyPath,
                            sibFile.Culture,
                            sibParsed.ErrorMessage ?? "Invalid placeholder.",
                        }.ToEquatableArray()
                    )
                );
                continue;
            }

            var mismatch = _CheckPlaceholderParity(neutralParams, sibParsed.Template.Parameters);
            if (mismatch is not null)
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.PlaceholderMismatch,
                        sibProp.Value.Location,
                        new[] { sibFile.Culture, keyPath, mismatch }.ToEquatableArray()
                    )
                );
                continue;
            }

            localeTemplates.Add(
                new LocaleTemplateModel(
                    sibFile.Culture,
                    IsNeutral: false,
                    sibParsed.Template,
                    EquatableArray<PluralFormTemplateModel>.Empty
                )
            );
        }

        localeTemplates.Add(
            new LocaleTemplateModel(
                neutralCulture,
                IsNeutral: true,
                neutralParsed.Template,
                EquatableArray<PluralFormTemplateModel>.Empty
            )
        );

        return new CatalogEntryModel(
            memberName,
            wireCode,
            neutralText,
            neutralParams,
            localeTemplates.ToEquatableArray(),
            IsPlural: false,
            PluralParameterName: null
        );
    }

    private static CatalogEntryModel? _BuildPluralEntry(
        CatalogSectionKind kind,
        string catalogDisplayName,
        string memberName,
        string? wireCode,
        string codesTypePath,
        string keyPath,
        string neutralCulture,
        JsonProperty neutralProp,
        List<(ParsedFileEntry File, JsonNode? Node, bool IsRegionalOverride)> siblingObjects,
        List<CatalogWireCodeRegistration> allWireCodes,
        Dictionary<string, CatalogWireCodeRegistration> wireCodeOwners,
        List<DiagnosticInfo> diagnostics
    )
    {
        var neutralLocaleLabel = neutralCulture.Length == 0 ? "neutral" : neutralCulture;
        var allowParamCapture = kind == CatalogSectionKind.Errors;

        var pluralDeclProp = _GetProperty(neutralProp.Value, "$plural")!;
        if (
            pluralDeclProp.Value.Kind != JsonNodeKind.String
            || string.IsNullOrWhiteSpace(pluralDeclProp.Value.StringValue)
        )
        {
            diagnostics.Add(
                new DiagnosticInfo(
                    DiagnosticDescriptors.InvalidPluralEntry,
                    pluralDeclProp.Value.Location,
                    new[]
                    {
                        keyPath,
                        neutralLocaleLabel,
                        "'$plural' must be a non-empty parameter name string.",
                    }.ToEquatableArray()
                )
            );
            return null;
        }

        var rawPluralParam = pluralDeclProp.Value.StringValue!.Trim();
        var pluralIsParam = rawPluralParam.StartsWith("@", StringComparison.Ordinal);
        if (pluralIsParam)
        {
            rawPluralParam = rawPluralParam.Substring(1);
            if (!allowParamCapture)
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.ParamPlaceholderOutsideErrors,
                        pluralDeclProp.Value.Location,
                        new[] { rawPluralParam, keyPath, neutralLocaleLabel }.ToEquatableArray()
                    )
                );
                return null;
            }
        }

        if (!TemplateParser.IsValidPlaceholderIdentifier(rawPluralParam))
        {
            diagnostics.Add(
                new DiagnosticInfo(
                    DiagnosticDescriptors.InvalidPluralEntry,
                    pluralDeclProp.Value.Location,
                    new[]
                    {
                        keyPath,
                        neutralLocaleLabel,
                        $"'$plural' value '{rawPluralParam}' is not a valid identifier.",
                    }.ToEquatableArray()
                )
            );
            return null;
        }

        var pluralParamName = TemplateParser.ToCamelCase(rawPluralParam);
        var neutralForms = _ParsePluralForms(
            neutralProp.Value,
            keyPath,
            neutralLocaleLabel,
            pluralParamName,
            pluralIsParam,
            allowParamCapture,
            expectedPluralParamName: pluralParamName,
            diagnostics
        );

        if (neutralForms is null)
        {
            return null;
        }

        // Build unified parameter list: plural count parameter first, then any additional placeholders found across neutral forms.
        var paramList = new List<CatalogParameterModel>();
        var paramMap = new Dictionary<string, CatalogParameterModel>(StringComparer.Ordinal);

        var countParam = new CatalogParameterModel(
            pluralParamName,
            TemplateParser.EscapeParameterName(pluralParamName),
            "T" + TemplateParser.ToPascalCase(pluralParamName),
            IsParam: pluralIsParam,
            IsPluralCount: true
        );
        paramList.Add(countParam);
        paramMap.Add(pluralParamName, countParam);

        foreach (var form in neutralForms)
        {
            foreach (var p in form.Template.Parameters)
            {
                if (paramMap.TryGetValue(p.Name, out var existing))
                {
                    if (existing.IsParam != p.IsParam)
                    {
                        if (existing.IsPluralCount && p.IsParam)
                        {
                            // Upgrade countParam to IsParam=true if referenced with {@count} in a form.
                            var updated = existing with { IsParam = true };
                            paramList[0] = updated;
                            paramMap[p.Name] = updated;
                        }
                        else if (!existing.IsPluralCount)
                        {
                            diagnostics.Add(
                                new DiagnosticInfo(
                                    DiagnosticDescriptors.PlaceholderMismatch,
                                    neutralProp.Value.Location,
                                    new[]
                                    {
                                        neutralLocaleLabel,
                                        keyPath,
                                        $"Placeholder '{p.Name}' mixes '{{@{p.Name}}}' and '{{{p.Name}}}' across plural forms.",
                                    }.ToEquatableArray()
                                )
                            );
                            return null;
                        }
                    }
                }
                else
                {
                    paramList.Add(p);
                    paramMap.Add(p.Name, p);
                }
            }
        }

        if (wireCode is not null)
        {
            _RegisterWireCode(
                wireCode,
                kind,
                codesTypePath,
                memberName,
                neutralProp.NameLocation,
                allWireCodes,
                wireCodeOwners,
                diagnostics
            );
        }

        var expectedParams = paramList.ToEquatableArray();
        var localeTemplates = new List<LocaleTemplateModel>();

        foreach (var (sibFile, sibNode, isRegionalOverride) in siblingObjects)
        {
            var sibProp = sibNode is null ? null : _GetProperty(sibNode, neutralProp.Name);
            if (sibProp is null)
            {
                if (!isRegionalOverride)
                {
                    diagnostics.Add(
                        new DiagnosticInfo(
                            DiagnosticDescriptors.MissingLocaleKey,
                            sibNode?.Location ?? sibFile.Root.Location,
                            new[] { sibFile.Culture, catalogDisplayName, keyPath }.ToEquatableArray()
                        )
                    );
                }

                continue;
            }

            if (sibProp.Value.Kind != JsonNodeKind.Object)
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.InvalidPluralEntry,
                        sibProp.Value.Location,
                        new[]
                        {
                            keyPath,
                            sibFile.Culture,
                            "Sibling locale must define a plural object matching the neutral catalog.",
                        }.ToEquatableArray()
                    )
                );
                continue;
            }

            var sibForms = _ParsePluralForms(
                sibProp.Value,
                keyPath,
                sibFile.Culture,
                pluralParamName,
                paramList[0].IsParam,
                allowParamCapture,
                expectedPluralParamName: pluralParamName,
                diagnostics
            );

            if (sibForms is null)
            {
                continue;
            }

            if (
                !_MatchesNeutralParameters(
                    sibForms,
                    sibProp.Value.Location,
                    sibFile.Culture,
                    keyPath,
                    paramMap,
                    diagnostics
                )
            )
            {
                continue;
            }

            localeTemplates.Add(
                new LocaleTemplateModel(
                    sibFile.Culture,
                    IsNeutral: false,
                    SingleTemplate: null,
                    sibForms.ToEquatableArray()
                )
            );
        }

        localeTemplates.Add(
            new LocaleTemplateModel(
                neutralCulture,
                IsNeutral: true,
                SingleTemplate: null,
                neutralForms.ToEquatableArray()
            )
        );

        var otherText = neutralForms
            .First(f => string.Equals(f.Category, "other", StringComparison.Ordinal))
            .Template.RawText;

        return new CatalogEntryModel(
            memberName,
            wireCode,
            otherText,
            expectedParams,
            localeTemplates.ToEquatableArray(),
            IsPlural: true,
            PluralParameterName: pluralParamName
        );
    }

    /// <summary>Reports the first placeholder of a sibling's plural forms that the neutral catalog does not declare the same way.</summary>
    private static bool _MatchesNeutralParameters(
        List<PluralFormTemplateModel> siblingForms,
        LocationInfo location,
        string culture,
        string keyPath,
        Dictionary<string, CatalogParameterModel> neutralParameters,
        List<DiagnosticInfo> diagnostics
    )
    {
        foreach (var form in siblingForms)
        {
            foreach (var p in form.Template.Parameters)
            {
                string mismatch;
                if (!neutralParameters.TryGetValue(p.Name, out var expected))
                {
                    mismatch = $"Unexpected placeholder '{{{p.Name}}}' in plural form '{form.Category}'.";
                }
                else if (expected.IsParam != p.IsParam && !(expected.IsPluralCount && !p.IsParam))
                {
                    mismatch = $"Placeholder '{p.Name}' capture ('@') does not match the neutral catalog.";
                }
                else
                {
                    continue;
                }

                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.PlaceholderMismatch,
                        location,
                        new[] { culture, keyPath, mismatch }.ToEquatableArray()
                    )
                );
                return false;
            }
        }

        return true;
    }

    private static List<PluralFormTemplateModel>? _ParsePluralForms(
        JsonNode pluralObject,
        string keyPath,
        string localeLabel,
        string pluralParamName,
        bool pluralIsParam,
        bool allowParamCapture,
        string expectedPluralParamName,
        List<DiagnosticInfo> diagnostics
    )
    {
        var formsByCategory = new Dictionary<string, ParsedTemplateModel>(StringComparer.Ordinal);
        var hasError = false;

        foreach (var prop in pluralObject.Properties ?? [])
        {
            if (string.Equals(prop.Name, "$plural", StringComparison.Ordinal))
            {
                if (prop.Value.Kind == JsonNodeKind.String)
                {
                    var declared = prop.Value.StringValue!.Trim().TrimStart('@');
                    var declaredCamel = TemplateParser.ToCamelCase(declared);
                    if (!string.Equals(declaredCamel, expectedPluralParamName, StringComparison.Ordinal))
                    {
                        diagnostics.Add(
                            new DiagnosticInfo(
                                DiagnosticDescriptors.PlaceholderMismatch,
                                prop.Value.Location,
                                new[]
                                {
                                    localeLabel,
                                    keyPath,
                                    $"'$plural' parameter '{declared}' does not match neutral '{expectedPluralParamName}'.",
                                }.ToEquatableArray()
                            )
                        );
                        hasError = true;
                    }
                }

                continue;
            }

            if (!_ValidPluralCategories.Contains(prop.Name))
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.InvalidPluralEntry,
                        prop.NameLocation,
                        new[]
                        {
                            keyPath,
                            localeLabel,
                            $"Unknown CLDR plural category '{prop.Name}'; allowed categories are zero, one, two, few, many, other.",
                        }.ToEquatableArray()
                    )
                );
                hasError = true;
                continue;
            }

            if (prop.Value.Kind != JsonNodeKind.String)
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.InvalidPluralEntry,
                        prop.Value.Location,
                        new[]
                        {
                            keyPath,
                            localeLabel,
                            $"Plural category '{prop.Name}' must have a string value.",
                        }.ToEquatableArray()
                    )
                );
                hasError = true;
                continue;
            }

            var text = prop.Value.StringValue ?? string.Empty;
            if (string.IsNullOrWhiteSpace(text))
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.EmptyTranslationValue,
                        prop.Value.Location,
                        new[] { $"{keyPath}.{prop.Name}", localeLabel }.ToEquatableArray()
                    )
                );
            }

            var parsed = TemplateParser.Parse(text, allowParamCapture, pluralParamName);
            if (parsed.InvalidParamOutsideErrors is not null)
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.ParamPlaceholderOutsideErrors,
                        prop.Value.Location,
                        new[]
                        {
                            parsed.InvalidParamOutsideErrors,
                            $"{keyPath}.{prop.Name}",
                            localeLabel,
                        }.ToEquatableArray()
                    )
                );
                hasError = true;
                continue;
            }

            if (parsed.Template is null)
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.InvalidPlaceholder,
                        prop.Value.Location,
                        new[]
                        {
                            $"{keyPath}.{prop.Name}",
                            localeLabel,
                            parsed.ErrorMessage ?? "Invalid placeholder.",
                        }.ToEquatableArray()
                    )
                );
                hasError = true;
                continue;
            }

            // Preserve pluralIsParam on count parameter if declared on $plural.
            var template = parsed.Template;
            if (pluralIsParam && template.Parameters.Any(p => p.IsPluralCount && !p.IsParam))
            {
                template = template with
                {
                    Parameters = template
                        .Parameters.Select(p => p.IsPluralCount ? p with { IsParam = true } : p)
                        .ToEquatableArray(),
                };
            }

            formsByCategory[prop.Name] = template;
        }

        if (!formsByCategory.ContainsKey("other"))
        {
            diagnostics.Add(
                new DiagnosticInfo(
                    DiagnosticDescriptors.InvalidPluralEntry,
                    pluralObject.Location,
                    new[]
                    {
                        keyPath,
                        localeLabel,
                        "Plural entry must define the required 'other' fallback category.",
                    }.ToEquatableArray()
                )
            );
            return null;
        }

        if (hasError)
        {
            return null;
        }

        var ordered = new List<PluralFormTemplateModel>(formsByCategory.Count);
        foreach (var category in _PluralCategoryOrder)
        {
            if (formsByCategory.TryGetValue(category, out var tmpl))
            {
                ordered.Add(new PluralFormTemplateModel(category, tmpl));
            }
        }

        return ordered;
    }

    private static string? _CheckPlaceholderParity(
        EquatableArray<CatalogParameterModel> neutral,
        EquatableArray<CatalogParameterModel> localized
    )
    {
        var neutralByName = neutral.ToDictionary(p => p.Name, StringComparer.Ordinal);
        var localizedByName = localized.ToDictionary(p => p.Name, StringComparer.Ordinal);

        foreach (var p in neutral)
        {
            if (!localizedByName.TryGetValue(p.Name, out var loc))
            {
                return $"missing placeholder '{{{p.Name}}}'";
            }

            if (p.IsParam != loc.IsParam)
            {
                return p.IsParam
                    ? $"placeholder '{{{p.Name}}}' must use '{{@{p.Name}}}' to match neutral"
                    : $"placeholder '{{@{p.Name}}}' must use '{{{p.Name}}}' without '@' to match neutral";
            }
        }

        foreach (var loc in localized)
        {
            if (!neutralByName.ContainsKey(loc.Name))
            {
                return $"unexpected placeholder '{{{loc.Name}}}' not present in neutral";
            }
        }

        return null;
    }

    private static void _RegisterWireCode(
        string wireCode,
        CatalogSectionKind kind,
        string codesTypePath,
        string constantName,
        LocationInfo? location,
        List<CatalogWireCodeRegistration> allWireCodes,
        Dictionary<string, CatalogWireCodeRegistration> wireCodeOwners,
        List<DiagnosticInfo> diagnostics
    )
    {
        var registration = new CatalogWireCodeRegistration(wireCode, kind, codesTypePath, constantName, location);

        if (wireCodeOwners.TryGetValue(wireCode, out var existing))
        {
            diagnostics.Add(
                new DiagnosticInfo(
                    DiagnosticDescriptors.DuplicateWireCode,
                    location,
                    new[]
                    {
                        wireCode,
                        $"{existing.TypeFullName}.{existing.ConstantName}",
                        $"{codesTypePath}.{constantName}",
                    }.ToEquatableArray()
                )
            );
            return;
        }

        wireCodeOwners.Add(wireCode, registration);
        allWireCodes.Add(registration);
    }

    private static void _CheckSiblingMetadataConsistency(
        ParsedFileEntry neutralFile,
        List<ParsedFileEntry> siblings,
        List<DiagnosticInfo> diagnostics
    )
    {
        foreach (var sibling in siblings)
        {
            _CheckMetadataField(
                sibling,
                "Namespace",
                neutralFile.Input.Namespace,
                sibling.Input.Namespace,
                diagnostics
            );
            _CheckMetadataField(
                sibling,
                "ClassName",
                neutralFile.Input.ClassName,
                sibling.Input.ClassName,
                diagnostics
            );
            _CheckMetadataField(sibling, "Prefix", neutralFile.Input.Prefix, sibling.Input.Prefix, diagnostics);
            _CheckMetadataField(
                sibling,
                "Visibility",
                neutralFile.Input.Visibility,
                sibling.Input.Visibility,
                diagnostics
            );
            _CheckMetadataField(
                sibling,
                "CodeSeparator",
                neutralFile.Input.CodeSeparator,
                sibling.Input.CodeSeparator,
                diagnostics
            );
        }
    }

    private static void _CheckMetadataField(
        ParsedFileEntry sibling,
        string propertyName,
        string? neutralValue,
        string? siblingValue,
        List<DiagnosticInfo> diagnostics
    )
    {
        if (string.IsNullOrWhiteSpace(siblingValue))
        {
            return;
        }

        if (!string.Equals(neutralValue?.Trim(), siblingValue!.Trim(), StringComparison.Ordinal))
        {
            diagnostics.Add(
                new DiagnosticInfo(
                    DiagnosticDescriptors.InconsistentMetadata,
                    sibling.Root.Location,
                    new[]
                    {
                        Path.GetFileName(sibling.Input.Path),
                        propertyName,
                        siblingValue.Trim(),
                        neutralValue?.Trim() ?? "(default)",
                    }.ToEquatableArray()
                )
            );
        }
    }

    private static void _ValidateRootProperties(ParsedFileEntry file, bool isNeutral, List<DiagnosticInfo> diagnostics)
    {
        foreach (var prop in file.Root.Properties ?? [])
        {
            if (_SectionKeys.Contains(prop.Name) || _MetadataKeys.Contains(prop.Name))
            {
                continue;
            }

            diagnostics.Add(
                new DiagnosticInfo(
                    isNeutral ? DiagnosticDescriptors.InvalidJson : DiagnosticDescriptors.OrphanLocaleKey,
                    prop.NameLocation,
                    isNeutral
                        ? new[]
                        {
                            Path.GetFileName(file.Input.Path),
                            $"Unknown root property '{prop.Name}'; expected errors, messages, text, name, prefix, namespace, visibility, or separator.",
                        }.ToEquatableArray()
                        : new[] { file.Culture, Path.GetFileName(file.Input.Path), prop.Name }.ToEquatableArray()
                )
            );
        }
    }

    private static string? _ReadOptionalStringProperty(
        JsonNode root,
        string name,
        string filePath,
        List<DiagnosticInfo> diagnostics
    )
    {
        var prop = _GetProperty(root, name);
        if (prop is null)
        {
            return null;
        }

        if (prop.Value.Kind != JsonNodeKind.String)
        {
            diagnostics.Add(
                new DiagnosticInfo(
                    DiagnosticDescriptors.InvalidJson,
                    prop.Value.Location,
                    new[] { Path.GetFileName(filePath), $"Property '{name}' must be a string." }.ToEquatableArray()
                )
            );
            return null;
        }

        return prop.Value.StringValue;
    }

    private static bool _IsEntry(JsonNode node)
    {
        return node.Kind == JsonNodeKind.String || (node.Kind == JsonNodeKind.Object && _IsPluralObject(node));
    }

    private static bool _IsPluralObject(JsonNode node)
    {
        return _GetProperty(node, "$plural") is not null;
    }

    private static bool _IsRegionalOverride(string culture, HashSet<string> siblingCultureSet)
    {
        var dash = culture.LastIndexOf('-');
        while (dash > 0)
        {
            var parent = culture.Substring(0, dash);
            if (siblingCultureSet.Contains(parent))
            {
                return true;
            }

            dash = parent.LastIndexOf('-');
        }

        return false;
    }

    private static JsonProperty? _GetProperty(JsonNode node, string name)
    {
        if (node.Properties is null)
        {
            return null;
        }

        foreach (var prop in node.Properties)
        {
            if (string.Equals(prop.Name, name, StringComparison.Ordinal))
            {
                return prop;
            }
        }

        return null;
    }

    private static string _ComputeNamespace(
        string? jsonNamespace,
        CatalogFileInput file,
        ResourceCatalogGlobalOptions globalOptions,
        string assemblyName
    )
    {
        if (!string.IsNullOrWhiteSpace(jsonNamespace))
        {
            return NamespaceName.From(jsonNamespace!.Trim());
        }

        if (!string.IsNullOrWhiteSpace(file.Namespace))
        {
            return NamespaceName.From(file.Namespace!.Trim());
        }

        var rootNs = !string.IsNullOrWhiteSpace(globalOptions.RootNamespace)
            ? globalOptions.RootNamespace.Trim()
            : assemblyName;

        var relativeDir = _ComputeRelativeDirectory(file, globalOptions.ProjectDir);
        if (string.IsNullOrWhiteSpace(relativeDir))
        {
            return NamespaceName.From(rootNs);
        }

        var suffix = relativeDir.Replace('\\', '.').Replace('/', '.').Trim('.');
        return string.IsNullOrEmpty(suffix)
            ? NamespaceName.From(rootNs)
            : NamespaceName.From(string.IsNullOrEmpty(rootNs) ? suffix : $"{rootNs}.{suffix}");
    }

    private static string _ComputeRelativeDirectory(CatalogFileInput file, string projectDir)
    {
        if (!string.IsNullOrWhiteSpace(file.Link))
        {
            return Path.GetDirectoryName(file.Link!.Replace('\\', '/')) ?? string.Empty;
        }

        var normalizedFile = file.Path.Replace('\\', '/');
        var fileDir = Path.GetDirectoryName(normalizedFile)?.Replace('\\', '/') ?? string.Empty;

        if (string.IsNullOrWhiteSpace(projectDir))
        {
            return string.Empty;
        }

        var normalizedProjectDir = projectDir.Replace('\\', '/').TrimEnd('/');
        if (
            fileDir.StartsWith(normalizedProjectDir, StringComparison.OrdinalIgnoreCase)
            && (fileDir.Length == normalizedProjectDir.Length || fileDir[normalizedProjectDir.Length] == '/')
        )
        {
            return fileDir.Substring(normalizedProjectDir.Length).Trim('/');
        }

        return string.Empty;
    }

    private static string _GetUniqueHintName(HashSet<string> used, string ns, string baseName)
    {
        var candidate = string.IsNullOrEmpty(ns) ? baseName : $"{ns}.{baseName}";
        if (used.Add(candidate))
        {
            return candidate;
        }

        for (var i = 1; ; i++)
        {
            var next = $"{candidate}_{i.ToString(CultureInfo.InvariantCulture)}";
            if (used.Add(next))
            {
                return next;
            }
        }
    }

    public static (string Directory, string Stem, string Culture) SplitFilePath(string path, string neutralCulture)
    {
        var normalizedPath = path.Replace('\\', '/');
        var dir = Path.GetDirectoryName(normalizedPath)?.Replace('\\', '/') ?? string.Empty;
        var fileName = Path.GetFileName(normalizedPath);

        var withoutExt =
            fileName.EndsWith(".res.json", StringComparison.OrdinalIgnoreCase)
                ? fileName.Substring(0, fileName.Length - ".res.json".Length)
            : fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? fileName.Substring(0, fileName.Length - ".json".Length)
            : Path.GetFileNameWithoutExtension(fileName);

        var lastDot = withoutExt.LastIndexOf('.');
        if (lastDot > 0 && lastDot < withoutExt.Length - 1)
        {
            var candidate = withoutExt.Substring(lastDot + 1);
            if (IsCultureTag(candidate, neutralCulture))
            {
                return (dir, withoutExt.Substring(0, lastDot), candidate);
            }
        }

        return (dir, withoutExt, string.Empty);
    }

    /// <summary>
    /// Recognizes standard BCP-47 culture tags (two-letter ISO-639 language with optional 4-letter script and/or
    /// 2-letter / 3-digit region, such as <c>en</c>, <c>ar</c>, <c>ar-EG</c>, <c>zh-Hans-CN</c>, <c>es-419</c>), or
    /// an exact match for the configured neutral culture. Avoids misclassifying dotted stems like <c>My.App.res.json</c>.
    /// </summary>
    public static bool IsCultureTag(string candidate, string neutralCulture)
    {
        if (string.IsNullOrEmpty(candidate))
        {
            return false;
        }

        if (
            !string.IsNullOrEmpty(neutralCulture)
            && string.Equals(candidate, neutralCulture, StringComparison.OrdinalIgnoreCase)
        )
        {
            return true;
        }

        var parts = candidate.Split('-');
        if (parts.Length is < 1 or > 3)
        {
            return false;
        }

        if (parts[0].Length != 2 || !_IsAllAsciiLetters(parts[0]))
        {
            return false;
        }

        if (parts.Length == 1)
        {
            return true;
        }

        if (parts.Length == 2)
        {
            return _IsRegion(parts[1]) || _IsScript(parts[1]);
        }

        return _IsScript(parts[1]) && _IsRegion(parts[2]);
    }

    private static bool _IsScript(string part) => part.Length == 4 && _IsAllAsciiLetters(part);

    private static bool _IsRegion(string part) =>
        (part.Length == 2 && _IsAllAsciiLetters(part)) || (part.Length == 3 && _IsAllAsciiDigits(part));

    private static bool _IsAllAsciiLetters(string value)
    {
        foreach (var ch in value)
        {
            if (ch is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z')))
            {
                return false;
            }
        }

        return value.Length > 0;
    }

    private static bool _IsAllAsciiDigits(string value)
    {
        foreach (var ch in value)
        {
            if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        return value.Length > 0;
    }

    private sealed class ParsedFileEntry(CatalogFileInput input, string culture, JsonNode root)
    {
        public CatalogFileInput Input { get; } = input;
        public string Culture { get; } = culture;
        public JsonNode Root { get; } = root;
    }

    private sealed class GroupKeyComparer : IEqualityComparer<(string Directory, string Stem)>
    {
        public static readonly GroupKeyComparer Instance = new();

        public bool Equals((string Directory, string Stem) x, (string Directory, string Stem) y) =>
            string.Equals(x.Directory, y.Directory, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Stem, y.Stem, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Directory, string Stem) obj)
        {
            unchecked
            {
                var h1 = StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Directory);
                var h2 = StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Stem);
                return (h1 * 397) ^ h2;
            }
        }
    }
}
