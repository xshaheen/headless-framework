// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;

namespace Headless.Jobs;

/// <summary>
/// The missed-run and overlap settings a new cron definition is stamped with, resolved the same way whether a seed or a
/// scheduling call creates it: the recurring options, else the job's <c>[Job]</c> values, else the scheduler defaults.
/// </summary>
internal static class CronCreationPolicies
{
    public static (MissedRunPolicy OnMissedRun, int GraceSeconds, CronOverlapPolicy OnOverlap) Resolve(
        string function,
        JobFunctionRegistration? registration,
        RecurringJobOptions? options,
        SchedulerOptionsBuilder schedulerOptions
    )
    {
        var onMissedRun = options?.OnMissedRun ?? registration?.OnMissedRun ?? schedulerOptions.DefaultMissedRunPolicy;
        var graceSeconds = options?.MissedRunGraceSeconds
            ?? registration?.MissedRunGraceSeconds
            ?? schedulerOptions.DefaultMissedRunGraceSeconds;
        var onOverlap = options?.OnOverlap ?? registration?.OnOverlap ?? schedulerOptions.DefaultOverlapPolicy;

        if (!Enum.IsDefined(onMissedRun))
        {
            throw new JobValidationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Missed-run policy value '{(int)onMissedRun}' is not defined for function '{function}'."
                )
            );
        }

        if (graceSeconds <= 0)
        {
            throw new JobValidationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Missed-run grace must be greater than zero seconds for function '{function}' but was {graceSeconds}."
                )
            );
        }

        if (!Enum.IsDefined(onOverlap))
        {
            throw new JobValidationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Overlap policy value '{(int)onOverlap}' is not defined for function '{function}'."
                )
            );
        }

        return (onMissedRun, graceSeconds, onOverlap);
    }
}
