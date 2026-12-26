// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Resources;
using Microsoft.CodeAnalysis;

namespace Headless.UnitOfWork.Analyzers;

/// <summary>Contains every diagnostic descriptor the unit-of-work analyzers report.</summary>
/// <remarks>
/// Every descriptor is declared with a literal ID, category, and severity so the release-tracking analyzer can
/// check it against <c>AnalyzerReleases.Shipped.md</c> and <c>AnalyzerReleases.Unshipped.md</c>. Text comes from
/// <c>DiagnosticMessages.resx</c>, and each help link targets the rule's section in the diagnostics guide. Every
/// rule is an error: the build passes and the code runs with the mistake in it, and the damage shows only when the unit
/// rolls back or the process stops. <see cref="TrackedContext"/> is a warning, because the path that tracks may never reach
/// the call. A call that is right as written takes a pragma with its reason, and a host changes a rule per ID in
/// <c>.editorconfig</c>.
/// </remarks>
internal static class DiagnosticDescriptors
{
    private const string _Category = "Headless.UnitOfWork.Analyzers";

    private const string _HelpLinkBase =
        "https://github.com/xshaheen/headless-framework/blob/main/docs/llms/diagnostics.md#";

    private static readonly ResourceManager _Resources = new(
        "Headless.UnitOfWork.Analyzers.Resources.DiagnosticMessages",
        typeof(DiagnosticDescriptors).Assembly
    );

    private static readonly string[] _CustomTags = [WellKnownDiagnosticTags.Telemetry];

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
