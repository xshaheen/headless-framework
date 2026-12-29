// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace System;

public static class HeadlessDateTimeExtensions
{
    /// <summary>
    /// Converts the specified <see cref="DateTime"/> to a <see cref="DateTimeOffset"/> in the given <see cref="TimeZoneInfo"/>,
    /// interpreting the wall-clock date and time as unspecified and applying the matching offset (including DST if applicable).
    /// Ambiguous fall-back times use the zone's standard offset (matching <see cref="TimeZoneInfo.GetUtcOffset(DateTime)"/>).
    /// </summary>
    /// <param name="dateTime">The <see cref="DateTime"/> to convert.</param>
    /// <param name="timezone">The target <see cref="TimeZoneInfo"/>.</param>
    /// <returns>A <see cref="DateTimeOffset"/> representing the same wall-clock date and time in the specified timezone.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="timezone"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="dateTime"/> falls inside a daylight-saving spring-forward gap in <paramref name="timezone"/>.</exception>
    [SystemPure]
    public static DateTimeOffset AsTimezone(this DateTime dateTime, TimeZoneInfo timezone)
    {
        Argument.IsNotNull(timezone);
        var unspecifiedDateTime = DateTime.SpecifyKind(dateTime, DateTimeKind.Unspecified);

        if (timezone.IsInvalidTime(unspecifiedDateTime))
        {
            throw new ArgumentException(
                $"The date and time '{unspecifiedDateTime:O}' does not exist in time zone '{timezone.Id}' because of a daylight-saving transition.",
                nameof(dateTime)
            );
        }

        var offset = timezone.GetUtcOffset(unspecifiedDateTime);

        return new DateTimeOffset(unspecifiedDateTime, offset);
    }

    /// <summary>Returns a copy of <paramref name="dateTime"/> with the time-of-day reset to midnight (00:00:00).</summary>
    /// <param name="dateTime">The <see cref="DateTime"/> whose date portion is preserved.</param>
    /// <returns>A new <see cref="DateTime"/> at the start of the same day, retaining the original <see cref="DateTime.Kind"/>.</returns>
    [SystemPure]
    public static DateTime ClearTime(this DateTime dateTime)
    {
        // Date keeps the original Kind (Utc/Local/Unspecified); a new DateTime(y, m, d) would reset it to Unspecified.
        return dateTime.Date;
    }

    /// <summary>
    /// Returns a new <see cref="DateTime"/> object that removes time information beyond millisecond precision from the provided instance.
    /// </summary>
    /// <param name="date">The <see cref="DateTime"/> object that would be used as a source for the non-truncated time parts.</param>
    /// <returns>
    /// An object that is equivalent to <paramref name="date" /> up to millisecond precision, and empty beyond milliseconds.
    /// </returns>
    /// <remarks>
    /// Sub-millisecond ticks are floored (truncated toward the millisecond boundary), so the result is never later than
    /// the original <paramref name="date" />.
    /// </remarks>
    [SystemPure]
    public static DateTime TruncateToMilliseconds(this DateTime date)
    {
        // Floor the ticks to the millisecond boundary; AddTicks preserves Kind and avoids re-validating calendar parts.
        return date.AddTicks(-(date.Ticks % TimeSpan.TicksPerMillisecond));
    }

    /// <summary>
    /// Returns a new <see cref="DateTime"/> object that removes time information beyond second precision from the provided instance.
    /// </summary>
    /// <param name="date">The <see cref="DateTime"/> object that would be used as a source for the non-truncated time parts.</param>
    /// <returns>
    /// An object that is equivalent to <paramref name="date" /> up to second precision, and empty beyond seconds.
    /// </returns>
    [SystemPure]
    public static DateTime TruncateToSeconds(this DateTime date)
    {
        // Floor the ticks to the second boundary; AddTicks preserves Kind and avoids re-validating calendar parts.
        return date.AddTicks(-(date.Ticks % TimeSpan.TicksPerSecond));
    }

    /// <summary>
    /// Returns a new <see cref="DateTime"/> object that removes time information beyond minute precision from the provided instance.
    /// </summary>
    /// <param name="date">The <see cref="DateTime"/> object that would be used as a source for the non-truncated time parts.</param>
    /// <returns>
    /// An object that is equivalent to <paramref name="date" /> up to minute precision, and empty beyond minutes.
    /// </returns>
    [SystemPure]
    public static DateTime TruncateToMinutes(this DateTime date)
    {
        // Floor the ticks to the minute boundary; AddTicks preserves Kind and avoids re-validating calendar parts.
        return date.AddTicks(-(date.Ticks % TimeSpan.TicksPerMinute));
    }

