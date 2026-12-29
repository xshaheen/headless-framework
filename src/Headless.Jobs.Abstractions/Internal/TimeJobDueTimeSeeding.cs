// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs.Internal;

/// <summary>Applies a <see cref="TimeJobDueTimeSeeder"/> to the rows of one write, shared by every built-in store.</summary>
internal static class TimeJobDueTimeSeeding
{
    public static void Apply(IEnumerable<TimeJobEntity> roots, TimeJobDueTimeSeeder seeder, DateTimeOffset storeNow)
    {
        var pending = new Stack<TimeJobEntity>(roots);
        var visited = new HashSet<TimeJobEntity>(ReferenceEqualityComparer.Instance);

        while (pending.TryPop(out var job))
        {
            if (!visited.Add(job))
            {
                throw new JobValidationException("A time-job chain cannot contain cycles or reuse one child instance.");
            }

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
