// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Modules.SourceGenerator.Registrations;
using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.NeededClasses;

/// <summary>The classes of the project that a class with a role takes in its constructor.</summary>
/// <param name="ClassName">The metadata name of the class with the role.</param>
/// <param name="DisplayName">Its name as a message shows it.</param>
/// <param name="IsSingleton">Whether its role makes it a singleton, which can take no scoped class.</param>
/// <param name="Needs">The metadata names of the classes it takes.</param>
internal sealed record ClassNeeds(string ClassName, string DisplayName, bool IsSingleton, EquatableArray<string> Needs)
    : RoleModel
{
    /// <summary>
    /// Reads a class with a role, or returns <see langword="null"/> when it takes no class of its project or when the
    /// container never constructs it.
    /// </summary>
    public static ClassNeeds? Of(INamedTypeSymbol type, ClassConstructors constructors, bool isSingleton)
    {
        if (type.IsAbstract || constructors.WhyNeverConstructed() is not null)
        {
            return null;
        }

        var needs = In(type, constructors).Select(ClassNames.MetadataNameOf).ToEquatableArray();

        return needs.Count == 0
            ? null
            : new ClassNeeds(ClassNames.MetadataNameOf(type), type.ToDisplayString(), isSingleton, needs);
    }

    /// <summary>The classes of the same project that the constructor of <paramref name="type"/> takes.</summary>
    /// <remarks>
    /// With several constructors, what the container holds decides which one it calls, so nothing here can say what the
    /// class needs.
    /// </remarks>
    public static IEnumerable<INamedTypeSymbol> In(INamedTypeSymbol type, ClassConstructors constructors)
    {
        var called = constructors.Public.ToList();

        return called.Count == 1
            ? called[0]
                .Parameters.Where(parameter => IsNeed(parameter, type.ContainingAssembly))
                .Select(parameter => (INamedTypeSymbol)parameter.Type)
            : [];
    }

    /// <summary>
    /// Whether <paramref name="parameter"/> asks for a class of <paramref name="project"/>. One with a default value is not needed,
    /// and a keyed one is a registration under a name that only its author knows. One with a type argument that does not
    /// resolve is left to the message about that type.
    /// </summary>
    public static bool IsNeed(ConstructorParameter parameter, IAssemblySymbol project) =>
        parameter.Type is INamedTypeSymbol { TypeKind: TypeKind.Class } type
        && SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, project)
        && !parameter.HasDefaultValue
        && !parameter.IsKeyed
        && !UnresolvedDependency.HasErrorType(type);
}
