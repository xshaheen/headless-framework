// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text;
using Headless.Generators;
using Headless.Resources.Generator.Parsing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Headless.Resources.Generator.Emitting;

internal static class CatalogEmitter
{
    private const string _GeneratorName = "Headless.Resources.Generator";

    private static readonly HashSet<string> _SystemObjectMembers =
    [
        with(StringComparer.Ordinal),
        "Equals",
        "ReferenceEquals",
        "ToString",
        "GetHashCode",
        "GetType",
        "MemberwiseClone",
    ];

    public static void EmitCatalog(
        SourceProductionContext context,
        CatalogEmitModel catalog,
        HashSet<string> partialOverrides
    )
    {
        var sb = new SourceCodeBuilder();
        sb.AppendSourceHeader(_GeneratorName);
        sb.AppendNamespace(catalog.Namespace);

        var first = true;
        if (catalog.Errors is not null)
        {
            _EmitSection(sb, catalog, catalog.Errors, partialOverrides);
            first = false;
        }

        if (catalog.Messages is not null)
        {
            if (!first)
            {
                sb.NewLine();
            }

            _EmitSection(sb, catalog, catalog.Messages, partialOverrides);
            first = false;
        }

        if (catalog.Text is not null)
        {
            if (!first)
            {
                sb.NewLine();
            }

            _EmitSection(sb, catalog, catalog.Text, partialOverrides);
        }

        context.AddSource($"{catalog.HintNameBase}.g.cs", sb.ToSourceText());
    }

    public static void EmitAssemblyWireCatalog(
        SourceProductionContext context,
        string assemblyName,
        bool hasHeadlessPrimitives,
        EquatableArray<CatalogWireCodeRegistration> wireCodes
    )
    {
        if (!hasHeadlessPrimitives || wireCodes.Count == 0)
        {
            return;
        }

        var ns = NamespaceName.From(assemblyName);
        var sb = new SourceCodeBuilder();
        sb.AppendSourceHeader(_GeneratorName);
        sb.AppendLine(
            $"[assembly: global::Headless.Primitives.ResourceCatalogAttribute(typeof(global::{ns}.__HeadlessResourceCatalog))]"
        );
        sb.NewLine();
        sb.AppendNamespace(ns);
        sb.AppendLine(
            "[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]"
        );
        sb.AppendLine($"[global::System.CodeDom.Compiler.GeneratedCode(\"{_GeneratorName}\", \"1.0.0\")]");
        sb.AppendLine("internal sealed class __HeadlessResourceCatalog : global::Headless.Primitives.IResourceCatalog");
        sb.OpenBracket();
        sb.AppendLine("private static readonly global::Headless.Primitives.ResourceCatalogEntry[] _Entries =");
        sb.AppendLine("[");

        var ordered = wireCodes
            .OrderBy(c => c.Kind)
            .ThenBy(c => c.Code, StringComparer.Ordinal)
            .ThenBy(c => c.TypeFullName, StringComparer.Ordinal)
            .ThenBy(c => c.ConstantName, StringComparer.Ordinal);

        foreach (var entry in ordered)
        {
            var kindExpr =
                entry.Kind == CatalogSectionKind.Errors
                    ? "global::Headless.Primitives.ResourceCatalogKind.Error"
                    : "global::Headless.Primitives.ResourceCatalogKind.Message";

            var trailingArgs =
                entry.Kind == CatalogSectionKind.Errors
                    ? entry.Description is not null
                        ? $", {_FormatWireParams(entry.Params)}, {SymbolDisplay.FormatLiteral(entry.Description, quote: true)}"
                        : $", {_FormatWireParams(entry.Params)}"
                    : entry.Description is not null
                        ? $", null, {SymbolDisplay.FormatLiteral(entry.Description, quote: true)}"
                        : "";

            if (entry.ErrorKind is { } errorKind)
            {
                trailingArgs += $", ErrorKind: global::Headless.Primitives.ResourceCatalogErrorKind.{errorKind}";
            }

            sb.AppendIndentation()
                .ContinueLine(
                    $"new({SymbolDisplay.FormatLiteral(entry.Code, quote: true)}, {kindExpr}, {SymbolDisplay.FormatLiteral(assemblyName, quote: true)}, {SymbolDisplay.FormatLiteral(entry.TypeFullName, quote: true)}, {SymbolDisplay.FormatLiteral(entry.ConstantName, quote: true)}, {SymbolDisplay.FormatLiteral(entry.Group, quote: true)}{trailingArgs}),"
                );
        }

        sb.AppendLine("];");
        sb.NewLine();
        sb.AppendLine(
            "public global::System.Collections.Generic.IReadOnlyList<global::Headless.Primitives.ResourceCatalogEntry> Entries => _Entries;"
        );
        sb.CloseBracket();

        context.AddSource("HeadlessResourceCatalog.g.cs", sb.ToSourceText());
    }

    private static string _FormatWireParams(EquatableArray<CatalogWireParamRegistration> wireParams)
    {
        if (wireParams.Count == 0)
        {
            return "[]";
        }

        var items = string.Join(
            ", ",
            wireParams.Select(p =>
            {
                var typeExpr = _ParamTypeExpression(p.DeclaredType);
                var nullableSuffix = p.IsNullable ? ", true" : "";
                return $"new({SymbolDisplay.FormatLiteral(p.Name, quote: true)}, {typeExpr}{nullableSuffix})";
            })
        );

        return $"[{items}]";
    }

