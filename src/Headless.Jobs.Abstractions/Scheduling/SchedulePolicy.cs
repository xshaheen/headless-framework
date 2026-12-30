// Copyright (c) Mahmoud Shaheen. All rights reserved.

#pragma warning disable MA0048 // Topic file grouping the policy record with the two value types it is made of.

using System.Runtime.InteropServices;

namespace Headless.Jobs;

/// <summary>A daily window of local time, from <see cref="Start"/> (included) to <see cref="End"/> (excluded).</summary>
/// <param name="Start">The first local time of day the window admits.</param>
/// <param name="End">
/// The first local time of day the window no longer admits. An end earlier than the start wraps past midnight, so
/// <c>22:00</c> to <c>06:00</c> admits the late evening and the early morning.
/// </param>
[StructLayout(LayoutKind.Auto)]
public readonly record struct ScheduleTimeWindow(TimeOnly Start, TimeOnly End);

/// <summary>A month and day that repeats every year, such as 25 December.</summary>
/// <param name="Month">The month, 1 to 12.</param>
/// <param name="Day">The day of the month. 29 February applies in leap years only.</param>
[StructLayout(LayoutKind.Auto)]
public readonly record struct ScheduleAnnualDate(int Month, int Day);

/// <summary>
/// A named business calendar that decides which instants a job may be scheduled at. The policy holds data only, so
/// every node and the dashboard reach the same answer.
/// </summary>
/// <remarks>
/// An instant is admitted when, read in <see cref="TimeZoneId"/>, its weekday is allowed, its time of day falls in a
/// window, its date is not excluded, every policy in <see cref="RequiredPolicyNames"/> admits it, and no policy in
/// <see cref="ExcludedPolicyNames"/> admits it. Each referenced policy reads the instant in its own time zone. Weekday
/// and date rules apply to the instant's own local date, including for the after-midnight part of a window that wraps.
/// </remarks>
public sealed record SchedulePolicy
{
    /// <summary>Gets the unique, case-sensitive policy name.</summary>
    public required string Name { get; init; }

    /// <summary>Gets a free-text description.</summary>
    public string? Description { get; init; }

    /// <summary>Gets the IANA time zone the calendar rules are read in.</summary>
    public required string TimeZoneId { get; init; }

    /// <summary>Gets the allowed weekdays; empty allows every day.</summary>
    public IReadOnlyList<DayOfWeek> AllowedDaysOfWeek { get; init; } = [];

    /// <summary>Gets the daily windows; empty allows the whole day.</summary>
    public IReadOnlyList<ScheduleTimeWindow> TimeWindows { get; init; } = [];

    /// <summary>Gets the local dates that are never admitted.</summary>
    public IReadOnlyList<DateOnly> ExcludedDates { get; init; } = [];

    /// <summary>Gets the month-and-day pairs that are never admitted, in any year.</summary>
    public IReadOnlyList<ScheduleAnnualDate> ExcludedAnnualDates { get; init; } = [];

    /// <summary>
    /// Gets the names of the registered <see cref="IScheduleDateProvider"/> instances that supply excluded dates.
    /// </summary>
    public IReadOnlyList<string> DateProviderNames { get; init; } = [];

    /// <summary>
    /// Gets the dates the providers supplied when the policy was last written. The write fills this; a caller's value is
    /// replaced.
    /// </summary>
    public IReadOnlyList<DateOnly> ProvidedExcludedDates { get; init; } = [];

    /// <summary>Gets the policies that must also admit an instant.</summary>
    public IReadOnlyList<string> RequiredPolicyNames { get; init; } = [];

    /// <summary>Gets the policies whose admitted instants this policy excludes.</summary>
    public IReadOnlyList<string> ExcludedPolicyNames { get; init; } = [];

    /// <summary>
    /// Gets the revision of the policy's effective calendar. It starts at 1 and rises when this policy, or a policy it
    /// references, changes. The store owns it; a caller's value is ignored.
    /// </summary>
    public long Version { get; init; }

    /// <summary>
    /// Gets the seed owner when the policy is declared in code, or <see langword="null"/> for one created at run time.
    /// The seed owns this value; a caller's value is ignored.
    /// </summary>
    public string? SeedOwner { get; init; }
}
