// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Jobs;

/// <summary>Lets a module contribute Jobs registrations without owning the host's Jobs setup.</summary>
[PublicAPI]
public static class JobsContributionExtensions
{
    /// <summary>
    /// Contributes Jobs registrations from a module. The host applies every contribution, in the order it was added,
    /// when its job registry is built. A host that has contributions and never calls <c>AddHeadlessJobs</c> does not
    /// start.
    /// </summary>
    /// <remarks>
    /// <paramref name="configure"/> runs once, synchronously, during this call and only records descriptors. The
    /// <c>[Job]</c> classes of a project need no call here: its generated <c>AppModule</c> makes it. Use it to tune a job
    /// from the module that owns it. A module never calls <c>AddHeadlessJobs</c>, which the host owns. A contribution
    /// counts whether it is added before or after the host's <c>AddHeadlessJobs</c> call, as long as it is added before
    /// the service provider is built.
    /// </remarks>
    /// <param name="services">The host's service collection.</param>
    /// <param name="configure">Adds this module's registrations.</param>
    /// <returns>The same <paramref name="services"/>, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    public static IServiceCollection ConfigureJobs(
        this IServiceCollection services,
        [InstantHandle] Action<JobsContributionBuilder> configure
    )
    {
        Argument.IsNotNull(services);
        Argument.IsNotNull(configure);

        configure(new JobsContributionBuilder(services));
        JobsSetupCheck.Add(services);

        return services;
    }
}
