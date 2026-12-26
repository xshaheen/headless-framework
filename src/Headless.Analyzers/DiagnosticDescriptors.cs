// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Resources;
using Microsoft.CodeAnalysis;

namespace Headless.Analyzers;

/// <summary>Contains every diagnostic descriptor the analyzers in this assembly report.</summary>
/// <remarks>
/// Every descriptor is declared with a literal ID, category, and severity so the release-tracking analyzer can check it
/// against <c>AnalyzerReleases.Shipped.md</c> and <c>AnalyzerReleases.Unshipped.md</c>. Text comes from
/// <c>DiagnosticMessages.resx</c>, and each help link targets the rule's row in the guide of the feature it belongs to.
/// </remarks>
internal static class DiagnosticDescriptors
{
    private const string _Category = "Headless.Analyzers";

    private const string _Guides = "https://github.com/xshaheen/headless-framework/blob/main/docs/llms/";
    private const string _CoreGuide = _Guides + "core.md#";
    private const string _EndpointGuide = _Guides + "api/minimal-api.md#";

    private static readonly ResourceManager _Resources = new(
        "Headless.Analyzers.Resources.DiagnosticMessages",
        typeof(DiagnosticDescriptors).Assembly
    );

    private static readonly string[] _CustomTags = [WellKnownDiagnosticTags.Telemetry];

    public static readonly DiagnosticDescriptor IgnoredResult = new(
        "HF3001",
        _Resource("IgnoredResultTitle"),
        _Resource("IgnoredResultMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("IgnoredResultDescription"),
        helpLinkUri: _CoreGuide + "hf3001",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor IgnoredSendOutcome = new(
        "HF3002",
        _Resource("IgnoredSendOutcomeTitle"),
        _Resource("IgnoredSendOutcomeMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("IgnoredSendOutcomeDescription"),
        helpLinkUri: _CoreGuide + "hf3002",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor RawResultEndpoint = new(
        "HE004",
        _Resource("RawResultEndpointTitle"),
        _Resource("RawResultEndpointMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("RawResultEndpointDescription"),
        helpLinkUri: _EndpointGuide + "he004",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor DirectEndpointGroupMap = new(
        "HE006",
        _Resource("DirectEndpointGroupMapTitle"),
        _Resource("DirectEndpointGroupMapMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("DirectEndpointGroupMapDescription"),
        helpLinkUri: _EndpointGuide + "he006",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor ConditionalEndpointGroup = new(
        "HE007",
        _Resource("ConditionalEndpointGroupTitle"),
        _Resource("ConditionalEndpointGroupMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("ConditionalEndpointGroupDescription"),
        helpLinkUri: _EndpointGuide + "he007",
        customTags: _CustomTags
    );

    private static LocalizableResourceString _Resource(string name) =>
        new(name, _Resources, typeof(DiagnosticDescriptors));
}