    /// <summary>
    /// Returns a new <see cref="DateTime"/> object that removes time information beyond hour precision from the provided instance.
    /// </summary>
    /// <param name="date">The <see cref="DateTime"/> object that would be used as a source for the non-truncated time parts.</param>
    /// <returns>
    /// An object that is equivalent to <paramref name="date" /> up to hour precision, and empty beyond hours.
    /// </returns>
    [SystemPure]
    public static DateTime TruncateToHours(this DateTime date)
    {
        // Floor the ticks to the hour boundary; AddTicks preserves Kind and avoids re-validating calendar parts.
        return date.AddTicks(-(date.Ticks % TimeSpan.TicksPerHour));
    }

    /// <summary>
    /// Converts the specified <see cref="DateTime"/> to Unix time in seconds.
    /// <see cref="DateTimeKind.Unspecified"/> values are treated as UTC (matching <see cref="NormalizeToUtc"/>).
    /// </summary>
    /// <param name="date">The <see cref="DateTime"/> to convert.</param>
    /// <returns>The number of seconds that have elapsed since 1970-01-01T00:00:00Z.</returns>
    [SystemPure]
    public static long ToUnixTimeSeconds(this DateTime date)
    {
        return new DateTimeOffset(date.NormalizeToUtc()).ToUnixTimeSeconds();
    }

    /// <summary>
    /// Converts the specified <see cref="DateTime"/> to Unix time in milliseconds.
    /// <see cref="DateTimeKind.Unspecified"/> values are treated as UTC (matching <see cref="NormalizeToUtc"/>).
    /// </summary>
    /// <param name="date">The <see cref="DateTime"/> to convert.</param>
    /// <returns>The number of milliseconds that have elapsed since 1970-01-01T00:00:00Z.</returns>
    [SystemPure]
    public static long ToUnixTimeMilliseconds(this DateTime date)
    {
        return new DateTimeOffset(date.NormalizeToUtc()).ToUnixTimeMilliseconds();
    }

    /// <summary>
    /// Safely adds a specified <see cref="TimeSpan"/> to the given <see cref="DateTime"/>.
    /// </summary>
    /// <param name="date">The <see cref="DateTime"/> to which the <paramref name="value"/> will be added.</param>
    /// <param name="value">The <see cref="TimeSpan"/> to add.</param>
    /// <returns>
    /// A new <see cref="DateTime"/> that is the sum of the original <paramref name="date"/> and the <paramref name="value"/>.
    /// If the result is less than <see cref="DateTime.MinValue"/>, <see cref="DateTime.MinValue"/> is returned.
    /// If the result is greater than <see cref="DateTime.MaxValue"/>, <see cref="DateTime.MaxValue"/> is returned.
    /// </returns>
    [SystemPure]
    public static DateTime SafeAdd(this DateTime date, TimeSpan value)
    {
        // Guard TimeSpan.MinValue explicitly because -long.MinValue overflows in unchecked 64-bit arithmetic.
        if (value == TimeSpan.MinValue)
        {
            return DateTime.MinValue;
        }

        // Compare against the bounds without computing date.Ticks + value.Ticks, which can overflow long
        // (TimeSpan.Ticks spans the full long range) before the clamp would ever run.
        if (value.Ticks > 0 && date.Ticks > DateTime.MaxValue.Ticks - value.Ticks)
        {
            return DateTime.MaxValue;
        }

        if (value.Ticks < 0 && date.Ticks < DateTime.MinValue.Ticks - value.Ticks)
        {
            return DateTime.MinValue;
        }

        return date.Add(value);
    }

    /// <summary>
    /// Floors the given <see cref="DateTime"/> to the nearest interval of the specified <see cref="TimeSpan"/>.
    /// </summary>
    /// <param name="date">The <see cref="DateTime"/> to floor.</param>
    /// <param name="interval">The positive <see cref="TimeSpan"/> interval to floor to.</param>
    /// <returns>A new <see cref="DateTime"/> floored to the nearest interval of the specified <paramref name="interval"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="interval"/> is zero or negative.</exception>
    [SystemPure]
    public static DateTime Floor(this DateTime date, TimeSpan interval)
    {
        Argument.IsPositive(interval);

        return date.AddTicks(-(date.Ticks % interval.Ticks));
    }

