// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Resources;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.Messaging;

/// <summary>Contains every diagnostic descriptor the messaging section reports.</summary>
/// <remarks>
/// Every descriptor is declared with a literal ID, category, and severity so the release-tracking analyzer can check it
/// against <c>AnalyzerReleases.Shipped.md</c> and <c>AnalyzerReleases.Unshipped.md</c>. Text comes from
/// <c>MessagingDiagnosticMessages.resx</c>, and each help link targets the rule's section in the diagnostics guide.
/// </remarks>
internal static class DiagnosticDescriptors
{
    private const string _Category = "Headless.Modules.SourceGenerator";

    private const string _HelpLinkBase =
        "https://github.com/xshaheen/headless-framework/blob/main/docs/llms/diagnostics.md#";

    private static readonly ResourceManager _Resources = new(
        "Headless.Modules.SourceGenerator.Resources.MessagingDiagnosticMessages",
        typeof(DiagnosticDescriptors).Assembly
    );

    private static readonly string[] _CustomTags = [WellKnownDiagnosticTags.Telemetry];

    public static readonly DiagnosticDescriptor InvalidConsumerIdentity = new(
        "HM001",
        _Resource("InvalidConsumerIdentityTitle"),
        _Resource("InvalidConsumerIdentityMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("InvalidConsumerIdentityMessage"),
        helpLinkUri: _HelpLinkBase + "hm001",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor DuplicateConsumerIdentity = new(
        "HM002",
        _Resource("DuplicateConsumerIdentityTitle"),
        _Resource("DuplicateConsumerIdentityMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("DuplicateConsumerIdentityMessage"),
        helpLinkUri: _HelpLinkBase + "hm002",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor MissingConsumeInterface = new(
        "HM003",
        _Resource("MissingConsumeInterfaceTitle"),
        _Resource("MissingConsumeInterfaceMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("MissingConsumeInterfaceMessage"),
        helpLinkUri: _HelpLinkBase + "hm003",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor DuplicateQueueConsumer = new(
        "HM004",
        _Resource("DuplicateQueueConsumerTitle"),
        _Resource("DuplicateQueueConsumerMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("DuplicateQueueConsumerMessage"),
        helpLinkUri: _HelpLinkBase + "hm004",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor InvalidFailurePolicy = new(
        "HM005",
        _Resource("InvalidFailurePolicyTitle"),
        _Resource("InvalidFailurePolicyMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("InvalidFailurePolicyMessage"),
        helpLinkUri: _HelpLinkBase + "hm005",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor SubscriptionHookWithoutEveryInstance = new(
        "HM006",
        _Resource("SubscriptionHookWithoutEveryInstanceTitle"),
        _Resource("SubscriptionHookWithoutEveryInstanceMessage"),
        _Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: _Resource("SubscriptionHookWithoutEveryInstanceMessage"),
        helpLinkUri: _HelpLinkBase + "hm006",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor InaccessibleConsumer = new(
        "HM007",
        _Resource("InaccessibleConsumerTitle"),
        _Resource("InaccessibleConsumerMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("InaccessibleConsumerMessage"),
        helpLinkUri: _HelpLinkBase + "hm007",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor AbstractOrGenericConsumer = new(
        "HM008",
        _Resource("AbstractOrGenericConsumerTitle"),
        _Resource("AbstractOrGenericConsumerMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("AbstractOrGenericConsumerMessage"),
        helpLinkUri: _HelpLinkBase + "hm008",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor MultipleLaneAttributes = new(
        "HM009",
        _Resource("MultipleLaneAttributesTitle"),
        _Resource("MultipleLaneAttributesMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("MultipleLaneAttributesMessage"),
        helpLinkUri: _HelpLinkBase + "hm009",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor FailurePolicyOnEveryInstance = new(
        "HM010",
        _Resource("FailurePolicyOnEveryInstanceTitle"),
        _Resource("FailurePolicyOnEveryInstanceMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("FailurePolicyOnEveryInstanceMessage"),
        helpLinkUri: _HelpLinkBase + "hm010",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor ResponderOnBusLane = new(
        "HM011",
        _Resource("ResponderOnBusLaneTitle"),
        _Resource("ResponderOnBusLaneMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("ResponderOnBusLaneMessage"),
        helpLinkUri: _HelpLinkBase + "hm011",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor ConsumerAndResponderForOneMessage = new(
        "HM012",
        _Resource("ConsumerAndResponderForOneMessageTitle"),
        _Resource("ConsumerAndResponderForOneMessageMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("ConsumerAndResponderForOneMessageMessage"),
        helpLinkUri: _HelpLinkBase + "hm012",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor MultipleResponseTypes = new(
        "HM013",
        _Resource("MultipleResponseTypesTitle"),
        _Resource("MultipleResponseTypesMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("MultipleResponseTypesMessage"),
        helpLinkUri: _HelpLinkBase + "hm013",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor ResponseTypeMismatch = new(
        "HM014",
        _Resource("ResponseTypeMismatchTitle"),
        _Resource("ResponseTypeMismatchMessage"),
        _Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: _Resource("ResponseTypeMismatchMessage"),
        helpLinkUri: _HelpLinkBase + "hm014",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor MixedConsumeAndConsumeBatch = new(
        "HM015",
        _Resource("MixedConsumeAndConsumeBatchTitle"),
        _Resource("MixedConsumeAndConsumeBatchMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("MixedConsumeAndConsumeBatchMessage"),
        helpLinkUri: _HelpLinkBase + "hm015",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor AbstractTopicMessage = new(
        "HA030",
        _Resource("AbstractTopicMessageTitle"),
        _Resource("AbstractTopicMessageMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("AbstractTopicMessageMessage"),
        helpLinkUri: _HelpLinkBase + "ha030",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor DuplicateTopic = new(
        "HA031",
        _Resource("DuplicateTopicTitle"),
        _Resource("DuplicateTopicMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("DuplicateTopicMessage"),
        helpLinkUri: _HelpLinkBase + "ha031",
        customTags: _CustomTags
    );

    public static readonly DiagnosticDescriptor UnusableTopic = new(
        "HA032",
        _Resource("UnusableTopicTitle"),
        _Resource("UnusableTopicMessage"),
        _Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: _Resource("UnusableTopicMessage"),
        helpLinkUri: _HelpLinkBase + "ha032",
        customTags: _CustomTags
    );

    private static LocalizableResourceString _Resource(string resourceName) =>
        new(resourceName, _Resources, typeof(DiagnosticDescriptors));
}
