// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Generators;
using Headless.Resources.Generator.Diagnostics;
using Headless.Resources.Generator.Emitting;
using Microsoft.CodeAnalysis.CSharp;

namespace Headless.Resources.Generator.Parsing;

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
        "isolate",
    ];

    private static readonly HashSet<string> _SectionKeys = [with(StringComparer.Ordinal), "errors", "messages", "text"];

    private static readonly Dictionary<string, string?> _AllowedParamTypes = new(StringComparer.Ordinal)
    {
        ["string"] = "string",
        ["bool"] = "bool",
        ["int"] = "int",
        ["long"] = "long",
        ["decimal"] = "decimal",
        ["double"] = "double",
        ["Guid"] = "global::System.Guid",
        ["DateOnly"] = "global::System.DateOnly",
        ["DateTimeOffset"] = "global::System.DateTimeOffset",
        ["TimeSpan"] = "global::System.TimeSpan",
        ["any"] = null,
    };

    private const string _AllowedParamTypeList =
        "string, bool, int, long, decimal, double, Guid, DateOnly, DateTimeOffset, TimeSpan, any";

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

    // Checked-in ISO 639-1 (plus legacy aliases) and standard BCP-47 / CLDR 3-letter primary language subtags so
    // culture-tag detection is deterministic across platforms and under DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1.
    private static readonly HashSet<string> _KnownLanguageSubtags =
    [
        with(StringComparer.OrdinalIgnoreCase),
        // ISO 639-1 two-letter language codes
        "aa",
        "ab",
        "ae",
        "af",
        "ak",
        "am",
        "an",
        "ar",
        "as",
        "av",
        "ay",
        "az",
        "ba",
        "be",
        "bg",
        "bh",
        "bi",
        "bm",
        "bn",
        "bo",
        "br",
        "bs",
        "ca",
        "ce",
        "ch",
        "co",
        "cr",
        "cs",
        "cu",
        "cv",
        "cy",
        "da",
        "de",
        "dv",
        "dz",
        "ee",
        "el",
        "en",
        "eo",
        "es",
        "et",
        "eu",
        "fa",
        "ff",
        "fi",
        "fj",
        "fo",
        "fr",
        "fy",
        "ga",
        "gd",
        "gl",
        "gn",
        "gu",
        "gv",
        "ha",
        "he",
        "hi",
        "ho",
        "hr",
        "ht",
        "hu",
        "hy",
        "hz",
        "ia",
        "id",
        "ie",
        "ig",
        "ii",
        "ik",
        "io",
        "is",
        "it",
        "iu",
        "ja",
        "jv",
        "ka",
        "kg",
        "ki",
        "kj",
        "kk",
        "kl",
        "km",
        "kn",
        "ko",
        "kr",
        "ks",
        "ku",
        "kv",
        "kw",
        "ky",
        "la",
        "lb",
        "lg",
        "li",
        "ln",
        "lo",
        "lt",
        "lu",
        "lv",
        "mg",
        "mh",
        "mi",
        "mk",
        "ml",
        "mn",
        "mr",
        "ms",
        "mt",
        "my",
        "na",
        "nb",
        "nd",
        "ne",
        "ng",
        "nl",
        "nn",
        "no",
        "nr",
        "nv",
        "ny",
        "oc",
        "oj",
        "om",
        "or",
        "os",
        "pa",
        "pi",
        "pl",
        "ps",
        "pt",
        "qu",
        "rm",
        "rn",
        "ro",
        "ru",
        "rw",
        "sa",
        "sc",
        "sd",
        "se",
        "sg",
        "si",
        "sk",
        "sl",
        "sm",
        "sn",
        "so",
        "sq",
        "sr",
        "ss",
        "st",
        "su",
        "sv",
        "sw",
        "ta",
        "te",
        "tg",
        "th",
        "ti",
        "tk",
        "tl",
        "tn",
        "to",
        "tr",
        "ts",
        "tt",
        "tw",
        "ty",
        "ug",
        "uk",
        "ur",
        "uz",
        "ve",
        "vi",
        "vo",
        "wa",
        "wo",
        "xh",
        "yi",
        "yo",
        "za",
        "zh",
        "zu",
        // Legacy ISO 639-1 aliases
        "iw",
        "in",
        "ji",
        "jw",
        "mo",
        "sh",
        // Standard BCP-47 / CLDR three-letter primary language subtags
        "agq",
        "ain",
        "akz",
        "ann",
        "arn",
        "arp",
        "ars",
        "asa",
        "ast",
        "azb",
        "bal",
        "ban",
        "bas",
        "bem",
        "bez",
        "bgc",
        "bgn",
        "bho",
        "blo",
        "blt",
        "brx",
        "bss",
        "byn",
        "cad",
        "cch",
        "ccp",
        "ceb",
        "cgg",
        "cho",
        "chr",
        "cic",
        "ckb",
        "cop",
        "crh",
        "csb",
        "csw",
        "dav",
        "dje",
        "doi",
        "dsb",
        "dua",
        "dyo",
        "ebu",
        "efi",
        "ewo",
        "fil",
        "frr",
        "fur",
        "gaa",
        "gez",
        "gsw",
        "guw",
        "guz",
        "haw",
        "hmn",
        "hnj",
        "hsb",
        "ibb",
        "ilo",
        "jbo",
        "jgo",
        "jmc",
        "kaa",
        "kab",
        "kaj",
        "kam",
        "kcg",
        "kde",
        "kea",
        "ken",
        "kge",
        "kgp",
        "khq",
        "kkj",
        "kln",
        "kok",
        "kpe",
        "krc",
        "ksb",
        "ksf",
        "ksh",
        "kxv",
        "lag",
        "lij",
        "lkt",
        "lld",
        "lmo",
        "lou",
        "lrc",
        "luo",
        "luy",
        "mai",
        "mas",
        "mdf",
        "mer",
        "mfe",
        "mgh",
        "mgo",
        "mic",
        "mni",
        "moh",
        "mos",
        "mua",
        "mus",
        "mzn",
        "nah",
        "naq",
        "nds",
        "nmg",
        "nnh",
        "nqo",
        "nso",
        "nus",
        "nyn",
        "osa",
        "pap",
        "pcd",
        "pcm",
        "pis",
        "pms",
        "prg",
        "quc",
        "quz",
        "raj",
        "rhg",
        "rif",
        "rof",
        "rwk",
        "sah",
        "saq",
        "sat",
        "sbp",
        "scn",
        "sdh",
        "seh",
        "ses",
        "sgs",
        "shi",
        "shn",
        "sid",
        "skr",
        "sma",
        "smi",
        "smj",
        "smn",
        "sms",
        "ssy",
        "syr",
        "szl",
        "teo",
        "tig",
        "tkl",
        "tok",
        "tpi",
        "trv",
        "twq",
        "tyv",
        "tzm",
        "vai",
        "vec",
        "vmw",
        "vun",
        "wae",
        "wal",
        "wbp",
        "wuu",
        "xnr",
        "xog",
        "yav",
        "yrl",
        "yue",
        "zgh",
        "zlm",
    ];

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
        var emittedSectionVisibility = new Dictionary<string, string>(StringComparer.Ordinal);
        var usedMembersByType = new Dictionary<string, Dictionary<string, (bool IsGroup, string Source)>>(
            StringComparer.Ordinal
        );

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
            var orderedGroupFiles = entry.Value.OrderBy(f => f.Input.Path, StringComparer.Ordinal).ToList();
            var groupFiles = new List<ParsedFileEntry>(orderedGroupFiles.Count);
            var seenCultures = new Dictionary<string, ParsedFileEntry>(StringComparer.OrdinalIgnoreCase);

            foreach (var fileEntry in orderedGroupFiles)
            {
                if (seenCultures.TryGetValue(fileEntry.Culture, out var prior))
                {
                    var cultureLabel = fileEntry.Culture.Length == 0 ? "neutral" : fileEntry.Culture;
                    diagnostics.Add(
                        new DiagnosticInfo(
                            DiagnosticDescriptors.InvalidJson,
                            fileEntry.Root.Location,
                            new[]
                            {
                                Path.GetFileName(fileEntry.Input.Path),
                                $"Duplicate culture '{cultureLabel}' in catalog group '{groupStem}'; already defined by '{Path.GetFileName(prior.Input.Path)}'.",
                            }.ToEquatableArray()
                        )
                    );
                    continue;
                }

                seenCultures.Add(fileEntry.Culture, fileEntry);
                groupFiles.Add(fileEntry);
            }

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
                neutralCultureSetting,
                neutralFile,
                siblings,
                globalOptions,
                environment,
                usedHintNames,
                emittedSectionVisibility,
                usedMembersByType,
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
        string neutralCultureSetting,
        ParsedFileEntry neutralFile,
        List<ParsedFileEntry> siblings,
        ResourceCatalogGlobalOptions globalOptions,
        CompilationEnvironment environment,
        HashSet<string> usedHintNames,
        Dictionary<string, string> emittedSectionVisibility,
        Dictionary<string, Dictionary<string, (bool IsGroup, string Source)>> usedMembersByType,
        List<CatalogWireCodeRegistration> allWireCodes,
        Dictionary<string, CatalogWireCodeRegistration> wireCodeOwners,
        List<DiagnosticInfo> diagnostics
    )
    {
        // Read catalog settings from neutral JSON, then MSBuild item metadata, then project defaults.
        var jsonName = _ReadOptionalStringProperty(neutralFile.Root, "name", neutralFile.Input.Path, diagnostics);
        var jsonPrefix = _ReadOptionalStringProperty(neutralFile.Root, "prefix", neutralFile.Input.Path, diagnostics);
        var jsonNamespace = _ReadOptionalStringProperty(
            neutralFile.Root,
            "namespace",
            neutralFile.Input.Path,
            diagnostics
        );
        var jsonVisibilityProp = _GetProperty(neutralFile.Root, "visibility");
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
        var jsonIsolate = _ReadOptionalBoolProperty(neutralFile.Root, "isolate", neutralFile.Input.Path, diagnostics);

        _ValidateRootProperties(neutralFile, isNeutral: true, diagnostics);
        foreach (var sibling in siblings)
        {
            _ValidateRootProperties(sibling, isNeutral: false, diagnostics);
        }

        // Check metadata consistency across siblings (JSON and MSBuild) against neutral effective explicit values.
        _CheckSiblingMetadataConsistency(
            neutralFile,
            jsonNamespace,
            jsonName,
            jsonPrefix,
            jsonVisibility,
            jsonSeparator,
            jsonIsolate,
            siblings,
            diagnostics
        );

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

        string visibility;
        if (string.Equals(visibilityRaw, "internal", StringComparison.OrdinalIgnoreCase))
        {
            visibility = "internal";
        }
        else if (string.Equals(visibilityRaw, "public", StringComparison.OrdinalIgnoreCase))
        {
            visibility = "public";
        }
        else
        {
            diagnostics.Add(
                new DiagnosticInfo(
                    DiagnosticDescriptors.InvalidJson,
                    jsonVisibilityProp?.Value.Location ?? neutralFile.Root.Location,
                    new[]
                    {
                        Path.GetFileName(neutralFile.Input.Path),
                        $"Invalid visibility '{visibilityRaw}'; expected 'public' or 'internal'.",
                    }.ToEquatableArray()
                )
            );
            return null;
        }

        var ns = _ComputeNamespace(jsonNamespace, neutralFile.Input, globalOptions, environment.AssemblyName);
        var effectiveNeutralCulture = string.IsNullOrEmpty(neutralFile.Culture)
            ? neutralCultureSetting
            : neutralFile.Culture;

        var siblingCultureSet = new HashSet<string>(siblings.Select(s => s.Culture), StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(neutralFile.Culture))
        {
            siblingCultureSet.Add(neutralFile.Culture);
        }

        var errorsSection = _BuildSection(
            CatalogSectionKind.Errors,
            "errors",
            baseName + "Errors",
            ns,
            visibility,
            prefix,
            separator,
            jsonIsolate,
            effectiveNeutralCulture,
            neutralFile,
            siblings,
            siblingCultureSet,
            environment,
            emittedSectionVisibility,
            usedMembersByType,
            allWireCodes,
            wireCodeOwners,
            diagnostics
        );

        var messagesSection = _BuildSection(
            CatalogSectionKind.Messages,
            "messages",
            baseName + "Messages",
            ns,
            visibility,
            prefix,
            separator,
            jsonIsolate,
            effectiveNeutralCulture,
            neutralFile,
            siblings,
            siblingCultureSet,
            environment,
            emittedSectionVisibility,
            usedMembersByType,
            allWireCodes,
            wireCodeOwners,
            diagnostics
        );

        var textSection = _BuildSection(
            CatalogSectionKind.Text,
            "text",
            baseName + "Text",
            ns,
            visibility,
            prefix,
            separator,
            jsonIsolate,
            effectiveNeutralCulture,
            neutralFile,
            siblings,
            siblingCultureSet,
            environment,
            emittedSectionVisibility,
            usedMembersByType,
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
            effectiveNeutralCulture,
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
        string visibility,
        string prefix,
        string separator,
        bool? catalogIsolate,
        string effectiveNeutralCulture,
        ParsedFileEntry neutralFile,
        List<ParsedFileEntry> siblings,
        HashSet<string> siblingCultureSet,
        CompilationEnvironment environment,
        Dictionary<string, string> emittedSectionVisibility,
        Dictionary<string, Dictionary<string, (bool IsGroup, string Source)>> usedMembersByType,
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

        var fullSectionType = string.IsNullOrEmpty(ns) ? rootClassName : $"{ns}.{rootClassName}";
        var fullRootCodesType = $"{fullSectionType}.Codes";
        var firstWireCode = allWireCodes.Count;

        var rootNode = _BuildNode(
            kind,
            rootClassName,
            enclosingClassName: rootClassName,
            fullTypePath: fullSectionType,
            codesTypePath: fullRootCodesType,
            keyPathPrefix: sectionKey,
            wireCodePrefix: prefix,
            separator: separator,
            catalogIsolate: catalogIsolate,
            neutralCulture: neutralFile.Culture,
            effectiveNeutralCulture: effectiveNeutralCulture,
            neutralObject: neutralSection.Value,
            siblingObjects: siblingSections,
            usedMembersByType: usedMembersByType,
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

        var emitGeneratedCodeAttribute = true;
        if (emittedSectionVisibility.TryGetValue(fullSectionType, out var existingVisibility))
        {
            emitGeneratedCodeAttribute = false;
            if (!string.Equals(existingVisibility, visibility, StringComparison.Ordinal))
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.CollidingMemberName,
                        neutralSection.NameLocation,
                        new[]
                        {
                            rootClassName,
                            rootClassName,
                            $"Catalog partial declaration visibility '{visibility}' conflicts with '{existingVisibility}' in another catalog.",
                        }.ToEquatableArray()
                    )
                );
            }
        }
        else
        {
            emittedSectionVisibility.Add(fullSectionType, visibility);
        }

        return new CatalogSectionModel(kind, rootClassName, rootNode, emitGeneratedCodeAttribute);
    }

    private static CatalogNodeModel _BuildNode(
        CatalogSectionKind kind,
        string catalogDisplayName,
        string enclosingClassName,
        string fullTypePath,
        string codesTypePath,
        string keyPathPrefix,
        string wireCodePrefix,
        string separator,
        bool? catalogIsolate,
        string neutralCulture,
        string effectiveNeutralCulture,
        JsonNode neutralObject,
        List<(ParsedFileEntry File, JsonNode? Node, bool IsRegionalOverride)> siblingObjects,
        Dictionary<string, Dictionary<string, (bool IsGroup, string Source)>> usedMembersByType,
        List<CatalogWireCodeRegistration> allWireCodes,
        Dictionary<string, CatalogWireCodeRegistration> wireCodeOwners,
        List<DiagnosticInfo> diagnostics,
        bool isRoot
    )
    {
        var entries = new List<CatalogEntryModel>();
        var children = new List<CatalogNodeModel>();
        var usedMembers = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!usedMembersByType.TryGetValue(fullTypePath, out var globalTypeMembers))
        {
            globalTypeMembers = [with(StringComparer.Ordinal)];
            usedMembersByType.Add(fullTypePath, globalTypeMembers);
        }

        var neutralKeys = new HashSet<string>(StringComparer.Ordinal);
        var neutralLocaleLabel = neutralCulture.Length == 0 ? "neutral" : neutralCulture;
        var neutralMembers = _ReadNeutralMembers(
            kind,
            catalogDisplayName,
            keyPathPrefix,
            neutralLocaleLabel,
            neutralObject,
            neutralKeys,
            diagnostics
        );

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

        foreach (var (prop, neutralPath, errorKind, metadataProp) in neutralMembers)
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

            var isGroup = prop.Value.Kind == JsonNodeKind.Object && !_IsEntry(prop.Value);
            if (globalTypeMembers.TryGetValue(memberName, out var existingGlobal))
            {
                if (!existingGlobal.IsGroup || !isGroup)
                {
                    diagnostics.Add(
                        new DiagnosticInfo(
                            DiagnosticDescriptors.CollidingMemberName,
                            prop.NameLocation,
                            new[]
                            {
                                catalogDisplayName,
                                memberName,
                                $"Conflicts with '{existingGlobal.Source}' declared in another catalog for '{fullTypePath}'.",
                            }.ToEquatableArray()
                        )
                    );
                    continue;
                }
            }
            else
            {
                globalTypeMembers.Add(memberName, (isGroup, neutralPath));
            }

            usedMembers.Add(memberName, neutralPath);

            var nextWireCode = string.IsNullOrEmpty(wireCodePrefix)
                ? prop.Name
                : wireCodePrefix + separator + prop.Name;

            if (prop.Value.Kind == JsonNodeKind.String)
            {
                var entry = _BuildStringEntry(
                    kind,
                    errorKind,
                    catalogDisplayName,
                    memberName,
                    kind == CatalogSectionKind.Text ? null : nextWireCode,
                    codesTypePath,
                    keyPath,
                    catalogIsolate,
                    neutralCulture,
                    prop,
                    metadataProp,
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
                    errorKind,
                    catalogDisplayName,
                    memberName,
                    kind == CatalogSectionKind.Text ? null : nextWireCode,
                    codesTypePath,
                    keyPath,
                    catalogIsolate,
                    neutralCulture,
                    effectiveNeutralCulture,
                    prop,
                    metadataProp,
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
                    fullTypePath: $"{fullTypePath}.{memberName}",
                    codesTypePath: $"{codesTypePath}.{memberName}",
                    keyPathPrefix: keyPath,
                    wireCodePrefix: nextWireCode,
                    separator: separator,
                    catalogIsolate: catalogIsolate,
                    neutralCulture: neutralCulture,
                    effectiveNeutralCulture: effectiveNeutralCulture,
                    neutralObject: prop.Value,
                    siblingObjects: childSiblings,
                    usedMembersByType: usedMembersByType,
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

        // Report orphan keys (and disallowed @<key> metadata) in sibling files.
        foreach (var (sibFile, sibNode, _) in siblingObjects)
        {
            if (sibNode?.Properties is null)
            {
                continue;
            }

            foreach (var sibProp in sibNode.Properties)
            {
                if (sibProp.Name.StartsWith("$", StringComparison.Ordinal))
                {
                    diagnostics.Add(
                        new DiagnosticInfo(
                            DiagnosticDescriptors.InvalidJson,
                            sibProp.NameLocation,
                            new[]
                            {
                                Path.GetFileName(sibFile.Input.Path),
                                _FormatReservedDirectiveMessage(sibProp.Name, keyPathPrefix),
                            }.ToEquatableArray()
                        )
                    );
                    continue;
                }

                if (sibProp.Name.StartsWith("@", StringComparison.Ordinal))
                {
                    // If a non-errors translation only wrote "params" inside @<key>, tell them immediately that "params"
                    // is errors-only rather than telling them to move it to the neutral catalog where it would also fail.
                    var onlyParamsOutsideErrors =
                        kind != CatalogSectionKind.Errors
                        && sibProp.Value.Kind == JsonNodeKind.Object
                        && sibProp.Value.Properties is { Count: 1 } sibMetaProps
                        && string.Equals(sibMetaProps[0].Name, "params", StringComparison.Ordinal);

                    var reason = onlyParamsOutsideErrors
                        ? $"'params' in '{sibProp.Name}' is only supported in the 'errors' section."
                        : $"Declare '{sibProp.Name}' only in the neutral catalog; translation files must omit '@<key>' metadata.";
                    diagnostics.Add(
                        new DiagnosticInfo(
                            DiagnosticDescriptors.InvalidParamsEntry,
                            sibProp.NameLocation,
                            new[] { $"{keyPathPrefix}.{sibProp.Name}", sibFile.Culture, reason }.ToEquatableArray()
                        )
                    );
                    continue;
                }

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
    /// its kind, so the kind reaches neither the generated member nor the wire code. Sibling <c>@&lt;key&gt;</c>
    /// metadata objects inside an error kind attach to their matching entry.
    /// </summary>
    /// <param name="neutralKeys">Receives every declared name, rejected ones included, so a translation of a rejected
    /// entry is not also reported as an orphan.</param>
    private static List<(
        JsonProperty Property,
        string Path,
        CatalogErrorKind? ErrorKind,
        JsonProperty? MetadataProperty
    )> _ReadNeutralMembers(
        CatalogSectionKind kind,
        string catalogDisplayName,
        string keyPathPrefix,
        string neutralLocaleLabel,
        JsonNode neutralObject,
        HashSet<string> neutralKeys,
        List<DiagnosticInfo> diagnostics
    )
    {
        var members =
            new List<(
                JsonProperty Property,
                string Path,
                CatalogErrorKind? ErrorKind,
                JsonProperty? MetadataProperty
            )>();

        var nonErrorMetadataByTarget =
            kind != CatalogSectionKind.Errors ? new Dictionary<string, JsonProperty>(StringComparer.Ordinal) : null;
        var nonErrorDeclaredKeys =
            kind != CatalogSectionKind.Errors ? new HashSet<string>(StringComparer.Ordinal) : null;

        if (nonErrorMetadataByTarget is not null)
        {
            foreach (var prop in neutralObject.Properties ?? [])
            {
                if (!prop.Name.StartsWith("@", StringComparison.Ordinal))
                {
                    if (!prop.Name.StartsWith("$", StringComparison.Ordinal))
                    {
                        nonErrorDeclaredKeys!.Add(prop.Name);
                    }

                    continue;
                }

                if (prop.Name.Length == 1)
                {
                    diagnostics.Add(
                        new DiagnosticInfo(
                            DiagnosticDescriptors.InvalidParamsEntry,
                            prop.NameLocation,
                            new[]
                            {
                                $"{keyPathPrefix}.{prop.Name}",
                                neutralLocaleLabel,
                                "Metadata key '@' must name a sibling entry (for example '@receipt').",
                            }.ToEquatableArray()
                        )
                    );
                }
                else
                {
                    nonErrorMetadataByTarget[prop.Name.Substring(1)] = prop;
                }
            }
        }

        foreach (var prop in neutralObject.Properties ?? [])
        {
            var path = $"{keyPathPrefix}.{prop.Name}";

            if (prop.Name.StartsWith("$", StringComparison.Ordinal))
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.InvalidJson,
                        prop.NameLocation,
                        new[]
                        {
                            catalogDisplayName,
                            _FormatReservedDirectiveMessage(prop.Name, keyPathPrefix),
                        }.ToEquatableArray()
                    )
                );
                continue;
            }

            if (prop.Name.StartsWith("@", StringComparison.Ordinal))
            {
                if (kind != CatalogSectionKind.Errors)
                {
                    if (prop.Name.Length > 1)
                    {
                        var targetName = prop.Name.Substring(1);
                        if (!nonErrorDeclaredKeys!.Contains(targetName))
                        {
                            diagnostics.Add(
                                new DiagnosticInfo(
                                    DiagnosticDescriptors.InvalidParamsEntry,
                                    prop.NameLocation,
                                    new[]
                                    {
                                        path,
                                        neutralLocaleLabel,
                                        $"Metadata key '{prop.Name}' has no matching sibling entry '{targetName}'.",
                                    }.ToEquatableArray()
                                )
                            );
                        }
                    }

                    continue;
                }

                // When a misplaced entry directly under errors or a group has its own @<key> metadata, HRESX016 on the
                // entry already tells the author to move both under an error kind; avoid doubling the diagnostics.
                if (
                    prop.Name.Length > 1
                    && _GetProperty(neutralObject, prop.Name.Substring(1)) is { } misplacedEntry
                    && _IsEntry(misplacedEntry.Value)
                )
                {
                    continue;
                }

                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.InvalidParamsEntry,
                        prop.NameLocation,
                        new[]
                        {
                            path,
                            neutralLocaleLabel,
                            $"Entry metadata '{prop.Name}' must be declared beside its entry inside an error kind object.",
                        }.ToEquatableArray()
                    )
                );
                continue;
            }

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

                JsonProperty? attachedMeta = null;
                if (
                    nonErrorMetadataByTarget is not null
                    && nonErrorMetadataByTarget.TryGetValue(prop.Name, out var foundMeta)
                )
                {
                    if (prop.Value.Kind == JsonNodeKind.Object && !_IsEntry(prop.Value))
                    {
                        diagnostics.Add(
                            new DiagnosticInfo(
                                DiagnosticDescriptors.InvalidParamsEntry,
                                foundMeta.NameLocation,
                                new[]
                                {
                                    $"{keyPathPrefix}.{foundMeta.Name}",
                                    neutralLocaleLabel,
                                    $"Metadata key '{foundMeta.Name}' cannot attach to group '{prop.Name}'; declare it beside an entry.",
                                }.ToEquatableArray()
                            )
                        );
                    }
                    else
                    {
                        attachedMeta = foundMeta;
                    }
                }

                members.Add((prop, path, ErrorKind: null, MetadataProperty: attachedMeta));

                if (kind == CatalogSectionKind.Errors)
                {
                    // An entry directly in a group usually means the group is a misspelled kind, and a correct
                    // translation then holds that entry at this level.
                    neutralKeys.UnionWith(
                        (prop.Value.Properties ?? [])
                            .Where(p =>
                                !p.Name.StartsWith("@", StringComparison.Ordinal)
                                && !p.Name.StartsWith("$", StringComparison.Ordinal)
                                && _IsEntry(p.Value)
                            )
                            .Select(p => p.Name)
                    );
                }

                continue;
            }

            var declaredEntries = new HashSet<string>(StringComparer.Ordinal);
            var metadataByTarget = new Dictionary<string, JsonProperty>(StringComparer.Ordinal);

            foreach (var entry in prop.Value.Properties ?? [])
            {
                if (entry.Name.StartsWith("$", StringComparison.Ordinal))
                {
                    diagnostics.Add(
                        new DiagnosticInfo(
                            DiagnosticDescriptors.InvalidJson,
                            entry.NameLocation,
                            new[]
                            {
                                catalogDisplayName,
                                _FormatReservedDirectiveMessage(entry.Name, path),
                            }.ToEquatableArray()
                        )
                    );
                    continue;
                }

                if (entry.Name.StartsWith("@", StringComparison.Ordinal))
                {
                    if (entry.Name.Length == 1)
                    {
                        diagnostics.Add(
                            new DiagnosticInfo(
                                DiagnosticDescriptors.InvalidParamsEntry,
                                entry.NameLocation,
                                new[]
                                {
                                    $"{path}.{entry.Name}",
                                    neutralLocaleLabel,
                                    "Metadata key '@' must name a sibling entry (for example '@duplicate_reference').",
                                }.ToEquatableArray()
                            )
                        );
                    }
                    else
                    {
                        metadataByTarget[entry.Name.Substring(1)] = entry;
                    }
                }
                else
                {
                    declaredEntries.Add(entry.Name);
                }
            }

            foreach (var entry in prop.Value.Properties ?? [])
            {
                var entryPath = $"{path}.{entry.Name}";

                if (entry.Name.StartsWith("$", StringComparison.Ordinal))
                {
                    continue;
                }

                if (entry.Name.StartsWith("@", StringComparison.Ordinal))
                {
                    if (entry.Name.Length > 1)
                    {
                        var targetName = entry.Name.Substring(1);
                        if (!declaredEntries.Contains(targetName))
                        {
                            diagnostics.Add(
                                new DiagnosticInfo(
                                    DiagnosticDescriptors.InvalidParamsEntry,
                                    entry.NameLocation,
                                    new[]
                                    {
                                        entryPath,
                                        neutralLocaleLabel,
                                        $"Metadata key '{entry.Name}' has no matching sibling entry '{targetName}'.",
                                    }.ToEquatableArray()
                                )
                            );
                        }
                    }

                    continue;
                }

                neutralKeys.Add(entry.Name);

                if (entry.Value.Kind == JsonNodeKind.Object && !_IsEntry(entry.Value))
                {
                    var directiveChildren = (entry.Value.Properties ?? [])
                        .Where(p => p.Name.StartsWith("$", StringComparison.Ordinal))
                        .ToList();

                    if (directiveChildren.Count > 0)
                    {
                        foreach (var directive in directiveChildren)
                        {
                            diagnostics.Add(
                                new DiagnosticInfo(
                                    DiagnosticDescriptors.InvalidJson,
                                    directive.NameLocation,
                                    new[]
                                    {
                                        catalogDisplayName,
                                        _FormatReservedDirectiveMessage(directive.Name, entryPath),
                                    }.ToEquatableArray()
                                )
                            );
                        }

                        // Keep any sibling entries inside a misplaced nested kind out of false HRESX004 orphan warnings.
                        neutralKeys.UnionWith(
                            (entry.Value.Properties ?? [])
                                .Where(p =>
                                    !p.Name.StartsWith("@", StringComparison.Ordinal)
                                    && !p.Name.StartsWith("$", StringComparison.Ordinal)
                                )
                                .Select(p => p.Name)
                        );
                        continue;
                    }

                    diagnostics.Add(
                        new DiagnosticInfo(
                            DiagnosticDescriptors.ErrorKindUsedAsGroup,
                            entry.NameLocation,
                            new[] { prop.Name, entryPath }.ToEquatableArray()
                        )
                    );

                    // A correct translation of a kind inside a kind holds the entries at this level.
                    neutralKeys.UnionWith(
                        (entry.Value.Properties ?? [])
                            .Where(p =>
                                !p.Name.StartsWith("@", StringComparison.Ordinal)
                                && !p.Name.StartsWith("$", StringComparison.Ordinal)
                            )
                            .Select(p => p.Name)
                    );
                    continue;
                }

                metadataByTarget.TryGetValue(entry.Name, out var metadataProp);
                members.Add((entry, entryPath, errorKind, metadataProp));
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
        List<(
            JsonProperty Property,
            string Path,
            CatalogErrorKind? ErrorKind,
            JsonProperty? MetadataProperty
        )> neutralMembers,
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
                    !child.Name.StartsWith("@", StringComparison.Ordinal)
                    && !child.Name.StartsWith("$", StringComparison.Ordinal)
                    && (
                        child.Value.Kind == JsonNodeKind.Object
                        || (neutralKeys.Contains(child.Name) && !_ValidPluralCategories.Contains(child.Name))
                    )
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
        CatalogErrorKind? errorKind,
        string catalogDisplayName,
        string memberName,
        string? wireCode,
        string codesTypePath,
        string keyPath,
        bool? catalogIsolate,
        string neutralCulture,
        JsonProperty neutralProp,
        JsonProperty? metadataProp,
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

        var neutralTemplateParams = neutralParsed.Template.Parameters;
        var resolvedMeta = _ResolveEntryMetadata(
            kind,
            catalogIsolate,
            neutralProp,
            metadataProp,
            keyPath,
            neutralLocaleLabel,
            neutralTemplateParams,
            diagnostics
        );
        if (resolvedMeta is null)
        {
            return null;
        }

        var entryParams = resolvedMeta.Value.Parameters.ToEquatableArray();

        if (wireCode is not null)
        {
            _RegisterWireCode(
                wireCode,
                kind,
                errorKind,
                codesTypePath,
                memberName,
                neutralProp.NameLocation,
                _ExtractWireParams(kind, entryParams),
                resolvedMeta.Value.Description,
                allWireCodes,
                wireCodeOwners,
                diagnostics
            );
        }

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

            var mismatch = _CheckPlaceholderParity(neutralTemplateParams, sibParsed.Template.Parameters);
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
            entryParams,
            localeTemplates.ToEquatableArray(),
            IsPlural: false,
            PluralParameterName: null
        )
        {
            Description = resolvedMeta.Value.Description,
            IsolateBidi = resolvedMeta.Value.IsolateBidi,
        };
    }

    private static CatalogEntryModel? _BuildPluralEntry(
        CatalogSectionKind kind,
        CatalogErrorKind? errorKind,
        string catalogDisplayName,
        string memberName,
        string? wireCode,
        string codesTypePath,
        string keyPath,
        bool? catalogIsolate,
        string neutralCulture,
        string effectiveNeutralCulture,
        JsonProperty neutralProp,
        JsonProperty? metadataProp,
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
            catalogDisplayName,
            keyPath,
            neutralLocaleLabel,
            pluralCulture: effectiveNeutralCulture,
            isNeutral: true,
            pluralParamName,
            pluralIsParam,
            neutralPluralDeclaredWithAt: pluralIsParam,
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
            IsPluralCount: true,
            RawName: rawPluralParam,
            DeclaredType: "long",
            CSharpType: "long"
        );
        paramList.Add(countParam);
        paramMap.Add(pluralParamName, countParam);

        foreach (var form in neutralForms)
        {
            foreach (var p in form.Template.Parameters)
            {
                if (paramMap.TryGetValue(p.Name, out var existing))
                {
                    if (
                        !string.IsNullOrEmpty(existing.RawName)
                        && !string.IsNullOrEmpty(p.RawName)
                        && !string.Equals(existing.RawName, p.RawName, StringComparison.Ordinal)
                    )
                    {
                        diagnostics.Add(
                            new DiagnosticInfo(
                                DiagnosticDescriptors.InvalidPlaceholder,
                                neutralProp.Value.Location,
                                new[]
                                {
                                    $"{keyPath}.{form.Category}",
                                    neutralLocaleLabel,
                                    $"Placeholders '{{{existing.RawName}}}' and '{{{p.RawName}}}' both normalize to parameter '{p.Name}'.",
                                }.ToEquatableArray()
                            )
                        );
                        return null;
                    }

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

        var resolvedMeta = _ResolveEntryMetadata(
            kind,
            catalogIsolate,
            neutralProp,
            metadataProp,
            keyPath,
            neutralLocaleLabel,
            paramList,
            diagnostics
        );
        if (resolvedMeta is null)
        {
            return null;
        }

        var expectedParams = resolvedMeta.Value.Parameters.ToEquatableArray();

        if (wireCode is not null)
        {
            _RegisterWireCode(
                wireCode,
                kind,
                errorKind,
                codesTypePath,
                memberName,
                neutralProp.NameLocation,
                _ExtractWireParams(kind, expectedParams),
                resolvedMeta.Value.Description,
                allWireCodes,
                wireCodeOwners,
                diagnostics
            );
        }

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
                Path.GetFileName(sibFile.Input.Path),
                keyPath,
                sibFile.Culture,
                pluralCulture: sibFile.Culture,
                isNeutral: false,
                pluralParamName,
                paramList[0].IsParam,
                neutralPluralDeclaredWithAt: pluralIsParam,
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
        )
        {
            Description = resolvedMeta.Value.Description,
            IsolateBidi = resolvedMeta.Value.IsolateBidi,
        };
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
        var seenNonPlural = new HashSet<string>(StringComparer.Ordinal);

        foreach (var form in siblingForms)
        {
            foreach (var p in form.Template.Parameters)
            {
                string mismatch;
                if (!neutralParameters.TryGetValue(p.Name, out var expected))
                {
                    mismatch = $"Unexpected placeholder '{{{p.Name}}}' in plural form '{form.Category}'.";
                }
                else if (
                    !string.IsNullOrEmpty(expected.RawName)
                    && !string.IsNullOrEmpty(p.RawName)
                    && !string.Equals(expected.RawName, p.RawName, StringComparison.Ordinal)
                )
                {
                    mismatch =
                        $"Placeholder '{{{p.RawName}}}' in plural form '{form.Category}' does not match neutral '{{{expected.RawName}}}'.";
                }
                else if (expected.IsParam != p.IsParam && !(expected.IsPluralCount && !p.IsParam))
                {
                    mismatch = $"Placeholder '{p.Name}' capture ('@') does not match the neutral catalog.";
                }
                else
                {
                    if (!expected.IsPluralCount)
                    {
                        seenNonPlural.Add(expected.Name);
                    }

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

        foreach (var expected in neutralParameters.Values)
        {
            if (!expected.IsPluralCount && !seenNonPlural.Contains(expected.Name))
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.PlaceholderMismatch,
                        location,
                        new[]
                        {
                            culture,
                            keyPath,
                            $"missing placeholder '{{{expected.Name}}}' in all plural forms",
                        }.ToEquatableArray()
                    )
                );
                return false;
            }
        }

        return true;
    }

    private static List<PluralFormTemplateModel>? _ParsePluralForms(
        JsonNode pluralObject,
        string fileDisplayName,
        string keyPath,
        string localeLabel,
        string pluralCulture,
        bool isNeutral,
        string pluralParamName,
        bool pluralIsParam,
        bool neutralPluralDeclaredWithAt,
        bool allowParamCapture,
        string expectedPluralParamName,
        List<DiagnosticInfo> diagnostics
    )
    {
        if (!CldrPluralEmitter.IsSupportedLocale(pluralCulture))
        {
            diagnostics.Add(
                new DiagnosticInfo(
                    DiagnosticDescriptors.InvalidPluralEntry,
                    pluralObject.Location,
                    new[]
                    {
                        keyPath,
                        localeLabel,
                        $"Locale '{pluralCulture}' has no built-in CLDR cardinal plural rule; plural entries require a locale with a defined CLDR cardinal rule.",
                    }.ToEquatableArray()
                )
            );
            return null;
        }

        var formsByCategory = new Dictionary<string, ParsedTemplateModel>(StringComparer.Ordinal);
        var hasOtherProperty = false;
        var hasError = false;

        foreach (var prop in pluralObject.Properties ?? [])
        {
            if (string.Equals(prop.Name, "$plural", StringComparison.Ordinal))
            {
                if (!isNeutral)
                {
                    if (prop.Value.Kind != JsonNodeKind.String || string.IsNullOrWhiteSpace(prop.Value.StringValue))
                    {
                        diagnostics.Add(
                            new DiagnosticInfo(
                                DiagnosticDescriptors.InvalidPluralEntry,
                                prop.Value.Location,
                                new[]
                                {
                                    keyPath,
                                    localeLabel,
                                    "'$plural' must be a non-empty parameter name string.",
                                }.ToEquatableArray()
                            )
                        );
                        hasError = true;
                        continue;
                    }

                    var rawDeclared = prop.Value.StringValue!.Trim();
                    var declaredIsParam = rawDeclared.StartsWith("@", StringComparison.Ordinal);
                    if (declaredIsParam)
                    {
                        rawDeclared = rawDeclared.Substring(1);
                        if (!allowParamCapture)
                        {
                            diagnostics.Add(
                                new DiagnosticInfo(
                                    DiagnosticDescriptors.ParamPlaceholderOutsideErrors,
                                    prop.Value.Location,
                                    new[] { rawDeclared, keyPath, localeLabel }.ToEquatableArray()
                                )
                            );
                            hasError = true;
                            continue;
                        }
                    }

                    if (!TemplateParser.IsValidPlaceholderIdentifier(rawDeclared))
                    {
                        diagnostics.Add(
                            new DiagnosticInfo(
                                DiagnosticDescriptors.InvalidPluralEntry,
                                prop.Value.Location,
                                new[]
                                {
                                    keyPath,
                                    localeLabel,
                                    $"'$plural' value '{rawDeclared}' is not a valid identifier.",
                                }.ToEquatableArray()
                            )
                        );
                        hasError = true;
                        continue;
                    }

                    var declaredCamel = TemplateParser.ToCamelCase(rawDeclared);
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
                                    $"'$plural' parameter '{rawDeclared}' does not match neutral '{expectedPluralParamName}'.",
                                }.ToEquatableArray()
                            )
                        );
                        hasError = true;
                        continue;
                    }

                    if ((declaredIsParam && !pluralIsParam) || (!declaredIsParam && neutralPluralDeclaredWithAt))
                    {
                        diagnostics.Add(
                            new DiagnosticInfo(
                                DiagnosticDescriptors.PlaceholderMismatch,
                                prop.Value.Location,
                                new[]
                                {
                                    localeLabel,
                                    keyPath,
                                    $"'$plural' capture ('@') for '{rawDeclared}' does not match the neutral catalog.",
                                }.ToEquatableArray()
                            )
                        );
                        hasError = true;
                    }
                }

                continue;
            }

            if (prop.Name.StartsWith("$", StringComparison.Ordinal))
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.InvalidJson,
                        prop.NameLocation,
                        new[]
                        {
                            fileDisplayName,
                            $"Reserved directive key '{prop.Name}' in '{keyPath}' is not supported; only '$plural' is allowed in plural objects.",
                        }.ToEquatableArray()
                    )
                );
                hasError = true;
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

            if (string.Equals(prop.Name, "other", StringComparison.Ordinal))
            {
                hasOtherProperty = true;
            }

            if (!CldrPluralEmitter.IsSupportedCategory(pluralCulture, prop.Name))
            {
                var cultureHint =
                    isNeutral && string.Equals(localeLabel, "neutral", StringComparison.Ordinal)
                        ? $"locale '{localeLabel}' (resolved as '{pluralCulture}')"
                        : $"locale '{pluralCulture}'";
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.InvalidPluralEntry,
                        prop.NameLocation,
                        new[]
                        {
                            keyPath,
                            localeLabel,
                            $"CLDR plural category '{prop.Name}' is not supported for {cultureHint} and would never match.",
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

        if (!hasOtherProperty)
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

        var expectedCategories = CldrPluralEmitter.GetExpectedCategories(pluralCulture);
        if (expectedCategories.Count > 0)
        {
            var missing = new List<string>();
            foreach (var expected in expectedCategories)
            {
                if (!formsByCategory.ContainsKey(expected))
                {
                    missing.Add(expected);
                }
            }

            if (missing.Count > 0)
            {
                var label =
                    missing.Count == 1
                        ? $"category '{missing[0]}'"
                        : $"categories {string.Join(", ", missing.Select(c => $"'{c}'"))}";

                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.MissingPluralCategory,
                        pluralObject.Location,
                        new[] { keyPath, localeLabel, label }.ToEquatableArray()
                    )
                );
            }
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

            if (
                !string.IsNullOrEmpty(p.RawName)
                && !string.IsNullOrEmpty(loc.RawName)
                && !string.Equals(p.RawName, loc.RawName, StringComparison.Ordinal)
            )
            {
                return $"placeholder '{{{loc.RawName}}}' does not match neutral '{{{p.RawName}}}'";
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

    private static EquatableArray<CatalogWireParamRegistration> _ExtractWireParams(
        CatalogSectionKind kind,
        EquatableArray<CatalogParameterModel> parameters
    )
    {
        if (kind != CatalogSectionKind.Errors || parameters.Count == 0)
        {
            return EquatableArray<CatalogWireParamRegistration>.Empty;
        }

        List<CatalogWireParamRegistration>? wireParams = null;

        foreach (var p in parameters)
        {
            if (!p.IsParam)
            {
                continue;
            }

            wireParams ??= [];
            wireParams.Add(new CatalogWireParamRegistration(p.Name, p.DeclaredType ?? "any", p.IsNullable));
        }

        return wireParams is null ? EquatableArray<CatalogWireParamRegistration>.Empty : wireParams.ToEquatableArray();
    }

    private static void _RegisterWireCode(
        string wireCode,
        CatalogSectionKind kind,
        CatalogErrorKind? errorKind,
        string codesTypePath,
        string constantName,
        LocationInfo? location,
        EquatableArray<CatalogWireParamRegistration> wireParams,
        string? description,
        List<CatalogWireCodeRegistration> allWireCodes,
        Dictionary<string, CatalogWireCodeRegistration> wireCodeOwners,
        List<DiagnosticInfo> diagnostics
    )
    {
        var registration = new CatalogWireCodeRegistration(wireCode, kind, codesTypePath, constantName, location)
        {
            Params = wireParams,
            Description = description,
            ErrorKind = errorKind,
        };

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
        string? neutralJsonNamespace,
        string? neutralJsonName,
        string? neutralJsonPrefix,
        string? neutralJsonVisibility,
        string? neutralJsonSeparator,
        bool? neutralJsonIsolate,
        List<ParsedFileEntry> siblings,
        List<DiagnosticInfo> diagnostics
    )
    {
        var neutralNamespace = !string.IsNullOrWhiteSpace(neutralJsonNamespace)
            ? neutralJsonNamespace
            : neutralFile.Input.Namespace;
        var neutralClassName = !string.IsNullOrWhiteSpace(neutralJsonName)
            ? neutralJsonName
            : neutralFile.Input.ClassName;
        var neutralPrefix = neutralJsonPrefix is not null ? neutralJsonPrefix : neutralFile.Input.Prefix;
        var neutralVisibility = !string.IsNullOrWhiteSpace(neutralJsonVisibility)
            ? neutralJsonVisibility
            : neutralFile.Input.Visibility;
        var neutralSeparator = !string.IsNullOrEmpty(neutralJsonSeparator)
            ? neutralJsonSeparator
            : neutralFile.Input.CodeSeparator;

        foreach (var sibling in siblings)
        {
            var sibJsonName = _ReadOptionalStringProperty(sibling.Root, "name", sibling.Input.Path, diagnostics);
            var sibJsonPrefix = _ReadOptionalStringProperty(sibling.Root, "prefix", sibling.Input.Path, diagnostics);
            var sibJsonNamespace = _ReadOptionalStringProperty(
                sibling.Root,
                "namespace",
                sibling.Input.Path,
                diagnostics
            );
            var sibJsonVisibilityProp = _GetProperty(sibling.Root, "visibility");
            var sibJsonVisibility = _ReadOptionalStringProperty(
                sibling.Root,
                "visibility",
                sibling.Input.Path,
                diagnostics
            );
            var sibJsonSeparator = _ReadOptionalStringProperty(
                sibling.Root,
                "separator",
                sibling.Input.Path,
                diagnostics
            );
            var sibJsonIsolate = _ReadOptionalBoolProperty(sibling.Root, "isolate", sibling.Input.Path, diagnostics);

            var siblingVisibilityValid =
                string.IsNullOrWhiteSpace(sibJsonVisibility)
                || string.Equals(sibJsonVisibility!.Trim(), "public", StringComparison.OrdinalIgnoreCase)
                || string.Equals(sibJsonVisibility.Trim(), "internal", StringComparison.OrdinalIgnoreCase);

            if (!siblingVisibilityValid)
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.InvalidJson,
                        sibJsonVisibilityProp?.Value.Location ?? sibling.Root.Location,
                        new[]
                        {
                            Path.GetFileName(sibling.Input.Path),
                            $"Invalid visibility '{sibJsonVisibility!.Trim()}'; expected 'public' or 'internal'.",
                        }.ToEquatableArray()
                    )
                );
            }

            _CheckMetadataField(sibling, "Namespace", neutralNamespace, sibling.Input.Namespace, diagnostics);
            _CheckMetadataField(sibling, "Namespace", neutralNamespace, sibJsonNamespace, diagnostics);
            _CheckMetadataField(sibling, "ClassName", neutralClassName, sibling.Input.ClassName, diagnostics);
            _CheckMetadataField(sibling, "ClassName", neutralClassName, sibJsonName, diagnostics);
            _CheckMetadataField(
                sibling,
                "Prefix",
                neutralPrefix,
                sibling.Input.Prefix,
                diagnostics,
                allowEmptyValue: true
            );
            _CheckMetadataField(sibling, "Prefix", neutralPrefix, sibJsonPrefix, diagnostics, allowEmptyValue: true);
            _CheckMetadataField(
                sibling,
                "Visibility",
                neutralVisibility,
                sibling.Input.Visibility,
                diagnostics,
                comparison: StringComparison.OrdinalIgnoreCase
            );
            if (siblingVisibilityValid)
            {
                _CheckMetadataField(
                    sibling,
                    "Visibility",
                    neutralVisibility,
                    sibJsonVisibility,
                    diagnostics,
                    comparison: StringComparison.OrdinalIgnoreCase
                );
            }
            _CheckMetadataField(sibling, "CodeSeparator", neutralSeparator, sibling.Input.CodeSeparator, diagnostics);
            _CheckMetadataField(sibling, "CodeSeparator", neutralSeparator, sibJsonSeparator, diagnostics);
            if (sibJsonIsolate.HasValue)
            {
                var neutralIsolateStr = neutralJsonIsolate.HasValue
                    ? (neutralJsonIsolate.Value ? "true" : "false")
                    : null;
                var sibIsolateStr = sibJsonIsolate.Value ? "true" : "false";
                _CheckMetadataField(sibling, "Isolate", neutralIsolateStr, sibIsolateStr, diagnostics);
            }
        }
    }

    private static void _CheckMetadataField(
        ParsedFileEntry sibling,
        string propertyName,
        string? neutralValue,
        string? siblingValue,
        List<DiagnosticInfo> diagnostics,
        StringComparison comparison = StringComparison.Ordinal,
        bool allowEmptyValue = false
    )
    {
        if (allowEmptyValue ? siblingValue is null : string.IsNullOrWhiteSpace(siblingValue))
        {
            return;
        }

        if (!string.Equals(neutralValue?.Trim(), siblingValue!.Trim(), comparison))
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

            if (prop.Name.StartsWith("$", StringComparison.Ordinal))
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.InvalidJson,
                        prop.NameLocation,
                        new[]
                        {
                            Path.GetFileName(file.Input.Path),
                            $"Reserved directive key '{prop.Name}' is not supported at the catalog root; only '$schema' is allowed at the root.",
                        }.ToEquatableArray()
                    )
                );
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
                            $"Unknown root property '{prop.Name}'; expected errors, messages, text, name, prefix, namespace, visibility, separator, or isolate.",
                        }.ToEquatableArray()
                        : new[] { file.Culture, Path.GetFileName(file.Input.Path), prop.Name }.ToEquatableArray()
                )
            );
        }
    }

    private static string _FormatReservedDirectiveMessage(string directiveName, string parentPath) =>
        string.Equals(directiveName, "$plural", StringComparison.Ordinal)
            ? $"Directive '$plural' is only valid inside a plural entry object, not directly under '{parentPath}'."
            : $"Reserved directive key '{directiveName}' under '{parentPath}' is not supported; keys starting with '$' are reserved for generator directives.";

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

    private static bool? _ReadOptionalBoolProperty(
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

        if (prop.Value.Kind != JsonNodeKind.Boolean)
        {
            diagnostics.Add(
                new DiagnosticInfo(
                    DiagnosticDescriptors.InvalidJson,
                    prop.Value.Location,
                    new[]
                    {
                        Path.GetFileName(filePath),
                        $"Property '{name}' must be a boolean (true or false).",
                    }.ToEquatableArray()
                )
            );
            return null;
        }

        return prop.Value.BooleanValue;
    }

    private readonly record struct ResolvedEntryMetadata(
        List<CatalogParameterModel> Parameters,
        string? Description,
        bool IsolateBidi
    );

    private static ResolvedEntryMetadata? _ResolveEntryMetadata(
        CatalogSectionKind kind,
        bool? catalogIsolate,
        JsonProperty entryProp,
        JsonProperty? metadataProp,
        string keyPath,
        string localeLabel,
        IReadOnlyList<CatalogParameterModel> templateParameters,
        List<DiagnosticInfo> diagnostics
    )
    {
        var defaultIsolate = catalogIsolate ?? (kind is CatalogSectionKind.Errors or CatalogSectionKind.Messages);
        var requiredCaptured =
            kind == CatalogSectionKind.Errors
                ? templateParameters.Where(p => p.IsParam && !p.IsPluralCount).ToList()
                : [];

        if (metadataProp is null)
        {
            if (requiredCaptured.Count == 0)
            {
                return new ResolvedEntryMetadata(
                    [.. templateParameters],
                    Description: null,
                    IsolateBidi: defaultIsolate
                );
            }

            var capturedNames = string.Join(", ", requiredCaptured.Select(p => $"{{@{p.Name}}}"));
            var jsonEntries = string.Join(", ", requiredCaptured.Select(p => $"\"@{p.Name}\": \"<type>\""));
            diagnostics.Add(
                new DiagnosticInfo(
                    DiagnosticDescriptors.InvalidParamsEntry,
                    entryProp.Value.Location,
                    new[]
                    {
                        keyPath,
                        localeLabel,
                        $"Error captures {capturedNames} without declaring parameter types. Add sibling metadata: \"@{entryProp.Name}\": {{ \"params\": {{ {jsonEntries} }} }}.",
                    }.ToEquatableArray()
                )
            );
            return null;
        }

        if (metadataProp.Value.Kind != JsonNodeKind.Object)
        {
            diagnostics.Add(
                new DiagnosticInfo(
                    DiagnosticDescriptors.InvalidParamsEntry,
                    metadataProp.Value.Location,
                    new[]
                    {
                        keyPath,
                        localeLabel,
                        $"Entry metadata '{metadataProp.Name}' must be a JSON object.",
                    }.ToEquatableArray()
                )
            );
            return null;
        }

        var metaProperties = metadataProp.Value.Properties ?? [];
        if (metaProperties.Count == 0)
        {
            var supported =
                kind == CatalogSectionKind.Errors
                    ? "'params', 'description', or 'isolate'"
                    : "'description' or 'isolate'";
            diagnostics.Add(
                new DiagnosticInfo(
                    DiagnosticDescriptors.InvalidParamsEntry,
                    metadataProp.Value.Location,
                    new[]
                    {
                        keyPath,
                        localeLabel,
                        $"Entry metadata '{metadataProp.Name}' must define at least one of {supported}.",
                    }.ToEquatableArray()
                )
            );
            return null;
        }

        var hasStructureError = false;
        string? description = null;
        bool? entryIsolate = null;
        JsonProperty? paramsProp = null;

        foreach (var child in metaProperties)
        {
            if (string.Equals(child.Name, "params", StringComparison.Ordinal))
            {
                if (kind != CatalogSectionKind.Errors)
                {
                    diagnostics.Add(
                        new DiagnosticInfo(
                            DiagnosticDescriptors.InvalidParamsEntry,
                            child.NameLocation,
                            new[]
                            {
                                keyPath,
                                localeLabel,
                                $"'params' in '{metadataProp.Name}' is only supported in the 'errors' section.",
                            }.ToEquatableArray()
                        )
                    );
                    hasStructureError = true;
                }
                else
                {
                    paramsProp = child;
                }

                continue;
            }

            if (string.Equals(child.Name, "description", StringComparison.Ordinal))
            {
                if (child.Value.Kind != JsonNodeKind.String || string.IsNullOrWhiteSpace(child.Value.StringValue))
                {
                    diagnostics.Add(
                        new DiagnosticInfo(
                            DiagnosticDescriptors.InvalidParamsEntry,
                            child.Value.Location,
                            new[]
                            {
                                keyPath,
                                localeLabel,
                                $"'description' in '{metadataProp.Name}' must be a non-empty string.",
                            }.ToEquatableArray()
                        )
                    );
                    hasStructureError = true;
                }
                else
                {
                    description = child.Value.StringValue!.Trim();
                }

                continue;
            }

            if (string.Equals(child.Name, "isolate", StringComparison.Ordinal))
            {
                if (child.Value.Kind != JsonNodeKind.Boolean)
                {
                    diagnostics.Add(
                        new DiagnosticInfo(
                            DiagnosticDescriptors.InvalidParamsEntry,
                            child.Value.Location,
                            new[]
                            {
                                keyPath,
                                localeLabel,
                                $"'isolate' in '{metadataProp.Name}' must be a boolean (true or false).",
                            }.ToEquatableArray()
                        )
                    );
                    hasStructureError = true;
                }
                else
                {
                    entryIsolate = child.Value.BooleanValue;
                }

                continue;
            }

            var supportedList =
                kind == CatalogSectionKind.Errors
                    ? "'params', 'description', and 'isolate'"
                    : "'description' and 'isolate'";
            diagnostics.Add(
                new DiagnosticInfo(
                    DiagnosticDescriptors.InvalidParamsEntry,
                    child.NameLocation,
                    new[]
                    {
                        keyPath,
                        localeLabel,
                        $"Unknown property '{child.Name}' in '{metadataProp.Name}'; supported properties are {supportedList}.",
                    }.ToEquatableArray()
                )
            );
            hasStructureError = true;
        }

        List<CatalogParameterModel>? resolvedParams;
        if (kind == CatalogSectionKind.Errors)
        {
            if (paramsProp is not null)
            {
                resolvedParams = _ParseTypedParamsObject(
                    metadataProp.Name,
                    paramsProp,
                    keyPath,
                    localeLabel,
                    templateParameters,
                    requiredCaptured,
                    diagnostics
                );
            }
            else if (requiredCaptured.Count > 0)
            {
                if (!hasStructureError)
                {
                    var capturedNames = string.Join(", ", requiredCaptured.Select(p => $"{{@{p.Name}}}"));
                    var jsonEntries = string.Join(", ", requiredCaptured.Select(p => $"\"@{p.Name}\": \"<type>\""));
                    diagnostics.Add(
                        new DiagnosticInfo(
                            DiagnosticDescriptors.InvalidParamsEntry,
                            metadataProp.Value.Location,
                            new[]
                            {
                                keyPath,
                                localeLabel,
                                $"Error captures {capturedNames} without declaring parameter types. Add \"params\": {{ {jsonEntries} }} to '{metadataProp.Name}'.",
                            }.ToEquatableArray()
                        )
                    );
                }

                resolvedParams = null;
            }
            else
            {
                resolvedParams = [.. templateParameters];
            }
        }
        else
        {
            resolvedParams = [.. templateParameters];
        }

        if (hasStructureError || resolvedParams is null)
        {
            return null;
        }

        return new ResolvedEntryMetadata(resolvedParams, description, entryIsolate ?? defaultIsolate);
    }

    private static List<CatalogParameterModel>? _ParseTypedParamsObject(
        string metadataKeyName,
        JsonProperty paramsProp,
        string keyPath,
        string localeLabel,
        IReadOnlyList<CatalogParameterModel> templateParameters,
        List<CatalogParameterModel> requiredCaptured,
        List<DiagnosticInfo> diagnostics
    )
    {
        if (paramsProp.Value.Kind == JsonNodeKind.Array)
        {
            diagnostics.Add(
                new DiagnosticInfo(
                    DiagnosticDescriptors.InvalidParamsEntry,
                    paramsProp.Value.Location,
                    new[]
                    {
                        keyPath,
                        localeLabel,
                        "'params' must be a JSON object mapping '@name' to a scalar type (for example { \"@existingOrderId\": \"Guid\" }); the array form is no longer supported.",
                    }.ToEquatableArray()
                )
            );
            return null;
        }

        if (
            paramsProp.Value.Kind != JsonNodeKind.Object
            || paramsProp.Value.Properties is not { Count: > 0 } paramProps
        )
        {
            diagnostics.Add(
                new DiagnosticInfo(
                    DiagnosticDescriptors.InvalidParamsEntry,
                    paramsProp.Value.Location,
                    new[]
                    {
                        keyPath,
                        localeLabel,
                        "'params' must be a non-empty JSON object mapping '@name' to a scalar type (for example { \"@existingOrderId\": \"Guid\" }).",
                    }.ToEquatableArray()
                )
            );
            return null;
        }

        var templateByIgnoreCase = new Dictionary<string, CatalogParameterModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var tp in templateParameters)
        {
            if (!templateByIgnoreCase.ContainsKey(tp.Name))
            {
                templateByIgnoreCase.Add(tp.Name, tp);
            }
        }

        var templateParamTypes = new Dictionary<string, (string DeclaredType, string? CSharpType)>(
            StringComparer.Ordinal
        );
        var wireOnlyParams = new List<CatalogParameterModel>();
        var seenByIgnoreCase = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var mentionedByIgnoreCase = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasError = false;

        foreach (var paramProp in paramProps)
        {
            var rawKey = paramProp.Name;
            if (!rawKey.StartsWith("@", StringComparison.Ordinal))
            {
                if (TemplateParser.IsValidPlaceholderIdentifier(rawKey))
                {
                    mentionedByIgnoreCase.Add(TemplateParser.ToCamelCase(rawKey));
                }

                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.InvalidParamsEntry,
                        paramProp.NameLocation,
                        new[]
                        {
                            keyPath,
                            localeLabel,
                            $"Prefix '{rawKey}' with '@' ('@{rawKey}'); every key in 'params' is a wire parameter.",
                        }.ToEquatableArray()
                    )
                );
                hasError = true;
                continue;
            }

            var rawName = rawKey.Substring(1);
            if (rawName.Length == 0)
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.InvalidParamsEntry,
                        paramProp.NameLocation,
                        new[]
                        {
                            keyPath,
                            localeLabel,
                            "Parameter key '@' in 'params' is missing a name (for example '@existingOrderId').",
                        }.ToEquatableArray()
                    )
                );
                hasError = true;
                continue;
            }

            if (!TemplateParser.IsValidPlaceholderIdentifier(rawName))
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.InvalidParamsEntry,
                        paramProp.NameLocation,
                        new[]
                        {
                            keyPath,
                            localeLabel,
                            $"Parameter name '{rawName}' in '{rawKey}' is not a valid identifier.",
                        }.ToEquatableArray()
                    )
                );
                hasError = true;
                continue;
            }

            var camelName = TemplateParser.ToCamelCase(rawName);
            mentionedByIgnoreCase.Add(camelName);

            if (paramProp.Value.Kind != JsonNodeKind.String || string.IsNullOrWhiteSpace(paramProp.Value.StringValue))
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.InvalidParamsEntry,
                        paramProp.Value.Location,
                        new[]
                        {
                            keyPath,
                            localeLabel,
                            $"Parameter '{rawKey}' must specify a scalar type string ({_AllowedParamTypeList}).",
                        }.ToEquatableArray()
                    )
                );
                hasError = true;
                continue;
            }

            var rawType = paramProp.Value.StringValue!.Trim();
            var isNullable = rawType.EndsWith("?", StringComparison.Ordinal);
            var baseType = isNullable ? rawType.Substring(0, rawType.Length - 1) : rawType;

            if (!_AllowedParamTypes.TryGetValue(baseType, out var csharpType))
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.InvalidParamsEntry,
                        paramProp.Value.Location,
                        new[]
                        {
                            keyPath,
                            localeLabel,
                            $"Unsupported parameter type '{rawType}' for '{rawKey}'; allowed types are {_AllowedParamTypeList} (wire-only non-any types may end with '?').",
                        }.ToEquatableArray()
                    )
                );
                hasError = true;
                continue;
            }

            if (isNullable && string.Equals(baseType, "any", StringComparison.Ordinal))
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.InvalidParamsEntry,
                        paramProp.Value.Location,
                        new[]
                        {
                            keyPath,
                            localeLabel,
                            $"Type 'any?' on '{rawKey}' is not valid; use 'any' without '?' or a concrete nullable scalar type.",
                        }.ToEquatableArray()
                    )
                );
                hasError = true;
                continue;
            }

            if (seenByIgnoreCase.TryGetValue(camelName, out var existingRawKey))
            {
                var reason = string.Equals(existingRawKey, rawKey, StringComparison.Ordinal)
                    ? $"Duplicate parameter '{rawKey}' in 'params'."
                    : $"Parameters '{existingRawKey}' and '{rawKey}' in 'params' collide on wire parameter name '{camelName}'.";

                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.InvalidParamsEntry,
                        paramProp.NameLocation,
                        new[] { keyPath, localeLabel, reason }.ToEquatableArray()
                    )
                );
                hasError = true;
                continue;
            }

            seenByIgnoreCase.Add(camelName, rawKey);

            if (templateByIgnoreCase.TryGetValue(camelName, out var existingTemplate))
            {
                var existingName = string.IsNullOrEmpty(existingTemplate.RawName)
                    ? existingTemplate.Name
                    : existingTemplate.RawName;

                if (existingTemplate.IsPluralCount)
                {
                    var reason = existingTemplate.IsParam
                        ? $"Plural count parameter '{rawKey}' is already typed as 'long' by '$plural'; remove '{rawKey}' from 'params'."
                        : $"Parameter '{rawKey}' collides with '$plural' parameter '{existingName}'; use '\"$plural\": \"@{existingName}\"' instead (plural counts are always 'long').";
                    diagnostics.Add(
                        new DiagnosticInfo(
                            DiagnosticDescriptors.InvalidParamsEntry,
                            paramProp.NameLocation,
                            new[] { keyPath, localeLabel, reason }.ToEquatableArray()
                        )
                    );
                    hasError = true;
                    continue;
                }

                if (!existingTemplate.IsParam)
                {
                    diagnostics.Add(
                        new DiagnosticInfo(
                            DiagnosticDescriptors.InvalidParamsEntry,
                            paramProp.NameLocation,
                            new[]
                            {
                                keyPath,
                                localeLabel,
                                $"Parameter '{rawKey}' collides with non-captured template placeholder '{{{existingName}}}'; use '{{@{existingName}}}' in the message to send it to clients, or remove '{rawKey}' from 'params'.",
                            }.ToEquatableArray()
                        )
                    );
                    hasError = true;
                    continue;
                }

                if (!string.Equals(camelName, existingTemplate.Name, StringComparison.Ordinal))
                {
                    diagnostics.Add(
                        new DiagnosticInfo(
                            DiagnosticDescriptors.InvalidParamsEntry,
                            paramProp.NameLocation,
                            new[]
                            {
                                keyPath,
                                localeLabel,
                                $"Parameter '{rawKey}' collides case-insensitively with template placeholder '{{@{existingName}}}'; use '@{existingTemplate.Name}' to match its exact casing.",
                            }.ToEquatableArray()
                        )
                    );
                    hasError = true;
                    continue;
                }

                if (isNullable)
                {
                    diagnostics.Add(
                        new DiagnosticInfo(
                            DiagnosticDescriptors.InvalidParamsEntry,
                            paramProp.Value.Location,
                            new[]
                            {
                                keyPath,
                                localeLabel,
                                $"Template placeholder '{{@{existingName}}}' cannot be nullable ('{rawType}'); remove '?' or make it a wire-only parameter.",
                            }.ToEquatableArray()
                        )
                    );
                    hasError = true;
                    continue;
                }

                templateParamTypes.Add(existingTemplate.Name, (baseType, csharpType));
                continue;
            }

            wireOnlyParams.Add(
                new CatalogParameterModel(
                    camelName,
                    TemplateParser.EscapeParameterName(camelName),
                    "T" + TemplateParser.ToPascalCase(camelName),
                    IsParam: true,
                    IsPluralCount: false,
                    RawName: rawName,
                    IsWireOnly: true,
                    DeclaredType: baseType,
                    CSharpType: csharpType,
                    IsNullable: isNullable
                )
            );
        }

        // Verify every captured template placeholder has a declared type in params.
        var wireOnlyNames = wireOnlyParams.Select(p => p.Name).ToList();
        foreach (var captured in requiredCaptured)
        {
            if (templateParamTypes.ContainsKey(captured.Name))
            {
                continue;
            }

            // Skip reporting a missing type if this parameter was already mentioned (for example with an invalid type or missing '@').
            if (mentionedByIgnoreCase.Contains(captured.Name))
            {
                continue;
            }

            var suggestion = _FindClosestName(captured.Name, wireOnlyNames);
            var action = suggestion is not null
                ? $"Rename '@{suggestion}' to '@{captured.Name}' or add \"@{captured.Name}\": \"<type>\" to '{metadataKeyName}.params'."
                : $"Add \"@{captured.Name}\": \"<type>\" to '{metadataKeyName}.params'.";
            diagnostics.Add(
                new DiagnosticInfo(
                    DiagnosticDescriptors.InvalidParamsEntry,
                    paramsProp.Value.Location,
                    new[]
                    {
                        keyPath,
                        localeLabel,
                        $"Captured placeholder '{{@{captured.Name}}}' is missing from '{metadataKeyName}.params'. {action}",
                    }.ToEquatableArray()
                )
            );
            hasError = true;
        }

        if (hasError)
        {
            return null;
        }

        var result = new List<CatalogParameterModel>(templateParameters.Count + wireOnlyParams.Count);
        foreach (var tp in templateParameters)
        {
            if (templateParamTypes.TryGetValue(tp.Name, out var typed))
            {
                result.Add(tp with { DeclaredType = typed.DeclaredType, CSharpType = typed.CSharpType });
            }
            else
            {
                result.Add(tp);
            }
        }

        result.AddRange(wireOnlyParams);
        return result;
    }

    private static string? _FindClosestName(string target, List<string> candidates)
    {
        string? best = null;
        var bestDistance = 3; // Only suggest edits at Levenshtein distance <= 2.

        foreach (var candidate in candidates)
        {
            var distance = _LevenshteinDistanceIgnoreCase(target, candidate);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = candidate;
            }
        }

        return best;
    }

    private static int _LevenshteinDistanceIgnoreCase(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 2)
        {
            return 3;
        }

        var prev = new int[b.Length + 1];
        var curr = new int[b.Length + 1];

        for (var j = 0; j <= b.Length; j++)
        {
            prev[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            var ca = char.ToLowerInvariant(a[i - 1]);
            for (var j = 1; j <= b.Length; j++)
            {
                var cb = char.ToLowerInvariant(b[j - 1]);
                var cost = ca == cb ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }

            (prev, curr) = (curr, prev);
        }

        return prev[b.Length];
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
        // Roslyn rejects '@' in hint names, so drop keyword escapes from the generated file name.
        var safeNs = ns.Replace("@", string.Empty);
        var safeBase = baseName.Replace("@", string.Empty);
        var candidate = string.IsNullOrEmpty(safeNs) ? safeBase : $"{safeNs}.{safeBase}";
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
    /// Recognizes standard BCP-47 culture tags (known two- or three-letter ISO-639 primary language with optional
    /// 4-letter script and/or 2-letter / 3-digit region, such as <c>en</c>, <c>ar</c>, <c>ar-EG</c>, <c>fil</c>,
    /// <c>ckb</c>, <c>zh-Hans-CN</c>, <c>es-419</c>), or an exact match for the configured neutral culture. Avoids
    /// misclassifying dotted stems like <c>My.App.res.json</c> or <c>Order.UI.res.json</c>.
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

        if (
            parts[0].Length is not (2 or 3)
            || !_IsAllAsciiLetters(parts[0])
            || !_KnownLanguageSubtags.Contains(parts[0])
        )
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
