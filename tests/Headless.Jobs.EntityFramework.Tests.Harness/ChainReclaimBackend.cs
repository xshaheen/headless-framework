// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;

namespace Tests;

/// <summary>
/// Two hosts on one database are two nodes. A lease is judged on the database clock, so a lapse rewrites the stored
/// deadline into the past instead of moving an application clock.
/// </summary>
internal sealed class ChainReclaimBackend<TFixture>(
    TFixture fixture,
    StartedJobsHost deadHost,
    StartedJobsHost liveHost
) : IChainReclaimScenarioBackend
    where TFixture : class, IJobsCoordinationFixture
{
    public IJobPersistenceProvider<TimeJobEntity, CronJobEntity> DeadNode { get; } = deadHost.Persistence;

    public IJobPersistenceProvider<TimeJobEntity, CronJobEntity> LiveNode { get; } = liveHost.Persistence;

    public async Task LapseLeasesAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        foreach (var id in ids)
        {
            var lease = (await LiveNode.GetTimeJobByIdAsync(id, cancellationToken))!.Lease;
            await fixture.OverwriteLeaseAsync(
                fixture.QualifiedTimeJobsTable,
                id,
                lease with
                {
                    ExpiresAt = lease.ExpiresAt!.Value.AddHours(-1),
                },
                cancellationToken
            );
        }
    }
}
