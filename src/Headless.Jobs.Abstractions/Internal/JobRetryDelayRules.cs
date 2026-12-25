// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Reliability;

namespace Headless.Jobs.Internal;

/// <summary>How long a run waits before a retry when its row stores retry delays.</summary>
internal static class JobRetryDelayRules
{
    /// <summary>
    /// Returns the wait before the retry at <paramref name="retryIndex"/>, where the first retry is 0. The last delay
    /// repeats, and a delay counts as at least zero and at most <see cref="FailurePolicyDefinition.MaxDelayLimit"/>.
    /// </summary>
    /// <remarks>
    /// <c>RetryDelays</c> is a public array on the job entity that nothing validates. A negative value, such as a typo,
    /// would break the retry mechanism, and an oversized one would park the run far past any delay a failure policy may
    /// declare.
    /// </remarks>
    public static TimeSpan GetDelay(TimeSpan[] delays, int retryIndex)
    {
        var delay = delays[Math.Clamp(retryIndex, 0, delays.Length - 1)];

        if (delay < TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        return delay > FailurePolicyDefinition.MaxDelayLimit ? FailurePolicyDefinition.MaxDelayLimit : delay;
    }
}
