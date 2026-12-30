// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Jobs;

/// <summary>Changes schedule policies at run time.</summary>
internal sealed class SchedulePolicyWriter(
    IJobPersistenceProvider persistenceProvider,
    IEnumerable<IScheduleDateProvider> dateProviders,
    CronScheduleCache cron,
    TimeProvider timeProvider,
    IJobsHostScheduler hostScheduler
)
{
    public async Task<SchedulePolicy> UpsertAsync(SchedulePolicy policy, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(policy);
        var materialized = await SchedulePolicyDates
            .MaterializeAsync(policy, dateProviders, timeProvider.GetUtcNow(), cancellationToken)
            .ConfigureAwait(false);

        await persistenceProvider
            .ChangeSchedulePoliciesAsync(
                state => SchedulePolicyPlanner.Upsert(state, [materialized], seedOwner: null, cron),
                cancellationToken
            )
            .ConfigureAwait(false);
        // A re-projected definition may now be due before the dispatcher's next wake.
        hostScheduler.Restart();

        var stored = await persistenceProvider.GetSchedulePoliciesAsync(cancellationToken).ConfigureAwait(false);

        return stored.Policies.FirstOrDefault(x => string.Equals(x.Name, policy.Name, StringComparison.Ordinal))
            ?? throw new JobSchedulePolicyNotFoundException(policy.Name);
    }

    public async Task<bool> DeleteAsync(string name, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(name);
        var change = await persistenceProvider
            .ChangeSchedulePoliciesAsync(state => SchedulePolicyPlanner.Delete(state, name), cancellationToken)
            .ConfigureAwait(false);

        return change.Deletes.Count != 0;
    }
}
