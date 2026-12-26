// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Modules.SourceGenerator.RequestHandlers;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>Reports a request that a project sends and no project handles, so the send throws.</summary>
/// <remarks>
/// A handler counts even when nobody adds the module that registers it: the module is then the one mistake to report, or
/// the host left it out on purpose.
/// </remarks>
internal sealed class UnhandledRequestCheck : HostCheck
{
    private const string _OpenHandler = "Headless.Mediator.IRequestHandler<";

    public override DiagnosticDescriptor Rule => HostDiagnosticDescriptors.UnhandledRequest;

    public override ImmutableArray<string> FactKinds =>
        [HostFactKinds.RequestSent, HostFactKinds.RequestHandled, RequestHandlerSection.FactKind];

    public override IEnumerable<HostFinding> Run(HostModel host)
    {
        // A handler may be in facts that this build cannot read.
        if (host.UnreadableProjects.Length > 0 || _AddsModuleOutOfSight(host))
        {
            return [];
        }

        var handled = new HashSet<HostType>(
            host.FactsOf(RequestHandlerSection.FactKind)
                .Select(stated => stated.Fact.RelatedArgument)
                .Concat(host.FactsOf(HostFactKinds.RequestHandled).Select(stated => stated.Fact.Subject))
                .OfType<HostType>()
        );

        // Somebody registers the open interface, for requests that only the running application knows.
        if (handled.Any(request => request.Name.StartsWith(_OpenHandler, StringComparison.Ordinal)))
        {
            return [];
        }

        return host.FactsOf(HostFactKinds.RequestSent)
            .Where(stated => host.Calls(stated.Project) && !handled.Contains(stated.Fact.Subject))
            .GroupBy(stated => stated.Fact.Subject, stated => stated.Project.Name)
            .OrderBy(sent => sent.Key.Name, StringComparer.Ordinal)
            .Select(sent =>
                HostFinding.Create(
                    HostSubject.Of(sent.Key),
                    sent.Key.Name,
                    string.Join(" and ", sent.Select(project => $"'{project}'"))
                )
            );
    }

    // The host does not reference every project that its own references do, such as with
    // DisableTransitiveProjectReferences. The handlers of such a module are out of sight.
    private static bool _AddsModuleOutOfSight(HostModel host) =>
        host.AddedModules.Any(module =>
            module.Assembly is { } assembly
            && !host.Projects.Any(project => string.Equals(project.Name, assembly, StringComparison.Ordinal))
        );
}
