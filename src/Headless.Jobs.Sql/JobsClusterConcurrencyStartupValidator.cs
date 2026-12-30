// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Jobs;

/// <summary>
/// Fails startup when a registered job sets <c>ClusterMaxConcurrency</c> on an engine whose claims cannot honor a
/// cluster-wide limit. Without the check the misconfiguration surfaces only when the scheduler first claims, after the
/// host reported a healthy start.
/// </summary>
/// <remarks>A host with background services disabled never claims, so it passes.</remarks>
/// <param name="services">
/// The provider the check resolves from inside <c>ValidateAsync</c>: the job catalog that knows the cluster limits is
/// built on first resolution, after every contribution has been recorded.
/// </param>
internal sealed class JobsClusterConcurrencyStartupValidator(IServiceProvider services) : IHeadlessStartupValidator
{
    public Task ValidateAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<JobsOptionsBuilder>() is { RegisterBackgroundServices: false })
        {
            return Task.CompletedTask;
        }

        if (services.GetService<JobsClusterConcurrency>() is not { HasLimits: true } clusterConcurrency)
        {
            return Task.CompletedTask;
        }

        var provider = services.GetRequiredService<RelationalJobsStorage>().Provider;

        if (provider.SupportsClusterConcurrency)
        {
            return Task.CompletedTask;
        }

        throw new InvalidOperationException(
            $"Headless.Jobs: jobs {string.Join(", ", clusterConcurrency.LimitedFunctions)} set ClusterMaxConcurrency, "
                + $"which {provider.Dialect.DisplayName} claims cannot enforce. Use the PostgreSQL or SQL Server Jobs "
                + "provider, or remove ClusterMaxConcurrency."
        );
    }
}
