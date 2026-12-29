// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Resources;
using Microsoft.CodeAnalysis;

namespace Headless.Analyzers;

/// <summary>Contains every diagnostic descriptor the analyzers in this assembly report.</summary>
/// <remarks>
/// Every descriptor is declared with a literal ID, category, and severity so the release-tracking analyzer can check it
/// against <c>AnalyzerReleases.Shipped.md</c> and <c>AnalyzerReleases.Unshipped.md</c>. Text comes from
/// <c>DiagnosticMessages.resx</c>, and each help link targets the rule's section in the diagnostics guide.
/// </remarks>
internal static class DiagnosticDescriptors
{
    private const string _Category = "Headless.Analyzers";

    private const string _HelpLinkBase =
        "https://github.com/xshaheen/headless-framework/blob/main/docs/llms/diagnostics.md#";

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
        helpLinkUri: _HelpLinkBase + "hf3001",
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
        helpLinkUri: _HelpLinkBase + "he006",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor LiteralKey = new(
        "HF3004",
        _Resource("LiteralKeyTitle"),
        _Resource("LiteralKeyMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("LiteralKeyDescription"),
        helpLinkUri: _HelpLinkBase + "hf3004",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor InvalidKeyDeclaration = new(
        "HF3005",
        _Resource("InvalidKeyDeclarationTitle"),
        _Resource("InvalidKeyDeclarationMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("InvalidKeyDeclarationDescription"),
        helpLinkUri: _HelpLinkBase + "hf3005",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor HiddenBlockFailure = new(
        "HF3003",
        _Resource("HiddenBlockFailureTitle"),
        _Resource("HiddenBlockFailureMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("HiddenBlockFailureDescription"),
        helpLinkUri: _HelpLinkBase + "hf3003",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor UndeclaredKey = new(
        "HF3006",
        _Resource("UndeclaredKeyTitle"),
        _Resource("UndeclaredKeyMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("UndeclaredKeyDescription"),
        helpLinkUri: _HelpLinkBase + "hf3006",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor LoneValidationRule = new(
        "HF3007",
        _Resource("LoneValidationRuleTitle"),
        _Resource("LoneValidationRuleMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("LoneValidationRuleDescription"),
        helpLinkUri: _HelpLinkBase + "hf3007",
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

    public static readonly DiagnosticDescriptor MiddlewareOrder = new(
        "HE008",
        _Resource("MiddlewareOrderTitle"),
        _Resource("MiddlewareOrderMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("MiddlewareOrderDescription"),
        helpLinkUri: _HelpLinkBase + "he008",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor OutboxReceiver = new(
        "HF2001",
        _Resource("OutboxReceiverTitle"),
        _Resource("OutboxReceiverMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("OutboxReceiverDescription"),
        helpLinkUri: _HelpLinkBase + "hf2001",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor JobsReceiver = new(
        "HF2002",
        _Resource("JobsReceiverTitle"),
        _Resource("JobsReceiverMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("JobsReceiverDescription"),
        helpLinkUri: _HelpLinkBase + "hf2002",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor TransactionLocksReceiver = new(
        "HF2003",
        _Resource("TransactionLocksReceiverTitle"),
        _Resource("TransactionLocksReceiverMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("TransactionLocksReceiverDescription"),
        helpLinkUri: _HelpLinkBase + "hf2003",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor LeasesReceiver = new(
        "HF2004",
        _Resource("LeasesReceiverTitle"),
        _Resource("LeasesReceiverMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("LeasesReceiverDescription"),
        helpLinkUri: _HelpLinkBase + "hf2004",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor IdempotencyReceiver = new(
        "HF2005",
        _Resource("IdempotencyReceiverTitle"),
        _Resource("IdempotencyReceiverMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("IdempotencyReceiverDescription"),
        helpLinkUri: _HelpLinkBase + "hf2005",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor TrackedContext = new(
        "HF2006",
        _Resource("TrackedContextTitle"),
        _Resource("TrackedContextMessage"),
        _Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: _Resource("TrackedContextDescription"),
        helpLinkUri: _HelpLinkBase + "hf2006",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor SendInsideBlock = new(
        "HF2007",
        _Resource("SendInsideBlockTitle"),
        _Resource("SendInsideBlockMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("SendInsideBlockDescription"),
        helpLinkUri: _HelpLinkBase + "hf2007",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor JobsWithoutTwin = new(
        "HF2008",
        _Resource("JobsWithoutTwinTitle"),
        _Resource("JobsWithoutTwinMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("JobsWithoutTwinDescription"),
        helpLinkUri: _HelpLinkBase + "hf2008",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor EnqueueAfterBlock = new(
        "HF2009",
        _Resource("EnqueueAfterBlockTitle"),
        _Resource("EnqueueAfterBlockMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("EnqueueAfterBlockDescription"),
        helpLinkUri: _HelpLinkBase + "hf2009",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor ManagerWrite = new(
        "HF2010",
        _Resource("ManagerWriteTitle"),
        _Resource("ManagerWriteMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("ManagerWriteDescription"),
        helpLinkUri: _HelpLinkBase + "hf2010",
        customTags: _CustomTags
    );

    private static LocalizableResourceString _Resource(string name) =>
        new(name, _Resources, typeof(DiagnosticDescriptors));
}
