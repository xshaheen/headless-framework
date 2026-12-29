// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generators;

namespace Headless.Modules.Generator;

/// <summary>What a section adds to the module of one project.</summary>
/// <param name="Source">
/// The section's part of the module, or <see langword="null"/> when the project has nothing to register here. A project
/// gets a module when at least one section has source.
/// </param>
/// <param name="Facts">What the host's build may read. A section can state facts with no source.</param>
/// <param name="Diagnostics">Every rule the section reports. Only these may hold a location.</param>
internal sealed record SectionOutput(
    string? Source,
    EquatableArray<ModuleFact> Facts,
    EquatableArray<DiagnosticInfo> Diagnostics
)
{
    /// <summary>
    /// The packages that read what <see cref="Source"/> registers, when it has no effect without one of them. Empty when it
    /// always has an effect. A module in which every section names some is asked for only in a host that references one;
    /// <see cref="Host.ModuleUse"/> says what such a host loses.
    /// </summary>
    public EquatableArray<string> UsedBy { get; init; } = EquatableArray<string>.Empty;

    /// <summary>
    /// Diagnostics reported even when the project declares no <c>IModule</c>, such as checking caller-side calls
    /// against referenced assemblies.
    /// </summary>
    public EquatableArray<DiagnosticInfo> AlwaysDiagnostics { get; init; } = EquatableArray<DiagnosticInfo>.Empty;

    public static SectionOutput Empty { get; } =
        new(Source: null, EquatableArray<ModuleFact>.Empty, EquatableArray<DiagnosticInfo>.Empty);

    public SectionOutput WithoutModule() =>
        AlwaysDiagnostics.Count == 0 ? Empty : Empty with { AlwaysDiagnostics = AlwaysDiagnostics };
}
