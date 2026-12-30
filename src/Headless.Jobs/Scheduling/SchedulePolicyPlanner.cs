// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs.Internal;

namespace Headless.Jobs;

/// <summary>
/// Decides what a policy change writes, from the state a store read inside its transaction. Pure, so every provider
/// shares one set of rules.
/// </summary>
internal static class SchedulePolicyPlanner
{
    public const string RetiredOccurrenceReason = "Excluded by a changed schedule policy";

    /// <summary>
    /// Inserts or replaces <paramref name="policies"/> together, keeping each existing seed owner unless
    /// <paramref name="seedOwner"/> claims them.
    /// </summary>
    public static SchedulePolicyChange Upsert(
        SchedulePolicyState state,
        IReadOnlyList<SchedulePolicy> policies,
        string? seedOwner,
        CronScheduleCache cron
    )
    {
        var stored = state.Policies.ToDictionary(x => x.Name, StringComparer.Ordinal);
        var next = new Dictionary<string, SchedulePolicy>(stored, StringComparer.Ordinal);
        var written = new HashSet<string>(StringComparer.Ordinal);
        var recalculated = new HashSet<string>(StringComparer.Ordinal);

        foreach (var policy in policies)
        {
            var candidate = SchedulePolicyValidator.Normalize(policy);
            var existing = stored.GetValueOrDefault(candidate.Name);
            candidate = _KeepElapsedDates(candidate, existing, state.StoreNow);
            var owner = seedOwner ?? existing?.SeedOwner;
            var changed = existing is null || !SchedulePolicyValidator.HasSameContent(existing, candidate);

            if (!changed && string.Equals(existing!.SeedOwner, owner, StringComparison.Ordinal))
            {
                continue;
            }

            next[candidate.Name] = candidate with { SeedOwner = owner, Version = existing?.Version ?? 0 };
            written.Add(candidate.Name);

            if (changed)
            {
                recalculated.Add(candidate.Name);
            }
        }

        // A policy's effective calendar changes when anything it references changes.
        bool added;

        do
        {
            added = false;

            foreach (var policy in next.Values)
            {
                if (
                    !recalculated.Contains(policy.Name)
                    && policy.RequiredPolicyNames.Concat(policy.ExcludedPolicyNames).Any(recalculated.Contains)
                )
                {
                    added = recalculated.Add(policy.Name);
                }
            }
        } while (added);

        foreach (var name in recalculated)
        {
            next[name] = next[name] with { Version = next[name].Version + 1 };
            written.Add(name);
        }

        var calendars = new Dictionary<string, ScheduleCalendar>(StringComparer.Ordinal);

        foreach (var name in recalculated)
        {
            var calendar = ScheduleCalendar.Compile(name, next);

            if (calendar.NextAdmitted(state.StoreNow) is null)
            {
                throw new ArgumentException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Schedule policy '{name}' admits no instant in the next {ScheduleCalendar.Horizon.Days} days."
                    ),
                    nameof(policies)
                );
            }

