// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Jobs;

/// <summary>
/// Stops the start of a host that registers jobs and never calls <c>AddHeadlessJobs</c>, where no job would ever run
/// and nothing would say so.
/// </summary>
/// <remarks>
/// It validates options instead of running as a hosted service, because this package reaches no hosting code and every
/// kind of host validates options first: a worker, a web host, a test host, and a deploy verb. It reads the built
/// container, so the order of the module and <c>AddHeadlessJobs</c> does not matter.
/// </remarks>
internal sealed class JobsSetupCheck(
    IServiceProvider services,
    IEnumerable<JobsModuleContribution> modules,
    IEnumerable<JobsTuningContribution> tunings
) : IValidateOptions<JobsSetupRequirement>
{
    public ValidateOptionsResult Validate(string? name, JobsSetupRequirement options)
    {
        // A ConfigureJobs call that recorded nothing leaves no job to run.
        if (!modules.Any() && !tunings.Any())
        {
            return ValidateOptionsResult.Success;
        }

        // Only AddHeadlessJobs registers the manager. The probe never builds it, and a container without the probe is
        // not one that skipped the setup.
        if (services.GetService<IServiceProviderIsService>()?.IsService(typeof(IInternalJobManager)) is not false)
        {
            return ValidateOptionsResult.Success;
        }

        var moduleNames = modules
            .Select(static module => module.ModuleType.FullName ?? module.ModuleType.Name)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var subject =
            moduleNames.Length != 0
                ? $"These modules declare jobs or job middleware: {string.Join(", ", moduleNames)}."
                : $"These jobs are tuned: {string.Join(", ", tunings.Select(static x => $"'{x.Tuning.Identity}'").Distinct(StringComparer.Ordinal))}.";

        return ValidateOptionsResult.Fail(
            $"{subject} This host has no Jobs setup, so it can neither run nor schedule them. Call "
                + "services.AddHeadlessJobs(...) from the Headless.Jobs package, before or after the modules. In a host "
                + "that must not run jobs itself, call options.DisableBackgroundServices() inside it."
        );
    }

    /// <summary>Adds the check once, however many modules contribute.</summary>
    public static void Add(IServiceCollection services)
    {
        if (services.Any(static descriptor => descriptor.ServiceType == typeof(IValidateOptions<JobsSetupRequirement>)))
        {
            return;
        }

        services.AddSingleton<IValidateOptions<JobsSetupRequirement>, JobsSetupCheck>();
        services.AddOptions<JobsSetupRequirement>().ValidateOnStart();
    }
}
