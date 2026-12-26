// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Resources;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>Contains the diagnostic descriptors about what a host and its references declare together.</summary>
/// <remarks>
/// Every descriptor is declared with a literal ID, category, and severity so the release-tracking analyzer can check it
/// against <c>AnalyzerReleases.Shipped.md</c> and <c>AnalyzerReleases.Unshipped.md</c>. Text comes from
/// <c>HostDiagnosticMessages.resx</c>, and each help link targets the rule's section in the diagnostics guide.
/// </remarks>
internal static class HostDiagnosticDescriptors
{
    private const string _Category = "Headless.Modules.SourceGenerator";
    private const string _HelpLinkBase =
        "https://github.com/xshaheen/headless-framework/blob/main/docs/llms/diagnostics.md#";

    private static readonly ResourceManager _Resources = new(
        "Headless.Modules.SourceGenerator.Resources.HostDiagnosticMessages",
        typeof(HostDiagnosticDescriptors).Assembly
    );

    private static readonly string[] _CustomTags = [WellKnownDiagnosticTags.Telemetry];

    public static readonly DiagnosticDescriptor TwoOwners = new(
        "HA020",
        _Resource("TwoOwnersTitle"),
        _Resource("TwoOwnersMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("TwoOwnersMessage"),
        helpLinkUri: _HelpLinkBase + "ha020",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor ForgottenModule = new(
        "HA021",
        _Resource("ForgottenModuleTitle"),
        _Resource("ForgottenModuleMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("ForgottenModuleMessage"),
        helpLinkUri: _HelpLinkBase + "ha021",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor UnhandledRequest = new(
        "HA022",
        _Resource("UnhandledRequestTitle"),
        _Resource("UnhandledRequestMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("UnhandledRequestMessage"),
        helpLinkUri: _HelpLinkBase + "ha022",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor UnreadableFacts = new(
        "HA023",
        _Resource("UnreadableFactsTitle"),
        _Resource("UnreadableFactsMessage"),
        _Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: _Resource("UnreadableFactsMessage"),
        helpLinkUri: _HelpLinkBase + "ha023",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor MistakenExemption = new(
        "HA024",
        _Resource("MistakenExemptionTitle"),
        _Resource("MistakenExemptionMessage"),
        _Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: _Resource("MistakenExemptionMessage"),
        helpLinkUri: _HelpLinkBase + "ha024",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor TwoTopics = new(
        "HA033",
        _Resource("TwoTopicsTitle"),
        _Resource("TwoTopicsMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("TwoTopicsMessage"),
        helpLinkUri: _HelpLinkBase + "ha033",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor UnconsumedTopic = new(
        "HA034",
        _Resource("UnconsumedTopicTitle"),
        _Resource("UnconsumedTopicMessage"),
        _Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: _Resource("UnconsumedTopicMessage"),
        helpLinkUri: _HelpLinkBase + "ha034",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor MissingTopic = new(
        "HA035",
        _Resource("MissingTopicTitle"),
        _Resource("MissingTopicMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("MissingTopicMessage"),
        helpLinkUri: _HelpLinkBase + "ha035",
        customTags: _CustomTags
    );

    private static LocalizableResourceString _Resource(string resourceName) =>
        new(resourceName, _Resources, typeof(HostDiagnosticDescriptors));
}
