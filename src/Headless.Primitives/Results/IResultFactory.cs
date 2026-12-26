// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Primitives;

/// <summary>
/// Lets generic code return a failure without knowing the success type.
/// </summary>
/// <typeparam name="TSelf">The result type itself.</typeparam>
/// <remarks>
/// Constrain the type parameter to <c>IResultFactory&lt;TResult&gt;</c> and return <c>TResult.Failure(error)</c>. Code
/// whose type parameter has no such constraint, such as a mediator behavior, throws the error instead.
/// </remarks>
[PublicAPI]
public interface IResultFactory<TSelf> : IResultOutcome
    where TSelf : IResultFactory<TSelf>
{
    /// <summary>Creates a failed result.</summary>
    /// <param name="error">The reason the operation failed.</param>
    /// <returns>A failed result carrying <paramref name="error"/>.</returns>
    static abstract TSelf Failure(Error error);
}
