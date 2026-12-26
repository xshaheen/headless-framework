// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Headless.Primitives;

/// <summary>Reads the outcome of a value whose type the calling code does not know.</summary>
[PublicAPI]
public static class ResultOutcome
{
    /// <summary>
    /// Gets the error of <paramref name="value"/> when it is a failed <see cref="IResultOutcome"/>. Any other value,
    /// <see langword="null"/> included, is no failure.
    /// </summary>
    /// <remarks>
    /// It allocates nothing for a <see cref="Result"/> or a <see cref="Result{T}"/>, while the pattern
    /// <c>value is IResultOutcome outcome</c> can box the struct on each call. A failure inside a tuple, a record, an MVC
    /// action result, or one of ASP.NET Core's own HTTP results is not seen.
    /// </remarks>
    /// <param name="value">The value to read.</param>
    /// <param name="error">The error, or <see langword="null"/> when the value is not a failed result.</param>
    /// <typeparam name="T">The static type of the value.</typeparam>
    /// <returns><see langword="true"/> when the value is a failed result.</returns>
    /// <exception cref="InvalidOperationException">The value is a result that was never assigned.</exception>
    // The optimizing JIT turns the check and the cast into a direct call on the struct. The attribute asks for that from
    // the first call: unoptimized code boxes, and a pattern variable keeps the box unless a runtime profile removes it.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static bool TryGetError<T>(T value, [NotNullWhen(true)] out Error? error)
    {
        if (value is IResultOutcome)
        {
            return ((IResultOutcome)value).TryGetError(out error);
        }

        error = null;

        return false;
    }
}
