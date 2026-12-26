// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>Reports a reference that was built with another version of the facts, which this build cannot read.</summary>
internal sealed class FactFormatCheck : HostCheck
{
    public override DiagnosticDescriptor Rule => HostDiagnosticDescriptors.UnreadableFacts;

    public override IEnumerable<HostFinding> Run(HostModel host) =>
        host.UnreadableProjects.Select(project =>
            HostFinding.Create(
                HostSubject.Of(project.Name),
                project.Name,
                project.UnreadableFormat!,
                ModuleSource.FactFormat.ToString(CultureInfo.InvariantCulture),
                project.IsNewer
                    ? "update the Headless packages of the host"
                    : $"update the Headless packages of '{project.Name}' and build it again"
            )
        );
}
