// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;

namespace Headless.SourceGenerators;

internal static class IncrementalPipelineExtensions
{
    /// <summary>Filters out null values from an incremental provider pipeline.</summary>
    public static IncrementalValuesProvider<T> WhereNotNull<T>(this IncrementalValuesProvider<T?> source)
        where T : class => source.Where(static result => result is not null).Select(static (result, _) => result!);

    /// <summary>
    /// Selects the compilation assembly name to preserve pipeline cache validity across edits.
    /// </summary>
    public static IncrementalValueProvider<string> SelectAssemblyName(
        this IncrementalValueProvider<Compilation> source
    ) => source.Select(static (compilation, _) => compilation.AssemblyName ?? string.Empty);

#pragma warning disable RS0030 // These two are the replacements that the banned Combine and Collect name.
    /// <summary>Collects the values into an array that compares by its items.</summary>
    public static IncrementalValueProvider<EquatableArray<T>> CollectEquatable<T>(
        this IncrementalValuesProvider<T> source
    )
        where T : class, IEquatable<T> => source.Collect().Select(static (items, _) => items.ToEquatableArray());

    /// <summary>
    /// Pairs two values. Use it in place of <c>Combine</c>, whose pair is a struct.
    /// </summary>
    /// <remarks>
    /// The runtime shares compiled generic code between classes and compiles it again for every struct. Each new pair of
    /// <c>Combine</c> costs the first build about a hundred methods inside the compiler, and nested pairs are new every
    /// time. With classes on both sides every step of the pipeline uses the same code.
    /// </remarks>
    public static IncrementalValueProvider<Joined<TLeft, TRight>> Join<TLeft, TRight>(
        this IncrementalValueProvider<TLeft> left,
        IncrementalValueProvider<TRight> right
    )
        where TLeft : class?
        where TRight : class? =>
        left.Combine(right).Select(static (pair, _) => new Joined<TLeft, TRight>(pair.Left, pair.Right));
#pragma warning restore RS0030
}

/// <summary>Two values of the pipeline, equal when both are.</summary>
internal sealed record Joined<TLeft, TRight>(TLeft Left, TRight Right)
    where TLeft : class?
    where TRight : class?;
