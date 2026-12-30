// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;

namespace Headless.Jobs.Provider;

internal sealed partial class JobsInMemoryPersistenceProvider
{
    private readonly ConcurrentDictionary<string, SchedulePolicy> _schedulePolicies = new(StringComparer.Ordinal);
    private readonly Lock _schedulePoliciesLock = new();

    public Task<SchedulePolicySnapshot> GetSchedulePoliciesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_schedulePoliciesLock)
        {
            return Task.FromResult(
                new SchedulePolicySnapshot
                {
                    Policies = [.. _schedulePolicies.Values],
                    StoreNow = _timeProvider.GetUtcNow(),
                }
            );
        }
    }

    public Task<SchedulePolicyChange> ChangeSchedulePoliciesAsync(
        Func<SchedulePolicyState, SchedulePolicyChange> plan,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_schedulePoliciesLock)
        {
            var observed = _cronJobs
                .Values.Where(x => x.SchedulePolicyName is not null)
                .ToDictionary(x => x.Id, _CloneCronJob);

            var change = plan(
                new SchedulePolicyState
                {
                    Policies = [.. _schedulePolicies.Values],
                    CronJobs = [.. observed.Values],
                    PendingOccurrences =
                    [
                        .. _cronOccurrences
                            .Values.Where(x =>
                                observed.ContainsKey(x.CronJobId) && x.Status is JobStatus.Idle or JobStatus.Queued
                            )
                            .Select(x => new CronPendingOccurrence(x.Id, x.CronJobId, x.ScheduledAt)),
                    ],
                    StoreNow = _timeProvider.GetUtcNow(),
                }
            );

            foreach (var policy in change.Upserts)
            {
                _schedulePolicies[policy.Name] = policy;
            }

            foreach (var name in change.Deletes)
            {
                _schedulePolicies.TryRemove(name, out _);
            }

            foreach (var reprojection in change.Reprojections)
            {
                lock (_GetCronDefinitionLock(reprojection.CronJobId))
                {
                    // A position that moved since the snapshot keeps its old policy version, which makes the
                    // dispatcher re-derive it under the new calendar before it fires.
                    if (
                        !_cronJobs.TryGetValue(reprojection.CronJobId, out var current)
                        || current.ReconciledThrough != observed[reprojection.CronJobId].ReconciledThrough
                        || current.ScheduleRevision != observed[reprojection.CronJobId].ScheduleRevision
                    )
                    {
                        continue;
                    }

                    var updated = _CloneCronJob(current);
                    updated.NextDueAt = reprojection.NextDueAt;
                    updated.SchedulePolicyVersion = reprojection.SchedulePolicyVersion;
                    _ApplyEvaluationFingerprint(updated, reprojection.EvaluationFingerprint);
                    _SetCronJob(updated);
                }
            }

            foreach (var id in change.RetiredOccurrenceIds)
            {
                _RetireExcludedOccurrence(id);
            }

            return Task.FromResult(change);
        }
    }

    private void _RetireExcludedOccurrence(Guid id)
    {
        if (!_cronOccurrences.TryGetValue(id, out var observed))
        {
            return;
        }

        lock (_GetCronDefinitionLock(observed.CronJobId))
        {
            if (
                !_cronOccurrences.TryGetValue(id, out var current)
                || current.Status is not (JobStatus.Idle or JobStatus.Queued)
            )
            {
                return;
            }

            var now = _timeProvider.GetUtcNow();
            var skipped = _CloneCronOccurrence(current);
            skipped.Status = JobStatus.Skipped;
            skipped.ExecutedAt = now;
            skipped.UpdatedAt = now;
            skipped.ChangedAt = _NextChangeMarker();
            skipped.SkippedReason = SchedulePolicyPlanner.RetiredOccurrenceReason;
            skipped.Disposition = CronOccurrenceDisposition.ReplacementOwed;
            skipped.Lease = _Revoked(skipped.Lease);
            _SetCronOccurrence(id, skipped);
        }
    }
}
