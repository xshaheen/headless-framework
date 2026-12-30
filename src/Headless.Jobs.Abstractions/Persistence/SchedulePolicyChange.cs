// Copyright (c) Mahmoud Shaheen. All rights reserved.

#pragma warning disable MA0048 // Topic file grouping the input and output of one policy store transaction.

namespace Headless.Jobs;

/// <summary>What a policy change reads inside its transaction.</summary>
public sealed record SchedulePolicyState
{
    /// <summary>Gets every stored policy.</summary>
    public required IReadOnlyList<SchedulePolicy> Policies { get; init; }

    /// <summary>Gets every cron definition that names a policy, paused ones included, locked for the change.</summary>
    public required IReadOnlyList<CronJobEntity> CronJobs { get; init; }

    /// <summary>
    /// Gets the <c>Idle</c> and <c>Queued</c> occurrences of <see cref="CronJobs"/> that are due after
    /// <see cref="StoreNow"/>, which a tighter calendar may have to retire.
    /// </summary>
    public required IReadOnlyList<CronPendingOccurrence> PendingOccurrences { get; init; }

    /// <summary>Gets the store clock.</summary>
    public required DateTimeOffset StoreNow { get; init; }
}

/// <summary>What a policy change writes.</summary>
public sealed record SchedulePolicyChange
{
    /// <summary>Gets the policies to insert or replace, by name.</summary>
    public IReadOnlyList<SchedulePolicy> Upserts { get; init; } = [];

    /// <summary>Gets the names of the policies to delete.</summary>
    public IReadOnlyList<string> Deletes { get; init; } = [];

    /// <summary>Gets the cron schedule positions to recompute under the new calendar.</summary>
    public IReadOnlyList<CronScheduleReprojection> Reprojections { get; init; } = [];

    /// <summary>
    /// Gets the pending cron occurrences the new calendar excludes. A store skips each one that is still <c>Idle</c>
    /// or <c>Queued</c>, revokes its lease, and marks it <see cref="CronOccurrenceDisposition.ReplacementOwed"/>, so
    /// the instant can be materialized again if a later calendar admits it.
    /// </summary>
    public IReadOnlyList<Guid> RetiredOccurrenceIds { get; init; } = [];
}

/// <summary>A cron occurrence that was materialized ahead of its due time and has not started.</summary>
/// <param name="Id">The occurrence.</param>
/// <param name="CronJobId">Its definition.</param>
/// <param name="ScheduledAt">The instant it stands at.</param>
public sealed record CronPendingOccurrence(Guid Id, Guid CronJobId, DateTimeOffset ScheduledAt);

/// <summary>A cron definition's new schedule position after its policy changed.</summary>
/// <param name="CronJobId">The definition.</param>
/// <param name="NextDueAt">The next instant both the expression and the policy admit.</param>
/// <param name="EvaluationFingerprint">The fingerprint of the rules that produced <paramref name="NextDueAt"/>.</param>
/// <param name="SchedulePolicyVersion">The policy version that produced <paramref name="NextDueAt"/>.</param>
public sealed record CronScheduleReprojection(
    Guid CronJobId,
    DateTimeOffset NextDueAt,
    string? EvaluationFingerprint,
    long SchedulePolicyVersion
);

/// <summary>The stored schedule policies and the store's clock, read together.</summary>
public sealed record SchedulePolicySnapshot
{
    /// <summary>Gets every stored policy.</summary>
    public required IReadOnlyList<SchedulePolicy> Policies { get; init; }

    /// <summary>Gets the store's clock at the read, which anchors a relative delay.</summary>
    public required DateTimeOffset StoreNow { get; init; }
}
