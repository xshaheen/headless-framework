// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Modules.SourceGenerator;
using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;

namespace Tests;

/// <summary>A section like the ones other features add: a generic role interface and classes the container constructs.</summary>
internal sealed class PluginSection(bool hasSource, params string[] usedBy) : ModuleSection
{
    public override string Name => "Plugins";

    public override ImmutableArray<RoleInterface> Roles =>
        [
            new("Shop", "IPlugin`1", IsConstructed: true, static (candidate, _) =>
                new Plugin(
                    candidate.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    candidate.Interface.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
                )
            ),
        ];

    public override IncrementalValueProvider<SectionOutput> Build(ModuleSectionContext context) =>
        context
            .RolesOf<Plugin>()
            .Combine(context.AssemblyName)
            .Select((source, _) => _Create(source.Right, source.Left));

    private SectionOutput _Create(string assemblyName, EquatableArray<Plugin> plugins)
    {
        if (plugins.Count == 0)
        {
            return SectionOutput.Empty;
        }

        var writer = ModuleSource.OpenSection(assemblyName, Name);
        writer.CloseBracket().CloseBracket().CloseBracket();

        return new SectionOutput(
            hasSource ? writer.ToString() : null,
            plugins
                .Select(plugin => new ModuleFact(
                    "plugin",
                    plugin.TypeName,
                    "shop.\"printer\"",
                    plugin.ArgumentTypeName
                ))
                .ToEquatableArray(),
            EquatableArray<DiagnosticInfo>.Empty
        )
        {
            UsedBy = usedBy.ToEquatableArray(),
        };
    }

    private sealed record Plugin(string TypeName, string ArgumentTypeName) : RoleModel;
}
