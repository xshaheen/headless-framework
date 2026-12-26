// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>Reports a module that no project adds, so nothing its project declares ever runs.</summary>
/// <remarks>
/// A module that only a package reads is reported only in a host that references the package. Anywhere else the line that
/// the message asks for would do nothing.
/// </remarks>
internal sealed class ForgottenModuleCheck : HostCheck
{
    public override DiagnosticDescriptor Rule => HostDiagnosticDescriptors.ForgottenModule;

    public override ImmutableArray<string> FactKinds => [HostFactKinds.ModuleUsedBy];

    public override IEnumerable<HostFinding> Run(HostModel host)
    {
        // The add may be in facts that this build cannot read. The references of such a project do not narrow that down: a
        // reference assembly leaves out a project that only its method bodies name, and an add is in a method body.
        if (host.UnreadableProjects.Length > 0)
        {
            yield break;
        }

        foreach (var project in host.Projects)
        {
            if (host.Runs(project) || project.Module is not { } module)
            {
                continue;
            }

            yield return HostFinding.Create(
                HostSubject.Of(module),
                module.Name,
                _LossOf(project, host),
                module.Assembly is null
                    ? $"add it where the host registers its services, with services.AddModule<{module.Name}>()"
                    : $"only project '{project.Name}' can name it, so call services.AddModule<{ModuleSource.ClassName}>() in a setup method of that project and call that method in the host"
            );
        }
    }

    private static string _LossOf(HostProject project, HostModel host)
    {
        var losses = host.UsesOf(project)
            .Select(use => string.Format(CultureInfo.InvariantCulture, use.Loss, project.Name))
            .ToList();

        return losses.Count == 0
            ? $"nothing that project '{project.Name}' declares runs in this host"
            : string.Join(", and ", losses);
    }
}
