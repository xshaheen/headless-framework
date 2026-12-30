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
    /// "no replacement". A workflow definition gets an occurrence too, because the schedule position is read from it;
    /// providers never insert it.
    /// </summary>
    public static Func<DateTimeOffset, CronJobOccurrenceEntity?> CreateStoreAnchored(
        CronJobEntity definition,
        CronScheduleCache cronScheduleCache,
        DateTimeOffset now,
        IGuidGenerator guidGenerator,
        ScheduleCalendar? calendar = null
    )
    {
        Argument.IsNotNull(definition);
        Argument.IsNotNull(cronScheduleCache);
        Argument.IsNotNull(guidGenerator);

        return scheduleAnchor =>
        {
            var storeAnchoredNext = cronScheduleCache.GetNextOccurrenceOrDefault(
                definition.Expression,
                scheduleAnchor,
                definition.TimeZoneId,
                calendar
            );

            return storeAnchoredNext is null ? null : Create(definition, storeAnchoredNext.Value, now, guidGenerator);
        };
    }

    public static CronJobOccurrenceEntity Create(
        CronJobEntity definition,
        DateTimeOffset scheduledAt,
        DateTimeOffset now,
        IGuidGenerator guidGenerator
    )
    {
        var occurrence = new CronJobOccurrenceEntity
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
