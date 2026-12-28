// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generator.Resources.Diagnostics;
using Headless.Generator.Resources.Emitting;
using Headless.Generator.Resources.Parsing;
using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Headless.Generator.Resources;

/// <summary>
/// Incremental Roslyn source generator that compiles per-slice JSON resource catalogs into strongly-typed
/// <c>*Errors</c>, <c>*Messages</c>, and <c>*Text</c> classes with zero-allocation parameterless descriptors,
/// generic <c>string.Create</c> formatting, zero-reflection wire-contract registration, and opt-in
/// <c>IErrorDescriptionLocalizer</c> generation.
/// </summary>
[Generator]
public sealed class ResourceCatalogGenerator : IIncrementalGenerator
{
    /// <summary>Tracking names of pipeline steps; incremental caching tests assert these stay cached on unrelated edits.</summary>
    internal static class TrackingNames
    {
        public const string GlobalOptions = nameof(GlobalOptions);
        public const string CompilationEnv = nameof(CompilationEnv);
        public const string CatalogFiles = nameof(CatalogFiles);
        public const string PartialOverrides = nameof(PartialOverrides);
        public const string CatalogBuild = nameof(CatalogBuild);
        public const string ErrorLocalizers = nameof(ErrorLocalizers);
        public const string Diagnostics = nameof(Diagnostics);
    }

    private const string _GenerateErrorLocalizerAttributeName = "Headless.Primitives.GenerateErrorLocalizerAttribute";
    private const string _ErrorTypeName = "Headless.Primitives.Error";
    private const string _IErrorDescriptionLocalizerTypeName = "Headless.Api.IErrorDescriptionLocalizer";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var globalOptions = context
            .AnalyzerConfigOptionsProvider.Select(static (provider, _) => ReadGlobalOptions(provider))
            .WithTrackingName(TrackingNames.GlobalOptions);

        var compilationEnv = context
            .CompilationProvider.Select(static (compilation, _) => _ReadCompilationEnvironment(compilation))
            .WithTrackingName(TrackingNames.CompilationEnv);

        var catalogFiles = context
            .AdditionalTextsProvider.Combine(context.AnalyzerConfigOptionsProvider)
            .Select(static (pair, ct) => _ReadCatalogFile(pair.Left, pair.Right, ct))
            .Where(static file => file is not null)
            .Select(static (file, _) => file!)
            .Collect()
            .Select(static (files, _) => files.ToEquatableArray())
            .WithTrackingName(TrackingNames.CatalogFiles);

        // Extract only compact "FullTypeName::MethodName" strings for user-declared public methods inside
        // partial *Errors / *Messages / *Text classes so no symbols/syntax nodes cross pipeline boundaries.
        var partialOverrides = context
            .SyntaxProvider.CreateSyntaxProvider(
                predicate: static (node, _) => _IsPartialCatalogMethodCandidate(node),
                transform: static (ctx, _) => _ExtractPartialOverrideKey(ctx)
            )
            .Where(static key => key is not null)
            .Select(static (key, _) => key!)
            .Collect()
            .Select(
                static (keys, _) =>
                    keys.Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToEquatableArray()
            )
            .WithTrackingName(TrackingNames.PartialOverrides);

        var catalogBuild = catalogFiles
            .Combine(globalOptions)
            .Combine(compilationEnv)
            .Select(static (tuple, _) => CatalogModelBuilder.Build(tuple.Left.Left, tuple.Left.Right, tuple.Right))
            .WithTrackingName(TrackingNames.CatalogBuild);

        // Opt-in [GenerateErrorLocalizer] targets discovered via ForAttributeWithMetadataName.
        var errorLocalizers = context
            .SyntaxProvider.ForAttributeWithMetadataName(
                _GenerateErrorLocalizerAttributeName,
                predicate: static (node, _) => node is ClassDeclarationSyntax,
                transform: static (ctx, _) => _ExtractErrorLocalizerTarget(ctx)
            )
            .Collect()
            .Select(static (items, _) => items.ToEquatableArray())
            .WithTrackingName(TrackingNames.ErrorLocalizers);

