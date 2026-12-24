// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Jobs;

/// <summary>
/// Resolves and validates the formatting and UI culture on the root scheduling entity before persistence: explicit
/// <see cref="BaseJobEntity.Culture"/> / <see cref="BaseJobEntity.UICulture"/> values win (and setting
/// <see cref="BaseJobEntity.Culture"/> alone applies to both), otherwise the ambient
/// <see cref="System.Globalization.CultureInfo.CurrentCulture"/> and
/// <see cref="System.Globalization.CultureInfo.CurrentUICulture"/> are captured for non-system time jobs when
/// <see cref="SchedulerOptionsBuilder.PropagateCulture"/> is enabled. Cron definitions never capture ambient culture.
/// </summary>
[PublicAPI]
public sealed class CulturePropagationScheduleMiddleware(SchedulerOptionsBuilder schedulerOptions)
    : IJobScheduleMiddleware
{
    private readonly SchedulerOptionsBuilder _schedulerOptions = Argument.IsNotNull(schedulerOptions);

    /// <inheritdoc/>
    public async Task InvokeAsync(
        JobScheduleContext context,
        JobScheduleNext next,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(context);
        Argument.IsNotNull(next);

        var job = context.Job;
        if (JobCultureValidation.IsPreservingStoredCulture)
        {
            JobCultureValidation.ValidateFinalTags(job);
        }
        else
        {
            var captureAmbient = job is not CronJobEntity && _schedulerOptions.PropagateCulture && !job.IsSystemJob;
            var (culture, uiCulture) = JobCultureValidation.ResolveForSchedule(
                job.Culture,
                job.UICulture,
                captureAmbient
            );
            job.Culture = culture;
            job.UICulture = uiCulture;
        }

        await next(cancellationToken).ConfigureAwait(false);
    }
}
