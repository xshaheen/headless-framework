// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Modules.SourceGenerator.Messaging;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>Reports a topic whose message no project of the host consumes, so whatever is published to it is lost.</summary>
/// <remarks>
/// A consumer counts even when nobody adds the module that registers it: the module is then the one mistake to report. The
/// topics of an installed library, which has an internal module, are an offer to the application and need no consumer.
/// </remarks>
internal sealed class UnconsumedTopicCheck : HostCheck
{
    public override DiagnosticDescriptor Rule => HostDiagnosticDescriptors.UnconsumedTopic;

    public override ImmutableArray<string> FactKinds =>
        [
            .. SourceGeneratorConstants.TopicFactKinds,
            .. SourceGeneratorConstants.ConsumerFactKinds,
            HostFactKinds.MessageSubscribed,
        ];

    public override IEnumerable<HostFinding> Run(HostModel host)
    {
        // A consumer may be in the part that this build cannot read.
        if (!host.References(SourceGeneratorConstants.Package) || host.IsPartlyOutOfSight)
        {
            return [];
        }

        var consumed = new HashSet<HostType>(
            host.FactsOf(SourceGeneratorConstants.ConsumerFactKinds)
                .Select(stated => MessageFacts.ConsumedBy(stated.Fact))
                .Concat(host.FactsOf(HostFactKinds.MessageSubscribed).Select(stated => stated.Fact.Subject))
                .OfType<HostType>()
        );

        return consumed.Any(MessageFacts.IsAnyMessage)
            ? []
            : host.FactsOf(SourceGeneratorConstants.TopicFactKinds)
                .Where(stated =>
                    stated
                        is { Fact: { IsConsumedElsewhere: false, Related: { } message }, Project.Module.Assembly: null }
                    && !consumed.Contains(message)
                    && host.Runs(stated.Project)
                )
                // Two projects may declare the same topic, and one of them knows who consumes it.
                .GroupBy(stated => stated.Fact.Related!)
                .Where(topics => !_IsConsumedElsewhere(host, topics.Key))
                .OrderBy(topics => topics.Key.Name, StringComparer.Ordinal)
                .Select(topics =>
                    HostFinding.Create(
                        HostSubject.Of(topics.Key),
                        string.Join(
                            " and ",
                            topics.Select(topic =>
                                $"'{topic.Fact.Subject.Name}.{topic.Fact.Member}' in project '{topic.Project.Name}'"
                            )
                        ),
                        topics.Key.Name
                    )
                );
    }

    private static bool _IsConsumedElsewhere(HostModel host, HostType message) =>
        host.FactsOf(SourceGeneratorConstants.TopicFactKinds)
            .Any(stated => stated.Fact.IsConsumedElsewhere && stated.Fact.Related == message);
}
