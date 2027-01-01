// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives;

namespace Headless.UnitOfWork;

/// <summary>
/// Thrown by <see cref="IUnitOfWork.CompleteAsync" />, by <c>RunAsync</c>, and by every other owner that commits a
/// unit, when the unit is marked rollback-only: a block that joined it returned a failed result, but the owner went on
/// as if the block had succeeded. The unit has failed and its <see cref="IUnitOfWork.OnFailed" /> callbacks ran.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Error" /> is the error the joined block returned. To fix the owner, read the joined block's result and
/// return its error from the owning block, or check the business rule before the joined call when the owner has to
/// commit its own writes either way.
/// </para>
/// <para>
/// An owner that returns a failed result of its own never sees this exception: the unit rolls back and the owner's
/// result reaches the caller. The exception is never replayed by a retry policy of <c>RunAsync</c>.
/// </para>
/// </remarks>
/// <param name="error">The error of the first joined block that failed.</param>
/// <exception cref="ArgumentNullException"><paramref name="error" /> is <see langword="null" />.</exception>
public sealed class UnitOfWorkRollbackOnlyException(Error error)
    : InvalidOperationException(_Describe(Argument.IsNotNull(error))),
        IHasError,
        IHasRetryAfter
{
    /// <summary>The error of the first joined block that failed.</summary>
    public Error Error { get; } = error;

    /// <summary>
    /// How long to wait before a retry, when <see cref="Error" /> is a <see cref="RateLimitedError" /> or an
    /// <see cref="UnavailableError" /> that says so; otherwise <see langword="null" />.
    /// </summary>
    public TimeSpan? RetryAfter =>
        Error switch
        {
            RateLimitedError rateLimited => rateLimited.RetryAfter,
            UnavailableError unavailable => unavailable.RetryAfter,
            _ => null,
        };

    private static string _Describe(Error error)
    {
        return $"A block that joined this unit of work returned a failed result ({error.Code}: {error.Message}), but the unit's owner went on as if the block had succeeded, so the unit did not complete. Read the joined block's result and return its error from the block that owns the unit. If you commit the transaction yourself, read IUnitOfWork.RollbackOnlyError before the commit and roll back when it is set.";
    }
}
