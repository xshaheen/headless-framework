// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.Registrations;

/// <summary>One constructor of a class, with what the container has to supply to call it.</summary>
internal sealed class ClassConstructor
{
    /// <summary>A constructor that the compiler shows.</summary>
    public ClassConstructor(IMethodSymbol symbol)
    {
        Symbol = symbol;
        IsPublic = symbol.DeclaredAccessibility == Accessibility.Public;
        Parameters = [.. symbol.Parameters.Select(parameter => new ConstructorParameter(parameter))];
    }

    /// <summary>The public constructor of a class that writes none, or writes only a primary one.</summary>
    public ClassConstructor(ImmutableArray<ConstructorParameter> parameters)
    {
        IsPublic = true;
        Parameters = parameters;
    }

    /// <summary>The compiler's symbol, or <see langword="null"/> for a constructor that has no declaration of its own.</summary>
    public IMethodSymbol? Symbol { get; }

    public bool IsPublic { get; }

    public ImmutableArray<ConstructorParameter> Parameters { get; }
}
