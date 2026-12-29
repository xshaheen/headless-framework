// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.Registrations;

/// <summary>A parameter that the container has to supply, of a constructor or of an endpoint.</summary>
internal readonly struct ConstructorParameter
{
    private readonly IParameterSymbol? _symbol;

    public ConstructorParameter(IParameterSymbol symbol)
    {
        _symbol = symbol;
        Type = symbol.Type;
        HasDefaultValue = symbol.HasExplicitDefaultValue;
    }

    /// <summary>A parameter without attributes, whose type exists.</summary>
    public ConstructorParameter(INamedTypeSymbol type, bool hasDefaultValue)
    {
        Type = type;
        HasDefaultValue = hasDefaultValue;
    }

    public ITypeSymbol Type { get; }

    public bool HasDefaultValue { get; }

    /// <summary>Whether it asks for a service under a key, or for the key itself.</summary>
    public bool IsKeyed =>
        _symbol is not null
        && _symbol
            .GetAttributes()
            .Any(attribute =>
                attribute.AttributeClass is { Name: "FromKeyedServicesAttribute" or "ServiceKeyAttribute" }
            );

    /// <summary>Where it is declared, or <see langword="null"/> when no message can be about it.</summary>
    public Location? FindLocation(CancellationToken cancellationToken) =>
        _symbol?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken).GetLocation();
}
