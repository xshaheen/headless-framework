// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.Managers;

internal partial class JobsManager
{
    /// <summary>
    /// Judges a one-time root's due time against its schedule policy, before anything is written, and applies the
    /// caller's violation action to it.
    /// </summary>
    /// <returns>
    /// The delay still to be resolved by the store: <see langword="null"/> once the policy has pinned an instant.
    /// </returns>
    private async Task<TimeSpan?> _AdmitAsync(
        TimeJobEntity root,
        TimeSpan? delay,
        CoordinatedJobContext? coordinated,
        bool keyed,
        CancellationToken cancellationToken,
        ScheduleCalendars? batch = null
    )
    {
        if (root.SchedulePolicyName is not { } policyName)
        {
            return delay;
        }

        if (keyed && root.SchedulePolicyViolationAction == SchedulePolicyViolationAction.Skip)
        {
            throw new ArgumentException(
                "Keyed scheduling does not accept the Skip violation action; use Reject or MoveForward.",
                nameof(root)
            );
        }

        var calendars = batch ?? _CalendarsFor(coordinated);
        var calendar = (await calendars.GetAsync(policyName, cancellationToken).ConfigureAwait(false))!;
        var now = await calendars.GetStoreNowAsync(cancellationToken).ConfigureAwait(false);
        var requested = root.ScheduledAt?.ToUniversalTime() ?? (now + (delay ?? TimeSpan.Zero));
        root.RequestedScheduledAt = requested;

        // The judged instant is pinned, an immediate run's included: resolving it again on the store clock at insert
        // could land outside what was admitted.
        root.ScheduledAt ??= requested;

        if (calendar.ExclusionReason(requested) is not { } reason)
        {
            return null;
        }

        switch (root.SchedulePolicyViolationAction)
        {
            case SchedulePolicyViolationAction.MoveForward:
                root.ScheduledAt = calendar.NextAdmitted(requested)
                    ?? throw new JobSchedulePolicyRejectedException(policyName, requested, reason);

                break;
            case SchedulePolicyViolationAction.Skip:
                root.ScheduledAt = requested;
                _SkipTree(root, $"Excluded by schedule policy '{policyName}': {reason}.", now);

                break;
            default:
                throw new JobSchedulePolicyRejectedException(policyName, requested, reason);
        }

        return null;
    }

    /// <summary>
    /// Refuses an edit that moves a job to an instant its policy excludes. An edit reports the violation whatever the
    /// job was scheduled with: the action belongs to the scheduling call and is not stored.
    /// </summary>
    private async Task _AdmitEditAsync(TimeJobEntity job, ScheduleCalendars? batch, CancellationToken cancellationToken)
    {
        if (job.SchedulePolicyName is null)
        {
            return;
        }

        var stored = await persistenceProvider.GetTimeJobByIdAsync(job.Id, cancellationToken).ConfigureAwait(false);

        // An edit that keeps the instant and the policy is not judged again: the policy may have changed since it was
        // admitted.
        if (
            stored is not null
            && stored.ScheduledAt == job.ScheduledAt?.ToUniversalTime()
            && string.Equals(stored.SchedulePolicyName, job.SchedulePolicyName, StringComparison.Ordinal)
        )
        {
            return;
        }

        job.SchedulePolicyViolationAction = SchedulePolicyViolationAction.Reject;
        await _AdmitAsync(job, delay: null, coordinated: null, keyed: false, cancellationToken, batch)
            .ConfigureAwait(false);
    }

    private static void _SkipTree(TimeJobEntity root, string reason, DateTimeOffset now)
    {
        var pending = new Stack<TimeJobEntity>();
        pending.Push(root);

        while (pending.TryPop(out var node))
        {
            node.Status = JobStatus.Skipped;
            node.SkippedReason = reason;
            node.ExecutedAt = now;

            foreach (var child in node.Children)
            {
                pending.Push(child);
            }
        }
    }
}
