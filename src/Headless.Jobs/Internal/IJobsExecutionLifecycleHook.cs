// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Jobs.Internal;

/// <summary>
/// Optional internal hook resolved by <see cref="JobsExecutionTaskHandler"/> so <c>Headless.Jobs.Testing</c> can
/// observe deterministic execution lifecycles, in-process retry waits, and sliding lease renewals without polling or
/// sleeping.
/// </summary>
internal interface IJobsExecutionLifecycleHook
{
    void OnExecutionStarted(Guid jobId);

    void OnExecutionFinished(Guid jobId);

    void OnRetryDelayStarted(Guid jobId, TimeSpan delay);

    void OnRetryDelayCompleted(Guid jobId);

    void OnLeaseRenewalWaiting(Guid jobId, TimeSpan delay);

    void OnLeaseRenewalStopped(Guid jobId);

    void OnBeforeStaticCompensationArm(JobContext context) { }

    void OnAfterStaticCompensationArm(JobContext context) { }

    void OnAttemptTimeoutArmed(Guid jobId, TimeSpan timeout) { }

    void OnAttemptTimeoutCleared(Guid jobId) { }

    IDisposable? BeginExecutionTimerScope(Guid jobId) => null;

    IDisposable? EnterTimerScope(Guid jobId, JobsLifecycleTimerKind kind) => null;

    Func<JobContext, CancellationToken, ValueTask<Result>>? TryResolveHandlerOverride(JobContext context) => null;
}
