// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Decides whether the join step of a fan-out runs once every branch has reached a terminal state.
/// </summary>
/// <remarks>
/// The join waits for every branch either way. The policy only decides what the join does once they are all done.
/// Values are persisted, so existing members keep their explicit values.
/// </remarks>
[PublicAPI]
public enum JoinPolicy
{
    /// <summary>
    /// Run the join only when every branch succeeded (<c>Succeeded</c> or <c>DueDone</c>). Otherwise the join ends
    /// <c>Failed</c> without invoking its handler, and its <c>Catch</c> continuation runs.
    /// </summary>
    AllSucceeded = 0,

    /// <summary>
    /// Run the join whatever each branch's outcome. The handler reads the outcomes through
    /// <c>JobContext.GetJoinBranchesAsync</c>.
    /// </summary>
    AllCompleted = 1,
}
