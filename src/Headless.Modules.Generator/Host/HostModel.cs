// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Generators;

namespace Headless.Modules.Generator.Host;

/// <summary>What a host and its references state together.</summary>
internal sealed class HostModel
{
    private readonly HashSet<HostType> _added;
    private readonly HashSet<string> _assemblies;

    /// <param name="own">The project that is being built.</param>
    /// <param name="references">Every reference that states facts.</param>
    /// <param name="assemblies">The name of every referenced assembly, with facts or not.</param>
    /// <param name="servesRequests">Whether the project calls <c>UseHeadless()</c>.</param>
    public HostModel(
        HostProject own,
        EquatableArray<HostProject> references,
        EquatableArray<string> assemblies,
        bool servesRequests
    )
    {
        _assemblies = new HashSet<string>(assemblies, StringComparer.Ordinal);
        Projects = [own, .. references.Where(project => project.UnreadableFormat is null)];
        UnreadableProjects = [.. references.Where(project => project.UnreadableFormat is not null)];
        AddedModules = [.. FactsOf(HostFactKinds.ModuleAdded).Select(stated => stated.Fact.Subject)];
        _added = [.. AddedModules];

        // A framework package adds its own module inside its setup, which makes no executable a host — even when that
        // module is empty or hand-written and therefore absent from the assembly manifest.
        AddsModules =
            own.Facts.Any(fact => fact.Kind is HostFactKinds.ModuleAdded)
            || references.Any(project =>
                project.Facts.Any(fact => fact.Kind is HostFactKinds.ModuleAdded && !fact.SubjectIsOwnAssembly)
            );
        ServesRequests = servesRequests;
    }

    /// <summary>Whether the project puts modules together, itself or through a project that does it for the host.</summary>
    public bool AddsModules { get; }

    /// <summary>
    /// Whether the project calls <c>UseHeadless()</c>. It runs an application even when it adds no module, so it may have
    /// lost its only line. A migration tool or a console tool makes no such call.
    /// </summary>
    public bool ServesRequests { get; }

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

    /// <summary>Whether the host references the assembly, with facts or not.</summary>
    public bool References(string assembly) => _assemblies.Contains(assembly);

    /// <summary>
    /// Whether a part of the host is out of sight: facts in another format, or a module in a project that the host does
    /// not reference, such as with <c>DisableTransitiveProjectReferences</c>. What a check misses may be there.
    /// </summary>
    public bool IsPartlyOutOfSight =>
        UnreadableProjects.Length > 0
        || AddedModules.Any(module =>
            module.Assembly is { } assembly
            && !Projects.Any(project => string.Equals(project.Name, assembly, StringComparison.Ordinal))
        );

    /// <summary>
    /// Whether the project has a module that does something in this host. One that only a package reads does nothing in a
    /// host that does not reference that package.
    /// </summary>
    public bool NeedsModule(HostProject project)
    {
        if (project.Module is null)
        {
            return false;
        }

        var readers = _ReadersOf(project).ToList();

        return readers.Count == 0 || readers.Exists(_assemblies.Contains);
    }

    /// <summary>
    /// What goes wrong when nobody adds the module of the project, when only packages read it. Empty for a module that has an
    /// effect of its own.
    /// </summary>
    public IEnumerable<ModuleUse> UsesOf(HostProject project)
    {
        var readers = new HashSet<string>(_ReadersOf(project).Where(_assemblies.Contains), StringComparer.Ordinal);

        return ModuleUse.All.Where(use => readers.Contains(use.Assembly));
    }

    /// <summary>Whether what the project declares is registered in this host, as far as a build can tell.</summary>
    public bool Runs(HostProject project) => !NeedsModule(project) || IsAdded(project.Module!);

    /// <summary>
    /// Whether the code of the project runs in this host. The host's own code does with or without its module, and so does
    /// the code of a project whose module holds only what a package reads.
    /// </summary>
    public bool Calls(HostProject project) =>
        ReferenceEquals(project, Projects[0]) || _ReadersOf(project).Any() || Runs(project);

    private static IEnumerable<string> _ReadersOf(HostProject project) =>
        project
            .Facts.Where(fact => fact.Kind is HostFactKinds.ModuleUsedBy)
            .Select(fact => fact.Identity)
            .OfType<string>();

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
