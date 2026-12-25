// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;

namespace Tests;

/// <summary>A cron definition's persisted schedule position: the reconciled-through watermark and the next due instant.</summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct CronSchedulePosition(DateTimeOffset ReconciledThrough, DateTimeOffset NextDueAt);
