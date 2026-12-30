// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Jobs;

/// <summary>
/// Joins the two run tables into one list or count. The committed reads and the reads enlisted in a unit of work
/// differ only in how they read one table, so both go through here.
/// </summary>
internal static class JobRunReads
{
    internal static async Task<JobRunPage> ListAsync(
        JobRunQuery query,
        JobRunCursor? after,
        int pageSize,
        Func<JobRunKind, JobRunPosition?, Task<IReadOnlyList<JobRunSummary>>> readRows
    )
    {
        Argument.IsNotNull(query);
        Argument.IsPositive(pageSize);

        if (after?.Fits(query) == false)
        {
            throw new ArgumentException(
                "The cursor was read with another sort, direction, filter, or search than this query.",
                nameof(after)
            );
        }

        var cursor = after ?? JobRunCursor.Start(query);
        var timeJobs = query.IncludesTimeJobs
            ? await readRows(JobRunKind.TimeJob, cursor.TimeJobs).ConfigureAwait(false)
            : [];
        var occurrences = query.IncludesCronJobOccurrences
            ? await readRows(JobRunKind.CronJobOccurrence, cursor.CronJobOccurrences).ConfigureAwait(false)
            : [];

        // A two-way merge that never reorders a table's rows: a store's text collation can disagree with any .NET
        // comparer, so the comparer only interleaves the tables, and each table's position moves to the last row
        // taken from it. Ties go to the time job, in either direction.
        var page = new List<JobRunSummary>(Math.Min(pageSize, timeJobs.Count + occurrences.Count));
        var next = cursor;
        var nextTimeJob = 0;
        var nextOccurrence = 0;

        while (page.Count < pageSize && (nextTimeJob < timeJobs.Count || nextOccurrence < occurrences.Count))
        {
            JobRunSummary run;

            if (nextOccurrence >= occurrences.Count)
            {
                run = timeJobs[nextTimeJob++];
            }
            else if (nextTimeJob >= timeJobs.Count)
            {
                run = occurrences[nextOccurrence++];
            }
            else
            {
                var order = JobRunPosition
                    .Of(timeJobs[nextTimeJob])
                    .CompareKey(query.SortBy, JobRunPosition.Of(occurrences[nextOccurrence]));

                run =
                    (query.Descending ? order >= 0 : order <= 0)
                        ? timeJobs[nextTimeJob++]
                        : occurrences[nextOccurrence++];
            }

            page.Add(run);
            next = next.WithPosition(run.Kind, JobRunPosition.Of(run));
        }

        var more =
            timeJobs.Count == pageSize
            || occurrences.Count == pageSize
            || nextTimeJob < timeJobs.Count
            || nextOccurrence < occurrences.Count;

        return new JobRunPage { Runs = page, Next = more ? next : null };
    }

    internal static async Task<JobRunCount> CountAsync(
        JobRunQuery query,
        int cap,
        Func<JobRunKind, int, Task<int>> countRows
    )
    {
        Argument.IsNotNull(query);
        Argument.IsPositive(cap);

        long matched = 0;

        foreach (var kind in KindsOf(query))
        {
            // One row past the cap proves the count is capped; the second table only needs what the first left.
            var remainingLimit = (int)Math.Min(int.MaxValue, (long)cap + 1L - matched);
            matched += await countRows(kind, remainingLimit).ConfigureAwait(false);

            if (matched > cap)
            {
                break;
            }
        }

        return JobRunCount.Of(matched, cap);
    }

    internal static JobRunKind[] KindsOf(JobRunQuery query)
    {
        return (query.IncludesTimeJobs, query.IncludesCronJobOccurrences) switch
        {
            (true, true) => [JobRunKind.TimeJob, JobRunKind.CronJobOccurrence],
            (true, false) => [JobRunKind.TimeJob],
            (false, true) => [JobRunKind.CronJobOccurrence],
            _ => [],
        };
    }
}
