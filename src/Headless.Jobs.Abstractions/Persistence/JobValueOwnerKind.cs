// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>The logical owner table of a row stored in <c>JobValues</c>.</summary>
[PublicAPI]
public enum JobValueOwnerKind
{
    /// <summary>Owned by a <see cref="TimeJobEntity{TTicker}"/> row.</summary>
    TimeJob = 0,

    /// <summary>Owned by a <see cref="CronJobOccurrenceEntity{TCronJob}"/> row.</summary>
    CronJobOccurrence = 1,
}
