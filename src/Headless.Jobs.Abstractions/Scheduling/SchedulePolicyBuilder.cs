// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Jobs;

/// <summary>Builds a <see cref="SchedulePolicy"/> for code declarations and run-time upserts.</summary>
/// <param name="name">The unique policy name; the policy starts in UTC and admits every instant.</param>
public sealed class SchedulePolicyBuilder(string name)
{
    private readonly string _name = Argument.IsNotNullOrWhiteSpace(name);
    private string? _description;
    private string _timeZoneId = "Etc/UTC";
    private readonly List<DayOfWeek> _days = [];
    private readonly List<ScheduleTimeWindow> _windows = [];
    private readonly List<DateOnly> _dates = [];
    private readonly List<ScheduleAnnualDate> _annualDates = [];
    private readonly List<string> _providers = [];
    private readonly List<string> _required = [];
    private readonly List<string> _excluded = [];

    /// <summary>Sets a free-text description.</summary>
    public SchedulePolicyBuilder Describe(string description)
    {
        _description = Argument.IsNotNull(description);

        return this;
    }

    /// <summary>Sets the IANA time zone the rules are read in; the default is <c>Etc/UTC</c>.</summary>
    public SchedulePolicyBuilder InTimeZone(string timeZoneId)
    {
        _timeZoneId = Argument.IsNotNullOrWhiteSpace(timeZoneId);

        return this;
    }

    /// <summary>Allows only these weekdays; calls accumulate.</summary>
    public SchedulePolicyBuilder AllowWeekdays(params ReadOnlySpan<DayOfWeek> days)
    {
        _days.AddRange(days);

        return this;
    }

    /// <summary>
    /// Adds a daily window from <paramref name="start"/> (included) to <paramref name="end"/> (excluded). An end
    /// earlier than the start wraps past midnight.
    /// </summary>
    public SchedulePolicyBuilder AllowBetween(TimeOnly start, TimeOnly end)
    {
        _windows.Add(new ScheduleTimeWindow(start, end));

        return this;
    }

    /// <summary>Excludes one local date.</summary>
    public SchedulePolicyBuilder ExcludeDate(DateOnly date)
    {
        _dates.Add(date);

        return this;
    }

    /// <summary>Excludes a month and day in every year.</summary>
    public SchedulePolicyBuilder ExcludeAnnualDate(int month, int day)
    {
        _annualDates.Add(new ScheduleAnnualDate(month, day));

        return this;
    }

    /// <summary>Excludes the dates the registered <see cref="IScheduleDateProvider"/> supplies.</summary>
    public SchedulePolicyBuilder ExcludeDatesFrom(string dateProviderName)
    {
        _providers.Add(Argument.IsNotNullOrWhiteSpace(dateProviderName));

        return this;
    }

    /// <summary>Also requires <paramref name="policyName"/> to admit the instant.</summary>
    public SchedulePolicyBuilder Require(string policyName)
    {
        _required.Add(Argument.IsNotNullOrWhiteSpace(policyName));

        return this;
    }

    /// <summary>Excludes every instant <paramref name="policyName"/> admits.</summary>
    public SchedulePolicyBuilder ExceptWhen(string policyName)
    {
        _excluded.Add(Argument.IsNotNullOrWhiteSpace(policyName));

        return this;
    }

    /// <summary>Returns the policy. The store validates it when it is written.</summary>
    public SchedulePolicy Build()
    {
        return new SchedulePolicy
        {
            Name = _name,
            Description = _description,
            TimeZoneId = _timeZoneId,
            AllowedDaysOfWeek = [.. _days],
            TimeWindows = [.. _windows],
            ExcludedDates = [.. _dates],
            ExcludedAnnualDates = [.. _annualDates],
            DateProviderNames = [.. _providers],
            RequiredPolicyNames = [.. _required],
            ExcludedPolicyNames = [.. _excluded],
        };
    }
}
