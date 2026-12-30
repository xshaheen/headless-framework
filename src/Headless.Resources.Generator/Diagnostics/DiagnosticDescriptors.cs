// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Resources;
using Microsoft.CodeAnalysis;

namespace Headless.Resources.Generator.Diagnostics;

/// <summary>Contains all diagnostic descriptors used by the resource catalog generator and analyzer.</summary>
/// <remarks>
/// Every descriptor is declared with a literal ID, category, and severity so the release-tracking analyzer can check it
/// against <c>AnalyzerReleases.Shipped.md</c> and <c>AnalyzerReleases.Unshipped.md</c>. Text comes from
/// <c>DiagnosticMessages.resx</c>, and each help link targets the rule's section in the diagnostics guide.
/// </remarks>
internal static class DiagnosticDescriptors
{
    private const string _Category = "Headless.Resources.Generator";

    private const string _HelpLinkBase =
        "https://github.com/xshaheen/headless-framework/blob/main/docs/llms/diagnostics.md#";

    private static readonly ResourceManager _Resources = new(
        "Headless.Resources.Generator.Resources.DiagnosticMessages",
        typeof(DiagnosticDescriptors).Assembly
    );

    private static readonly string[] _CustomTags = [WellKnownDiagnosticTags.Telemetry];

    public static readonly DiagnosticDescriptor InvalidJson = new(
        "HRESX001",
        _Resource("InvalidJsonTitle"),
        _Resource("InvalidJsonMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("InvalidJsonMessage"),
        helpLinkUri: _HelpLinkBase + "hresx001",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor MissingNeutralLocale = new(
        "HRESX002",
        _Resource("MissingNeutralLocaleTitle"),
        _Resource("MissingNeutralLocaleMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("MissingNeutralLocaleMessage"),
        helpLinkUri: _HelpLinkBase + "hresx002",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor MissingLocaleKey = new(
        "HRESX003",
        _Resource("MissingLocaleKeyTitle"),
        _Resource("MissingLocaleKeyMessage"),
        _Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: _Resource("MissingLocaleKeyMessage"),
        helpLinkUri: _HelpLinkBase + "hresx003",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor OrphanLocaleKey = new(
        "HRESX004",
        _Resource("OrphanLocaleKeyTitle"),
        _Resource("OrphanLocaleKeyMessage"),
        _Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: _Resource("OrphanLocaleKeyMessage"),
        helpLinkUri: _HelpLinkBase + "hresx004",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor PlaceholderMismatch = new(
        "HRESX005",
        _Resource("PlaceholderMismatchTitle"),
        _Resource("PlaceholderMismatchMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("PlaceholderMismatchMessage"),
        helpLinkUri: _HelpLinkBase + "hresx005",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor InvalidPlaceholder = new(
        "HRESX006",
        _Resource("InvalidPlaceholderTitle"),
        _Resource("InvalidPlaceholderMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("InvalidPlaceholderMessage"),
        helpLinkUri: _HelpLinkBase + "hresx006",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor EmptyTranslationValue = new(
        "HRESX007",
        _Resource("EmptyTranslationValueTitle"),
        _Resource("EmptyTranslationValueMessage"),
        _Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: _Resource("EmptyTranslationValueMessage"),
        helpLinkUri: _HelpLinkBase + "hresx007",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor ParamPlaceholderOutsideErrors = new(
        "HRESX008",
        _Resource("ParamPlaceholderOutsideErrorsTitle"),
        _Resource("ParamPlaceholderOutsideErrorsMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("ParamPlaceholderOutsideErrorsMessage"),
        helpLinkUri: _HelpLinkBase + "hresx008",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor InvalidPluralEntry = new(
        "HRESX009",
        _Resource("InvalidPluralEntryTitle"),
        _Resource("InvalidPluralEntryMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("InvalidPluralEntryMessage"),
        helpLinkUri: _HelpLinkBase + "hresx009",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor DuplicateWireCode = new(
        "HRESX010",
        _Resource("DuplicateWireCodeTitle"),
        _Resource("DuplicateWireCodeMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("DuplicateWireCodeMessage"),
        helpLinkUri: _HelpLinkBase + "hresx010",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor CollidingMemberName = new(
        "HRESX011",
        _Resource("CollidingMemberNameTitle"),
        _Resource("CollidingMemberNameMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("CollidingMemberNameMessage"),
        helpLinkUri: _HelpLinkBase + "hresx011",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor InconsistentMetadata = new(
        "HRESX012",
        _Resource("InconsistentMetadataTitle"),
        _Resource("InconsistentMetadataMessage"),
        _Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: _Resource("InconsistentMetadataMessage"),
        helpLinkUri: _HelpLinkBase + "hresx012",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor MissingPrimitivesReference = new(
        "HRESX013",
        _Resource("MissingPrimitivesReferenceTitle"),
        _Resource("MissingPrimitivesReferenceMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("MissingPrimitivesReferenceMessage"),
        helpLinkUri: _HelpLinkBase + "hresx013",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor InvalidErrorLocalizerTarget = new(
        "HRESX014",
        _Resource("InvalidErrorLocalizerTargetTitle"),
        _Resource("InvalidErrorLocalizerTargetMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("InvalidErrorLocalizerTargetMessage"),
        helpLinkUri: _HelpLinkBase + "hresx014",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor MissingApiAbstractionsReference = new(
        "HRESX015",
        _Resource("MissingApiAbstractionsReferenceTitle"),
        _Resource("MissingApiAbstractionsReferenceMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("MissingApiAbstractionsReferenceMessage"),
        helpLinkUri: _HelpLinkBase + "hresx015",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor MissingErrorKind = new(
        "HRESX016",
        _Resource("MissingErrorKindTitle"),
        _Resource("MissingErrorKindMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("MissingErrorKindMessage"),
        helpLinkUri: _HelpLinkBase + "hresx016",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor ErrorKindUsedAsGroup = new(
        "HRESX017",
        _Resource("ErrorKindUsedAsGroupTitle"),
        _Resource("ErrorKindUsedAsGroupMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("ErrorKindUsedAsGroupMessage"),
        helpLinkUri: _HelpLinkBase + "hresx017",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor ErrorKindInTranslation = new(
        "HRESX018",
        _Resource("ErrorKindInTranslationTitle"),
        _Resource("ErrorKindInTranslationMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("ErrorKindInTranslationMessage"),
        helpLinkUri: _HelpLinkBase + "hresx018",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor InvalidParamsEntry = new(
        "HRESX019",
        _Resource("InvalidParamsEntryTitle"),
        _Resource("InvalidParamsEntryMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("InvalidParamsEntryMessage"),
        helpLinkUri: _HelpLinkBase + "hresx019",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor MissingPluralCategory = new(
        "HRESX020",
        _Resource("MissingPluralCategoryTitle"),
        _Resource("MissingPluralCategoryMessage"),
        _Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: _Resource("MissingPluralCategoryMessage"),
        helpLinkUri: _HelpLinkBase + "hresx020",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor RawErrorCodeLiteral = new(
        "HRESX100",
        _Resource("RawErrorCodeLiteralTitle"),
        _Resource("RawErrorCodeLiteralMessage"),
        _Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: _Resource("RawErrorCodeLiteralMessage"),
        helpLinkUri: _HelpLinkBase + "hresx100",
        customTags: _CustomTags
    );

    // Reported at the end of the compilation, which the tag tells the IDE.
    public static readonly DiagnosticDescriptor ValidationTextLiteral = new(
        "HRESX101",
        _Resource("ValidationTextLiteralTitle"),
        _Resource("ValidationTextLiteralMessage"),
        _Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: _Resource("ValidationTextLiteralMessage"),
        helpLinkUri: _HelpLinkBase + "hresx101",
        customTags: [.. _CustomTags, WellKnownDiagnosticTags.CompilationEnd]
    );

    private static LocalizableResourceString _Resource(string resourceName) =>
        new(resourceName, _Resources, typeof(DiagnosticDescriptors));
}
