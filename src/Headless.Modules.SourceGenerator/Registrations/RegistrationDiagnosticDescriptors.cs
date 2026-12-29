// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Resources;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.Registrations;

/// <summary>Contains the diagnostic descriptors about a class that the module does not register.</summary>
/// <remarks>
/// Every descriptor is declared with a literal ID, category, and severity so the release-tracking analyzer can check it
/// against <c>AnalyzerReleases.Shipped.md</c> and <c>AnalyzerReleases.Unshipped.md</c>. Text comes from
/// <c>RegistrationDiagnosticMessages.resx</c>, and each help link targets the rule's section in the diagnostics guide.
/// </remarks>
internal static class RegistrationDiagnosticDescriptors
{
    private const string _Category = "Headless.Modules.SourceGenerator";
    private const string _HelpLinkBase =
        "https://github.com/xshaheen/headless-framework/blob/main/docs/llms/diagnostics.md#";

    private static readonly ResourceManager _Resources = new(
        "Headless.Modules.SourceGenerator.Resources.RegistrationDiagnosticMessages",
        typeof(RegistrationDiagnosticDescriptors).Assembly
    );

    private static readonly string[] _CustomTags = [WellKnownDiagnosticTags.Telemetry];

    public static readonly DiagnosticDescriptor UnregisteredNeededClass = new(
        "HA018",
        _Resource("UnregisteredNeededClassTitle"),
        _Resource("UnregisteredNeededClassMessage"),
        _Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: _Resource("UnregisteredNeededClassMessage"),
        helpLinkUri: _HelpLinkBase + "ha018",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor UnregisteredRoleClass = new(
        "HA019",
        _Resource("UnregisteredRoleClassTitle"),
        _Resource("UnregisteredRoleClassMessage"),
        _Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: _Resource("UnregisteredRoleClassMessage"),
        helpLinkUri: _HelpLinkBase + "ha019",
        customTags: _CustomTags
    );

    private static LocalizableResourceString _Resource(string resourceName) =>
        new(resourceName, _Resources, typeof(RegistrationDiagnosticDescriptors));
}
