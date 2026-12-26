// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.Endpoints;

/// <summary>
/// Records every endpoint group of the project for <c>app.MapEndpoints()</c>, and makes the module an endpoint group
/// itself, so <c>MapEndpoints&lt;AppModule&gt;()</c> puts one project's endpoints under a prefix or a policy.
/// </summary>
internal sealed class EndpointSection : ModuleSection
{
    private const string _Name = "Endpoints";
    private const string _FactKind = "endpoint-group";
    private const string _GroupInterface = "global::Headless.Api.IEndpointGroup";
    private const string _RouteBuilder = "global::Microsoft.AspNetCore.Routing.IEndpointRouteBuilder";
    private const string _Runtime = "global::Headless.Api.GeneratedEndpointGroups";

    public override string Name => _Name;

    // A group is never constructed, so its constructor needs no check.
    public override ImmutableArray<RoleInterface> Roles =>
        [new("Headless.Api", "IEndpointGroup", IsConstructed: false, EndpointGroup.Parse)];

    public override IncrementalValueProvider<SectionOutput> Build(ModuleSectionContext context) =>
        context
            .RolesOf<EndpointGroup>()
            .Combine(context.AssemblyName)
            .Select(static (source, _) => _Create(source.Right, source.Left));

    private static SectionOutput _Create(string assemblyName, EquatableArray<EndpointGroup> all)
    {
        if (all.Count == 0)
        {
            return SectionOutput.Empty;
        }

        // The file order decides nothing: groups map, and are reported, in the ordinal order of their names.
        var ordered = all.OrderBy(group => group.TypeName, StringComparer.Ordinal).ToList();
        var diagnostics = new List<DiagnosticInfo>();
        var mapped = new List<string>();
        var bases = new HashSet<string>(ordered.SelectMany(group => group.Bases), StringComparer.Ordinal);
        var borrowedMaps = new HashSet<string>(StringComparer.Ordinal);

        foreach (var group in ordered)
        {
            if (_Validate(group, bases, borrowedMaps) is { } diagnostic)
            {
                diagnostics.Add(diagnostic);
            }
            else if (group.Kind is EndpointGroupKind.Mappable)
            {
                mapped.Add(group.TypeName);
            }
        }

        // A group that failed a rule still gives the project its module, so the rule is the only error to fix.
        var declaresGroup = ordered.Exists(group =>
            group.Kind is EndpointGroupKind.Mappable or EndpointGroupKind.Inaccessible
        );

        return new SectionOutput(
            declaresGroup ? _Write(assemblyName, mapped) : null,
            mapped.Select(typeName => new ModuleFact(_FactKind, typeName)).ToEquatableArray(),
            diagnostics.ToEquatableArray()
        );
    }

    private static DiagnosticInfo? _Validate(EndpointGroup group, HashSet<string> bases, HashSet<string> borrowedMaps)
    {
        switch (group.Kind)
        {
            case EndpointGroupKind.Abstract:
                return bases.Contains(group.TypeName)
                    ? null
                    : _Report(DiagnosticDescriptors.AbstractEndpointGroup, group);
            case EndpointGroupKind.Generic:
                return bases.Contains(group.TypeName)
                    ? null
                    : _Report(DiagnosticDescriptors.GenericEndpointGroup, group);
            case EndpointGroupKind.Inaccessible:
                return _Report(DiagnosticDescriptors.InaccessibleEndpointGroup, group);
        }

        if (string.Equals(group.MapOwner, group.TypeName, StringComparison.Ordinal))
        {
            return null;
        }

        if (group.HidesMap)
        {
            return _Report(
                DiagnosticDescriptors.BorrowedEndpointGroupMap,
                group,
                _Display(group.MapOwner),
                "so the Map method that hides it never runs"
            );
        }

        // A base that is only a base lends its Map to one group: a second one would map the same routes again.
        return !group.SharesMap && borrowedMaps.Add(group.MapOwner)
            ? null
            : _Report(
                DiagnosticDescriptors.BorrowedEndpointGroupMap,
                group,
                _Display(group.MapOwner),
                "which another group already maps"
            );
    }

    private static DiagnosticInfo _Report(
        DiagnosticDescriptor descriptor,
        EndpointGroup group,
        params string[] details
    ) => new(descriptor, group.Location, details.Prepend(_Display(group.TypeName)).ToEquatableArray());

    private static string _Display(string typeName) => typeName.Replace("global::", "");

    private static string _Write(string assemblyName, List<string> groups)
    {
        var writer = ModuleSource.OpenSection(assemblyName, _Name, _GroupInterface);

        writer.Append($"{_Runtime}.Record<{ModuleSource.ClassName}>(services");
        foreach (var typeName in groups)
        {
            writer.ContinueLine(",").AppendIndentation().Continue($"typeof({typeName})");
        }

        writer.ContinueLine(");");
        writer.CloseBracket();
        writer.NewLine();
        writer.AppendLine($"static void {_GroupInterface}.Map({_RouteBuilder} endpoints)");
        writer.OpenBracket();

        // A constrained generic call reaches a group that implements Map explicitly, which TypeName.Map(...) cannot.
        foreach (var typeName in groups)
        {
            writer.AppendLine($"{_Runtime}.MapUnlessMapped<{typeName}>(endpoints);");
        }

        writer.CloseBracket();
        writer.CloseBracket();
        writer.CloseBracket();

        return writer.ToString();
    }
}
