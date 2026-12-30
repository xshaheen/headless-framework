// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>What happens when a one-time job or workflow is scheduled at an instant its policy excludes.</summary>
public enum SchedulePolicyViolationAction
{
    /// <summary>Refuse the call with <see cref="JobSchedulePolicyRejectedException"/>; nothing is written.</summary>
    Reject = 0,

    /// <summary>
    /// Store the job or workflow as already <c>Skipped</c>, so it never runs. Keyed scheduling does not accept this.
    /// </summary>
    Skip = 1,

    /// <summary>Move the scheduled instant to the next instant the policy admits.</summary>
    MoveForward = 2,
}