            calendars[name] = calendar;
        }

        var reprojections = new List<CronScheduleReprojection>();
        var retired = new List<Guid>();
        var pending = state.PendingOccurrences.ToLookup(x => x.CronJobId);

        foreach (var job in state.CronJobs)
        {
            if (job.SchedulePolicyName is null || !calendars.TryGetValue(job.SchedulePolicyName, out var calendar))
            {
                continue;
            }

            // A run materialized ahead of its instant is dispatched as stored, so moving the position is not enough.
            retired.AddRange(
                pending[job.Id]
                    .Where(x => x.ScheduledAt > state.StoreNow && !calendar.IsAdmitted(x.ScheduledAt))
                    .Select(x => x.Id)
            );

            // A definition without a position is positioned by the dispatcher under the new calendar.
            if (
                job.NextDueAt == default
                || !cron.TryComputeEvaluationFingerprint(job.TimeZoneId, out var fingerprint, calendar)
            )
            {
                continue;
            }

            var nextDue = cron.GetNextOccurrenceOrDefault(
                job.Expression,
                job.ReconciledThrough,
                job.TimeZoneId,
                calendar
            );

            reprojections.Add(
                new CronScheduleReprojection(job.Id, nextDue ?? DateTimeOffset.MaxValue, fingerprint, calendar.Version)
            );
        }

        return new SchedulePolicyChange
        {
            Upserts = [.. written.Order(StringComparer.Ordinal).Select(x => next[x])],
            Reprojections = reprojections,
            RetiredOccurrenceIds = retired,
        };
    }

    // Providers are read from yesterday on. A date dropped for having passed would make the run it excluded due again,
    // because skipped runs never move a definition's watermark.
    private static SchedulePolicy _KeepElapsedDates(
        SchedulePolicy candidate,
        SchedulePolicy? existing,
        DateTimeOffset storeNow
    )
    {
        if (existing is null || candidate.DateProviderNames.Count == 0)
        {
            return candidate;
        }

        var yesterday = DateOnly.FromDateTime(storeNow.UtcDateTime).AddDays(-1);
        var oldest = yesterday.AddDays(-ScheduleCalendar.Horizon.Days);
        var elapsed = existing.ProvidedExcludedDates.Where(x => x >= oldest && x < yesterday).ToArray();

        return elapsed.Length == 0
            ? candidate
            : candidate with
            {
                ProvidedExcludedDates = [.. elapsed.Union(candidate.ProvidedExcludedDates).Order()],
            };
    }

    /// <summary>Deletes <paramref name="name"/> when nothing references it.</summary>
    /// <exception cref="JobSchedulePolicyInUseException">A cron definition or a policy references it.</exception>
    public static SchedulePolicyChange Delete(SchedulePolicyState state, string name)
    {
        if (!state.Policies.Any(x => string.Equals(x.Name, name, StringComparison.Ordinal)))
        {
            return new SchedulePolicyChange();
        }

        var cronCount = state.CronJobs.Count(x => string.Equals(x.SchedulePolicyName, name, StringComparison.Ordinal));
        var policyNames = ReferencingPolicies(state.Policies, name);

        return cronCount == 0 && policyNames.Length == 0
            ? new SchedulePolicyChange { Deletes = [name] }
            : throw new JobSchedulePolicyInUseException(name, cronCount, policyNames);
    }

    /// <summary>
    /// Deletes several policies together, so ones that reference only each other can all go. A policy still named by
    /// a retired seeded definition, which lasts while its run does, stays for a later seed, with everything it
    /// references.
    /// </summary>
    /// <exception cref="JobSchedulePolicyInUseException">
    /// A live cron definition, or a policy that stays, references one of them.
    /// </exception>
    public static SchedulePolicyChange Retire(SchedulePolicyState state, IReadOnlyList<string> names)
    {
        var retiring = names.ToHashSet(StringComparer.Ordinal);
        var awaited = new Stack<string>(
            state
                .CronJobs.Where(x => JobsSeedId.IsRetiredMarker(x.InitIdentifier))
                .Select(x => x.SchedulePolicyName)
                .OfType<string>()
        );

        while (awaited.TryPop(out var name))
        {
            if (
                retiring.Remove(name)
                && state.Policies.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.Ordinal)) is { } kept
            )
            {
                foreach (var referenced in kept.RequiredPolicyNames.Concat(kept.ExcludedPolicyNames))
                {
                    awaited.Push(referenced);
                }
            }
        }

        var staying = state.Policies.Where(x => !retiring.Contains(x.Name)).ToArray();

        foreach (var name in retiring)
        {
            var cronCount = state.CronJobs.Count(x =>
                string.Equals(x.SchedulePolicyName, name, StringComparison.Ordinal)
            );
            var policyNames = ReferencingPolicies(staying, name);

            if (cronCount != 0 || policyNames.Length != 0)
            {
                throw new JobSchedulePolicyInUseException(name, cronCount, policyNames);
            }
        }

        return new SchedulePolicyChange { Deletes = [.. retiring.Order(StringComparer.Ordinal)] };
    }

    public static string[] ReferencingPolicies(IEnumerable<SchedulePolicy> policies, string name)
    {
        return
        [
            .. policies
                .Where(x =>
                    x.RequiredPolicyNames.Contains(name, StringComparer.Ordinal)
                    || x.ExcludedPolicyNames.Contains(name, StringComparer.Ordinal)
                )
                .Select(x => x.Name)
                .Order(StringComparer.Ordinal),
        ];
    }
}
