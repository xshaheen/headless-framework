// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;

namespace Headless.AuditLog;

/// <summary>What every storage's write inside a caller's unit of work shares.</summary>
internal static class AuditLogUnitWrites
{
    /// <summary>What an enlisted audit write is called in refusal messages.</summary>
    public const string Operation = "audit log";

    private const string _ReplayPreventedReason =
        "An audit log write joined a unit of work that the EF save pipeline observes, and that save replays without re-running the code that wrote it. Write it from code that owns its unit (a RunAsync block) to keep the save replayable.";

    /// <summary>
    /// Ends replay of an observed unit. Its owner cannot restore the row on a replay; only an owned unit re-runs the
    /// caller's block, which writes it again. Call it after the unit passed its checks, so a refused call leaves the
    /// unit replayable.
    /// </summary>
    public static void PreventReplayWhenObserved(IUnitOfWork unitOfWork)
    {
        if (unitOfWork.Resource is { IsOwned: false })
        {
            unitOfWork.PreventRetry(_ReplayPreventedReason);
        }
    }
}
