// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Headless.Modules.Generator.Messaging;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.Generator.Host;

/// <summary>
/// Reports a message that a project consumes and no project of the host names: the application would refuse to start,
/// because the consumer cannot know the name to subscribe to.
/// </summary>
/// <remarks>
/// A topic counts even when nobody adds the module that registers it: the module is then the one mistake to report.
/// </remarks>
internal sealed class MissingTopicCheck : HostCheck
{
    public override DiagnosticDescriptor Rule => HostDiagnosticDescriptors.MissingTopic;

    public override ImmutableArray<string> FactKinds =>
        [
            .. SourceGeneratorConstants.TopicFactKinds,
            .. SourceGeneratorConstants.ConsumerFactKinds,
            HostFactKinds.MessageDeclared,
        ];

    public override IEnumerable<HostFinding> Run(HostModel host)
    {
        // The topic may be in the part that this build cannot read.
        if (!host.References(SourceGeneratorConstants.Package) || host.IsPartlyOutOfSight)
        {
            return [];
        }

        var named = new HashSet<HostType>(
            host.FactsOf(SourceGeneratorConstants.TopicFactKinds)
                .Select(stated => stated.Fact.Related)
                .Concat(host.FactsOf(HostFactKinds.MessageDeclared).Select(stated => stated.Fact.Subject))
                .OfType<HostType>()
        );

        return named.Any(MessageFacts.IsAnyMessage)
            ? []
            : host.FactsOf(SourceGeneratorConstants.ConsumerFactKinds)
                .Where(stated => host.Runs(stated.Project))
                .Select(stated => (Message: MessageFacts.ConsumedBy(stated.Fact), Consumer: stated))
                .Where(consumed => consumed.Message is not null && !named.Contains(consumed.Message))
                .GroupBy(consumed => consumed.Message!, consumed => consumed.Consumer)
                .OrderBy(consumers => consumers.Key.Name, StringComparer.Ordinal)
                .Select(consumers =>
                    HostFinding.Create(
                        HostSubject.Of(consumers.Key),
                        consumers.Key.Name,
                        string.Join(
                            " and ",
                            consumers.Select(consumer =>
                                $"'{consumer.Fact.Subject.Name}' in project '{consumer.Project.Name}'"
                            )
                        ),
                        _LineOf(consumers.Key)
                    )
                );
    }

    // The start names the same line, with the type as a file with the right usings writes it.
    private static string _LineOf(HostType message)
    {
        // The first name of a run starts at @ or at its first letter, so that a long name with no dot is scanned once
        // rather than once from each of its letters.
        var type = Regex.Replace(
            message.Name,
            @"(?:(?:@|(?<!\w))\w+\.)+",
            "",
            RegexOptions.CultureInvariant,
            Regex.InfiniteMatchTimeout
        );

        return $"public static readonly CommittedTopic<{type}> {type.Split('<', '[')[0]} = new(\"the.name\");";
    }
}
