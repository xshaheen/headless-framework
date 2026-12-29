// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generators;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.Generator.Endpoints;

/// <summary>One type that implements <c>IEndpointGroup</c>, itself or through a base type.</summary>
/// <param name="TypeName">The type's fully qualified name. A generic type keeps its type parameters.</param>
/// <param name="MapOwner">The type whose <c>Map</c> method the group runs, which is a base type when the group inherits it.</param>
/// <param name="SharesMap">
/// Whether <paramref name="MapOwner"/> is a base type that can be mapped itself, so that its endpoints would map twice.
/// </param>
/// <param name="HidesMap">Whether the type, or a base below the owner, declares a <c>Map</c> method that the group does not run.</param>
/// <param name="Bases">The base types and interfaces through which the type is a group, each as its generic definition.</param>
/// <param name="Location">Set only when a rule can report the type, so that moving any other group changes no model.</param>
internal sealed record EndpointGroup(
    string TypeName,
    EndpointGroupKind Kind,
    string MapOwner,
    bool SharesMap,
    bool HidesMap,
    EquatableArray<string> Bases,
    LocationInfo? Location
) : RoleModel
{
    public static EndpointGroup Parse(RoleCandidate candidate, CancellationToken _)
    {
        var compilation = candidate.Compilation;
        var type = candidate.Type;
        var typeName = _NameOf(type);
        var kind = _KindOf(compilation, type);

        // Null only while the source does not compile, because the type must implement the method.
        var map = candidate
            .Interface.GetMembers("Map")
            .Select(type.FindImplementationForInterfaceMember)
            .FirstOrDefault(implementation => implementation is not null);
        var inheritsMap = map is not null && !SymbolEqualityComparer.Default.Equals(map.ContainingType, type);

        return new EndpointGroup(
            typeName,
            kind,
            inheritsMap ? _NameOf(map!.ContainingType) : typeName,
            inheritsMap
                && map!.ContainingType.AllInterfaces.Contains(candidate.Interface, SymbolEqualityComparer.Default)
                && _KindOf(compilation, map.ContainingType)
                    is EndpointGroupKind.Mappable
                        or EndpointGroupKind.Inaccessible,
            inheritsMap && _HidesMap(type, (IMethodSymbol)map!),
            _BasesOf(type, candidate.Interface).ToEquatableArray(),
            kind is EndpointGroupKind.Mappable && !inheritsMap ? null : LocationInfo.From(candidate.Location)
        );
    }

    private static EndpointGroupKind _KindOf(Compilation compilation, INamedTypeSymbol type) =>
        type switch
        {
            // An interface is abstract too.
            { IsAbstract: true } => EndpointGroupKind.Abstract,
            // So is a type nested in a generic one generic.
            { IsGenericType: true } => EndpointGroupKind.Generic,
            _ when !GeneratedCodeAccessibility.IsAccessible(compilation, type) => EndpointGroupKind.Inaccessible,
            _ => EndpointGroupKind.Mappable,
        };

    // The interface runs the Map method of the owner, so one that the type or a base below the owner declares is dead code.
    // A generic one cannot implement the interface, so it is a helper that only shares the name.
    private static bool _HidesMap(INamedTypeSymbol type, IMethodSymbol map)
    {
        for (
            var current = type;
            current is not null && !SymbolEqualityComparer.Default.Equals(current, map.ContainingType);
            current = current.BaseType
        )
        {
            var declaresMap = current
                .GetMembers("Map")
                .OfType<IMethodSymbol>()
                .Any(method =>
                    method is { IsStatic: true, Arity: 0, Parameters.Length: 1 }
                    && SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, map.Parameters[0].Type)
                );

            if (declaresMap)
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<string> _BasesOf(INamedTypeSymbol type, INamedTypeSymbol groupInterface)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            yield return _NameOf(current.OriginalDefinition);
        }

        foreach (var implemented in type.AllInterfaces)
        {
            if (implemented.AllInterfaces.Contains(groupInterface, SymbolEqualityComparer.Default))
            {
                yield return _NameOf(implemented.OriginalDefinition);
            }
        }
    }

    private static string _NameOf(INamedTypeSymbol type) => RoleTypeNames.Of(type);
}
