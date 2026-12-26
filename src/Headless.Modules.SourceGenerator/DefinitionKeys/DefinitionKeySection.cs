// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Modules.SourceGenerator.DefinitionProviders;
using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.DefinitionKeys;

/// <summary>
/// Hands every permission, setting, and feature key that the project declares to the start of the host, which names each
/// one that nothing defines.
/// </summary>
/// <remarks>
/// The build cannot say that a key is undefined, because a definition may come from a loop, a configured value, or another
/// project. Only the package that owns a family reads its keys, so a module with nothing else matters only beside it.
/// </remarks>
internal sealed class DefinitionKeySection : ModuleSection
{
    private const string _Name = "DefinitionKeys";

    public override string Name => _Name;

    public override IncrementalValueProvider<SectionOutput> Build(ModuleSectionContext context) =>
        context
            .Generator.SyntaxProvider.CreateSyntaxProvider(DefinitionKey.IsCandidate, DefinitionKey.Parse)
            .WhereNotNull()
            .CollectEquatable()
            .Join(context.AssemblyName)
            .Select(static (source, _) => _Create(source.Right, source.Left));

    private static SectionOutput _Create(string assemblyName, EquatableArray<DefinitionKey> keys)
    {
        if (keys.Count == 0)
        {
            return SectionOutput.Empty;
        }

        var ordered = keys.OrderBy(key => key.Family).ThenBy(key => key.Member, StringComparer.Ordinal).ToList();
        var families = ordered.GroupBy(key => key.Family).ToList();
        var writer = ModuleSource.OpenSection(assemblyName, _Name);

        foreach (var family in families)
        {
            writer.AppendLine(
                $"global::Headless.Hosting.ModuleServices.AddKeys<global::{family.Key.Namespace}.{family.Key}>("
            );
            writer.AppendLine("    services");

            foreach (var key in family)
            {
                writer.AppendLine(
                    $"    , new global::Headless.Hosting.DeclaredKey({HandlerSource.Literal(key.Name)}, {HandlerSource.Literal(key.Member)})"
                );
            }

            writer.AppendLine(");");
        }

        writer.CloseBracket();
        writer.CloseBracket();
        writer.CloseBracket();

        return SectionOutput.Empty with
        {
            Source = writer.ToString(),
            // The app map shows them. No host check reads one.
            Facts = ordered
                .Where(key => key.TypeName is not null)
                .Select(key => new ModuleFact(key.Family.FactKind, key.TypeName!, key.Name))
                .ToEquatableArray(),
            UsedBy = families.Select(family => family.Key.Namespace).ToEquatableArray(),
        };
    }
}
