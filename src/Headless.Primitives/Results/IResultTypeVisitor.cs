// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Primitives;

/// <summary>
/// Receives the success type of a result type as a type parameter, so generic code that holds only the closed result
/// type can build something typed without reflection.
/// </summary>
/// <typeparam name="TOut">What the visit returns.</typeparam>
public interface IResultTypeVisitor<out TOut>
{
    /// <summary>Called for <see cref="Result"/>, which carries no value.</summary>
    TOut VisitNoValue();

    /// <summary>Called for <see cref="Result{T}"/>.</summary>
    /// <typeparam name="T">The value type.</typeparam>
    TOut VisitValue<T>()
        where T : notnull;
}
