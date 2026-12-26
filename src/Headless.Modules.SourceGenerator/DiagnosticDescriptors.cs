// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Resources;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator;

/// <summary>Contains every diagnostic descriptor the module generator reports.</summary>
/// <remarks>
/// Every descriptor is declared with a literal ID, category, and severity so the release-tracking analyzer can check it
/// against <c>AnalyzerReleases.Shipped.md</c> and <c>AnalyzerReleases.Unshipped.md</c>. Text comes from
/// <c>DiagnosticMessages.resx</c>, and each help link targets the rule's row in the guide of the feature it belongs to.
/// </remarks>
internal static class DiagnosticDescriptors
{
    private const string _Category = "Headless.Modules.SourceGenerator";

    private const string _Guides = "https://github.com/xshaheen/headless-framework/blob/main/docs/llms/";
    private const string _ModuleGuide = _Guides + "core.md#";
    private const string _MediatorGuide = _Guides + "mediator.md#";
    private const string _EndpointGuide = _Guides + "api/minimal-api.md#";

    private static readonly ResourceManager _Resources = new(
        "Headless.Modules.SourceGenerator.Resources.DiagnosticMessages",
        typeof(DiagnosticDescriptors).Assembly
    );

    private static readonly string[] _CustomTags = [WellKnownDiagnosticTags.Telemetry];

    public static readonly DiagnosticDescriptor ModuleNameTaken = new(
        "HA001",
        _Resource("ModuleNameTakenTitle"),
        _Resource("ModuleNameTakenMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("ModuleNameTakenMessage"),
        helpLinkUri: _ModuleGuide + "ha001",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor UnresolvedDependency = new(
        "HA002",
        _Resource("UnresolvedDependencyTitle"),
        _Resource("UnresolvedDependencyMessage"),
        _Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: _Resource("UnresolvedDependencyMessage"),
        helpLinkUri: _ModuleGuide + "ha002",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor DuplicateRequestHandler = new(
        "HA003",
        _Resource("DuplicateRequestHandlerTitle"),
        _Resource("DuplicateRequestHandlerMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("DuplicateRequestHandlerMessage"),
        helpLinkUri: _MediatorGuide + "ha003",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor GenericRequestHandler = new(
        "HA004",
        _Resource("GenericRequestHandlerTitle"),
        _Resource("GenericRequestHandlerMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("GenericRequestHandlerMessage"),
        helpLinkUri: _MediatorGuide + "ha004",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor InaccessibleRequestHandler = new(
        "HA005",
        _Resource("InaccessibleRequestHandlerTitle"),
        _Resource("InaccessibleRequestHandlerMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("InaccessibleRequestHandlerMessage"),
        helpLinkUri: _MediatorGuide + "ha005",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor StructRequest = new(
        "HA006",
        _Resource("StructRequestTitle"),
        _Resource("StructRequestMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("StructRequestMessage"),
        helpLinkUri: _MediatorGuide + "ha006",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor AbstractEndpointGroup = new(
        "HE001",
        _Resource("AbstractEndpointGroupTitle"),
        _Resource("AbstractEndpointGroupMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("AbstractEndpointGroupMessage"),
        helpLinkUri: _EndpointGuide + "he001",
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
        helpLinkUri: _EndpointGuide + "he002",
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
        helpLinkUri: _EndpointGuide + "he003",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor BorrowedEndpointGroupMap = new(
        "HE005",
        _Resource("BorrowedEndpointGroupMapTitle"),
        _Resource("BorrowedEndpointGroupMapMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("BorrowedEndpointGroupMapMessage"),
        helpLinkUri: _EndpointGuide + "he005",
        customTags: _CustomTags
    );

    private static LocalizableResourceString _Resource(string resourceName) =>
        new(resourceName, _Resources, typeof(DiagnosticDescriptors));
}
