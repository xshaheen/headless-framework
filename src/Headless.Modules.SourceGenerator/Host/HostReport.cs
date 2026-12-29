// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>What the host's build says.</summary>
/// <param name="Findings">What the checks found and nobody exempted.</param>
/// <param name="Mistakes">The exemptions that say nothing, each with the reason.</param>
internal sealed record HostReport(EquatableArray<DiagnosticInfo> Findings, EquatableArray<ExemptionMistake> Mistakes)
{
    public static HostReport Empty { get; } =
        new(EquatableArray<DiagnosticInfo>.Empty, EquatableArray<ExemptionMistake>.Empty);
}

/// <summary>An exemption that is wrong, and what is wrong with it.</summary>
internal sealed record ExemptionMistake(HostExemption Exemption, string Problem);
