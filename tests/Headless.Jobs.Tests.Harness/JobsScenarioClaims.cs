// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;

namespace Tests;

/// <summary>Claims for the scenarios that drive the store by hand instead of through a running scheduler.</summary>
public static class JobsScenarioClaims
{
    /// <summary>
    /// Claims the one due time job <paramref name="match"/> selects, on the path a host would take. The scheduler's peek
    /// offers a job until one second after its due time and the fallback sweep takes it from then on, so on a busy machine
    /// a job can pass from one to the other between two statements. A job the peek wrongly leaves out still fails here,
    /// because the sweep refuses it for that first second.
    /// </summary>
    public static async Task<TimeJobEntity> ClaimDueAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        Func<TimeJobEntity, bool> match,
        CancellationToken cancellationToken
    )
    {
        var due = Array.FindAll((await store.GetEarliestTimeJobsAsync(cancellationToken)).Jobs, x => match(x));
        var claimed =
            due.Length == 0
                ? await store.QueueTimedOutTimeJobsAsync(cancellationToken).ToArrayAsync(cancellationToken)
                : await store.QueueTimeJobsAsync(due, cancellationToken).ToArrayAsync(cancellationToken);

        return claimed
            .Should()
            .ContainSingle(x => match(x), "a due job is claimed through the peek or, once a second late, the sweep")
            .Which;
    }
}