    private static string _ParamTypeExpression(string declaredType) =>
        declaredType switch
        {
            "string" => "global::Headless.Primitives.ResourceCatalogParamType.String",
            "bool" => "global::Headless.Primitives.ResourceCatalogParamType.Bool",
            "int" => "global::Headless.Primitives.ResourceCatalogParamType.Int",
            "long" => "global::Headless.Primitives.ResourceCatalogParamType.Long",
            "decimal" => "global::Headless.Primitives.ResourceCatalogParamType.Decimal",
            "double" => "global::Headless.Primitives.ResourceCatalogParamType.Double",
            "Guid" => "global::Headless.Primitives.ResourceCatalogParamType.Guid",
            "DateOnly" => "global::Headless.Primitives.ResourceCatalogParamType.DateOnly",
            "DateTimeOffset" => "global::Headless.Primitives.ResourceCatalogParamType.DateTimeOffset",
            "TimeSpan" => "global::Headless.Primitives.ResourceCatalogParamType.TimeSpan",
            _ => "global::Headless.Primitives.ResourceCatalogParamType.Any",
        };

    public static void EmitErrorLocalizer(
        SourceProductionContext context,
        ErrorLocalizerTargetModel target,
        EquatableArray<CatalogEmitModel> catalogs,
        HashSet<string> partialOverrides
    )
    {
        if (!target.IsValid)
        {
            return;
        }

        List<CatalogEmitModel> matchingCatalogs;
        if (target.SelectedCatalogFullNames.Count == 0)
        {
            matchingCatalogs = [.. catalogs.Where(c => c.Errors is not null)];
        }
        else
        {
            var errorCatalogs = catalogs.Where(c => c.Errors is not null).ToList();
            var matchedIndices = new HashSet<int>();

            foreach (var selector in target.SelectedCatalogFullNames)
            {
                // Semicolon separates ordered lexical scope levels; stop at the first scope that matches a catalog.
                foreach (var scope in selector.Split(';'))
                {
                    if (scope.Length == 0)
                    {
                        continue;
                    }

                    var exactCandidates = new HashSet<string>(StringComparer.Ordinal);
                    var wildcardCandidates = new HashSet<string>(StringComparer.Ordinal);

                    foreach (var candidate in scope.Split(','))
                    {
                        if (candidate.StartsWith("*", StringComparison.Ordinal))
                        {
                            wildcardCandidates.Add(candidate.Substring(1));
                        }
                        else if (candidate.Length > 0)
                        {
                            exactCandidates.Add(candidate);
                        }
                    }

                    var matchedInScope = false;
                    for (var i = 0; i < errorCatalogs.Count; i++)
                    {
                        var c = errorCatalogs[i];
                        var fullName = string.IsNullOrEmpty(c.Namespace)
                            ? c.Errors!.ClassName
                            : $"{c.Namespace}.{c.Errors!.ClassName}";

                        if (exactCandidates.Contains(fullName) || wildcardCandidates.Contains(c.Errors!.ClassName))
                        {
                            matchedIndices.Add(i);
                            matchedInScope = true;
                        }
                    }

                    if (matchedInScope)
                    {
                        break;
                    }
                }
            }

            matchingCatalogs = [];
            for (var i = 0; i < errorCatalogs.Count; i++)
            {
                if (matchedIndices.Contains(i))
                {
                    matchingCatalogs.Add(errorCatalogs[i]);
                }
            }
        }

        var sb = new SourceCodeBuilder();
        sb.AppendSourceHeader(_GeneratorName);
        sb.AppendNamespace(target.Namespace);
        sb.AppendLine($"[global::System.CodeDom.Compiler.GeneratedCode(\"{_GeneratorName}\", \"1.0.0\")]");
        sb.AppendLine(
            $"{target.Accessibility} partial class {target.ClassName} : global::Headless.Api.IErrorDescriptionLocalizer"
        );
        sb.OpenBracket();
        sb.AppendLine("/// <inheritdoc/>");
        sb.AppendLine("public string? Localize(global::Headless.Primitives.Error error)");
        sb.OpenBracket();
        sb.AppendLine("if (error is null)");
        sb.OpenBracket();
        sb.AppendLine("return null;");
        sb.CloseBracket();
        sb.NewLine();
        sb.AppendLine("var uiCulture = global::System.Globalization.CultureInfo.CurrentUICulture;");
        sb.AppendLine("var formatCulture = global::System.Globalization.CultureInfo.CurrentCulture;");
        sb.NewLine();
        sb.AppendLine("switch (error.Code)");
        sb.OpenBracket();

        var emittedCodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var catalog in matchingCatalogs)
        {
            var rootPrefix = string.IsNullOrEmpty(catalog.Namespace)
                ? $"global::{catalog.Errors!.ClassName}"
                : $"global::{catalog.Namespace}.{catalog.Errors!.ClassName}";

            _EmitLocalizerCases(sb, catalog.Errors!.Root, rootPrefix, rootPrefix, partialOverrides, emittedCodes);
        }

        sb.AppendLine("default:");
        sb.AppendIndentation().ContinueLine("return null;");
        sb.CloseBracket();
        sb.CloseBracket();
        sb.CloseBracket();

        // Roslyn rejects '@' in hint names, so drop keyword escapes from the generated file name.
        var safeNs = target.Namespace.Replace("@", string.Empty);
        var safeClass = target.ClassName.Replace("@", string.Empty);
        var hintName = string.IsNullOrEmpty(safeNs)
            ? $"{safeClass}.ErrorLocalizer.g.cs"
            : $"{safeNs}.{safeClass}.ErrorLocalizer.g.cs";

