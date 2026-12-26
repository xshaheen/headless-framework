// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Messaging.Internal;

/// <summary>
/// The rules the single and the batch executor share for a rehearsal: in Development and Test an attempt on the
/// transactional inbox runs its handler once and rolls it back, then runs it again in a new scope and commits.
/// </summary>
/// <remarks>
/// Only the transactional inbox is rehearsed. Below it the handler has no transaction, so a first pass could not be
/// undone. <see cref="IUnitOfWork.PreventRetry()"/> does not opt a consumer out: the outbox and the enlisted stores call
/// it themselves on a unit they only observe, as every inbox unit is, so it would exempt nearly every real consumer.
/// </remarks>
internal static class InboxRehearsal
{
    /// <summary>Whether this host rehearses, decided once by the unit-of-work factory it registered.</summary>
    public static bool IsOn(IServiceProvider provider)
    {
        return provider.GetService<IUnitOfWorkFactory>() is { } factory && UnitOfWorkRunner.Rehearses(factory);
    }

    /// <summary>
    /// Whether the pass after a rehearsal failed because of the consumer. An attempt that never reached the handler, a
    /// lost lease, a commit fault (the rehearsal commits nothing), a transient fault, a timeout, and a cancellation say
    /// nothing about whether the consumer can be repeated.
    /// </summary>
    public static bool IsBrokenRepeat(Exception exception, CancellationToken attemptToken)
    {
        return exception
                is not (
                    InboxAttemptNotStartedException
                    or StaleInboxAttemptException
                    or UncommittedInboxCommitException
                    or IndeterminateInboxCommitException
                )
            && RehearsalFaults.BlamesTheRepeat(exception, attemptToken);
    }
}
