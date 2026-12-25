// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Time.Testing;

namespace Tests.Fakes;

/// <summary>
/// Moves only the wall clock of <paramref name="inner"/>, as a time correction does; timestamps and pending timers keep
/// running on <paramref name="inner"/>, which the test advances.
/// </summary>
// create-timer: moves the wall clock apart from the timestamp, which FakeTimeProvider derives from it
internal sealed class WallClockShiftingTimeProvider(FakeTimeProvider inner) : TimeProvider
{
    private long _wallClockOffsetTicks;

    public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

    public override long TimestampFrequency => inner.TimestampFrequency;

    public override DateTimeOffset GetUtcNow() =>
        inner.GetUtcNow().AddTicks(Interlocked.Read(ref _wallClockOffsetTicks));

    public override long GetTimestamp() => inner.GetTimestamp();

    public void ShiftWallClock(TimeSpan shift) => Interlocked.Add(ref _wallClockOffsetTicks, shift.Ticks);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        inner.CreateTimer(callback, state, dueTime, period);
}
