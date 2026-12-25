// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;

namespace Headless.Api.MinimalApi.SourceGenerator.Validation;

/// <summary>Checks that generated code can map an endpoint group.</summary>
internal static class EndpointGroupValidator
{
    /// <summary>
    /// Returns the first reason generated code cannot map <paramref name="type"/>, or <see langword="null"/> when it can.
    /// </summary>
    public static DiagnosticInfo? Validate(INamedTypeSymbol type, Location location)
    {
        var descriptor = type switch
        {
            // An interface is abstract too, so this covers one that extends IEndpointGroup.
            { IsAbstract: true } => DiagnosticDescriptors.AbstractEndpointGroup,
            _ when _IsGeneric(type) => DiagnosticDescriptors.GenericEndpointGroup,
            _ when !GeneratedCodeAccessibility.IsAccessible(type) => DiagnosticDescriptors.InaccessibleEndpointGroup,
            _ => null,
        };

        return descriptor is null ? null : DiagnosticInfo.Create(descriptor, location, type.ToDisplayString());
    }

    private static bool _IsGeneric(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.Arity > 0)
            {
                return true;
            }
        }

        return false;
    }
}
