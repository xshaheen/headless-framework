// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>
/// One rule about everything a host references. It joins by its entry in <see cref="HostStep.Checks"/>; no other check
/// changes.
/// </summary>
internal abstract class HostCheck
{
    /// <summary>The rule. Its ID is what an exemption names.</summary>
    public abstract DiagnosticDescriptor Rule { get; }

    /// <summary>The kinds of fact that <see cref="Run"/> reads. The reader keeps no other kind.</summary>
    public virtual ImmutableArray<string> FactKinds => [];

    /// <summary>Everything that breaks the rule, in a fixed order.</summary>
    public abstract IEnumerable<HostFinding> Run(HostModel host);
}
