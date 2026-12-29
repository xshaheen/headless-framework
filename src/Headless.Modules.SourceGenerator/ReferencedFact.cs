// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator;

/// <summary>One fact of a referenced assembly, whichever attribute states it.</summary>
/// <param name="Kind">What <paramref name="Subject"/> is.</param>
/// <param name="Subject">The declaring type.</param>
internal readonly record struct ReferencedFact(string Kind, ITypeSymbol Subject)
{
    public ReferencedFact(string kind, ITypeSymbol subject, AttributeData attribute)
        : this(kind, subject)
    {
        Identity = ModuleFactReader.ValueOf<string>(attribute, nameof(Identity));
        Related = ModuleFactReader.ValueOf<ITypeSymbol>(attribute, nameof(Related));
        Member = ModuleFactReader.ValueOf<string>(attribute, nameof(Member));
        IsConsumedElsewhere = ModuleFactReader.ValueOf<object>(attribute, "ConsumedElsewhere") is true;
    }

    /// <summary>The durable name of the declaration, or <see langword="null"/>.</summary>
    public string? Identity { get; init; }

    /// <summary>The type the declaration is about, or <see langword="null"/>.</summary>
    public ITypeSymbol? Related { get; init; }

    /// <summary>The member of <see cref="Subject"/> that holds the declaration, or <see langword="null"/>.</summary>
    public string? Member { get; init; }

    /// <summary>Whether something this host does not run uses the declaration.</summary>
    public bool IsConsumedElsewhere { get; init; }
}