        context.AddSource(hintName, sb.ToSourceText());
    }

    private static void _EmitLocalizerCases(
        SourceCodeBuilder sb,
        CatalogNodeModel node,
        string typeExprPrefix,
        string codesExprPrefix,
        HashSet<string> partialOverrides,
        HashSet<string> emittedCodes
    )
    {
        foreach (var entry in node.Entries)
        {
            if (entry.WireCode is null || !emittedCodes.Add(entry.WireCode))
            {
                continue;
            }

            // Skip entries overridden with a private _Method (not callable from another class unless same class)
            // or parameterized entries with non-captured placeholders (their values are not in error.Params).
            var typeFullNameNoGlobal = typeExprPrefix.Substring("global::".Length);
            if (partialOverrides.Contains($"{typeFullNameNoGlobal}::{entry.MemberName}"))
            {
                continue;
            }

            var hasLocalized = entry.Templates.Count > 1;

            if (entry.Parameters.Count == 0 && !entry.IsPlural && !_RequiresWait(entry))
            {
                sb.AppendLine($"case {SymbolDisplay.FormatLiteral(entry.WireCode, quote: true)}:");
                sb.AppendIndentation().ContinueLine($"return {typeExprPrefix}.{entry.MemberName}(uiCulture).Message;");
                continue;
            }

            // Can localize parameterized errors when every template parameter is captured via {@param} (available in error.Params).
            // Call the internal generic __Format helper directly so concrete factory types, wire-only params, and retryAfter never get in the way.
            if (entry.Parameters.All(p => p.IsParam))
            {
                var formattedParameters = entry.Parameters.Where(p => !p.IsWireOnly).ToList();

                if (formattedParameters.Count == 0)
                {
                    var callArgs = hasLocalized ? "uiCulture" : string.Empty;
                    sb.AppendLine($"case {SymbolDisplay.FormatLiteral(entry.WireCode, quote: true)}:");
                    sb.AppendIndentation()
                        .ContinueLine($"return {typeExprPrefix}.__Format.{entry.MemberName}({callArgs});");
                    continue;
                }

                sb.AppendLine($"case {SymbolDisplay.FormatLiteral(entry.WireCode, quote: true)}:");
                sb.OpenBracket();
                sb.AppendLine("if (error.Params is null)");
                sb.OpenBracket();
                sb.AppendLine("return null;");
                sb.CloseBracket();

                var args = new List<string>(formattedParameters.Count + 2);
                for (var i = 0; i < formattedParameters.Count; i++)
                {
                    var p = formattedParameters[i];
                    var idx = i.ToString(CultureInfo.InvariantCulture);
                    var varName = $"__p{idx}";
                    sb.AppendLine(
                        $"if (!error.Params.TryGetValue({SymbolDisplay.FormatLiteral(p.Name, quote: true)}, out var {varName}))"
                    );
                    sb.OpenBracket();
                    sb.AppendLine("return null;");
                    sb.CloseBracket();

                    if (p.IsPluralCount)
                    {
                        var longName = $"__n{idx}";
                        sb.AppendLine($"long {longName};");
                        sb.AppendLine($"if ({varName} is long __l{idx}) {{ {longName} = __l{idx}; }}");
                        sb.AppendLine($"else if ({varName} is int __i{idx}) {{ {longName} = __i{idx}; }}");
                        sb.AppendLine($"else if ({varName} is short __s{idx}) {{ {longName} = __s{idx}; }}");
                        sb.AppendLine($"else if ({varName} is byte __b{idx}) {{ {longName} = __b{idx}; }}");
                        sb.AppendLine("else { return null; }");
                        args.Add(longName);
                    }
                    else
                    {
                        args.Add(varName);
                    }
                }

                if (hasLocalized)
                {
                    args.Add("uiCulture");
                }

                args.Add("formatCulture");
                sb.AppendLine($"return {typeExprPrefix}.__Format.{entry.MemberName}({string.Join(", ", args)});");
                sb.CloseBracket();
            }
        }

        foreach (var child in node.Children)
        {
            _EmitLocalizerCases(
                sb,
                child,
                $"{typeExprPrefix}.{child.Name}",
                $"{codesExprPrefix}.{child.Name}",
                partialOverrides,
                emittedCodes
            );
        }
    }

    private static void _EmitSection(
        SourceCodeBuilder sb,
        CatalogEmitModel catalog,
        CatalogSectionModel section,
        HashSet<string> partialOverrides
    )
    {
        if (section.EmitGeneratedCodeAttribute)
        {
            sb.AppendLine($"[global::System.CodeDom.Compiler.GeneratedCode(\"{_GeneratorName}\", \"1.0.0\")]");
        }

        sb.AppendLine($"{catalog.Visibility} static partial class {section.ClassName}");
        sb.OpenBracket();

        var fullTypeName = string.IsNullOrEmpty(catalog.Namespace)
            ? section.ClassName
            : $"{catalog.Namespace}.{section.ClassName}";

        if (section.Kind is CatalogSectionKind.Errors or CatalogSectionKind.Messages)
        {
            sb.AppendSummary($"Machine-readable wire codes for <see cref=\"{section.ClassName}\"/>.");
            sb.AppendLine("public static partial class Codes");
            sb.OpenBracket();
            _EmitCodesNode(sb, section.Kind, section.Root);
            sb.CloseBracket();
            sb.NewLine();
        }

        _EmitMembersNode(
            sb,
            catalog,
            section.Kind,
            section.Root,
            fullTypeName: fullTypeName,
            codesPathPrefix: "Codes",
            partialOverrides: partialOverrides
        );

        sb.CloseBracket();
    }

    private static void _EmitCodesNode(SourceCodeBuilder sb, CatalogSectionKind kind, CatalogNodeModel node)
    {
        var first = true;

        foreach (var entry in node.Entries)
        {
            if (entry.WireCode is null)
            {
                continue;
            }

            if (!first)
            {
                sb.NewLine();
            }

            if (entry.Description is not null)
            {
                sb.AppendSummary($"Wire code <c>{_EscapeXml(entry.WireCode)}</c>: {_EscapeXml(entry.Description)}");
                sb.AppendLine($"/// <remarks>Default message: \"{_EscapeXml(entry.NeutralSummary)}\".</remarks>");
            }
            else
            {
                sb.AppendSummary($"Wire code <c>{_EscapeXml(entry.WireCode)}</c>: {_EscapeXml(entry.NeutralSummary)}");
            }

            if (kind is CatalogSectionKind.Errors)
            {
                var names = entry
                    .Parameters.Where(static parameter => parameter.IsParam)
                    .Select(static parameter => SymbolDisplay.FormatLiteral(parameter.Name, quote: true));
                sb.AppendLine(
                    $"[global::Headless.Primitives.ResourceCatalogParamsAttribute({string.Join(", ", names)})]"
                );
            }

            var constNew = _SystemObjectMembers.Contains(entry.MemberName) ? "new " : string.Empty;
            sb.AppendLine(
                $"public {constNew}const string {entry.MemberName} = {SymbolDisplay.FormatLiteral(entry.WireCode, quote: true)};"
            );
            first = false;
        }

        foreach (var child in node.Children)
        {
            if (!first)
            {
                sb.NewLine();
            }

            var classNew = _SystemObjectMembers.Contains(child.Name) ? "new " : string.Empty;
            sb.AppendLine($"public {classNew}static partial class {child.Name}");
            sb.OpenBracket();
            _EmitCodesNode(sb, kind, child);
            sb.CloseBracket();
            first = false;
        }
    }

    private static void _EmitMembersNode(
        SourceCodeBuilder sb,
        CatalogEmitModel catalog,
        CatalogSectionKind kind,
        CatalogNodeModel node,
        string fullTypeName,
        string codesPathPrefix,
        HashSet<string> partialOverrides
    )
    {
        var first = true;

        foreach (var entry in node.Entries)
        {
            if (!first)
            {
                sb.NewLine();
            }

            var isOverridden = partialOverrides.Contains($"{fullTypeName}::{entry.MemberName}");
            var methodVisibility = isOverridden ? "private" : "public";
            var methodName = isOverridden ? "_" + entry.MemberName : entry.MemberName;
            var codeExpr = $"{codesPathPrefix}.{entry.MemberName}";

            if (entry.Parameters.Count == 0 && !entry.IsPlural && !_RequiresWait(entry))
            {
                _EmitParameterlessEntry(sb, kind, entry, methodVisibility, methodName, codeExpr);
            }
            else
            {
                _EmitParameterizedEntry(sb, catalog, kind, entry, methodVisibility, methodName, codeExpr);
            }

            first = false;
        }

        if (kind == CatalogSectionKind.Errors)
        {
            var formatEntries = node
                .Entries.Where(e => e.Parameters.Count > 0 || e.IsPlural || _RequiresWait(e))
                .ToList();

            if (formatEntries.Count > 0)
            {
                if (!first)
                {
                    sb.NewLine();
                }

                _EmitFormatClass(sb, catalog, formatEntries);
                first = false;
            }
        }

        foreach (var child in node.Children)
        {
            if (!first)
            {
                sb.NewLine();
            }

            var classNew = _SystemObjectMembers.Contains(child.Name) ? "new " : string.Empty;
            sb.AppendLine($"public {classNew}static partial class {child.Name}");
            sb.OpenBracket();
            _EmitMembersNode(
                sb,
                catalog,
                kind,
                child,
                fullTypeName: $"{fullTypeName}.{child.Name}",
                codesPathPrefix: $"{codesPathPrefix}.{child.Name}",
                partialOverrides: partialOverrides
            );
            sb.CloseBracket();
            first = false;
        }
    }

    private static void _EmitParameterlessEntry(
        SourceCodeBuilder sb,
        CatalogSectionKind kind,
        CatalogEntryModel entry,
        string methodVisibility,
        string methodName,
        string codeExpr
    )
    {
        var returnType = _ReturnType(kind, entry);
        var neutralTemplate = entry.Templates.First(t => t.IsNeutral);
        var localizedTemplates = entry.Templates.Where(t => !t.IsNeutral).ToList();

        if (kind is CatalogSectionKind.Errors or CatalogSectionKind.Messages)
        {
            // One shared immutable instance per locale, so a call allocates nothing.
            foreach (var tmpl in entry.Templates)
            {
                var fieldName = _SingletonFieldName(entry.MemberName, tmpl.Culture, tmpl.IsNeutral);
                var literal = _RenderPlainLiteral(tmpl.SingleTemplate!);
                sb.AppendLine($"private static readonly {returnType} {fieldName} = new({codeExpr}, {literal});");
            }

            sb.NewLine();
        }

        _AppendEntryDocs(sb, entry);
        sb.AppendLine(
            $"{methodVisibility} static {returnType} {methodName}(global::System.Globalization.CultureInfo? uiCulture = null)"
        );
        sb.OpenBracket();

        if (localizedTemplates.Count > 0)
        {
            sb.AppendLine("var __ui = uiCulture ?? global::System.Globalization.CultureInfo.CurrentUICulture;");
        }

        string ValueExpr(LocaleTemplateModel tmpl) =>
            kind is CatalogSectionKind.Errors or CatalogSectionKind.Messages
                ? _SingletonFieldName(entry.MemberName, tmpl.Culture, tmpl.IsNeutral)
                : _RenderPlainLiteral(tmpl.SingleTemplate!);

        _EmitCultureReturn(sb, localizedTemplates, neutralTemplate, ValueExpr);
        sb.CloseBracket();
    }

    private static void _EmitFormatClass(
        SourceCodeBuilder sb,
        CatalogEmitModel catalog,
        List<CatalogEntryModel> formatEntries
    )
    {
        // Omit [EditorBrowsable] so multiple partial catalogs sharing the same Errors class or group can each contribute
        // to `internal static partial class __Format` without triggering CS0579 (duplicate attribute on partial type).
        sb.AppendLine("internal static partial class __Format");
        sb.OpenBracket();

        var first = true;
        foreach (var entry in formatEntries)
        {
            if (!first)
            {
                sb.NewLine();
            }

            var formattedParams = entry.Parameters.Where(p => !p.IsWireOnly).ToList();
            var genericParams = formattedParams.Where(p => !p.IsPluralCount).Select(p => p.GenericTypeName).ToList();
            var genericSuffix = genericParams.Count > 0 ? $"<{string.Join(", ", genericParams)}>" : string.Empty;

            var neutralTemplate = entry.Templates.First(t => t.IsNeutral);
            var localizedTemplates = entry.Templates.Where(t => !t.IsNeutral).ToList();
            var hasLocalized = localizedTemplates.Count > 0;
            var hasFormatted = formattedParams.Count > 0;

            var paramDecls = formattedParams
                .Select(p =>
                    p.IsPluralCount ? $"long {p.EscapedParameterName}" : $"{p.GenericTypeName} {p.EscapedParameterName}"
                )
                .ToList();

            if (hasLocalized)
            {
                paramDecls.Add("global::System.Globalization.CultureInfo __ui");
            }

            if (hasFormatted)
            {
                paramDecls.Add("global::System.Globalization.CultureInfo __fmt");
            }

            // Only 0-parameter methods matching System.Object instance methods hide an inherited member; emitting `new`
            // on parameterized helpers or Equals/ReferenceEquals causes CS0109.
            var methodNew =
                paramDecls.Count == 0
                && entry.MemberName is "ToString" or "GetHashCode" or "GetType" or "MemberwiseClone"
                    ? "new "
                    : string.Empty;
            sb.AppendLine(
                $"internal static {methodNew}string {entry.MemberName}{genericSuffix}({string.Join(", ", paramDecls)})"
            );
            sb.OpenBracket();

            var paramLookup = entry.Parameters.ToDictionary(p => p.Name, StringComparer.Ordinal);

            string RenderLocale(LocaleTemplateModel tmpl)
            {
                var effectiveCulture = tmpl.IsNeutral ? catalog.NeutralCulture : tmpl.Culture;
                var isolatePlaceholders = entry.IsolateBidi && _IsRightToLeftCulture(effectiveCulture);

                if (entry.IsPlural)
                {
                    var countParam = paramLookup[entry.PluralParameterName!];
                    return CldrPluralEmitter.BuildPluralExpression(
                        effectiveCulture,
                        countParam.EscapedParameterName,
                        tmpl.PluralForms,
                        formTemplate => _RenderInterpolatedTemplate(formTemplate, paramLookup, isolatePlaceholders)
                    );
                }

                return _RenderInterpolatedTemplate(tmpl.SingleTemplate!, paramLookup, isolatePlaceholders);
            }

            _EmitCultureReturn(sb, localizedTemplates, neutralTemplate, RenderLocale);
            sb.CloseBracket();
            first = false;
        }

        sb.CloseBracket();
    }

    private static void _EmitParameterizedEntry(
        SourceCodeBuilder sb,
        CatalogEmitModel catalog,
        CatalogSectionKind kind,
        CatalogEntryModel entry,
        string methodVisibility,
        string methodName,
        string codeExpr
    )
    {
        var returnType = _ReturnType(kind, entry);
        var genericParams = entry
            .Parameters.Where(p => !p.IsPluralCount && p.CSharpType is null)
            .Select(p => p.GenericTypeName)
            .ToList();
        var genericSuffix = genericParams.Count > 0 ? $"<{string.Join(", ", genericParams)}>" : string.Empty;

        var usedParamNames = new HashSet<string>(entry.Parameters.Select(p => p.Name), StringComparer.Ordinal);
        var uiCultureParamName = usedParamNames.Contains("uiCulture") ? "__uiCulture" : "uiCulture";
        var formatCultureParamName = usedParamNames.Contains("formatCulture") ? "__formatCulture" : "formatCulture";

        var requiredParams = entry.Parameters.Where(p => !p.IsNullable).ToList();
        var optionalWireParams = entry.Parameters.Where(p => p.IsNullable).ToList();

        var paramDeclList = requiredParams
            .Select(p =>
                p.IsPluralCount ? $"long {p.EscapedParameterName}"
                : p.CSharpType is not null ? $"{p.CSharpType} {p.EscapedParameterName}"
                : $"{p.GenericTypeName} {p.EscapedParameterName}"
            )
            .ToList();

        // A 429 without the wait would leave the client guessing when to come back, so the caller must state it.
        // Required retryAfter must precede all optional wire-only and culture parameters (CS1737).
        var waitArgument = string.Empty;
        if (_RequiresWait(entry))
        {
            var waitParamName = usedParamNames.Contains("retryAfter") ? "__retryAfter" : "retryAfter";
            paramDeclList.Add($"global::System.TimeSpan {waitParamName}");
            waitArgument = $", {waitParamName}";
        }

        foreach (var p in optionalWireParams)
        {
            paramDeclList.Add($"{p.CSharpType}? {p.EscapedParameterName} = null");
        }

        var formattedParams = entry.Parameters.Where(p => !p.IsWireOnly).ToList();
        var hasFormattedParameters = formattedParams.Count > 0;

        paramDeclList.Add($"global::System.Globalization.CultureInfo? {uiCultureParamName} = null");
        if (hasFormattedParameters)
        {
            paramDeclList.Add($"global::System.Globalization.CultureInfo? {formatCultureParamName} = null");
        }

        var paramDecls = string.Join(", ", paramDeclList);

        _AppendEntryDocs(sb, entry);
        sb.AppendLine($"{methodVisibility} static {returnType} {methodName}{genericSuffix}({paramDecls})");
        sb.OpenBracket();

        var neutralTemplate = entry.Templates.First(t => t.IsNeutral);
        var localizedTemplates = entry.Templates.Where(t => !t.IsNeutral).ToList();
        var paramLookup = entry.Parameters.ToDictionary(p => p.Name, StringComparer.Ordinal);

        if (localizedTemplates.Count > 0)
        {
            sb.AppendLine(
                $"var __ui = {uiCultureParamName} ?? global::System.Globalization.CultureInfo.CurrentUICulture;"
            );
        }

        if (hasFormattedParameters)
        {
            sb.AppendLine(
                $"var __fmt = {formatCultureParamName} ?? {uiCultureParamName} ?? global::System.Globalization.CultureInfo.CurrentCulture;"
            );
        }

        if (kind == CatalogSectionKind.Errors)
        {
            var formatArgs = formattedParams.Select(p => p.EscapedParameterName).ToList();
            if (localizedTemplates.Count > 0)
            {
                formatArgs.Add("__ui");
            }

            if (hasFormattedParameters)
            {
                formatArgs.Add("__fmt");
            }

            sb.AppendLine($"var __message = __Format.{entry.MemberName}({string.Join(", ", formatArgs)});");
            sb.NewLine();

            var capturedParams = entry.Parameters.Where(p => p.IsParam).ToList();
            if (capturedParams.Count == 0)
            {
                sb.AppendLine($"return new {returnType}({codeExpr}, __message{waitArgument});");
            }
            else
            {
                var tuples = string.Join(
                    ", ",
                    capturedParams.Select(p =>
                        $"({SymbolDisplay.FormatLiteral(p.Name, quote: true)}, (object?){p.EscapedParameterName})"
                    )
                );
                sb.AppendLine($"return new {returnType}({codeExpr}, __message{waitArgument}, {tuples});");
            }

            sb.CloseBracket();
            return;
        }

        string RenderLocale(LocaleTemplateModel tmpl)
        {
            var effectiveCulture = tmpl.IsNeutral ? catalog.NeutralCulture : tmpl.Culture;
            var isolatePlaceholders = entry.IsolateBidi && _IsRightToLeftCulture(effectiveCulture);

            if (entry.IsPlural)
            {
                var countParam = paramLookup[entry.PluralParameterName!];
                return CldrPluralEmitter.BuildPluralExpression(
                    effectiveCulture,
                    countParam.EscapedParameterName,
                    tmpl.PluralForms,
                    formTemplate => _RenderInterpolatedTemplate(formTemplate, paramLookup, isolatePlaceholders)
                );
            }

            return _RenderInterpolatedTemplate(tmpl.SingleTemplate!, paramLookup, isolatePlaceholders);
        }

        if (kind == CatalogSectionKind.Text)
        {
            _EmitCultureReturn(sb, localizedTemplates, neutralTemplate, RenderLocale);
            sb.CloseBracket();
            return;
        }

        _EmitCultureAssignment(sb, "var __message", localizedTemplates, neutralTemplate, RenderLocale);
        sb.NewLine();
        sb.AppendLine($"return new {returnType}({codeExpr}, __message{waitArgument});");
        sb.CloseBracket();
    }

    private static void _EmitCultureReturn(
        SourceCodeBuilder sb,
        List<LocaleTemplateModel> localized,
        LocaleTemplateModel neutral,
        Func<LocaleTemplateModel, string> renderExpr
    )
    {
        if (localized.Count == 0)
        {
            sb.AppendLine($"return {renderExpr(neutral)};");
            return;
        }

        var hasAncestorOfNeutral = _HasAncestorOfNeutral(localized, neutral.Culture);
        var hasRegional = hasAncestorOfNeutral || localized.Exists(t => t.Culture.IndexOf('-') >= 0);

        if (!hasRegional)
        {
            sb.AppendLine("return __ui.TwoLetterISOLanguageName switch");
            sb.OpenBracket();
            foreach (var tmpl in localized)
            {
                sb.AppendLine(
                    $"{SymbolDisplay.FormatLiteral(tmpl.Culture.ToLowerInvariant(), quote: true)} => {renderExpr(tmpl)},"
                );
            }

            sb.AppendLine($"_ => {renderExpr(neutral)},");
            sb.CloseExpressionBracket();
            return;
        }

        // Multi-level fallback: walk CultureInfo.Parent chain (e.g., ar-EG -> ar -> neutral) with zero allocations.
        sb.AppendLine("for (var __c = __ui; __c is not null && __c.Name.Length > 0; __c = __c.Parent)");
        sb.OpenBracket();

        if (hasAncestorOfNeutral)
        {
            sb.AppendLine(
                $"if (string.Equals(__c.Name, {SymbolDisplay.FormatLiteral(neutral.Culture, quote: true)}, global::System.StringComparison.OrdinalIgnoreCase))"
            );
            sb.OpenBracket();
            sb.AppendLine("break;");
            sb.CloseBracket();
        }

        foreach (var tmpl in localized)
        {
            sb.AppendLine(
                $"if (string.Equals(__c.Name, {SymbolDisplay.FormatLiteral(tmpl.Culture, quote: true)}, global::System.StringComparison.OrdinalIgnoreCase))"
            );
            sb.OpenBracket();
            sb.AppendLine($"return {renderExpr(tmpl)};");
            sb.CloseBracket();
        }

        sb.CloseBracket();
        sb.NewLine();
        sb.AppendLine($"return {renderExpr(neutral)};");
    }

    private static void _EmitCultureAssignment(
        SourceCodeBuilder sb,
        string target,
        List<LocaleTemplateModel> localized,
        LocaleTemplateModel neutral,
        Func<LocaleTemplateModel, string> renderExpr
    )
    {
        if (localized.Count == 0)
        {
            sb.AppendLine($"{target} = {renderExpr(neutral)};");
            return;
        }

        var hasAncestorOfNeutral = _HasAncestorOfNeutral(localized, neutral.Culture);
        var hasRegional = hasAncestorOfNeutral || localized.Exists(t => t.Culture.IndexOf('-') >= 0);

        if (!hasRegional)
        {
            sb.AppendLine($"{target} = __ui.TwoLetterISOLanguageName switch");
            sb.OpenBracket();
            foreach (var tmpl in localized)
            {
                sb.AppendLine(
                    $"{SymbolDisplay.FormatLiteral(tmpl.Culture.ToLowerInvariant(), quote: true)} => {renderExpr(tmpl)},"
                );
            }

            sb.AppendLine($"_ => {renderExpr(neutral)},");
            sb.CloseExpressionBracket();
            return;
        }

        sb.AppendLine("string? __resolved = null;");
        sb.AppendLine("for (var __c = __ui; __c is not null && __c.Name.Length > 0; __c = __c.Parent)");
        sb.OpenBracket();

        if (hasAncestorOfNeutral)
        {
            sb.AppendLine(
                $"if (string.Equals(__c.Name, {SymbolDisplay.FormatLiteral(neutral.Culture, quote: true)}, global::System.StringComparison.OrdinalIgnoreCase))"
            );
            sb.OpenBracket();
            sb.AppendLine("break;");
            sb.CloseBracket();
        }

        foreach (var tmpl in localized)
        {
            sb.AppendLine(
                $"if (string.Equals(__c.Name, {SymbolDisplay.FormatLiteral(tmpl.Culture, quote: true)}, global::System.StringComparison.OrdinalIgnoreCase))"
            );
            sb.OpenBracket();
            sb.AppendLine($"__resolved = {renderExpr(tmpl)};");
            sb.AppendLine("break;");
            sb.CloseBracket();
        }

        sb.CloseBracket();
        sb.AppendLine($"{target} = __resolved ?? {renderExpr(neutral)};");
    }

    private static bool _HasAncestorOfNeutral(List<LocaleTemplateModel> localized, string neutralCulture)
    {
        if (string.IsNullOrEmpty(neutralCulture) || neutralCulture.IndexOf('-') < 0)
        {
            return false;
        }

        foreach (var tmpl in localized)
        {
            if (
                tmpl.Culture.Length > 0
                && tmpl.Culture.Length < neutralCulture.Length
                && neutralCulture[tmpl.Culture.Length] == '-'
                && neutralCulture.StartsWith(tmpl.Culture, StringComparison.OrdinalIgnoreCase)
            )
            {
                return true;
            }
        }

        return false;
    }

    private static readonly HashSet<string> _RtlScripts =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "Adlm",
        "Arab",
        "Hebr",
        "Mand",
        "Mend",
        "Nkoo",
        "Rohg",
        "Samr",
        "Syrc",
        "Thaa",
        "Yezi",
    ];

    // Static RTL language table so generated output is identical across platforms and under invariant globalization.
    private static readonly HashSet<string> _RtlLanguages =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "ar",
        "arc",
        "arz",
        "azb",
        "bal",
        "bgn",
        "bqi",
        "ckb",
        "dv",
        "fa",
        "fay",
        "glk",
        "he",
        "iw",
        "khw",
        "ks",
        "lrc",
        "luz",
        "mzn",
        "nqo",
        "pnb",
        "prd",
        "prs",
        "ps",
        "rhg",
        "sd",
        "sdh",
        "skr",
        "syr",
        "ug",
        "ur",
        "yi",
    ];

    // Languages whose writing direction depends on region when no script subtag is specified.
    private static readonly HashSet<string> _RtlLanguageRegions =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "az-IR",
        "ku-IQ",
        "ku-IR",
        "pa-PK",
        "uz-AF",
    ];

    // RTL languages whose regional variant uses an LTR script by default when no script subtag is specified.
    private static readonly HashSet<string> _LtrLanguageRegions = [with(StringComparer.OrdinalIgnoreCase), "sd-IN"];

    private static bool _IsRightToLeftCulture(string culture)
    {
        if (string.IsNullOrWhiteSpace(culture))
        {
            return false;
        }

        var parts = culture.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return false;
        }

        string? region = null;
        for (var i = 1; i < parts.Length; i++)
        {
            var subtag = parts[i];
            if (subtag.Length == 4 && _IsAsciiLetters(subtag))
            {
                return _RtlScripts.Contains(subtag);
            }

            if (region is null && subtag.Length == 2 && _IsAsciiLetters(subtag))
            {
                region = subtag;
            }
        }

        if (region is not null)
        {
            var langRegion = $"{parts[0]}-{region}";
            if (_LtrLanguageRegions.Contains(langRegion))
            {
                return false;
            }

            if (_RtlLanguageRegions.Contains(langRegion))
            {
                return true;
            }
        }

        return _RtlLanguages.Contains(parts[0]);
    }

    private static bool _IsAsciiLetters(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z')))
            {
                return false;
            }
        }

        return true;
    }

    private static bool _IsAlreadyIsolated(EquatableArray<TemplateSegmentModel> segments, int index)
    {
        if (index <= 0 || index + 1 >= segments.Count)
        {
            return false;
        }

        var prev = segments[index - 1];
        var next = segments[index + 1];
        if (
            prev.IsPlaceholder
            || next.IsPlaceholder
            || prev.LiteralOrName.Length == 0
            || next.LiteralOrName.Length == 0
        )
        {
            return false;
        }

        var before = prev.LiteralOrName[prev.LiteralOrName.Length - 1];
        var after = next.LiteralOrName[0];
        return before is '\u2066' or '\u2067' or '\u2068' && after == '\u2069';
    }

    private static string _RenderInterpolatedTemplate(
        ParsedTemplateModel template,
        Dictionary<string, CatalogParameterModel> paramLookup,
        bool isolatePlaceholders
    )
    {
        if (template.Parameters.Count == 0)
        {
            // No placeholders in this form (e.g., plural "zero": "No items.") -> plain string literal, 0 B allocated.
            return _RenderPlainLiteral(template);
        }

        var sb = new StringBuilder(template.RawText.Length + 32);
        sb.Append("string.Create(__fmt, $\"");

        for (var i = 0; i < template.Segments.Count; i++)
        {
            var seg = template.Segments[i];
            if (!seg.IsPlaceholder)
            {
                _AppendEscapedInterpolatedLiteral(sb, seg.LiteralOrName);
                continue;
            }

            var param = paramLookup[seg.LiteralOrName];
            var shouldIsolate =
                isolatePlaceholders && !param.IsPluralCount && !_IsAlreadyIsolated(template.Segments, i);

            if (shouldIsolate)
            {
                sb.Append("\\u2068");
            }

            sb.Append('{');
            sb.Append(param.EscapedParameterName);

            if (seg.Alignment.HasValue)
            {
                sb.Append(',');
                sb.Append(seg.Alignment.Value.ToString(CultureInfo.InvariantCulture));
            }

            if (seg.Format is not null)
            {
                sb.Append(':');
                _AppendEscapedFormatSpecifier(sb, seg.Format);
            }

            sb.Append('}');

            if (shouldIsolate)
            {
                sb.Append("\\u2069");
            }
        }

        sb.Append("\")");
        return sb.ToString();
    }

    private static string _RenderPlainLiteral(ParsedTemplateModel template)
    {
        var unescaped = new StringBuilder(template.RawText.Length);
        foreach (var seg in template.Segments)
        {
            unescaped.Append(seg.LiteralOrName);
        }

        return SymbolDisplay.FormatLiteral(unescaped.ToString(), quote: true);
    }

    private static void _AppendEscapedInterpolatedLiteral(StringBuilder sb, string text)
    {
        foreach (var ch in text)
        {
            switch (ch)
            {
                case '"':
                    sb.Append("\\\"");
                    break;
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                case '{':
                    sb.Append("{{");
                    break;
                case '}':
                    sb.Append("}}");
                    break;
                default:
                    if (char.IsControl(ch) || ch is '\u0085' or '\u2028' or '\u2029')
                    {
                        sb.Append("\\u").Append(((int)ch).ToString("X4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(ch);
                    }

                    break;
            }
        }
    }

    private static void _AppendEscapedFormatSpecifier(StringBuilder sb, string format)
    {
        foreach (var ch in format)
        {
            switch (ch)
            {
                case '"':
                    sb.Append("\\\"");
                    break;
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                default:
                    if (char.IsControl(ch) || ch is '\u0085' or '\u2028' or '\u2029')
                    {
                        sb.Append("\\u").Append(((int)ch).ToString("X4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(ch);
                    }

                    break;
            }
        }
    }

    private static string _SingletonFieldName(string memberName, string culture, bool isNeutral)
    {
        if (isNeutral)
        {
            return $"_{memberName}_Neutral";
        }

        var suffix = TemplateParser.ToPascalCase(culture);
        return $"_{memberName}_{suffix}";
    }

    private static bool _RequiresWait(CatalogEntryModel entry) => entry.ErrorKind is CatalogErrorKind.RateLimited;

    // The enum members carry the names of the error types, so a new kind needs no line here.
    private static string _ReturnType(CatalogSectionKind kind, CatalogEntryModel entry) =>
        kind switch
        {
            CatalogSectionKind.Errors => $"global::Headless.Primitives.{entry.ErrorKind}Error",
            CatalogSectionKind.Messages => "global::Headless.Primitives.MessageDescriptor",
            _ => "string",
        };

    private static void _AppendEntryDocs(SourceCodeBuilder sb, CatalogEntryModel entry)
    {
        if (entry.Description is not null)
        {
            sb.AppendSummary(_EscapeXml(entry.Description));
            var remarks = entry.WireCode is not null
                ? $"Wire code <c>{_EscapeXml(entry.WireCode)}</c>. Default message: \"{_EscapeXml(entry.NeutralSummary)}\"."
                : $"Default text: \"{_EscapeXml(entry.NeutralSummary)}\".";
            sb.AppendLine($"/// <remarks>{remarks}</remarks>");
            return;
        }

        sb.AppendSummary(_EntrySummary(entry));
    }

    private static string _EntrySummary(CatalogEntryModel entry) =>
        entry.WireCode is not null
            ? $"Gets <c>{_EscapeXml(entry.WireCode)}</c> with a localized message similar to \"{_EscapeXml(entry.NeutralSummary)}\"."
            : $"Looks up localized string similar to \"{_EscapeXml(entry.NeutralSummary)}\".";

    private static string _EscapeXml(string text)
    {
        var sb = new StringBuilder(text.Length);

        foreach (var ch in text)
        {
            switch (ch)
            {
                case '&':
                    sb.Append("&amp;");
                    break;
                case '<':
                    sb.Append("&lt;");
                    break;
                case '>':
                    sb.Append("&gt;");
                    break;
                case '\r' or '\n' or '\u0085' or '\u2028' or '\u2029':
                    sb.Append(' ');
                    break;
                default:
                    // XML 1.0 forbids C0 control characters other than tab, CR, and LF (CS1570 in doc comments).
                    if (ch is >= ' ' or '\t')
                    {
                        sb.Append(ch);
                    }

                    break;
            }
        }

        return sb.ToString();
    }
}
