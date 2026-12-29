// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Resources;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.Generator.Jobs;

/// <summary>
/// Contains every diagnostic descriptor of the jobs section.
/// </summary>
/// <remarks>
/// Every descriptor is declared with a literal ID, category, and severity so the release-tracking analyzer can check it
/// against <c>AnalyzerReleases.Shipped.md</c> and <c>AnalyzerReleases.Unshipped.md</c>. Text comes from
/// <c>JobDiagnosticMessages.resx</c>, and each help link targets the rule's section in the diagnostics guide.
/// </remarks>
internal static class DiagnosticDescriptors
{
    private const string _Category = "Headless.Modules.Generator";
    private const string _HelpLinkBase =
        "https://github.com/xshaheen/headless-framework/blob/main/docs/llms/diagnostics.md#";

    private static readonly ResourceManager _Resources = new(
        "Headless.Modules.Generator.Resources.JobDiagnosticMessages",
        typeof(DiagnosticDescriptors).Assembly
    );

    private static readonly string[] _CustomTags = [WellKnownDiagnosticTags.Telemetry];

    public static readonly DiagnosticDescriptor ClassAccessibility = new(
        "HF001",
        _Resource("ClassAccessibilityTitle"),
        _Resource("ClassAccessibilityMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("ClassAccessibilityMessage"),
        helpLinkUri: _HelpLinkBase + "hf001",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor InvalidCronExpression = new(
        "HF003",
        _Resource("InvalidCronExpressionTitle"),
        _Resource("InvalidCronExpressionMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("InvalidCronExpressionMessage"),
        helpLinkUri: _HelpLinkBase + "hf003",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor InvalidJobIdentity = new(
        "HF004",
        _Resource("InvalidJobIdentityTitle"),
        _Resource("InvalidJobIdentityMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("InvalidJobIdentityMessage"),
        helpLinkUri: _HelpLinkBase + "hf004",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor DuplicateJobIdentity = new(
        "HF005",
        _Resource("DuplicateJobIdentityTitle"),
        _Resource("DuplicateJobIdentityMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("DuplicateJobIdentityMessage"),
        helpLinkUri: _HelpLinkBase + "hf005",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor AbstractClass = new(
        "HF007",
        _Resource("AbstractClassTitle"),
        _Resource("AbstractClassMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("AbstractClassMessage"),
        helpLinkUri: _HelpLinkBase + "hf007",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor NestedClass = new(
        "HF008",
        _Resource("NestedClassTitle"),
        _Resource("NestedClassMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("NestedClassMessage"),
        helpLinkUri: _HelpLinkBase + "hf008",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor MissingJobInterface = new(
        "HF009",
        _Resource("MissingJobInterfaceTitle"),
        _Resource("MissingJobInterfaceMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("MissingJobInterfaceMessage"),
        helpLinkUri: _HelpLinkBase + "hf009",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor DuplicateArgumentType = new(
        "HF011",
        _Resource("DuplicateArgumentTypeTitle"),
        _Resource("DuplicateArgumentTypeMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("DuplicateArgumentTypeMessage"),
        helpLinkUri: _HelpLinkBase + "hf011",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor InvalidJobPriority = new(
        "HF012",
        _Resource("InvalidJobPriorityTitle"),
        _Resource("InvalidJobPriorityMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("InvalidJobPriorityMessage"),
        helpLinkUri: _HelpLinkBase + "hf012",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor InvalidMaxConcurrency = new(
        "HF013",
        _Resource("InvalidMaxConcurrencyTitle"),
        _Resource("InvalidMaxConcurrencyMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("InvalidMaxConcurrencyMessage"),
        helpLinkUri: _HelpLinkBase + "hf013",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor UnknownMiddlewareTarget = new(
        "HF014",
        _Resource("UnknownMiddlewareTargetTitle"),
        _Resource("UnknownMiddlewareTargetMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("UnknownMiddlewareTargetMessage"),
        helpLinkUri: _HelpLinkBase + "hf014",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor DuplicateMiddleware = new(
        "HF015",
        _Resource("DuplicateMiddlewareTitle"),
        _Resource("DuplicateMiddlewareMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("DuplicateMiddlewareMessage"),
        helpLinkUri: _HelpLinkBase + "hf015",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor ClassMiddlewareRequiresJob = new(
        "HF016",
        _Resource("ClassMiddlewareRequiresJobTitle"),
        _Resource("ClassMiddlewareRequiresJobMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("ClassMiddlewareRequiresJobMessage"),
        helpLinkUri: _HelpLinkBase + "hf016",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor ClassMiddlewareFunctionTarget = new(
        "HF017",
        _Resource("ClassMiddlewareFunctionTargetTitle"),
        _Resource("ClassMiddlewareFunctionTargetMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("ClassMiddlewareFunctionTargetMessage"),
        helpLinkUri: _HelpLinkBase + "hf017",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor InaccessibleMiddlewareType = new(
        "HF019",
        _Resource("InaccessibleMiddlewareTypeTitle"),
        _Resource("InaccessibleMiddlewareTypeMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("InaccessibleMiddlewareTypeMessage"),
        helpLinkUri: _HelpLinkBase + "hf019",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor InvalidMissedRunPolicy = new(
        "HF020",
        _Resource("InvalidMissedRunPolicyTitle"),
        _Resource("InvalidMissedRunPolicyMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("InvalidMissedRunPolicyMessage"),
        helpLinkUri: _HelpLinkBase + "hf020",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor InvalidMissedRunGrace = new(
        "HF021",
        _Resource("InvalidMissedRunGraceTitle"),
        _Resource("InvalidMissedRunGraceMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("InvalidMissedRunGraceMessage"),
        helpLinkUri: _HelpLinkBase + "hf021",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor InvalidOverlapPolicy = new(
        "HF022",
        _Resource("InvalidOverlapPolicyTitle"),
        _Resource("InvalidOverlapPolicyMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("InvalidOverlapPolicyMessage"),
        helpLinkUri: _HelpLinkBase + "hf022",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor InvalidFailurePolicy = new(
        "HF023",
        _Resource("InvalidFailurePolicyTitle"),
        _Resource("InvalidFailurePolicyMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("InvalidFailurePolicyMessage"),
        helpLinkUri: _HelpLinkBase + "hf023",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor InvalidExecutionTimeout = new(
        "HF024",
        _Resource("InvalidExecutionTimeoutTitle"),
        _Resource("InvalidExecutionTimeoutMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("InvalidExecutionTimeoutMessage"),
        helpLinkUri: _HelpLinkBase + "hf024",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor InvalidContractVersion = new(
        "HF025",
        _Resource("InvalidContractVersionTitle"),
        _Resource("InvalidContractVersionMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("InvalidContractVersionMessage"),
        helpLinkUri: _HelpLinkBase + "hf025",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor CustomRequestConverter = new(
        "HF026",
        _Resource("CustomRequestConverterTitle"),
        _Resource("CustomRequestConverterMessage"),
        _Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: _Resource("CustomRequestConverterMessage"),
        helpLinkUri: _HelpLinkBase + "hf026",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor UnrepresentableRequest = new(
        "HF027",
        _Resource("UnrepresentableRequestTitle"),
        _Resource("UnrepresentableRequestMessage"),
        _Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: _Resource("UnrepresentableRequestMessage"),
        helpLinkUri: _HelpLinkBase + "hf027",
        customTags: _CustomTags
    );

    private static LocalizableResourceString _Resource(string resourceName) =>
        new(resourceName, _Resources, typeof(DiagnosticDescriptors));
}
