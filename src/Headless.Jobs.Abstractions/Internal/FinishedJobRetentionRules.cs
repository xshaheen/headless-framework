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

    private readonly Dictionary<JobStatus, DateTimeOffset> _cutoffs = [];

    public FinishedJobRetentionRules(FinishedJobPurgeRequest request, DateTimeOffset storeNow)
    {
        Argument.IsNotNull(request);
        Argument.IsPositive(request.MaxBatchSize);
        Argument.IsPositive(request.MaxBatches);

        MaxBatchSize = request.MaxBatchSize;
        MaxPerPass = (int)Math.Min(int.MaxValue, (long)request.MaxBatchSize * request.MaxBatches);

        if (request.SucceededRetention is { } succeeded)
        {
            Argument.IsPositive(succeeded);
            var cutoff = _Cutoff(storeNow, succeeded);

            foreach (var status in _NonFailedStatuses)
            {
                _cutoffs[status] = cutoff;
            }
        }

        if (request.FailedRetention is { } failed)
        {
            Argument.IsPositive(failed);
            _cutoffs[JobStatus.Failed] = _Cutoff(storeNow, failed);
        }
    }

    /// <summary>The most chains, or occurrences, one transaction deletes.</summary>
    public int MaxBatchSize { get; }

    /// <summary>The most chains, and separately the most occurrences, the whole pass deletes.</summary>
    public int MaxPerPass { get; }

    /// <summary>Each status this pass deletes, with the latest finish instant it deletes.</summary>
    public IReadOnlyDictionary<JobStatus, DateTimeOffset> Cutoffs => _cutoffs;

    /// <summary>Whether a run finished in a status this pass deletes, long enough ago.</summary>
    public bool IsExpired(JobStatus status, DateTimeOffset? executedAt) =>
        executedAt is { } finishedAt && _cutoffs.TryGetValue(status, out var cutoff) && finishedAt <= cutoff;

    // A window longer than the calendar keeps everything instead of leaving the range of DateTimeOffset.
    private static DateTimeOffset _Cutoff(DateTimeOffset now, TimeSpan retention) =>
        retention >= now - DateTimeOffset.MinValue ? DateTimeOffset.MinValue : now - retention;
}
