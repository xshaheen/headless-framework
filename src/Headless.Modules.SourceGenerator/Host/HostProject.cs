// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.SourceGenerators;

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>One project of the host: the host itself or a reference that states facts.</summary>
/// <param name="Name">The assembly name.</param>
/// <param name="Module">The project's module, or <see langword="null"/> when it has none.</param>
/// <param name="Facts">What the project states, of the kinds that some check reads.</param>
internal sealed record HostProject(string Name, HostType? Module, EquatableArray<HostFact> Facts)
{
    /// <summary>
    /// The format of facts that this build cannot read, or <see langword="null"/>. Then the module and the facts are
    /// empty.
    /// </summary>
    public string? UnreadableFormat { get; init; }

    /// <summary>Whether a newer package wrote the facts, rather than an older one. Only for an unreadable format.</summary>
    public bool IsNewer { get; init; }

    /// <param name="name">The assembly name.</param>
    /// <param name="format">The format, or <see langword="null"/> when even that has a shape this build does not know.</param>
    public static HostProject Unreadable(string name, int? format) =>
        new(name, Module: null, EquatableArray<HostFact>.Empty)
        {
            UnreadableFormat = format?.ToString(CultureInfo.InvariantCulture) ?? "unknown",
            IsNewer = format is null or > ModuleSource.FactFormat,
        };
}
