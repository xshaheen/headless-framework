// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Modules.SourceGenerator.Registrations;
using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.DefinitionProviders;

/// <summary>Registers every class of the project that defines permissions, settings, or features.</summary>
internal sealed class DefinitionProviderSection : ModuleSection
{
    private const string _Name = "DefinitionProviders";

    public override string Name => _Name;

    public override ImmutableArray<RoleInterface> Roles =>
        [_RoleOf(DefinitionFamily.Permission), _RoleOf(DefinitionFamily.Setting), _RoleOf(DefinitionFamily.Feature)];

    public override IncrementalValueProvider<SectionOutput> Build(ModuleSectionContext context) =>
        context
            .RolesOf<DefinitionProvider>()
            .Combine(context.HandRegistrations)
            .Combine(context.AssemblyName)
            .Select(static (source, _) => _Create(source.Right, source.Left.Left, source.Left.Right));

    private static RoleInterface _RoleOf(DefinitionFamily family) =>
        new(_NamespaceOf(family), $"I{family}DefinitionProvider", IsConstructed: true, (candidate, _) =>
            DefinitionProvider.Parse(family, candidate)
        );

    private static string _NamespaceOf(DefinitionFamily family) => $"Headless.{family}s";

    /// <summary>
    /// Whether the module registers <paramref name="provider"/>. It leaves out one that the project makes itself, with
    /// arguments that the module does not know.
    /// </summary>
    public static bool IsRegistered(DefinitionProvider provider, ILookup<string, HandRegistration> byHand) =>
        provider.Problem is null && !byHand[provider.ClassName].Any(hand => hand.Makes(provider.Contract));

    private static SectionOutput _Create(
        string assemblyName,
        EquatableArray<DefinitionProvider> all,
        EquatableArray<HandRegistration> handRegistrations
    )
    {
        if (all.Count == 0)
        {
            return SectionOutput.Empty;
        }

        var byHand = handRegistrations.ToLookup(registration => registration.ClassName, StringComparer.Ordinal);
        var bases = new HashSet<string>(all.SelectMany(provider => provider.Bases), StringComparer.Ordinal);
        var registered = new List<DefinitionProvider>();
        // One constructor is one mistake, however many families the class defines.
        var reported = new HashSet<(string, string)>();
        var diagnostics = new List<DiagnosticInfo>();

        // A later setting definition overwrites an earlier one, so the names decide the order and not the files.
        foreach (
            var provider in all.OrderBy(provider => provider.Family)
                .ThenBy(provider => provider.TypeName, StringComparer.Ordinal)
        )
        {
            if (IsRegistered(provider, byHand))
            {
                registered.Add(provider);
            }
            else if (
                provider.Problem is not null
                && !bases.Contains(provider.TypeName)
                && !byHand[provider.ClassName].Any(hand => hand.Covers(provider.Contract))
                && reported.Add((provider.ClassName, provider.Problem))
            )
            {
                diagnostics.Add(_Report(provider));
            }
        }

        return new SectionOutput(
            registered.Count + diagnostics.Count > 0 ? _Write(assemblyName, registered) : null,
            registered
                .Select(provider => new ModuleFact(
                    provider.Family.ToString().ToLowerInvariant() + "-definition-provider",
                    provider.TypeName
                ))
                .ToEquatableArray(),
            diagnostics.ToEquatableArray()
        );
    }

    private static DiagnosticInfo _Report(DefinitionProvider provider)
    {
        var type = provider.TypeName.Replace("global::", "");

        return new DiagnosticInfo(
            RegistrationDiagnosticDescriptors.UnregisteredRoleClass,
            provider.Location,
            new[]
            {
                type,
                $"the application does not get the {provider.Family.ToString().ToLowerInvariant()}s it defines",
                provider.Problem!,
                $"services.AddSingleton<I{provider.Family}DefinitionProvider>(provider => new {type.Substring(type.LastIndexOf('.') + 1)}(...))",
            }.ToEquatableArray()
        );
    }

    private static string _Write(string assemblyName, List<DefinitionProvider> providers)
    {
        var writer = ModuleSource.OpenSection(assemblyName, _Name);

        foreach (var provider in providers)
        {
            writer.AppendLine(
                $"global::{_NamespaceOf(provider.Family)}.Setup{provider.Family}Definitions.Add{provider.Family}DefinitionProvider<{provider.TypeName}>(services);"
            );
        }

        writer.CloseBracket();
        writer.CloseBracket();
        writer.CloseBracket();

        return writer.ToString();
    }
}
