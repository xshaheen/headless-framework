// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs.Internal;

namespace Headless.Jobs.Provider;

// Bounded deletion of finished runs past their retention window for the in-memory provider.
internal sealed partial class JobsInMemoryPersistenceProvider
{
    public Task<FinishedJobPurgeResult> PurgeFinishedJobsAsync(
        FinishedJobPurgeRequest request,
        CancellationToken cancellationToken = default
    )
    {
        var rules = new FinishedJobRetentionRules(request, _timeProvider.GetUtcNow());
        cancellationToken.ThrowIfCancellationRequested();

        var timeJobs = _PurgeFinishedTimeJobs(rules, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var occurrences = _PurgeFinishedOccurrences(rules);

        return Task.FromResult(
            new FinishedJobPurgeResult { PurgedTimeJobs = timeJobs, PurgedCronJobOccurrences = occurrences }
        );
    }

    private int _PurgeFinishedTimeJobs(FinishedJobRetentionRules rules, CancellationToken cancellationToken)
    {
        // Read outside the lock, which scheduling also takes; each chain is checked again under it before it goes.
        var candidates = _timeJobs
            .Values.Where(job => job.ParentId is null && _IsPurgeable(job, rules))
            .OrderBy(static job => job.ExecutedAt)
            .Select(static job => job.Id)
            .Take(rules.MaxScannedRoots)
            .ToArray();

        var rows = 0;
        var chains = 0;
        var scanned = 0;
        var passStarted = _timeProvider.GetTimestamp();

        // One lock per batch, so a long purge never holds scheduling back for the whole pass.
        foreach (var batch in candidates.Chunk(rules.MaxBatchSize))
        {
            if (
                scanned >= rules.MaxScannedRoots
                || (
                    scanned > 0
                    && _timeProvider.GetElapsedTime(passStarted) >= JobValueLimits.DefaultFinishedJobPurgePassTimeBudget
                )
            )
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();

            List<Guid>? removedIds = null;
            lock (_keyedOperations)
            {
                Guid[] expired =
                [
                    .. batch.Where(rootId => _IsPurgeableChain(rootId, rules)).Take(rules.MaxPerPass - chains),
                ];
                rows += expired.Length == 0 ? 0 : _RemoveTimeJobsLocked(expired, out removedIds);
                chains += expired.Length;
            }

            scanned += batch.Length;

            // Release _keyedOperations before taking _attemptsLock so attempt cleanup stays off the keyed lock.
            if (removedIds is not null)
            {
                for (var i = 0; i < removedIds.Count; i++)
                {
                    _RemoveAttempts(_timeJobAttempts, removedIds[i]);
                }
            }

            if (chains == rules.MaxPerPass)
            {
                break;
            }
        }

        return rows;
    }

    private bool _IsPurgeableChain(Guid rootId, FinishedJobRetentionRules rules)
    {
        var visited = new HashSet<Guid> { rootId };
        var pending = new Stack<Guid>(visited);

        while (pending.TryPop(out var id))
        {
            if (!_timeJobs.TryGetValue(id, out var job) || !_IsPurgeable(job, rules))
            {
                return false;
            }

            foreach (var childId in _GetChildrenIds(id))
            {
                if (visited.Add(childId))
                {
                    pending.Push(childId);
                }
            }
        }

        return true;
    }

    private static bool _IsPurgeable(TimeJobEntity job, FinishedJobRetentionRules rules) =>
        job.WorkflowId is null && job.BusinessKey is null && rules.IsTimeJobExpired(job.Status, job.ExecutedAt);

    private int _PurgeFinishedOccurrences(FinishedJobRetentionRules rules)
    {
        var rows = _cronOccurrences.ToArray();
        var lastRuns = new Dictionary<Guid, DateTimeOffset>();

        foreach (var (_, occurrence) in rows)
        {
            if (
                occurrence.Status is not (JobStatus.Idle or JobStatus.Queued)
                && (!lastRuns.TryGetValue(occurrence.CronJobId, out var lastRun) || occurrence.ScheduledAt > lastRun)
            )
            {
                lastRuns[occurrence.CronJobId] = occurrence.ScheduledAt;
            }
        }

        var expired = rows.Where(row =>
                rules.IsOccurrenceExpired(row.Value.Status, row.Value.ExecutedAt)
                && row.Value.ScheduledAt < lastRuns[row.Value.CronJobId]
                && _cronJobs.TryGetValue(row.Value.CronJobId, out var cronJob)
                && row.Value.ScheduledAt <= cronJob.ReconciledThrough
            )
            .OrderBy(static row => row.Value.ExecutedAt)
            .Take(rules.MaxPerPass);

        // Removes the exact row it read, so an occurrence requeued since then stays.
        return expired.Count(_TryRemoveOccurrence);
    }
}
