// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.SourceGenerators;

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>What a host and its references state together.</summary>
internal sealed class HostModel
{
    private readonly HashSet<HostType> _added;

    public HostModel(HostProject own, EquatableArray<HostProject> references)
    {
        Projects = [own, .. references.Where(project => project.UnreadableFormat is null)];
        UnreadableProjects = [.. references.Where(project => project.UnreadableFormat is not null)];
        AddedModules = [.. FactsOf(HostFactKinds.ModuleAdded).Select(stated => stated.Fact.Subject)];
        _added = [.. AddedModules];

        // A framework package adds its own module inside its setup, which makes no executable a host.
        IsHost =
            own.Facts.Any(fact => fact.Kind is HostFactKinds.ModuleAdded)
            || references.Any(project =>
                project.Facts.Any(fact => fact.Kind is HostFactKinds.ModuleAdded && fact.Subject != project.Module)
            );
    }

    /// <summary>Whether the project puts modules together, itself or through a project that does it for the host.</summary>
    public bool IsHost { get; }

    /// <summary>The project that is being built, and after it every reference whose facts this build can read.</summary>
    public ImmutableArray<HostProject> Projects { get; }

    /// <summary>
    /// The references whose facts have another format. A check that reports what is missing leaves out what one of these
    /// may hold.
    /// </summary>
    public ImmutableArray<HostProject> UnreadableProjects { get; }

    /// <summary>The modules that some project adds.</summary>
    public ImmutableArray<HostType> AddedModules { get; }

    public bool IsAdded(HostType module) => _added.Contains(module);

    /// <summary>Whether what the project declares is registered in this host, as far as a build can tell.</summary>
    public bool Runs(HostProject project) => project.Module is null || IsAdded(project.Module);

    /// <summary>Whether the code of the project runs in this host. The host's own code does with or without its module.</summary>
    public bool Calls(HostProject project) => ReferenceEquals(project, Projects[0]) || Runs(project);

    /// <summary>Every fact of <paramref name="kinds"/>, with the project that states it.</summary>
    public IEnumerable<StatedFact> FactsOf(params string[] kinds) =>
        Projects.SelectMany(project =>
            project
                .Facts.Where(fact => kinds.Contains(fact.Kind, StringComparer.Ordinal))
                .Select(fact => new StatedFact(project, fact))
        );
}

/// <summary>A fact and the project that states it.</summary>
internal sealed record StatedFact(HostProject Project, HostFact Fact);
