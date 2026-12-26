// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Modules.SourceGenerator.RequestHandlers;
using Microsoft.CodeAnalysis;
using JobKinds = Headless.Modules.SourceGenerator.Jobs.SourceGeneratorConstants;
using MessagingKinds = Headless.Modules.SourceGenerator.Messaging.SourceGeneratorConstants;

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>
/// Reports what two projects both own: the application would refuse to start, because one of the two would never run. A
/// rule of the project itself reports two owners in one project.
/// </summary>
internal sealed class OwnerCheck : HostCheck
{
    private const string _Rename = "delete one, or give one of them another identity";

    public override DiagnosticDescriptor Rule => HostDiagnosticDescriptors.TwoOwners;

    public override ImmutableArray<string> FactKinds =>
        [
            JobKinds.FactKind,
            MessagingKinds.BusConsumerFactKind,
            MessagingKinds.QueueConsumerFactKind,
            MessagingKinds.ResponderFactKind,
            RequestHandlerSection.FactKind,
        ];

    public override IEnumerable<HostFinding> Run(HostModel host) =>
        _Find(host, "job", _IdentityOf, _Rename, JobKinds.FactKind)
            .Concat(
                _Find(
                    host,
                    "job argument type",
                    fact => Owned.Of(fact.Related),
                    "delete one, or give one of them an argument type of its own",
                    JobKinds.FactKind
                )
            )
            .Concat(_Find(host, "bus consumer", _IdentityOf, _Rename, MessagingKinds.BusConsumerFactKind))
            .Concat(
                _Find(
                    host,
                    "queue consumer",
                    _IdentityOf,
                    _Rename,
                    MessagingKinds.QueueConsumerFactKind,
                    MessagingKinds.ResponderFactKind
                )
            )
            .Concat(
                _Find(
                    host,
                    "queue message",
                    // A responder states the closed interface, and the message is its request.
                    fact =>
                        Owned.Of(fact.Kind is MessagingKinds.ResponderFactKind ? fact.RelatedArgument : fact.Related),
                    "delete one, or consume the message on the bus",
                    MessagingKinds.QueueConsumerFactKind,
                    MessagingKinds.ResponderFactKind
                )
            )
            .Concat(
                _Find(
                    host,
                    "request",
                    // One request may have two response types, each with a handler of its own.
                    fact => Owned.Of(fact.RelatedArgument) with { Contract = fact.Related },
                    "delete one, or give one of them a request of its own",
                    RequestHandlerSection.FactKind
                )
            );

    private static IEnumerable<HostFinding> _Find(
        HostModel host,
        string what,
        Func<HostFact, Owned> ownedBy,
        string fix,
        params string[] kinds
    ) =>
        host.FactsOf(kinds)
            .Where(stated => host.Runs(stated.Project))
            .GroupBy(stated => ownedBy(stated.Fact))
            .Where(owners =>
                owners.Key.Name is not null
                && owners.Select(owner => owner.Project.Name).Distinct(StringComparer.Ordinal).Skip(1).Any()
            )
            .OrderBy(owners => owners.Key.Name, StringComparer.Ordinal)
            .Select(owners =>
                HostFinding.Create(
                    owners.Key.Type is { } type ? HostSubject.Of(type) : HostSubject.Of(owners.Key.Name!),
                    what,
                    owners.Key.Name!,
                    string.Join(
                        " and ",
                        owners
                            .Select(owner => $"'{owner.Fact.Subject.Name}' in project '{owner.Project.Name}'")
                            .Distinct(StringComparer.Ordinal)
                            .OrderBy(owner => owner, StringComparer.Ordinal)
                    ),
                    fix
                )
            );

    private static Owned _IdentityOf(HostFact fact) => new(fact.Identity, Type: null, Contract: null);

    /// <summary>What must have one owner. Nothing is owned without a name.</summary>
    private readonly record struct Owned(string? Name, HostType? Type, HostType? Contract)
    {
        public static Owned Of(HostType? type) => new(type?.Name, type, Contract: null);
    }
}
