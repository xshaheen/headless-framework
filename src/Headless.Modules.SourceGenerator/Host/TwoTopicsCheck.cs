// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Modules.SourceGenerator.Messaging;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>
/// Reports a message type that two projects name differently: the application would refuse to start. <c>HA031</c> reports
/// two topics in one project.
/// </summary>
/// <remarks>
/// Two equal topics are one to the start. A project that consumes the message of another service declares the topic with
/// that service's name, and two such projects may meet in one host.
/// </remarks>
internal sealed class TwoTopicsCheck : HostCheck
{
    public override DiagnosticDescriptor Rule => HostDiagnosticDescriptors.TwoTopics;

    public override ImmutableArray<string> FactKinds => [.. SourceGeneratorConstants.TopicFactKinds];

    public override IEnumerable<HostFinding> Run(HostModel host) =>
        !host.References(SourceGeneratorConstants.Package)
            ? []
            : host.FactsOf(SourceGeneratorConstants.TopicFactKinds)
                .Where(stated => stated.Fact.Related is not null && host.Runs(stated.Project))
                .GroupBy(stated => stated.Fact.Related!)
                .Where(topics =>
                    topics.Select(topic => (topic.Fact.Kind, topic.Fact.Identity)).Distinct().Skip(1).Any()
                )
                .OrderBy(topics => topics.Key.Name, StringComparer.Ordinal)
                .Select(topics =>
                    HostFinding.Create(
                        HostSubject.Of(topics.Key),
                        topics.Key.Name,
                        string.Join(" and ", topics.Select(_Describe).OrderBy(topic => topic, StringComparer.Ordinal))
                    )
                );

    private static string _Describe(StatedFact topic)
    {
        var type =
            topic.Fact.Kind is SourceGeneratorConstants.CommittedTopicFactKind ? "CommittedTopic" : "SignalTopic";

        return $"the {type} '{topic.Fact.Subject.Name}.{topic.Fact.Member}' with the name '{topic.Fact.Identity}' in project '{topic.Project.Name}'";
    }
}
