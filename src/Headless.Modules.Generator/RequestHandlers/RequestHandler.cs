// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generators;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.Generator.RequestHandlers;

/// <summary>One request that a class handles, through its own interface list or a base class.</summary>
/// <param name="TypeName">The class's fully qualified name. A generic class keeps its type parameters.</param>
/// <param name="RequestTypeName">The request's fully qualified name.</param>
/// <param name="ResponseTypeName">The response's fully qualified name, or <see langword="null"/> for a request that returns nothing.</param>
/// <param name="Culprit">The type that <paramref name="Kind"/> is about: the class itself, its request, its response, or a type argument of these.</param>
/// <param name="IsRequestAccessible">Whether generated code can name the request, whatever the class is.</param>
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
    bool IsRequestAccessible,
    EquatableArray<string> Bases,
    LocationInfo? Location
) : RoleModel
{
    /// <summary>Reads one handler interface of a class. An abstract class or an interface is only a base, so it is left out.</summary>
    public static RequestHandler? Parse(RoleCandidate candidate, CancellationToken _)
    {
        var type = candidate.Type;

        if (type.IsAbstract)
        {
            return null;
        }

        var compilation = candidate.Compilation;
        var request = candidate.Interface.TypeArguments[0];
        var response = candidate.Interface.TypeArguments.Skip(1).FirstOrDefault();
        var (kind, culprit) = _KindOf(compilation, type, request, response);

        return new RequestHandler(
            RoleTypeNames.Of(type),
            RoleTypeNames.Of(request),
            response is null ? null : RoleTypeNames.Of(response),
            kind,
            RoleTypeNames.Of(culprit),
            kind is not RequestHandlerKind.Generic
                && GeneratedCodeAccessibility.IsAccessible(compilation, request)
                && !UnresolvedDependency.HasErrorType(request),
            RoleTypeNames.GenericBasesOf(type).ToEquatableArray(),
            LocationInfo.From(candidate.Location)
        );
    }

    private static (RequestHandlerKind Kind, ITypeSymbol Culprit) _KindOf(
        Compilation compilation,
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
                && !GeneratedCodeAccessibility.IsAccessible(compilation, named)
                && !UnresolvedDependency.HasErrorType(named)
            )
            {
                return (RequestHandlerKind.Inaccessible, RoleTypeNames.InaccessiblePartOf(compilation, named));
            }
        }

        return (RequestHandlerKind.Registrable, type);
    }
}
