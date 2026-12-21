// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.Internal;

/// <summary>
/// Optional internal hook resolved by <see cref="JobsExecutionTaskHandler"/> so <c>Headless.Jobs.Testing</c> can
/// observe deterministic in-process retry waits without polling or sleeping.
/// </summary>
internal interface IJobsExecutionLifecycleHook
{
    void OnRetryDelayStarted(Guid jobId, TimeSpan delay);

    void OnRetryDelayCompleted(Guid jobId);
}
