// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;

namespace Headless.Modules.Generator;

/// <summary>
/// A generator does not see what other generators write, so a declaration can name a type that does not exist yet. A rule
/// that would judge such a type stays silent, because the compiler reports the name when nothing writes it.
/// </summary>
internal static class UnresolvedDependency
{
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
