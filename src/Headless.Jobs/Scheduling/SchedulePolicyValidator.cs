// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Jobs;

/// <summary>Validates and normalizes a policy before it is stored.</summary>
internal static class SchedulePolicyValidator
{
    /// <summary>
    /// Returns <paramref name="policy"/> with its lists distinct and ordered, so equal calendars compare equal.
    /// </summary>
    public static SchedulePolicy Normalize(SchedulePolicy policy)
    {
        Argument.IsNotNull(policy);
        JobContract.ValidateName(policy.Name);

        if (!CronTimeZoneResolver.TryResolve(policy.TimeZoneId, TimeZoneInfo.Utc, out _) || policy.TimeZoneId is null)
        {
            throw _Invalid(policy, $"'{policy.TimeZoneId}' is not a known IANA time zone");
        }

        foreach (var day in policy.AllowedDaysOfWeek)
        {
            if (!Enum.IsDefined(day))
            {
                throw _Invalid(policy, $"'{day}' is not a day of the week");
            }
        }

        foreach (var window in policy.TimeWindows)
        {
            if (window.Start == window.End)
            {
                throw _Invalid(
                    policy,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"the window starting {window.Start:HH:mm} ends where it starts"
                    )
                );
            }
        }

        foreach (var date in policy.ExcludedAnnualDates)
        {
            // Validated against a leap year so that 29 February is accepted.
            if (date.Month is < 1 or > 12 || date.Day < 1 || date.Day > DateTime.DaysInMonth(2000, date.Month))
            {
                throw _Invalid(
                    policy,
                    string.Create(CultureInfo.InvariantCulture, $"month {date.Month} day {date.Day} is not a date")
                );
            }
        }

        foreach (var name in policy.DateProviderNames)
        {
            JobContract.ValidateName(name);
        }

        foreach (var name in policy.RequiredPolicyNames.Concat(policy.ExcludedPolicyNames))
        {
            JobContract.ValidateName(name);
        }

        return policy with
        {
            AllowedDaysOfWeek = [.. policy.AllowedDaysOfWeek.Distinct().Order()],
            TimeWindows = [.. policy.TimeWindows.Distinct().OrderBy(x => x.Start).ThenBy(x => x.End)],
            ExcludedDates = [.. policy.ExcludedDates.Distinct().Order()],
            ExcludedAnnualDates = [.. policy.ExcludedAnnualDates.Distinct().OrderBy(x => x.Month).ThenBy(x => x.Day)],
            DateProviderNames =
            [
                .. policy.DateProviderNames.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
            ],
            ProvidedExcludedDates = [.. policy.ProvidedExcludedDates.Distinct().Order()],
            RequiredPolicyNames =
            [
                .. policy.RequiredPolicyNames.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
            ],
            ExcludedPolicyNames =
            [
                .. policy.ExcludedPolicyNames.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
            ],
        };
    }

    /// <summary>Whether two normalized policies describe the same calendar, whatever their version and owner.</summary>
    public static bool HasSameContent(SchedulePolicy left, SchedulePolicy right)
    {
        return string.Equals(
            SchedulePolicyJson.Serialize(left with { Version = 0, SeedOwner = null }),
            SchedulePolicyJson.Serialize(right with { Version = 0, SeedOwner = null }),
            StringComparison.Ordinal
        );
    }

    private static ArgumentException _Invalid(SchedulePolicy policy, string reason)
    {
        return new ArgumentException($"Schedule policy '{policy.Name}' is invalid: {reason}.", nameof(policy));
    }
}
