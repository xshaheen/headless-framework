// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generators;
using Headless.Modules.Generator.Registrations;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.Generator.DefinitionProviders;

/// <summary>A class that defines permissions, settings, or features.</summary>
/// <param name="Family">What it defines.</param>
/// <param name="ClassName">The class's metadata name.</param>
/// <param name="TypeName">Its fully qualified name.</param>
/// <param name="Problem">Why the module cannot register it.</param>
/// <param name="Bases">The base classes of its project, which need no registration of their own.</param>
/// <param name="Location">Where the class is declared, only with a problem, so that moving a valid class changes nothing.</param>
internal sealed record DefinitionProvider(
    DefinitionFamily Family,
    string ClassName,
    string TypeName,
    string? Problem,
    EquatableArray<string> Bases,
    LocationInfo? Location
) : RoleModel
{
    /// <summary>The metadata name of what it is registered for.</summary>
    public string Contract => $"Headless.{Family}s.I{Family}DefinitionProvider";

    /// <summary>Reads one provider interface of a class. An abstract class or an interface is only a base.</summary>
    public static DefinitionProvider? Parse(DefinitionFamily family, RoleCandidate candidate)
    {
        var type = candidate.Type;

        if (type.IsAbstract)
        {
            return null;
        }

        var problem = _ProblemOf(candidate.Compilation, type, candidate.Constructors);

        return new DefinitionProvider(
            family,
            ClassNames.MetadataNameOf(type),
            RoleTypeNames.Of(type),
            problem,
            RoleTypeNames.OwnBasesOf(type).ToEquatableArray(),
            problem is null ? null : LocationInfo.From(candidate.Location)
        );
    }

    private static string? _ProblemOf(Compilation compilation, INamedTypeSymbol type, ClassConstructors constructors)
    {
        if (type.IsValueType)
        {
            return "it is a struct";
        }

        if (type.IsGenericType)
        {
            return "generated code has no type arguments for it";
        }

        return GeneratedCodeAccessibility.IsAccessible(compilation, type)
            ? constructors.WhyNeverConstructed()
            : $"generated code cannot name '{RoleTypeNames.InaccessiblePartOf(compilation, type).ToDisplayString()}'";
    }
}
