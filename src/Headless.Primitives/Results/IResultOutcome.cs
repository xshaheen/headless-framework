// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;

namespace Headless.Primitives;

/// <summary>
/// The outcome of a <see cref="Result"/> or a <see cref="Result{T}"/>, for code that receives either one and does not
/// know which, such as a transaction runner that rolls back when its block returned a failure.
/// </summary>
/// <remarks>
/// Test a value with <c>value is IResultOutcome outcome &amp;&amp; outcome.TryGetError(out var error)</c>. A result inside
/// a tuple, a record, or an HTTP response is not seen.
/// </remarks>
[PublicAPI]
public interface IResultOutcome
{
    /// <summary><see langword="true"/> when the operation succeeded.</summary>
    /// <exception cref="InvalidOperationException">The result was never assigned.</exception>
    bool IsSuccess { get; }

    /// <summary>Gets the error of a failed result.</summary>
    /// <param name="error">The error, or <see langword="null"/> when the operation succeeded.</param>
    /// <returns><see langword="true"/> when the operation failed.</returns>
    /// <exception cref="InvalidOperationException">The result was never assigned.</exception>
    bool TryGetError([MaybeNullWhen(false)] out Error error);
}
