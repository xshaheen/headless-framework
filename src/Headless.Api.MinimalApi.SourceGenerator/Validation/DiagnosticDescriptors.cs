// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Resources;
using Microsoft.CodeAnalysis;

namespace Headless.Api.MinimalApi.SourceGenerator.Validation;

/// <summary>Contains all diagnostic descriptors used by the endpoint source generator.</summary>
/// <remarks>
/// Every descriptor is declared with a literal ID, category, and severity so the release-tracking analyzer can check it
/// against <c>AnalyzerReleases.Shipped.md</c> and <c>AnalyzerReleases.Unshipped.md</c>. Text comes from
/// <c>DiagnosticMessages.resx</c>, and each help link targets the rule's row in the Minimal API guide.
/// </remarks>
internal static class DiagnosticDescriptors
{
    private const string _Category = "Headless.Api.MinimalApi.SourceGenerator";

    private const string _HelpLinkBase =
        "https://github.com/xshaheen/headless-framework/blob/main/docs/llms/api/minimal-api.md#";

    private static readonly ResourceManager _Resources = new(
        "Headless.Api.MinimalApi.SourceGenerator.Resources.DiagnosticMessages",
        typeof(DiagnosticDescriptors).Assembly
    );

    private static readonly string[] _CustomTags = [WellKnownDiagnosticTags.Telemetry];

    public static readonly DiagnosticDescriptor AbstractEndpointGroup = new(
        "HE001",
        _Resource("AbstractEndpointGroupTitle"),
        _Resource("AbstractEndpointGroupMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("AbstractEndpointGroupMessage"),
        helpLinkUri: _HelpLinkBase + "he001",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor GenericEndpointGroup = new(
        "HE002",
        _Resource("GenericEndpointGroupTitle"),
        _Resource("GenericEndpointGroupMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("GenericEndpointGroupMessage"),
        helpLinkUri: _HelpLinkBase + "he002",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor InaccessibleEndpointGroup = new(
        "HE003",
        _Resource("InaccessibleEndpointGroupTitle"),
        _Resource("InaccessibleEndpointGroupMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("InaccessibleEndpointGroupMessage"),
        helpLinkUri: _HelpLinkBase + "he003",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor RawResultEndpoint = new(
        "HE004",
        _Resource("RawResultEndpointTitle"),
        _Resource("RawResultEndpointMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("RawResultEndpointMessage"),
        helpLinkUri: _HelpLinkBase + "he004",
        customTags: _CustomTags
    );

    private static LocalizableResourceString _Resource(string resourceName) =>
        new(resourceName, _Resources, typeof(DiagnosticDescriptors));
}
