// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Dashboard;

namespace Headless.Jobs;

/// <summary>
/// Adapts the Jobs change read to the dashboard's change source: the dashboard cursor is the Jobs change cursor's own
/// text form, so a cursor one node returned resumes on any other, and each changed row is read back for its
/// projection, with the read-back row's change marker as the version so the projection and version always match.
/// </summary>
/// <remarks>
/// The reader reads every Jobs table: time jobs, cron jobs, and cron occurrences. A row deleted between the change read
/// and its read-back goes out with no projection, so open views refetch it and say it no longer exists.
/// </remarks>
internal sealed class JobsChangeSource(
    string moduleId,
    IJobsDashboardReader reader,
    TimeProvider timeProvider,
    int pageSize,
    TimeSpan overlapWindow
)
{
    private readonly string _moduleId = Argument.IsNotNullOrWhiteSpace(moduleId);
    private readonly IJobsDashboardReader _reader = Argument.IsNotNull(reader);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);

    public async Task<string> GetStartCursorAsync(CancellationToken cancellationToken)
    {
        return (await _reader.GetChangeStartCursorAsync(cancellationToken).ConfigureAwait(false)).ToString();
    }

    /// <summary>Reads the changes after <paramref name="cursor"/>, each read back for its projection.</summary>
    /// <exception cref="ArgumentException"><paramref name="cursor"/> is not a Jobs change cursor.</exception>
    public async Task<DashboardChangeBatch> ReadChangesAsync(string cursor, CancellationToken cancellationToken)
    {
        if (!JobChangeCursor.TryParse(cursor, out var parsed))
        {
            throw new ArgumentException($"'{cursor}' is not a Jobs change cursor.", nameof(cursor));
        }

        var page = await _reader
            .ReadChangesAsync(parsed, pageSize, overlapWindow, cancellationToken)
            .ConfigureAwait(false);

        if (page.Changes.Count == 0)
        {
            return new DashboardChangeBatch
            {
                Changes = [],
                Cursor = page.Cursor.ToString(),
                HasMore = false,
            };
        }

        var timeJobIds = new List<Guid>();
        var occurrenceIds = new List<Guid>();
        var cronJobIds = new List<Guid>();
        var workflowIds = new List<Guid>();

        foreach (var change in page.Changes)
        {
            switch (change.Kind)
            {
                case JobChangeKind.TimeJob:
                    timeJobIds.Add(change.Id);
                    break;
                case JobChangeKind.CronJobOccurrence:
                    occurrenceIds.Add(change.Id);
                    break;
                case JobChangeKind.CronJob:
                    cronJobIds.Add(change.Id);
                    break;
                case JobChangeKind.Workflow:
                    workflowIds.Add(change.Id);
                    break;
            }
        }

        var timeJobs =
            timeJobIds.Count > 0
                ? await _reader.GetRunsAsync(JobRunKind.TimeJob, timeJobIds, cancellationToken).ConfigureAwait(false)
                : null;
        var occurrences =
            occurrenceIds.Count > 0
                ? await _reader
                    .GetRunsAsync(JobRunKind.CronJobOccurrence, occurrenceIds, cancellationToken)
                    .ConfigureAwait(false)
                : null;
        var cronJobs =
            cronJobIds.Count > 0
                ? await _reader.GetCronJobsByIdsAsync(cronJobIds, cancellationToken).ConfigureAwait(false)
                : null;
        Dictionary<Guid, JobWorkflowRun>? workflows = null;
        if (workflowIds.Count > 0)
        {
            workflows = [with(workflowIds.Count)];
            foreach (var workflowId in workflowIds.Distinct())
            {
                if (await _reader.GetWorkflowAsync(workflowId, cancellationToken).ConfigureAwait(false) is { } wf)
                {
                    workflows[workflowId] = wf;
                }
            }
        }

        var nowUtc = cronJobs is { Count: > 0 } ? _timeProvider.GetUtcNow() : default;
        var changes = new List<DashboardChange>(page.Changes.Count);
        var calendars = cronJobs is { Count: > 0 } ? _reader.CreateScheduleCalendars() : null;

        foreach (var change in page.Changes)
        {
            changes.Add(
                await _ProjectAsync(
                        change,
                        timeJobs,
                        occurrences,
                        cronJobs,
                        workflows,
                        calendars,
                        nowUtc,
                        cancellationToken
                    )
                    .ConfigureAwait(false)
            );
        }

        return new DashboardChangeBatch
        {
            Changes = changes,
            Cursor = page.Cursor.ToString(),
            // A pass reads up to a page from each table, so a full page from any of them lifts the total to a page or
            // more; a total that reached it without one costs one extra read that comes back short.
            HasMore = page.Changes.Count >= pageSize,
        };
    }

    // A change read cannot tell whether a row entered or left a Needs-you state, so every read change refreshes it.
    private async Task<DashboardChange> _ProjectAsync(
        JobChange change,
        IReadOnlyDictionary<Guid, JobRunSummary>? timeJobs,
        IReadOnlyDictionary<Guid, JobRunSummary>? occurrences,
        IReadOnlyDictionary<Guid, CronJobEntity>? cronJobs,
        Dictionary<Guid, JobWorkflowRun>? workflows,
        ScheduleCalendars? calendars,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken
    )
    {
        if (change.Kind == JobChangeKind.Workflow)
        {
            if (workflows is not null && workflows.TryGetValue(change.Id, out var workflow))
            {
                // Both polled and local-published workflow changes use the committed monotonic Revision scale so a
                // polled ChangedAt tick never outranks a subsequent local repair notice.
                return JobsViews.Change(_moduleId, workflow);
            }

            return JobsViews.Removed(_moduleId, JobsViews.WorkflowKind, change.Id);
        }

        if (change.Kind == JobChangeKind.CronJob)
        {
            if (cronJobs is not null && cronJobs.TryGetValue(change.Id, out var cronJob))
            {
                var preview = await _reader
                    .PreviewAsync(
                        cronJob.Expression,
                        cronJob.TimeZoneId,
                        nowUtc,
                        count: 1,
                        calendars!,
                        cronJob.SchedulePolicyName,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                return JobsViews.Change(_moduleId, cronJob, preview);
            }

            return JobsViews.Removed(_moduleId, JobsViews.CronJobKind, change.Id);
        }

        var runs = change.Kind == JobChangeKind.TimeJob ? timeJobs : occurrences;

        if (runs is not null && runs.TryGetValue(change.Id, out var run))
        {
            return JobsViews.Change(_moduleId, run, affectsAttention: true);
        }

        return JobsViews.Removed(_moduleId, JobsViews.RunKind, change.Id);
    }
}
