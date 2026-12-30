// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>Materializes the dates a policy's providers supply, so scheduling never calls a provider.</summary>
internal static class SchedulePolicyDates
{
    public static async Task<SchedulePolicy> MaterializeAsync(
        SchedulePolicy policy,
        IEnumerable<IScheduleDateProvider> providers,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        if (policy.DateProviderNames.Count == 0)
        {
            return policy with { ProvidedExcludedDates = [] };
        }

        var byName = providers.ToDictionary(x => x.Name, StringComparer.Ordinal);
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        // One day back covers zones behind UTC; the far end matches the reach of the admission search.
        var from = today.AddDays(-1);
        var through = today.AddDays(ScheduleCalendar.Horizon.Days);
        var dates = new SortedSet<DateOnly>();

        foreach (var name in policy.DateProviderNames)
        {
            if (!byName.TryGetValue(name, out var provider))
            {
                throw new InvalidOperationException(
                    $"Schedule policy '{policy.Name}' names the date provider '{name}', which is not registered."
                );
            }

            dates.UnionWith(
                await provider.GetExcludedDatesAsync(from, through, cancellationToken).ConfigureAwait(false)
            );
        }

        return policy with
        {
            ProvidedExcludedDates = [.. dates],
        };
    }
}
