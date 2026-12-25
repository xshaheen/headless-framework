// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Jobs.Managers;

internal static class CronJobOccurrenceFactory
{
    /// <summary>
    /// The occurrence factory every fenced schedule write hands to its provider. The provider stamps the store clock
    /// inside its own transaction and calls this back with that exact persisted anchor, so the replacement occurrence
    /// is derived from the instant that was durably recorded rather than from a node-local guess. Returns
    /// <see langword="null" /> when the expression has no occurrence after the anchor, which the provider treats as
    /// "no replacement".
    /// </summary>
    public static Func<DateTimeOffset, CronJobOccurrenceEntity<TCronJob>?> CreateStoreAnchored<TCronJob>(
        TCronJob definition,
        CronScheduleCache cronScheduleCache,
        DateTimeOffset now,
        IGuidGenerator guidGenerator
    )
        where TCronJob : CronJobEntity
    {
        Argument.IsNotNull(definition);
        Argument.IsNotNull(cronScheduleCache);
        Argument.IsNotNull(guidGenerator);

        return scheduleAnchor =>
        {
            var storeAnchoredNext = cronScheduleCache.GetNextOccurrenceOrDefault(
                definition.Expression,
                scheduleAnchor,
                definition.TimeZoneId
            );

            return storeAnchoredNext is null ? null : Create(definition, storeAnchoredNext.Value, now, guidGenerator);
        };
    }

    public static CronJobOccurrenceEntity<TCronJob> Create<TCronJob>(
        TCronJob definition,
        DateTimeOffset scheduledAt,
        DateTimeOffset now,
        IGuidGenerator guidGenerator
    )
        where TCronJob : CronJobEntity
    {
        var occurrence = new CronJobOccurrenceEntity<TCronJob>
        {
            Id = guidGenerator.Create(),
            CronJobId = definition.Id,
            CronJob = definition,
            ScheduledAt = scheduledAt,
            Status = JobStatus.Idle,
            OnNodeDeath = definition.OnNodeDeath,
            CreatedAt = now,
            UpdatedAt = now,
        };
        occurrence.SnapshotContract(definition);
        return occurrence;
    }
}
