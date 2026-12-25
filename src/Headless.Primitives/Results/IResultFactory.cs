// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Primitives;

/// <summary>
/// Lets generic code, such as a mediator pipeline behavior, answer with a failure without knowing the success type.
/// </summary>
/// <typeparam name="TSelf">The result type itself.</typeparam>
/// <remarks>
/// Constrain the response type parameter to <c>IResultFactory&lt;TResponse&gt;</c> and return
/// <c>TResponse.Failure(error)</c>. A message whose handler returns a plain value does not meet the constraint, so a
/// container that honors generic constraints skips the behavior for it.
/// </remarks>
[PublicAPI]
public interface IResultFactory<TSelf>
    where TSelf : IResultFactory<TSelf>
{
    /// <summary><see langword="true"/> when the operation succeeded.</summary>
    bool IsSuccess { get; }

    /// <summary>Creates a failed result.</summary>
    /// <param name="error">The reason the operation failed.</param>
    /// <returns>A failed result carrying <paramref name="error"/>.</returns>
    static abstract TSelf Failure(Error error);
}
