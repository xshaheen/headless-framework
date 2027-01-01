// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generators;

namespace Headless.Resources.Generator.Parsing;

#pragma warning disable MA0048 // Related pipeline data records live together in one file.
internal enum CatalogSectionKind
{
    Errors = 0,
    Messages = 1,
    Text = 2,
}

/// <summary>The kind a neutral catalog states for an error entry: <c>errors.&lt;group&gt;.&lt;kind&gt;.&lt;name&gt;</c>.</summary>
internal enum CatalogErrorKind
{
    InvalidRequest = 0,
    Validation = 1,
    Unauthenticated = 2,
    Forbidden = 3,
    NotFound = 4,
    Conflict = 5,
    PreconditionFailed = 6,
    RateLimited = 7,
    Unavailable = 8,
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
    bool IsPluralCount,
    string RawName = "",
    bool IsWireOnly = false,
    string? DeclaredType = null,
    string? CSharpType = null,
    bool IsNullable = false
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
)
{
    /// <summary>The kind the neutral catalog states; <see langword="null"/> only for a message or text entry.</summary>
    public CatalogErrorKind? ErrorKind { get; init; }

    /// <summary>Optional description from <c>@&lt;key&gt;.description</c> in the neutral catalog.</summary>
    public string? Description { get; init; }

    /// <summary>Whether non-plural-count placeholders in right-to-left templates are wrapped with Unicode FSI/PDI marks.</summary>
    public bool IsolateBidi { get; init; }
}

internal sealed record CatalogNodeModel(
    string Name,
    EquatableArray<CatalogEntryModel> Entries,
    EquatableArray<CatalogNodeModel> Children
);

internal sealed record CatalogSectionModel(
    CatalogSectionKind Kind,
    string ClassName,
    CatalogNodeModel Root,
    bool EmitGeneratedCodeAttribute = true
);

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

internal sealed record CatalogWireParamRegistration(string Name, string DeclaredType, bool IsNullable);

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

    /// <summary>Declared wire parameters for an error entry, in parameter order. Empty for parameterless errors and messages.</summary>
    public EquatableArray<CatalogWireParamRegistration> Params { get; init; } =
        EquatableArray<CatalogWireParamRegistration>.Empty;

    /// <summary>Optional description from <c>@&lt;key&gt;.description</c> in the neutral catalog.</summary>
    public string? Description { get; init; }

    /// <summary>The kind the key of an error entry states. <see langword="null"/> for a message.</summary>
    public CatalogErrorKind? ErrorKind { get; init; }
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
