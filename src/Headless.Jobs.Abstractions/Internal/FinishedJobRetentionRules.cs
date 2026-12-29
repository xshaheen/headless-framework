// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Jobs.Internal;

/// <summary>The retention windows of one purge pass, resolved to the instants a finished run must precede.</summary>
internal sealed class FinishedJobRetentionRules
{
    private static readonly JobStatus[] _NonFailedStatuses =
    [
        JobStatus.Succeeded,
        JobStatus.DueDone,
        JobStatus.Cancelled,
        JobStatus.Skipped,
    ];

    public FinishedJobRetentionRules(FinishedJobPurgeRequest request, DateTimeOffset storeNow)
    {
        Argument.IsNotNull(request);
        Argument.IsPositive(request.MaxBatchSize);
        Argument.IsPositive(request.MaxBatches);

        MaxBatchSize = request.MaxBatchSize;
        MaxPerPass = (int)Math.Min(int.MaxValue, (long)request.MaxBatchSize * request.MaxBatches);
        MaxScannedRoots = (int)Math.Min(int.MaxValue, (long)MaxPerPass * 4);
        TimeJobCutoffs = _Cutoffs(request.SucceededRetention, request.FailedRetention, storeNow);
        OccurrenceCutoffs = _Cutoffs(
            request.CronOccurrenceSucceededRetention ?? request.SucceededRetention,
            request.CronOccurrenceFailedRetention ?? request.FailedRetention,
            storeNow
        );
    }

    /// <summary>The most chains, or occurrences, one transaction deletes.</summary>
    public int MaxBatchSize { get; }

    /// <summary>The most chains, and separately the most occurrences, the whole pass deletes.</summary>
    public int MaxPerPass { get; }

    /// <summary>The most expired roots the whole pass scans, so chains blocked by retained members cannot spin a pass.</summary>
    public int MaxScannedRoots { get; }

    /// <summary>Each time-job status this pass deletes, with the latest finish instant it deletes.</summary>
    public IReadOnlyDictionary<JobStatus, DateTimeOffset> TimeJobCutoffs { get; }

    /// <summary>Each cron occurrence status this pass deletes, with the latest finish instant it deletes.</summary>
    public IReadOnlyDictionary<JobStatus, DateTimeOffset> OccurrenceCutoffs { get; }

    /// <summary>Whether a time job finished in a status this pass deletes, long enough ago.</summary>
    public bool IsTimeJobExpired(JobStatus status, DateTimeOffset? executedAt) =>
        _IsExpired(TimeJobCutoffs, status, executedAt);

    /// <summary>Whether a cron occurrence finished in a status this pass deletes, long enough ago.</summary>
    public bool IsOccurrenceExpired(JobStatus status, DateTimeOffset? executedAt) =>
        _IsExpired(OccurrenceCutoffs, status, executedAt);

    private static bool _IsExpired(
        IReadOnlyDictionary<JobStatus, DateTimeOffset> cutoffs,
        JobStatus status,
        DateTimeOffset? executedAt
    ) => executedAt is { } finishedAt && cutoffs.TryGetValue(status, out var cutoff) && finishedAt <= cutoff;

    private static Dictionary<JobStatus, DateTimeOffset> _Cutoffs(
        TimeSpan? succeededRetention,
        TimeSpan? failedRetention,
        DateTimeOffset storeNow
    )
    {
        var cutoffs = new Dictionary<JobStatus, DateTimeOffset>();

        if (succeededRetention is { } succeeded)
        {
            Argument.IsPositive(succeeded);
            var cutoff = _Cutoff(storeNow, succeeded);

            foreach (var status in _NonFailedStatuses)
            {
                cutoffs[status] = cutoff;
            }
        }

        if (failedRetention is { } failed)
        {
            Argument.IsPositive(failed);
            cutoffs[JobStatus.Failed] = _Cutoff(storeNow, failed);
        }

        return cutoffs;
    }

    // A window longer than the calendar keeps everything instead of leaving the range of DateTimeOffset.
    private static DateTimeOffset _Cutoff(DateTimeOffset now, TimeSpan retention) =>
        retention >= now - DateTimeOffset.MinValue ? DateTimeOffset.MinValue : now - retention;
}
