// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using Headless.Tus.Internal;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Builds the tus metrics a scenario constructs by hand, over a meter factory of its own, so a listener that filters
/// on that factory hears only this scenario.
/// </summary>
internal static class TusTestMetrics
{
    public static TusMetrics Create()
    {
        return Create(out _);
    }

    public static TusMetrics Create(out IMeterFactory meterFactory)
    {
        // The provider lives as long as the meters: the factory disposes them with it.
        var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        meterFactory = services.GetRequiredService<IMeterFactory>();

        return new TusMetrics(meterFactory);
    }
}
