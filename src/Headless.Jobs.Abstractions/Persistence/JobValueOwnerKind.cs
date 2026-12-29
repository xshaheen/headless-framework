// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>The logical owner table of a row stored in <c>JobValues</c>.</summary>
public enum JobValueOwnerKind
{
    /// <summary>Owned by a <see cref="TimeJobEntity"/> row.</summary>
    TimeJob = 0,

    /// <summary>Owned by a <see cref="CronJobOccurrenceEntity"/> row.</summary>
    CronJobOccurrence = 1,
}
