// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Jobs.Internal;

/// <summary>
/// Builds the job catalog and validates the scheduling policies during startup validation and host CLI verbs
/// (<c>check</c>, <c>resources</c>, <c>seed</c>, <c>deploy</c>) so duplicate job registrations, missing failure
/// policies, or invalid tuning fail before hosted services start or external resources are mutated.
/// </summary>
/// <param name="services">
/// Provider the check resolves from inside <c>ValidateAsync</c>: the catalog is built on first resolution, after every
/// contribution has been recorded.
/// </param>
internal sealed class JobsCatalogStartupValidator(IServiceProvider services) : IHeadlessStartupValidator
{
    public Task ValidateAsync(CancellationToken cancellationToken)
    {
        _ = services.GetRequiredService<JobSchedulingPolicies>();

        return Task.CompletedTask;
    }
}
