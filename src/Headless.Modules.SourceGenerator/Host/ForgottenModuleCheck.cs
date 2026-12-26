// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>Reports a module that no project adds, so nothing its project declares ever runs.</summary>
internal sealed class ForgottenModuleCheck : HostCheck
{
    public override DiagnosticDescriptor Rule => HostDiagnosticDescriptors.ForgottenModule;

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
            if (project.Module is not { } module || host.IsAdded(module))
            {
                continue;
            }

            yield return HostFinding.Create(
                HostSubject.Of(module),
                module.Name,
                project.Name,
                module.Assembly is null
                    ? $"add it where the host registers its services, with services.AddModule<{module.Name}>()"
                    : $"only project '{project.Name}' can name it, so call services.AddModule<{ModuleSource.ClassName}>() in a setup method of that project and call that method in the host"
            );
        }
    }
}
