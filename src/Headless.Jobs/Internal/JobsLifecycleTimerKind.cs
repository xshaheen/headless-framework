// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.Internal;

/// <summary>Identifies a framework-owned timer created inside <see cref="JobsExecutionTaskHandler"/>.</summary>
internal enum JobsLifecycleTimerKind
{
    LeaseRenewal = 1,
    AttemptTimeout = 2,
    ProgressThrottle = 3,
}
