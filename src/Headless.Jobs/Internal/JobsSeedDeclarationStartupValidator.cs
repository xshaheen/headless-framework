// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Jobs.Internal;

/// <summary>
/// Rejects recurring-job declarations the seed could not write as one row each: two declarations with one key, which
/// would collide on one seeded id, and a declaration whose job this host does not register, or whose options are
/// invalid. The <c>seed</c> verb runs startup validators before any seeder, so a bad declaration fails before the seed
/// writes anything, and a normal start reports it instead of carrying it until the next deploy. A declaration whose
/// cron cannot fire is rejected too: the seed restores the declared expression over the stored one, so an unresolved
/// <c>%name%</c>, a typo, or an unknown zone would otherwise replace a working schedule with one that never runs.
/// </summary>
/// <param name="services">
/// Provider the check resolves from inside <c>ValidateAsync</c>: the declarations and the catalog are final only after
/// every registration has run.
/// </param>
internal sealed class JobsSeedDeclarationStartupValidator(IServiceProvider services) : IHeadlessStartupValidator
{
    public Task ValidateAsync(CancellationToken cancellationToken)
    {
        var declarations = services.GetRequiredService<JobsExecutionContext>().OptionsSeeding?.RecurringJobDeclarations;

        // Nothing declared, nothing to resolve: the common host pays no catalog build here.
        if (declarations is null || declarations.Count == 0)
        {
            return Task.CompletedTask;
        }

        var registry = services.GetRequiredService<JobFunctionRegistry>();
        var policies = services.GetRequiredService<JobSchedulingPolicies>();
        var scheduleCache = services.GetRequiredService<CronScheduleCache>();
        var schedulerOptions = services.GetRequiredService<SchedulerOptionsBuilder>();
        var configuration = services.GetService<IConfiguration>();
        var utcNow = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        var errors = new List<string>();

        foreach (var declaration in declarations)
        {
            if (!keys.Add(declaration.Key))
            {
                if (duplicates.Add(declaration.Key))
                {
                    errors.Add(
                        $"Recurring job declaration key '{declaration.Key}' is declared more than once; give each declaration its own key."
                    );
                }

                continue;
            }

            JobFunctionDescriptor? descriptor = null;

            if (declaration.Workflow is null)
            {
                descriptor = declaration.TryResolve(registry, out var error);

                if (descriptor is null)
                {
                    errors.Add(error!);
                    continue;
                }
            }

            try
            {
                string function;

                if (declaration.Workflow is { } workflow)
                {
                    function = services
                        .GetRequiredService<JobScheduler>()
                        .CompileRecurringWorkflow(workflow, declaration.Options)
                        .Root.Function;
                }
                else
                {
                    _ = policies.ResolveRecurring(descriptor!, declaration.Options);
                    function = descriptor!.FunctionName;
                }

                _ = CronCreationPolicies.Resolve(
                    function,
                    registry.Functions.GetValueOrDefault(function),
                    declaration.Options,
                    schedulerOptions
                );
                _ = JobCultureValidation.ResolveForSchedule(
                    declaration.Options?.Culture,
                    declaration.Options?.UICulture,
                    captureAmbient: false
                );
            }
            catch (Exception ex)
                when (ex
                        is ArgumentException
                            or JobValidationException
                            or InvalidOperationException
                            or JobFunctionNotFoundException
                )
            {
                errors.Add($"Recurring job declaration '{declaration.Key}' has invalid options: {ex.Message}");
            }

            var cronError = _ValidateCron(declaration, scheduleCache, configuration, utcNow);

            if (cronError is not null)
            {
                errors.Add(cronError);
            }
        }

        if (errors.Count > 0)
        {
            throw new InvalidOperationException(string.Join(' ', errors));
        }

        return Task.CompletedTask;
    }

    // Mirrors the runtime ScheduleRecurringAsync check, after the same %name% resolution the seed applies.
    private static string? _ValidateCron(
        RecurringJobDeclaration declaration,
        CronScheduleCache scheduleCache,
        IConfiguration? configuration,
        DateTimeOffset utcNow
    )
    {
        var timeZoneId = declaration.Options?.TimeZoneId;

        if (!scheduleCache.CanResolveTimeZone(timeZoneId))
        {
            return $"Recurring job declaration '{declaration.Key}' names time zone '{timeZoneId}', which this host cannot resolve.";
        }

        var expression = JobFunctionRegistryBuilder.ResolveCronExpression(declaration.CronExpression, configuration);

        if (expression.StartsWith('%', StringComparison.Ordinal))
        {
            return $"Recurring job declaration '{declaration.Key}' reads its cron from configuration key '{expression.Trim('%')}', which is not set.";
        }

        DateTimeOffset? next;

        try
        {
            next = scheduleCache.GetNextOccurrenceOrDefault(expression, utcNow, timeZoneId);
        }
        catch (ArgumentException)
        {
            next = null;
        }

        return next is null
            ? $"Recurring job declaration '{declaration.Key}' has cron expression '{expression}', which is invalid or has no future occurrence."
            : null;
    }
}
