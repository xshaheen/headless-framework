// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generators;
using Headless.Resources.Generator.Diagnostics;
using Headless.Resources.Generator.Emitting;
using Headless.Resources.Generator.Parsing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Headless.Resources.Generator;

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
    private const int _MaxUsingAliasDepth = 8;

    private static readonly SymbolDisplayFormat _SourceNameFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.WithGlobalNamespaceStyle(SymbolDisplayGlobalNamespaceStyle.Omitted);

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
                predicate: static (node, _) => node is TypeDeclarationSyntax,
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

    internal static string ReadNeutralCulture(
        AdditionalText additionalText,
        AnalyzerConfigOptionsProvider optionsProvider,
        string defaultNeutralCulture
    )
    {
        var fileOptions = optionsProvider.GetOptions(additionalText);
        fileOptions.TryGetValue("build_metadata.AdditionalFiles.NeutralCulture", out var neutralCulture);
        return string.IsNullOrWhiteSpace(neutralCulture) ? defaultNeutralCulture : neutralCulture!.Trim();
    }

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
        var typeDecl = (TypeDeclarationSyntax)context.TargetNode;
        var symbol = (INamedTypeSymbol)context.TargetSymbol;
        var location = typeDecl.Identifier.GetLocation();

        var isPartial = typeDecl.Modifiers.Any(SyntaxKind.PartialKeyword);
        var isValidShape =
            typeDecl is ClassDeclarationSyntax
            && !symbol.IsRecord
            && isPartial
            && !symbol.IsStatic
            && !symbol.IsGenericType
            && !symbol.IsFileLocal
            && symbol.ContainingType is null;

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
            if (
                attr.ConstructorArguments.Length == 1
                && attr.ConstructorArguments[0] is { Kind: TypedConstantKind.Array, IsNull: false } catalogArg
            )
            {
                var syntaxTypeArgs = _ExtractTypeOfSyntaxes(attr);
                var values = catalogArg.Values;

                for (var i = 0; i < values.Length; i++)
                {
                    if (values[i].Value is not INamedTypeSymbol catalogType)
                    {
                        continue;
                    }

                    if (catalogType.TypeKind != TypeKind.Error)
                    {
                        selectedCatalogs.Add(_FullTypeName(catalogType));
                        continue;
                    }

                    var typeSyntax = i < syntaxTypeArgs.Count ? syntaxTypeArgs[i] : null;
                    _AddErrorCatalogSelection(selectedCatalogs, catalogType, typeSyntax, context.SemanticModel, symbol);
                }
            }
        }

        var ns = symbol.ContainingNamespace is { IsGlobalNamespace: false }
            ? symbol.ContainingNamespace.ToDisplayString(_SourceNameFormat)
            : string.Empty;

        var accessibility = symbol.DeclaredAccessibility switch
        {
            Accessibility.Public => "public",
            _ => "internal",
        };

        return new ErrorLocalizerTargetModel(
            Namespace: ns,
            ClassName: _EscapeIdentifier(symbol.Name),
            Accessibility: accessibility,
            SelectedCatalogFullNames: selectedCatalogs.OrderBy(s => s, StringComparer.Ordinal).ToEquatableArray(),
            IsValid: diagnostics.Count == 0,
            Diagnostics: diagnostics.ToEquatableArray()
        );
    }

    private static List<TypeSyntax?> _ExtractTypeOfSyntaxes(AttributeData attr)
    {
        var result = new List<TypeSyntax?>();
        if (attr.ApplicationSyntaxReference?.GetSyntax() is not AttributeSyntax { ArgumentList: { } argList })
        {
            return result;
        }

        foreach (var arg in argList.Arguments)
        {
            if (
                arg.NameEquals is not null
                || (
                    arg.NameColon is not null
                    && !string.Equals(arg.NameColon.Name.Identifier.ValueText, "catalogTypes", StringComparison.Ordinal)
                )
            )
            {
                continue;
            }

            _CollectTypeOfSyntaxes(arg.Expression, result);
        }

        return result;
    }

    private static void _CollectTypeOfSyntaxes(ExpressionSyntax expr, List<TypeSyntax?> result)
    {
        while (expr is ParenthesizedExpressionSyntax paren)
        {
            expr = paren.Expression;
        }

        if (
            expr is PostfixUnaryExpressionSyntax postfix
            && postfix.IsKind(SyntaxKind.SuppressNullableWarningExpression)
        )
        {
            _CollectTypeOfSyntaxes(postfix.Operand, result);
            return;
        }

        if (expr is CastExpressionSyntax cast)
        {
            _CollectTypeOfSyntaxes(cast.Expression, result);
            return;
        }

        switch (expr)
        {
            case TypeOfExpressionSyntax typeOfExpr:
                result.Add(typeOfExpr.Type);
                break;
            case ArrayCreationExpressionSyntax { Initializer: { } init }:
                foreach (var item in init.Expressions)
                {
                    _CollectTypeOfSyntaxes(item, result);
                }

                break;
            case ArrayCreationExpressionSyntax { Initializer: null }:
                break;
            case ImplicitArrayCreationExpressionSyntax { Initializer: { } init }:
                foreach (var item in init.Expressions)
                {
                    _CollectTypeOfSyntaxes(item, result);
                }

                break;
            case CollectionExpressionSyntax collection:
                foreach (var elem in collection.Elements)
                {
                    if (elem is ExpressionElementSyntax exprElem)
                    {
                        _CollectTypeOfSyntaxes(exprElem.Expression, result);
                    }
                    else
                    {
                        result.Add(null);
                    }
                }

                break;
            default:
                // Keep syntax indices aligned with ConstructorArguments[0].Values when an element is null or non-typeof.
                result.Add(null);
                break;
        }
    }

    private static void _AddErrorCatalogSelection(
        List<string> selectedCatalogs,
        INamedTypeSymbol catalogType,
        TypeSyntax? typeSyntax,
        SemanticModel semanticModel,
        INamedTypeSymbol targetSymbol
    )
    {
        if (typeSyntax is QualifiedNameSyntax qualified)
        {
            var leftSymbol = semanticModel.GetSymbolInfo(qualified.Left).Symbol;
            if (leftSymbol is INamespaceSymbol { IsGlobalNamespace: false } resolvedNs)
            {
                selectedCatalogs.Add(
                    $"{resolvedNs.ToDisplayString(_SourceNameFormat)}.{_EscapeIdentifier(qualified.Right.Identifier.ValueText)}"
                );
                return;
            }

            if (leftSymbol is INamedTypeSymbol resolvedType)
            {
                selectedCatalogs.Add(
                    $"{_FullTypeName(resolvedType)}.{_EscapeIdentifier(qualified.Right.Identifier.ValueText)}"
                );
                return;
            }

            if (_TryResolveAliasQualifiedPath(qualified, semanticModel, out var aliasQualifiedSelector))
            {
                selectedCatalogs.Add(aliasQualifiedSelector);
                return;
            }

            var rawQualified = _ExtractDottedTypeName(qualified, out var isGlobalQualified);
            if (!string.IsNullOrEmpty(rawQualified))
            {
                if (isGlobalQualified)
                {
                    selectedCatalogs.Add(rawQualified);
                }
                else
                {
                    var scopes = _BuildQualifiedScopeCandidates(
                        qualified,
                        rawQualified,
                        targetSymbol.ContainingNamespace,
                        semanticModel
                    );
                    selectedCatalogs.Add(string.Join(";", scopes));
                }

                return;
            }
        }
        else if (typeSyntax is AliasQualifiedNameSyntax aliasQualified)
        {
            if (string.Equals(aliasQualified.Alias.Identifier.ValueText, "global", StringComparison.Ordinal))
            {
                selectedCatalogs.Add(_EscapeIdentifier(aliasQualified.Name.Identifier.ValueText));
                return;
            }

            var aliasSymbol = semanticModel.GetSymbolInfo(aliasQualified.Alias).Symbol;
            if (aliasSymbol is INamespaceSymbol { IsGlobalNamespace: false } aliasNs)
            {
                selectedCatalogs.Add(
                    $"{aliasNs.ToDisplayString(_SourceNameFormat)}.{_EscapeIdentifier(aliasQualified.Name.Identifier.ValueText)}"
                );
                return;
            }

            if (_TryResolveAliasQualifiedPath(aliasQualified, semanticModel, out var aliasQualifiedSelector))
            {
                selectedCatalogs.Add(aliasQualifiedSelector);
                return;
            }
        }
        else if (typeSyntax is IdentifierNameSyntax identifier)
        {
            var rawSimpleName = identifier.Identifier.ValueText;
            var escapedSimpleName = _EscapeIdentifier(rawSimpleName);
            var scopes = _BuildLexicalScopeCandidates(
                identifier,
                targetSymbol.ContainingNamespace,
                rawSimpleName,
                escapedSimpleName,
                semanticModel,
                out var resolvedByAlias
            );

            if (!resolvedByAlias)
            {
                // Fall back to simple-name match only if no lexical scope or alias matched (e.g., global usings in another file).
                scopes.Add("*" + escapedSimpleName);
            }

            selectedCatalogs.Add(string.Join(";", scopes));
            return;
        }

        selectedCatalogs.Add("*" + _EscapeIdentifier(catalogType.Name));
    }

    private static bool _TryResolveAliasQualifiedPath(
        TypeSyntax syntax,
        SemanticModel semanticModel,
        out string selector
    )
    {
        var suffixSegments = new Stack<string>();
        var current = syntax;
        while (current is QualifiedNameSyntax qualified)
        {
            suffixSegments.Push(_EscapeIdentifier(qualified.Right.Identifier.ValueText));
            current = qualified.Left;
        }

        if (
            current is not AliasQualifiedNameSyntax aliasQualified
            || string.Equals(aliasQualified.Alias.Identifier.ValueText, "global", StringComparison.Ordinal)
        )
        {
            selector = string.Empty;
            return false;
        }

        suffixSegments.Push(_EscapeIdentifier(aliasQualified.Name.Identifier.ValueText));
        var suffix = string.Join(".", suffixSegments);
        var aliasName = aliasQualified.Alias.Identifier.ValueText;

        var aliasSymbol = semanticModel.GetSymbolInfo(aliasQualified.Alias).Symbol;
        if (aliasSymbol is INamespaceSymbol { IsGlobalNamespace: false } aliasNs)
        {
            selector = $"{aliasNs.ToDisplayString(_SourceNameFormat)}.{suffix}";
            return true;
        }

        var scopes = new List<string>();
        _ExpandUsingAliasInEnclosingScopes(
            scopes,
            aliasQualified.Parent,
            aliasName,
            suffix,
            aliasQualified.Alias,
            semanticModel,
            depth: 0
        );

        if (scopes.Count > 0)
        {
            selector = string.Join(";", scopes);
            return true;
        }

        selector = string.Empty;
        return false;
    }

    private static List<string> _BuildQualifiedScopeCandidates(
        QualifiedNameSyntax qualified,
        string rawQualified,
        INamespaceSymbol? containingNs,
        SemanticModel semanticModel
    )
    {
        var suffixSegments = new Stack<string>();
        TypeSyntax leftmost = qualified;
        while (leftmost is QualifiedNameSyntax q)
        {
            suffixSegments.Push(_EscapeIdentifier(q.Right.Identifier.ValueText));
            leftmost = q.Left;
        }

        var rootId = leftmost as IdentifierNameSyntax;
        var rootAliasName = rootId?.Identifier.ValueText;
        var suffix = suffixSegments.Count > 0 ? string.Join(".", suffixSegments) : string.Empty;

        var scopes = new List<string>();
        var nsStack = _BuildNamespaceStack(containingNs);
        var nsIndex = 0;

        for (var current = qualified.Parent; current is not null; current = current.Parent)
        {
            if (current is BaseNamespaceDeclarationSyntax nsDecl)
            {
                var declParts = _CountNamespaceSegments(nsDecl.Name);
                var remaining = Math.Min(declParts, nsStack.Count - nsIndex);

                if (remaining > 0)
                {
                    scopes.Add($"{nsStack[nsIndex++]}.{rawQualified}");
                }

                if (rootAliasName is not null && _TryFindAliasDirective(nsDecl.Usings, rootAliasName) is { } nsAlias)
                {
                    _AppendExpandedAliasDirective(scopes, nsAlias, suffix, semanticModel, depth: 0);
                    return scopes;
                }

                for (var i = 1; i < remaining; i++)
                {
                    scopes.Add($"{nsStack[nsIndex++]}.{rawQualified}");
                }
            }
            else if (current is CompilationUnitSyntax cu)
            {
                while (nsIndex < nsStack.Count)
                {
                    scopes.Add($"{nsStack[nsIndex++]}.{rawQualified}");
                }

                if (rootAliasName is not null && _TryFindAliasDirective(cu.Usings, rootAliasName) is { } cuAlias)
                {
                    _AppendExpandedAliasDirective(scopes, cuAlias, suffix, semanticModel, depth: 0);
                    return scopes;
                }

                if (rootId is not null && _TryAppendSemanticAlias(scopes, rootId, suffix, semanticModel, depth: 0))
                {
                    return scopes;
                }

                scopes.Add(rawQualified);
            }
        }

        return scopes;
    }

    private static List<string> _BuildLexicalScopeCandidates(
        IdentifierNameSyntax identifier,
        INamespaceSymbol? containingNs,
        string rawSimpleName,
        string escapedSimpleName,
        SemanticModel semanticModel,
        out bool resolvedByAlias
    )
    {
        resolvedByAlias = false;
        var scopes = new List<string>();

        // Walk syntax scopes from innermost enclosing namespace outward to compilation unit, mirroring C# name lookup:
        // at each namespace level, check the namespace itself first, then its using directives.
        var nsStack = _BuildNamespaceStack(containingNs);
        var nsIndex = 0;

        for (var current = identifier.Parent; current is not null; current = current.Parent)
        {
            if (current is BaseNamespaceDeclarationSyntax nsDecl)
            {
                var declParts = _CountNamespaceSegments(nsDecl.Name);
                var remaining = Math.Min(declParts, nsStack.Count - nsIndex);

                // In C#, `namespace A.B { using X; }` searches A.B, then X, then A.
                if (remaining > 0)
                {
                    scopes.Add($"{nsStack[nsIndex++]}.{escapedSimpleName}");
                }

                if (_TryFindAliasDirective(nsDecl.Usings, rawSimpleName) is { } nsAlias)
                {
                    _AppendExpandedAliasDirective(scopes, nsAlias, suffix: string.Empty, semanticModel, depth: 0);
                    resolvedByAlias = true;
                    return scopes;
                }

                var usings = _ExtractUsingCandidates(nsDecl.Usings, escapedSimpleName);
                if (usings.Count > 0)
                {
                    scopes.Add(string.Join(",", usings));
                }

                for (var i = 1; i < remaining; i++)
                {
                    scopes.Add($"{nsStack[nsIndex++]}.{escapedSimpleName}");
                }
            }
            else if (current is CompilationUnitSyntax cu)
            {
                while (nsIndex < nsStack.Count)
                {
                    scopes.Add($"{nsStack[nsIndex++]}.{escapedSimpleName}");
                }

                if (_TryFindAliasDirective(cu.Usings, rawSimpleName) is { } cuAlias)
                {
                    _AppendExpandedAliasDirective(scopes, cuAlias, suffix: string.Empty, semanticModel, depth: 0);
                    resolvedByAlias = true;
                    return scopes;
                }

                if (_TryAppendSemanticAlias(scopes, identifier, suffix: string.Empty, semanticModel, depth: 0))
                {
                    resolvedByAlias = true;
                    return scopes;
                }

                scopes.Add(escapedSimpleName);

                var usings = _ExtractUsingCandidates(cu.Usings, escapedSimpleName);
                if (usings.Count > 0)
                {
                    scopes.Add(string.Join(",", usings));
                }
            }
        }

        return scopes;
    }

    private static List<string> _BuildNamespaceStack(INamespaceSymbol? containingNs)
    {
        var nsStack = new List<string>();
        for (var ns = containingNs; ns is { IsGlobalNamespace: false }; ns = ns.ContainingNamespace)
        {
            nsStack.Add(ns.ToDisplayString(_SourceNameFormat));
        }

        return nsStack;
    }

    private static UsingDirectiveSyntax? _TryFindAliasDirective(
        SyntaxList<UsingDirectiveSyntax> usings,
        string aliasName
    )
    {
        foreach (var u in usings)
        {
            if (
                u.Alias is not null
                && u.Name is not null
                && string.Equals(u.Alias.Name.Identifier.ValueText, aliasName, StringComparison.Ordinal)
            )
            {
                return u;
            }
        }

        return null;
    }

    private static void _ExpandUsingAliasInEnclosingScopes(
        List<string> scopes,
        SyntaxNode? startScope,
        string aliasName,
        string suffix,
        IdentifierNameSyntax? aliasIdentifier,
        SemanticModel semanticModel,
        int depth
    )
    {
        if (depth >= _MaxUsingAliasDepth)
        {
            return;
        }

        for (var current = startScope; current is not null; current = current.Parent)
        {
            if (current is BaseNamespaceDeclarationSyntax nsDecl)
            {
                if (_TryFindAliasDirective(nsDecl.Usings, aliasName) is { } nsAlias)
                {
                    _AppendExpandedAliasDirective(scopes, nsAlias, suffix, semanticModel, depth + 1);
                    return;
                }
            }
            else if (current is CompilationUnitSyntax cu)
            {
                if (_TryFindAliasDirective(cu.Usings, aliasName) is { } cuAlias)
                {
                    _AppendExpandedAliasDirective(scopes, cuAlias, suffix, semanticModel, depth + 1);
                    return;
                }
            }
        }

        if (aliasIdentifier is not null)
        {
            _TryAppendSemanticAlias(scopes, aliasIdentifier, suffix, semanticModel, depth + 1);
        }
    }

    private static bool _TryAppendSemanticAlias(
        List<string> scopes,
        IdentifierNameSyntax nameSyntax,
        string suffix,
        SemanticModel semanticModel,
        int depth
    )
    {
        if (depth >= _MaxUsingAliasDepth)
        {
            return false;
        }

        if (semanticModel.GetAliasInfo(nameSyntax) is { } aliasSymbol)
        {
            if (aliasSymbol.Target is INamespaceSymbol { IsGlobalNamespace: false } targetNs)
            {
                var nsPath = targetNs.ToDisplayString(_SourceNameFormat);
                scopes.Add(string.IsNullOrEmpty(suffix) ? nsPath : $"{nsPath}.{suffix}");
                return true;
            }

            if (aliasSymbol.Target is INamedTypeSymbol { TypeKind: not TypeKind.Error } targetType)
            {
                var typePath = _FullTypeName(targetType);
                scopes.Add(string.IsNullOrEmpty(suffix) ? typePath : $"{typePath}.{suffix}");
                return true;
            }

            if (
                aliasSymbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is SyntaxNode declNode
                && declNode.FirstAncestorOrSelf<UsingDirectiveSyntax>() is { } usingDirective
            )
            {
                var beforeCount = scopes.Count;
                _AppendExpandedAliasDirective(scopes, usingDirective, suffix, semanticModel, depth + 1);
                return scopes.Count > beforeCount;
            }
        }

        // Global using aliases whose target is not yet generated may not bind via GetAliasInfo; scan compilation global usings.
        var aliasName = nameSyntax.Identifier.ValueText;
        foreach (var tree in semanticModel.Compilation.SyntaxTrees)
        {
            if (tree.GetRoot() is not CompilationUnitSyntax root)
            {
                continue;
            }

            foreach (var u in root.Usings)
            {
                if (
                    u.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword)
                    && u.Alias is not null
                    && u.Name is not null
                    && string.Equals(u.Alias.Name.Identifier.ValueText, aliasName, StringComparison.Ordinal)
                )
                {
                    var beforeCount = scopes.Count;
                    _AppendExpandedAliasDirective(scopes, u, suffix, semanticModel, depth + 1);
                    return scopes.Count > beforeCount;
                }
            }
        }

        return false;
    }

    private static void _AppendExpandedAliasDirective(
        List<string> scopes,
        UsingDirectiveSyntax aliasDirective,
        string suffix,
        SemanticModel semanticModel,
        int depth
    )
    {
        if (depth >= _MaxUsingAliasDepth || aliasDirective.Name is null)
        {
            return;
        }

        var targetName = aliasDirective.Name;
        var targetPath = _ExtractDottedTypeName(targetName, out var isGlobalQualified);
        if (string.IsNullOrEmpty(targetPath))
        {
            return;
        }

        var combined = string.IsNullOrEmpty(suffix) ? targetPath : $"{targetPath}.{suffix}";

        if (isGlobalQualified)
        {
            scopes.Add(combined);
            return;
        }

        // A using alias inside a namespace may reference an enclosing namespace or an outer-scope alias.
        var enclosingNamespaces = _GetSyntaxEnclosingNamespaces(aliasDirective);
        foreach (var ns in enclosingNamespaces)
        {
            scopes.Add($"{ns}.{combined}");
        }

        if (aliasDirective.Parent?.Parent is { } outerScope)
        {
            var suffixSegments = new Stack<string>();
            if (!string.IsNullOrEmpty(suffix))
            {
                suffixSegments.Push(suffix);
            }

            TypeSyntax leftmost = targetName;
            while (leftmost is QualifiedNameSyntax q)
            {
                suffixSegments.Push(_EscapeIdentifier(q.Right.Identifier.ValueText));
                leftmost = q.Left;
            }

            string? outerAliasName = null;
            if (leftmost is IdentifierNameSyntax targetRoot)
            {
                outerAliasName = targetRoot.Identifier.ValueText;
            }
            else if (
                leftmost is AliasQualifiedNameSyntax targetAlias
                && !string.Equals(targetAlias.Alias.Identifier.ValueText, "global", StringComparison.Ordinal)
            )
            {
                suffixSegments.Push(_EscapeIdentifier(targetAlias.Name.Identifier.ValueText));
                outerAliasName = targetAlias.Alias.Identifier.ValueText;
            }

            if (outerAliasName is not null)
            {
                var nestedSuffix = suffixSegments.Count > 0 ? string.Join(".", suffixSegments) : string.Empty;
                var beforeOuter = scopes.Count;
                _ExpandUsingAliasInEnclosingScopes(
                    scopes,
                    outerScope,
                    outerAliasName,
                    nestedSuffix,
                    aliasIdentifier: null,
                    semanticModel,
                    depth + 1
                );

                if (scopes.Count > beforeOuter)
                {
                    return;
                }
            }
        }

        scopes.Add(combined);
    }

    private static List<string> _GetSyntaxEnclosingNamespaces(SyntaxNode node)
    {
        var parts = new List<string>();
        for (var current = node.Parent; current is not null; current = current.Parent)
        {
            if (current is BaseNamespaceDeclarationSyntax nsDecl)
            {
                var nsName = _ExtractDottedTypeName(nsDecl.Name, out _);
                if (!string.IsNullOrEmpty(nsName))
                {
                    var segments = nsName.Split('.');
                    for (var i = segments.Length - 1; i >= 0; i--)
                    {
                        parts.Add(segments[i]);
                    }
                }
            }
        }

        parts.Reverse();
        var result = new List<string>(parts.Count);
        for (var count = parts.Count; count >= 1; count--)
        {
            result.Add(string.Join(".", parts.Take(count)));
        }

        return result;
    }

    private static int _CountNamespaceSegments(NameSyntax name)
    {
        return name is QualifiedNameSyntax qualified ? _CountNamespaceSegments(qualified.Left) + 1 : 1;
    }

    private static List<string> _ExtractUsingCandidates(SyntaxList<UsingDirectiveSyntax> usings, string simpleName)
    {
        var list = new List<string>();
        foreach (var u in usings)
        {
            if (u.Alias is not null || u.StaticKeyword.IsKind(SyntaxKind.StaticKeyword) || u.Name is null)
            {
                continue;
            }

            var nsName = _ExtractDottedTypeName(u.Name, out _);
            if (!string.IsNullOrEmpty(nsName))
            {
                list.Add($"{nsName}.{simpleName}");
            }
        }

        return list;
    }

    private static string _ExtractDottedTypeName(TypeSyntax syntax, out bool isGlobalQualified)
    {
        switch (syntax)
        {
            case IdentifierNameSyntax id:
                isGlobalQualified = false;
                return _EscapeIdentifier(id.Identifier.ValueText);
            case AliasQualifiedNameSyntax alias:
                isGlobalQualified = string.Equals(alias.Alias.Identifier.ValueText, "global", StringComparison.Ordinal);
                return isGlobalQualified
                    ? _EscapeIdentifier(alias.Name.Identifier.ValueText)
                    : $"{_EscapeIdentifier(alias.Alias.Identifier.ValueText)}.{_EscapeIdentifier(alias.Name.Identifier.ValueText)}";
            case QualifiedNameSyntax qualified:
                var left = _ExtractDottedTypeName(qualified.Left, out isGlobalQualified);
                var right = _EscapeIdentifier(qualified.Right.Identifier.ValueText);
                return string.IsNullOrEmpty(left) ? right : $"{left}.{right}";
            default:
                isGlobalQualified = false;
                return string.Empty;
        }
    }

    private static string _EscapeIdentifier(string identifier) =>
        SyntaxFacts.GetKeywordKind(identifier) != SyntaxKind.None ? "@" + identifier : identifier;

    private static string _FullTypeName(INamedTypeSymbol type)
    {
        var names = new Stack<string>();
        var current = type;
        while (current is not null)
        {
            names.Push(_EscapeIdentifier(current.Name));
            current = current.ContainingType;
        }

        var ns = type.ContainingNamespace is { IsGlobalNamespace: false }
            ? type.ContainingNamespace.ToDisplayString(_SourceNameFormat)
            : string.Empty;

        var typePath = string.Join(".", names);
        return string.IsNullOrEmpty(ns) ? typePath : $"{ns}.{typePath}";
    }
}