        // 1. Emit per-catalog source files (depends only on catalogs + partial overrides, not diagnostics).
        context.RegisterSourceOutput(
            catalogBuild.Select(static (b, _) => b.Catalogs).Combine(partialOverrides),
            static (spc, pair) =>
            {
                var (catalogs, overrides) = pair;
                if (catalogs.Count == 0)
                {
                    return;
                }

                var overrideSet = new HashSet<string>(overrides, StringComparer.Ordinal);
                foreach (var catalog in catalogs)
                {
                    CatalogEmitter.EmitCatalog(spc, catalog, overrideSet);
                }
            }
        );

        // 2. Emit assembly-level zero-reflection wire-contract catalog registration.
        context.RegisterSourceOutput(
            catalogBuild.Select(static (b, _) => b.WireCodes).Combine(compilationEnv),
            static (spc, pair) =>
            {
                var (wireCodes, env) = pair;
                CatalogEmitter.EmitAssemblyWireCatalog(spc, env.AssemblyName, env.HasHeadlessPrimitives, wireCodes);
            }
        );

        // 3. Emit opt-in [GenerateErrorLocalizer] classes.
        context.RegisterSourceOutput(
            errorLocalizers.Combine(catalogBuild.Select(static (b, _) => b.Catalogs)).Combine(partialOverrides),
            static (spc, tuple) =>
            {
                var ((targets, catalogs), overrides) = tuple;
                if (targets.Count == 0)
                {
                    return;
                }

                var overrideSet = new HashSet<string>(overrides, StringComparer.Ordinal);
                foreach (var target in targets)
                {
                    CatalogEmitter.EmitErrorLocalizer(spc, target, catalogs, overrideSet);
                }
            }
        );

        // 4. Report diagnostics independently of source emission.
        var allDiagnostics = catalogBuild
            .Select(static (b, _) => b.Diagnostics)
            .Combine(errorLocalizers)
            .Select(
                static (pair, _) =>
                {
                    var list = new List<DiagnosticInfo>(pair.Left.Count);
                    list.AddRange(pair.Left);

                    foreach (var target in pair.Right)
                    {
                        list.AddRange(target.Diagnostics);
                    }

                    return list.ToEquatableArray();
                }
            )
            .WithTrackingName(TrackingNames.Diagnostics);

