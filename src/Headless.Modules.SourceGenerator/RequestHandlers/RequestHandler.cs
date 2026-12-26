// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.RequestHandlers;

/// <summary>One request that a class handles, through its own interface list or a base class.</summary>
/// <param name="TypeName">The class's fully qualified name. A generic class keeps its type parameters.</param>
/// <param name="RequestTypeName">The request's fully qualified name.</param>
/// <param name="ResponseTypeName">The response's fully qualified name, or <see langword="null"/> for a request that returns nothing.</param>
/// <param name="Culprit">The type that <paramref name="Kind"/> is about: the class itself, its request, its response, or a type argument of these.</param>
/// <param name="Bases">The generic definitions of its generic base classes, which need no handler of their own.</param>
/// <param name="Location">
/// Where the class is declared. Every handler can be the second one for its request, so every model holds it. Moving code
/// then changes the models of that file, but not what the section makes of them.
/// </param>
internal sealed record RequestHandler(
    string TypeName,
    string RequestTypeName,
    string? ResponseTypeName,
    RequestHandlerKind Kind,
    string Culprit,
    EquatableArray<string> Bases,
    LocationInfo? Location
) : RoleModel
{
    // A tuple's element names are no part of its type, so two responses that differ only in them are the same response.
    private static readonly SymbolDisplayFormat _NameFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(
            SymbolDisplayMiscellaneousOptions.ExpandValueTuple
        );

    /// <summary>Reads one handler interface of a class. An abstract class or an interface is only a base, so it is left out.</summary>
    public static RequestHandler? Parse(RoleCandidate candidate, CancellationToken _)
    {
        var type = candidate.Type;

        if (type.IsAbstract)
        {
            return null;
        }

        var request = candidate.Interface.TypeArguments[0];
        var response = candidate.Interface.TypeArguments.Skip(1).FirstOrDefault();
        var (kind, culprit) = _KindOf(type, request, response);

        return new RequestHandler(
            _NameOf(type),
            _NameOf(request),
            response is null ? null : _NameOf(response),
            kind,
            _NameOf(culprit),
            _GenericBasesOf(type).ToEquatableArray(),
            LocationInfo.From(candidate.Location)
        );
    }

    private static (RequestHandlerKind Kind, ITypeSymbol Culprit) _KindOf(
        INamedTypeSymbol type,
        ITypeSymbol request,
        ITypeSymbol? response
    )
    {
        // A type nested in a generic one is generic too.
        if (type.IsGenericType)
        {
            return (RequestHandlerKind.Generic, type);
        }

        if (type.IsValueType || request.IsValueType)
        {
            return (RequestHandlerKind.Struct, type.IsValueType ? type : request);
        }

        // A type that does not resolve yet is not inaccessible: the generated call names it, so it compiles or fails there.
        foreach (var named in new[] { type, request, response })
        {
            if (
                named is not null
                && !GeneratedCodeAccessibility.IsAccessible(named)
                && !UnresolvedDependency.HasErrorType(named)
            )
            {
                return (RequestHandlerKind.Inaccessible, _InaccessiblePartOf(named));
            }
        }

        return (RequestHandlerKind.Registrable, type);
    }

    // The type to change: for List<Hidden> and Outer<Hidden>.Inner that is Hidden, because changing the rest does not help.
    private static ITypeSymbol _InaccessiblePartOf(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol array)
        {
            return _InaccessiblePartOf(array.ElementType);
        }

        for (var current = type as INamedTypeSymbol; current is not null; current = current.ContainingType)
        {
            var argument = current.TypeArguments.FirstOrDefault(argument =>
                !GeneratedCodeAccessibility.IsAccessible(argument)
            );

            if (argument is not null)
            {
                return _InaccessiblePartOf(argument);
            }
        }

        return type;
    }

    private static IEnumerable<string> _GenericBasesOf(INamedTypeSymbol type)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType)
            {
                yield return _NameOf(current.OriginalDefinition);
            }
        }
    }

    private static string _NameOf(ITypeSymbol type) => type.ToDisplayString(_NameFormat);
}
