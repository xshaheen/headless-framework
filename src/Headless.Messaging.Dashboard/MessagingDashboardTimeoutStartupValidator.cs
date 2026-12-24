// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Dashboard;
using Headless.Hosting;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.Dashboard;

/// <summary>
/// Fails the host at start when <see cref="MessagingDashboardOptions.StoreTimeout"/> is not shorter than the shell's
/// <see cref="HeadlessDashboardOptions.AggregationTimeout"/>.
/// </summary>
/// <remarks>
/// The shell marks the whole module stale once its window closes, so a store or peer wait that reaches it turns one slow
/// store or node into a module with no answer at all, where a shorter wait would name that source and show the rest.
/// The two options belong to different packages, so neither options validator sees both. It reads the two options and
/// does no I/O.
/// </remarks>
internal sealed class MessagingDashboardTimeoutStartupValidator(
    IOptions<MessagingDashboardOptions> module,
    IOptions<HeadlessDashboardOptions> dashboard
) : IHeadlessStartupValidator
{
    public Task ValidateAsync(CancellationToken cancellationToken)
    {
        var storeTimeout = module.Value.StoreTimeout;
        var aggregationTimeout = dashboard.Value.AggregationTimeout;

        if (storeTimeout >= aggregationTimeout)
        {
            var store = storeTimeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
            var aggregation = aggregationTimeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);

            throw new InvalidOperationException(
                $"The Messaging dashboard module's StoreTimeout ({store} s) must be shorter than the dashboard's "
                    + $"AggregationTimeout ({aggregation} s): the shell marks the whole module stale when its window "
                    + "closes, so one slow store or node would hide every answer. Lower StoreTimeout or raise "
                    + "AggregationTimeout."
            );
        }

        return Task.CompletedTask;
    }
}
