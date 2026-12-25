// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// A definition's initial schedule position, derived from the instant the STORE reported inside the inserting
/// transaction.
/// </summary>
/// <remarks>
/// A definition inserted without a position is positioned by whichever node encounters it first, anchored at THAT
/// encounter's instant — so every tick between creation and the first poll is silently dropped rather than resolved by
/// the definition's own missed-run policy (#817). Seeding closes that window by making creation itself the anchor.
/// </remarks>
[PublicAPI]
public readonly record struct CronSchedulePositionSeed
{
    /// <summary>The watermark: the UTC instant through which the schedule is reconciled at creation.</summary>
    public required DateTimeOffset ReconciledThrough { get; init; }

    /// <summary>The first occurrence (UTC) after <see cref="ReconciledThrough"/> — the indexed dispatch key.</summary>
    public required DateTimeOffset NextDueAt { get; init; }

    /// <summary>Fingerprint of the rules the position was derived under.</summary>
    public string? EvaluationFingerprint { get; init; }
}

/// <summary>
/// Derives one definition's initial schedule position from the store instant the provider read inside the inserting
/// transaction.
/// </summary>
/// <remarks>
/// Inverted on purpose: schedule evaluation belongs to the manager (it owns the cron cache) while the clock belongs to
/// the store, so the provider calls back with its anchor instead of the manager guessing one from its own clock. Mirrors
/// the occurrence-factory callback <c>UpdateCronJobsAtomicallyAsync</c> already takes.
/// </remarks>
/// <param name="definition">The definition being inserted.</param>
/// <param name="storeNow">The store's UTC instant, read inside the inserting transaction.</param>
[PublicAPI]
public delegate CronSchedulePositionSeed CronSchedulePositionSeeder(CronJobEntity definition, DateTimeOffset storeNow);

/// <summary>
/// What a seeded insert actually persisted: the store anchor it used and the earliest position it wrote.
/// </summary>
/// <remarks>
/// Callers arm their scheduler restart from <see cref="EarliestNextDueAt"/> rather than from a locally computed
/// projection. Keeping a node-computed copy alive as a second source of truth is what lets the row and the wake disagree
/// under clock skew — the row would carry the store's projection while the restart arbitrated against this node's.
/// </remarks>
[PublicAPI]
public sealed record CronSchedulePositionSeedResult
{
    /// <summary>Nothing was inserted.</summary>
    public static readonly CronSchedulePositionSeedResult Empty = new() { StoreNow = null, AffectedRows = 0 };

    /// <summary>
    /// The store's UTC instant the seed was anchored on, or <see langword="null"/> when nothing was inserted.
    /// </summary>
    public required DateTimeOffset? StoreNow { get; init; }

    /// <summary>Rows written.</summary>
    public required int AffectedRows { get; init; }

    /// <summary>
    /// The earliest <see cref="CronSchedulePositionSeed.NextDueAt"/> persisted by this insert (UTC), in the
    /// STORE's clock domain, or <see langword="null"/> when nothing was inserted.
    /// </summary>
    public DateTimeOffset? EarliestNextDueAt { get; init; }
}
