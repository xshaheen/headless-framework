// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.RateLimiting;

/// <summary>A budget admitting at most <see cref="Limit"/> attempts per <see cref="Window"/>.</summary>
/// <remarks>
/// Windows align to Unix time unless <see cref="Lockout"/> is set. Changing the window length or switching
/// between fixed and rolling windows selects a separate budget. An active lockout retains its limit and duration.
/// </remarks>
[PublicAPI]
public sealed record AttemptQuota
{
    /// <summary>Initializes a quota.</summary>
    /// <param name="limit">The number of attempts admitted per window; at least one.</param>
    /// <param name="window">The window length; a positive whole number of seconds.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="limit"/> is below one, or <paramref name="window"/> is not positive.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="window"/> is not a whole number of seconds.</exception>
    public AttemptQuota(int limit, TimeSpan window)
    {
        Argument.IsPositive(limit);
        Argument.IsPositive(window);

        // Windows are bucketed by whole Unix seconds; a fractional window would round to a different length in
        // every process that computed it, and a sub-second one would divide by zero.
        Argument.IsTrue(
            window.Ticks % TimeSpan.TicksPerSecond == 0,
            "The window must be a whole number of seconds.",
            nameof(window)
        );

        Limit = limit;
        Window = window;
    }

    /// <summary>The number of attempts admitted per window.</summary>
    public int Limit { get; }

    /// <summary>The window length.</summary>
    public TimeSpan Window { get; }

    /// <summary>
    /// When set, the window starts with the first attempt. The last allowed attempt starts this lockout,
    /// replacing the window's remaining time. Refused attempts do not extend it.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The specified duration is not positive.</exception>
    public TimeSpan? Lockout
    {
        get;
        init
        {
            if (value is { } duration)
            {
                Argument.IsPositive(duration, paramName: nameof(Lockout));
            }

            field = value;
        }
    }
}
