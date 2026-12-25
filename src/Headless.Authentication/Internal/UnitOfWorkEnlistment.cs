// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;

namespace Headless.Authentication.Internal;

/// <summary>The unit checks that do not depend on the store, shared by the enlisted challenge, session, and TOTP paths.</summary>
internal static class UnitOfWorkEnlistment
{
    private const string _ReplayPreventedReason =
        "An authentication write joined a unit of work that the EF save pipeline observes, and that save replays without re-running the code that wrote it. Write it from code that owns its unit (BeginAsync or RunAsync) to keep the save replayable.";

    public static void RequireActive(IUnitOfWork unitOfWork, string operation)
    {
        if (unitOfWork.State != UnitOfWorkState.Active)
        {
            throw new InvalidOperationException(
                $"The unit of work is {unitOfWork.State}; an {operation} needs a live transaction to join."
            );
        }
    }

    /// <summary>
    /// Stops the replay of an observed unit. An owned unit replays the caller's block, which runs the write again, so
    /// it stays replayable; an observed unit's save would replay without it. Call it only after every check passed, so
    /// a refused call never makes the unit non-retryable.
    /// </summary>
    public static void PreventUnsafeReplay(IUnitOfWork unitOfWork)
    {
        if (unitOfWork.Resource is { IsOwned: false })
        {
            unitOfWork.PreventRetry(_ReplayPreventedReason);
        }
    }

    public static InvalidOperationException StoreCannotEnlist(object store, string capability)
    {
        return new InvalidOperationException(
            $"The registered store '{store.GetType().FullName}' does not implement {capability}, so it cannot write "
                + "inside a unit of work. Use a store that does, or call the injected service, which commits on its own."
        );
    }
}
