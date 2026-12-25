// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.Internal;

/// <summary>Applies a <see cref="TimeJobDueTimeSeeder"/> to the rows of one write, shared by every built-in store.</summary>
internal static class TimeJobDueTimeSeeding
{
    public static void Apply<TTimeJob>(
        IEnumerable<TTimeJob> roots,
        TimeJobDueTimeSeeder seeder,
        DateTimeOffset storeNow
    )
        where TTimeJob : TimeJobEntity<TTimeJob>, new()
    {
        var pending = new Stack<TTimeJob>(roots);

        while (pending.TryPop(out var job))
        {
            if (seeder(job, storeNow) is { } dueAt)
            {
                job.ScheduledAt = dueAt;
            }

            foreach (var child in job.Children)
            {
                pending.Push(child);
            }
        }
    }
}