        context.RegisterDiagnosticsOutput(allDiagnostics);
    }

    internal static ResourceCatalogGlobalOptions ReadGlobalOptions(AnalyzerConfigOptionsProvider provider)
    {
        var global = provider.GlobalOptions;
        global.TryGetValue("build_property.RootNamespace", out var rootNamespace);
        global.TryGetValue("build_property.ProjectDir", out var projectDir);
        global.TryGetValue("build_property.HeadlessResourcesNeutralCulture", out var neutralCulture);
        global.TryGetValue("build_property.HeadlessResourcesCodeSeparator", out var codeSeparator);
        global.TryGetValue("build_property.HeadlessResourcesVisibility", out var visibility);

        return new ResourceCatalogGlobalOptions(
            RootNamespace: rootNamespace ?? string.Empty,
            ProjectDir: projectDir ?? string.Empty,
            NeutralCulture: string.IsNullOrWhiteSpace(neutralCulture) ? "en" : neutralCulture!.Trim(),
            CodeSeparator: string.IsNullOrEmpty(codeSeparator) ? ":" : codeSeparator!,
            Visibility: string.IsNullOrWhiteSpace(visibility) ? "public" : visibility!.Trim()
        );
    }

    private static CompilationEnvironment _ReadCompilationEnvironment(Compilation compilation)
    {
        return new CompilationEnvironment(
            AssemblyName: compilation.AssemblyName ?? "GeneratedResources",
            HasHeadlessPrimitives: compilation.GetTypeByMetadataName(_ErrorTypeName) is not null,
            HasIErrorDescriptionLocalizer: compilation.GetTypeByMetadataName(_IErrorDescriptionLocalizerTypeName)
                is not null
        );
    }

    /// <summary>Whether the build compiles the file as a catalog, by its name or by its item metadata.</summary>
    internal static bool IsCatalog(AdditionalText additionalText, AnalyzerConfigOptionsProvider optionsProvider)
    {
        if (!additionalText.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var fileOptions = optionsProvider.GetOptions(additionalText);

        return (
                additionalText.Path.EndsWith(".res.json", StringComparison.OrdinalIgnoreCase)
                || _IsMarkedTrue(fileOptions, "HeadlessResource")
            ) && !_IsMarkedTrue(fileOptions, "SkipFile");
    }

    private static bool _IsMarkedTrue(AnalyzerConfigOptions fileOptions, string metadata) =>
        fileOptions.TryGetValue("build_metadata.AdditionalFiles." + metadata, out var value)
        && string.Equals(value?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    private static CatalogFileInput? _ReadCatalogFile(
        AdditionalText additionalText,
        AnalyzerConfigOptionsProvider optionsProvider,
        CancellationToken cancellationToken
    )
    {
        if (!IsCatalog(additionalText, optionsProvider))
        {
            return null;
        }

        var path = additionalText.Path;
        var fileOptions = optionsProvider.GetOptions(additionalText);

        fileOptions.TryGetValue("build_metadata.AdditionalFiles.Namespace", out var ns);
        fileOptions.TryGetValue("build_metadata.AdditionalFiles.ClassName", out var className);
        fileOptions.TryGetValue("build_metadata.AdditionalFiles.Prefix", out var prefix);
        fileOptions.TryGetValue("build_metadata.AdditionalFiles.Visibility", out var visibility);
        fileOptions.TryGetValue("build_metadata.AdditionalFiles.CodeSeparator", out var separator);
        fileOptions.TryGetValue("build_metadata.AdditionalFiles.NeutralCulture", out var neutralCulture);
        fileOptions.TryGetValue("build_metadata.AdditionalFiles.Link", out var link);

        var sourceText = additionalText.GetText(cancellationToken);

        return new CatalogFileInput(
            Path: path,
            Text: sourceText?.ToString(),
            IsExplicitResource: _IsMarkedTrue(fileOptions, "HeadlessResource"),
            SkipFile: false,
            Namespace: string.IsNullOrWhiteSpace(ns) ? null : ns,
            ClassName: string.IsNullOrWhiteSpace(className) ? null : className,
            Prefix: prefix?.Length > 0 ? prefix : null,
            Visibility: string.IsNullOrWhiteSpace(visibility) ? null : visibility,
            CodeSeparator: string.IsNullOrEmpty(separator) ? null : separator,
            NeutralCulture: string.IsNullOrWhiteSpace(neutralCulture) ? null : neutralCulture,
            Link: string.IsNullOrWhiteSpace(link) ? null : link
        );
    }

    private static bool _IsPartialCatalogMethodCandidate(SyntaxNode node)
    {
        if (node is not MethodDeclarationSyntax method)
        {
            return false;
        }

        if (!method.Modifiers.Any(SyntaxKind.PublicKeyword) || !method.Modifiers.Any(SyntaxKind.StaticKeyword))
        {
            return false;
        }

        if (
            method.Parent is not ClassDeclarationSyntax parentClass
            || !parentClass.Modifiers.Any(SyntaxKind.PartialKeyword)
        )
        {
            return false;
        }

        // Walk up to the outermost enclosing class to check if it looks like a catalog class (*Errors / *Messages / *Text).
        var outer = parentClass;
        while (outer.Parent is ClassDeclarationSyntax enclosing)
        {
            if (!enclosing.Modifiers.Any(SyntaxKind.PartialKeyword))
            {
                return false;
            }

            outer = enclosing;
        }

        var name = outer.Identifier.ValueText;
        return name.EndsWith("Errors", StringComparison.Ordinal)
            || name.EndsWith("Messages", StringComparison.Ordinal)
            || name.EndsWith("Text", StringComparison.Ordinal);
    }

    private static string? _ExtractPartialOverrideKey(GeneratorSyntaxContext context)
    {
        if (context.Node is not MethodDeclarationSyntax method)
        {
            return null;
        }

        if (context.SemanticModel.GetDeclaredSymbol(method) is not IMethodSymbol symbol)
        {
            return null;
        }

        if (symbol.DeclaredAccessibility != Accessibility.Public || !symbol.IsStatic || symbol.ContainingType is null)
        {
            return null;
        }

        var fullTypeName = _FullTypeName(symbol.ContainingType);
        return $"{fullTypeName}::{symbol.Name}";
    }

    private static ErrorLocalizerTargetModel _ExtractErrorLocalizerTarget(GeneratorAttributeSyntaxContext context)
    {
        var diagnostics = new List<DiagnosticInfo>();
        var classDecl = (ClassDeclarationSyntax)context.TargetNode;
        var symbol = (INamedTypeSymbol)context.TargetSymbol;
        var location = classDecl.Identifier.GetLocation();

        var isPartial = classDecl.Modifiers.Any(SyntaxKind.PartialKeyword);
        var isValidShape = isPartial && !symbol.IsStatic && !symbol.IsGenericType && symbol.ContainingType is null;

        if (!isValidShape)
        {
            diagnostics.Add(
                DiagnosticInfo.Create(
                    DiagnosticDescriptors.InvalidErrorLocalizerTarget,
                    location,
                    symbol.ToDisplayString()
                )
            );
        }

        var hasLocalizerInterface =
            context.SemanticModel.Compilation.GetTypeByMetadataName(_IErrorDescriptionLocalizerTypeName) is not null;
        if (!hasLocalizerInterface)
        {
            diagnostics.Add(
                DiagnosticInfo.Create(DiagnosticDescriptors.MissingApiAbstractionsReference, location, symbol.Name)
            );
        }

        var selectedCatalogs = new List<string>();
        foreach (var attr in context.Attributes)
        {
            if (attr.ConstructorArguments.Length == 1 && attr.ConstructorArguments[0].Kind == TypedConstantKind.Array)
            {
                foreach (var item in attr.ConstructorArguments[0].Values)
                {
                    if (item.Value is INamedTypeSymbol catalogType)
                    {
                        // A catalog type emitted by this same generator run may still be an IErrorTypeSymbol during
                        // attribute extraction; match by simple class name in that case.
                        selectedCatalogs.Add(
                            catalogType.TypeKind == TypeKind.Error ? "*" + catalogType.Name : _FullTypeName(catalogType)
                        );
                    }
                }
            }
        }

        var ns = symbol.ContainingNamespace is { IsGlobalNamespace: false }
            ? symbol.ContainingNamespace.ToDisplayString()
            : string.Empty;

        var accessibility = symbol.DeclaredAccessibility switch
        {
            Accessibility.Public => "public",
            _ => "internal",
        };

        return new ErrorLocalizerTargetModel(
            Namespace: ns,
            ClassName: symbol.Name,
            Accessibility: accessibility,
            SelectedCatalogFullNames: selectedCatalogs.OrderBy(s => s, StringComparer.Ordinal).ToEquatableArray(),
            IsValid: diagnostics.Count == 0,
            Diagnostics: diagnostics.ToEquatableArray()
        );
    }

    private static string _FullTypeName(INamedTypeSymbol type)
    {
        var names = new Stack<string>();
        var current = type;
        while (current is not null)
        {
            names.Push(current.Name);
            current = current.ContainingType;
        }

        var ns = type.ContainingNamespace is { IsGlobalNamespace: false }
            ? type.ContainingNamespace.ToDisplayString()
            : string.Empty;

        var typePath = string.Join(".", names);
        return string.IsNullOrEmpty(ns) ? typePath : $"{ns}.{typePath}";
    }
}