    /// <summary>
    /// Ceils the given <see cref="DateTime"/> to the nearest interval of the specified <see cref="TimeSpan"/>.
    /// </summary>
    /// <param name="date">The <see cref="DateTime"/> to ceil.</param>
    /// <param name="interval">The positive <see cref="TimeSpan"/> interval to ceil to.</param>
    /// <returns>A new <see cref="DateTime"/> ceiled to the nearest interval of the specified <paramref name="interval"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="interval"/> is zero or negative.</exception>
    [SystemPure]
    public static DateTime Ceiling(this DateTime date, TimeSpan interval)
    {
        Argument.IsPositive(interval);

        var remainder = date.Ticks % interval.Ticks;

        // A value already on the boundary is its own ceiling; adding a whole interval would skip a slot.
        return remainder == 0 ? date : date.AddTicks(interval.Ticks - remainder);
    }

    /// <summary>Extracts the date portion of <paramref name="date"/> as a <see cref="DateOnly"/>, ignoring the time-of-day.</summary>
    /// <param name="date">The <see cref="DateTime"/> to convert.</param>
    /// <returns>A <see cref="DateOnly"/> for the same calendar date, without any time-zone conversion.</returns>
    [SystemPure]
    public static DateOnly ToDateOnly(this DateTime date)
    {
        return DateOnly.FromDateTime(date);
    }

    /// <summary>
    /// Normalizes <paramref name="date"/> to UTC and extracts the resulting date portion as a <see cref="DateOnly"/>.
    /// <see cref="DateTimeKind.Unspecified"/> values are treated as UTC (matching <see cref="NormalizeToUtc"/>).
    /// </summary>
    /// <param name="date">The <see cref="DateTime"/> to normalize to UTC before extracting the date.</param>
    /// <returns>A <see cref="DateOnly"/> for the UTC calendar date corresponding to <paramref name="date"/>.</returns>
    [SystemPure]
    public static DateOnly ToUtcDateOnly(this DateTime date)
    {
        return DateOnly.FromDateTime(date.NormalizeToUtc());
    }

    /// <summary>Extracts the time-of-day portion of <paramref name="date"/> as a <see cref="TimeOnly"/>, ignoring the date.</summary>
    /// <param name="date">The <see cref="DateTime"/> to convert.</param>
    /// <returns>A <see cref="TimeOnly"/> for the same time-of-day, without any time-zone conversion.</returns>
    [SystemPure]
    public static TimeOnly ToTimeOnly(this DateTime date)
    {
        return TimeOnly.FromDateTime(date);
    }

    /// <summary>
    /// Normalizes <paramref name="date"/> to UTC and extracts the resulting time-of-day as a <see cref="TimeOnly"/>.
    /// <see cref="DateTimeKind.Unspecified"/> values are treated as UTC (matching <see cref="NormalizeToUtc"/>).
    /// </summary>
    /// <param name="date">The <see cref="DateTime"/> to normalize to UTC before extracting the time-of-day.</param>
    /// <returns>A <see cref="TimeOnly"/> for the UTC time-of-day corresponding to <paramref name="date"/>.</returns>
    [SystemPure]
    public static TimeOnly ToUtcTimeOnly(this DateTime date)
    {
        return TimeOnly.FromDateTime(date.NormalizeToUtc());
    }

    /// <summary>
    /// Normalizes <paramref name="date"/> to <see cref="DateTimeKind.Utc"/> so an instant can be persisted or
    /// compared without depending on the ambient machine timezone.
    /// </summary>
    /// <param name="date">The value to normalize.</param>
    /// <returns>
    /// A <see cref="DateTime"/> with <see cref="DateTimeKind.Utc"/>. <see cref="DateTimeKind.Local"/> values are
    /// converted; <see cref="DateTimeKind.Unspecified"/> values are re-stamped in place.
    /// </returns>
    /// <remarks>
    /// <see cref="DateTimeKind.Unspecified"/> is assumed to ALREADY be UTC and is stamped without conversion — it is
    /// the kind relational providers hand back on read. Interpreting it as local would silently shift every value
    /// read from the database by the host's UTC offset.
    /// </remarks>
    [SystemPure]
    public static DateTime NormalizeToUtc(this DateTime date)
    {
        return date.Kind switch
        {
            DateTimeKind.Utc => date,
            DateTimeKind.Local => date.ToUniversalTime(),
            _ => DateTime.SpecifyKind(date, DateTimeKind.Utc),
        };
    }
}
