// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator;

/// <summary>
/// Reports a class the container constructs when its constructor takes a type the build cannot resolve at this point. A
/// generator does not see what other generators write, so such a dependency can be neither checked nor registered, and
/// leaving the class out in silence would move the failure to the first request.
/// </summary>
/// <remarks>The scan calls it for roles that are interfaces. A section that finds its classes by an attribute calls it itself.</remarks>
internal static class UnresolvedDependency
{
    public static DiagnosticInfo? Find(INamedTypeSymbol type, CancellationToken cancellationToken)
    {
        if (type.IsAbstract)
        {
            return null;
        }

        var parameter = type
            .InstanceConstructors.SelectMany(constructor => constructor.Parameters)
            .FirstOrDefault(parameter => HasErrorType(parameter.Type));

        return parameter is null
            ? null
            : DiagnosticInfo.Create(
                DiagnosticDescriptors.UnresolvedDependency,
                parameter.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken).GetLocation(),
                type.ToDisplayString(),
                parameter.Type.ToDisplayString()
            );
    }

    /// <summary>Whether <paramref name="type"/> is, or contains, a type that does not exist at this point.</summary>
    public static bool HasErrorType(ITypeSymbol type) =>
        type switch
        {
            IErrorTypeSymbol => true,
            IArrayTypeSymbol array => HasErrorType(array.ElementType),
            // A type nested in a generic one has the missing argument on its container.
            INamedTypeSymbol named => named.TypeArguments.Any(HasErrorType)
                || (named.ContainingType is { } container && HasErrorType(container)),
            _ => false,
        };
}
