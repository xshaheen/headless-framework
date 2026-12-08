// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Observes job status transitions after persistence commits, allowing tests and in-process readers
/// to react without polling the backing store.
/// </summary>
/// <remarks>
/// Observers run on the job execution and dispatch paths. Implementations must return promptly and must not throw;
/// offload any I/O or slow work to a background queue.
/// </remarks>
[PublicAPI]
public interface IJobStateObserver
{
    /// <summary>Called after a job row's status write has committed to the persistence provider.</summary>
    /// <param name="transition">The committed status transition.</param>
    void OnStateChanged(JobStateTransition transition);
}
