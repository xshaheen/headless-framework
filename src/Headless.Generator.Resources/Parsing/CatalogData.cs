// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;

namespace Headless.Generator.Resources.Parsing;

#pragma warning disable MA0048 // Related pipeline data records live together in one file.
internal enum CatalogSectionKind
{
    Errors = 0,
    Messages = 1,
    Text = 2,
}

internal sealed record CatalogFileInput(
    string Path,
    string? Text,
    bool IsExplicitResource,
    bool SkipFile,
    string? Namespace,
    string? ClassName,
    string? Prefix,
    string? Visibility,
    string? CodeSeparator,
    string? NeutralCulture,
    string? Link
);

internal sealed record CatalogParameterModel(
    string Name,
    string EscapedParameterName,
    string GenericTypeName,
    bool IsParam,
    bool IsPluralCount
);

internal sealed record TemplateSegmentModel(bool IsPlaceholder, string LiteralOrName, int? Alignment, string? Format);

internal sealed record ParsedTemplateModel(
    string RawText,
    EquatableArray<TemplateSegmentModel> Segments,
    EquatableArray<CatalogParameterModel> Parameters
);

internal sealed record PluralFormTemplateModel(string Category, ParsedTemplateModel Template);

internal sealed record LocaleTemplateModel(
    string Culture,
    bool IsNeutral,
    ParsedTemplateModel? SingleTemplate,
    EquatableArray<PluralFormTemplateModel> PluralForms
);

internal sealed record CatalogEntryModel(
    string MemberName,
    string? WireCode,
    string NeutralSummary,
    EquatableArray<CatalogParameterModel> Parameters,
    EquatableArray<LocaleTemplateModel> Templates,
    bool IsPlural,
    string? PluralParameterName
);

internal sealed record CatalogNodeModel(
    string Name,
    EquatableArray<CatalogEntryModel> Entries,
    EquatableArray<CatalogNodeModel> Children
);

internal sealed record CatalogSectionModel(CatalogSectionKind Kind, string ClassName, CatalogNodeModel Root);

internal sealed record CatalogEmitModel(
    string HintNameBase,
    string Namespace,
    string BaseName,
    string Visibility,
    string NeutralCulture,
    EquatableArray<string> LocalizedCultures,
    CatalogSectionModel? Errors,
    CatalogSectionModel? Messages,
    CatalogSectionModel? Text
);

internal sealed record CatalogWireCodeRegistration(
    string Code,
    CatalogSectionKind Kind,
    string TypeFullName,
    string ConstantName,
    LocationInfo? Location
)
{
    /// <summary>The constant's group as a client names it: the catalog class and its nested groups, without the namespace or <c>Codes</c>.</summary>
    public string Group { get; init; } = TypeFullName;
}

internal sealed record CatalogBuildResult(
    EquatableArray<CatalogEmitModel> Catalogs,
    EquatableArray<CatalogWireCodeRegistration> WireCodes,
    EquatableArray<DiagnosticInfo> Diagnostics
);

internal sealed record ErrorLocalizerTargetModel(
    string Namespace,
    string ClassName,
    string Accessibility,
    EquatableArray<string> SelectedCatalogFullNames,
    bool IsValid,
    EquatableArray<DiagnosticInfo> Diagnostics
);

internal sealed record CompilationEnvironment(
    string AssemblyName,
    bool HasHeadlessPrimitives,
    bool HasIErrorDescriptionLocalizer
);
