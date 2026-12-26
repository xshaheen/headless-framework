// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;

namespace Headless.Primitives;

/// <summary>
/// The outcome of a <see cref="Result"/>, a <see cref="Result{T}"/>, or a Headless Minimal API result converted from one,
/// for code that receives any of them and does not know which, such as a transaction runner that rolls back when its
/// block returned a failure.
/// </summary>
/// <remarks>
/// Generic code tests a value with <see cref="ResultOutcome.TryGetError{T}"/>, which does not box the struct. A failure
/// inside a tuple, a record, an MVC action result, or one of ASP.NET Core's own HTTP results, <c>Results&lt;...&gt;</c>
/// included, is not seen.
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
