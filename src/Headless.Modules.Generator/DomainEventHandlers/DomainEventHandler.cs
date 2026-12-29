// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generators;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.Generator.DomainEventHandlers;

/// <summary>One domain event that a class handles, through its own interface list or a base class.</summary>
/// <param name="TypeName">The class's fully qualified name. A generic class keeps its type parameters.</param>
/// <param name="PayloadTypeName">The event's fully qualified name.</param>
/// <param name="Culprit">The type that <paramref name="Kind"/> is about: the class itself, its event, or a type argument of these.</param>
/// <param name="Bases">The generic definitions of its generic base classes, which need no registration of their own.</param>
/// <param name="Location">
/// Where the class is declared, only when it can break a rule, so that moving a valid handler changes nothing.
/// </param>
internal sealed record DomainEventHandler(
    string TypeName,
    string PayloadTypeName,
    DomainEventHandlerKind Kind,
    string Culprit,
    EquatableArray<string> Bases,
    LocationInfo? Location
) : RoleModel
{
    /// <summary>
    /// Reads one handler interface of a class. An abstract class or an interface is only a base, so it is left out.
    /// </summary>
    public static DomainEventHandler? Parse(RoleCandidate candidate, CancellationToken _)
    {
        var type = candidate.Type;

        if (type.IsAbstract)
        {
            return null;
        }

        var payload = candidate.Interface.TypeArguments[0];
        // A decorator is registered by hand, so the rules about what generated code can register do not apply to it. An
        // event that reaches no handler makes it useless however it is registered.
        var (kind, culprit) = _Wraps(type, candidate.Interface)
            ? (_ProblemOf(payload) ?? DomainEventHandlerKind.Decorator, payload)
            : _KindOf(candidate.Compilation, type, payload);

        return new DomainEventHandler(
            RoleTypeNames.Of(type),
            RoleTypeNames.Of(payload),
            kind,
            RoleTypeNames.Of(culprit),
            RoleTypeNames.GenericBasesOf(type).ToEquatableArray(),
            kind is DomainEventHandlerKind.OneEvent ? null : LocationInfo.From(candidate.Location)
        );
    }

    private static (DomainEventHandlerKind Kind, ITypeSymbol Culprit) _KindOf(
        Compilation compilation,
        INamedTypeSymbol type,
        ITypeSymbol payload
    )
    {
        if (type.IsValueType || payload.IsValueType)
        {
            return (DomainEventHandlerKind.Struct, type.IsValueType ? type : payload);
        }

        // A type nested in a generic one is generic too.
        if (type.IsGenericType)
        {
            if (!_HandlesEveryEvent(type, payload))
            {
                return (DomainEventHandlerKind.Generic, type);
            }

            return GeneratedCodeAccessibility.IsDeclarationAccessible(type)
                ? (DomainEventHandlerKind.EveryEvent, type)
                : (DomainEventHandlerKind.Inaccessible, type);
        }

        // A type that does not resolve yet is not inaccessible: the generated call names it, so it compiles or fails there.
        foreach (var named in new[] { type, payload })
        {
            if (
                !GeneratedCodeAccessibility.IsAccessible(compilation, named)
                && !UnresolvedDependency.HasErrorType(named)
            )
            {
                return (DomainEventHandlerKind.Inaccessible, RoleTypeNames.InaccessiblePartOf(compilation, named));
            }
        }

        return _ProblemOf(payload) is { } problem ? (problem, payload) : (DomainEventHandlerKind.OneEvent, type);
    }

    /// <summary>Why no event of this type reaches a handler, or <see langword="null"/> when one can.</summary>
    /// <remarks>
    /// The dispatcher looks for handlers of the exact type of an event. No object has an abstract type, and a handler of
    /// object was meant to handle every event.
    /// </remarks>
    private static DomainEventHandlerKind? _ProblemOf(ITypeSymbol payload)
    {
        if (payload.IsValueType)
        {
            return DomainEventHandlerKind.Struct;
        }

        return payload.IsAbstract || payload is { SpecialType: SpecialType.System_Object } or IDynamicTypeSymbol
            ? DomainEventHandlerKind.AbstractEvent
            : null;
    }

    // A decorator takes the handler it implements, and a composite takes all of them.
    private static bool _Wraps(INamedTypeSymbol type, INamedTypeSymbol contract)
    {
        return type
            .InstanceConstructors.SelectMany(constructor => constructor.Parameters)
            .Any(parameter =>
                isContract(parameter.Type)
                || parameter.Type switch
                {
                    IArrayTypeSymbol array => isContract(array.ElementType),
                    INamedTypeSymbol named => named.TypeArguments.Any(isContract),
                    _ => false,
                }
            );

        bool isContract(ITypeSymbol candidate) => SymbolEqualityComparer.Default.Equals(candidate, contract);
    }

    private static bool _HandlesEveryEvent(INamedTypeSymbol type, ITypeSymbol payload) =>
        type.ContainingType is not { IsGenericType: true }
        && type.TypeParameters.Length == 1
        && SymbolEqualityComparer.Default.Equals(payload, type.TypeParameters[0]);
}
