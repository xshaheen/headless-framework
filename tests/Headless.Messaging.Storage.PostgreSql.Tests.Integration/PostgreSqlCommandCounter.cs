// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics;

namespace Tests;

/// <summary>Counts the commands one storage call sends to PostgreSQL. A command batch counts once; begin and commit do not count.</summary>
internal static class PostgreSqlCommandCounter
{
    private static readonly ActivitySource _CountingSource = new("Tests.RoundTrips");

    /// <summary>
    /// Counts the commands Npgsql runs under one root activity, so commands other tests run in parallel are not
    /// counted: each command's activity joins the ambient trace the storage call flows in.
    /// </summary>
    public static async Task<(IReadOnlyList<string> Commands, T Result)> CountAsync<T>(Func<Task<T>> action)
    {
        var commands = new ConcurrentQueue<string>();
        ActivityTraceId? trace = null;
        using var listener = new ActivityListener
        {
            // By name: comparing to the source itself would create it inside this callback, too late to be listened to.
            ShouldListenTo = static source => source.Name is "Npgsql" or "Tests.RoundTrips",
            Sample = static (ref _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (
                    string.Equals(activity.Source.Name, "Npgsql", StringComparison.Ordinal)
                    && activity.TraceId == trace
                )
                {
                    commands.Enqueue(activity.DisplayName);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        T result;
        using (var root = _CountingSource.StartActivity("count"))
        {
            root.Should().NotBeNull();
            trace = root!.TraceId;
            result = await action();
        }

        return ([.. commands], result);
    }
}
