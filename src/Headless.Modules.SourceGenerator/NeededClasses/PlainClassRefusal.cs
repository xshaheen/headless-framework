// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.NeededClasses;

/// <summary>Why a class is not safe to register as scoped, and what its author writes instead.</summary>
/// <param name="Reason">What about the class decides it, as a clause.</param>
/// <param name="Registration">The line to add.</param>
internal sealed record PlainClassRefusal(string Reason, string Registration)
{
    /// <summary>The name of <paramref name="type"/> as a line beside it would write it.</summary>
    public static string NameOf(INamedTypeSymbol type) =>
        type.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat);
}
