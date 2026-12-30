// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;

namespace Headless.Jobs;

/// <summary>
/// The calendars of one scheduling pass: reads the stored policies at most once, and only when a definition names one.
/// </summary>
/// <remarks>Create one per pass and drop it with the pass, so a later pass sees later policy changes.</remarks>
internal sealed class ScheduleCalendars(Func<CancellationToken, Task<SchedulePolicySnapshot>> read)
{
    private readonly Lock _lock = new();
    private readonly ConcurrentDictionary<string, ScheduleCalendar> _compiled = new(StringComparer.Ordinal);
    private Task<(Dictionary<string, SchedulePolicy> Policies, DateTimeOffset StoreNow)>? _snapshot;

    public ScheduleCalendars(IJobPersistenceProvider provider)
        : this(provider.GetSchedulePoliciesAsync) { }

    /// <summary>The calendar of <paramref name="policyName"/>, or <see langword="null"/> when it is null.</summary>
    /// <exception cref="JobSchedulePolicyNotFoundException">The policy or one it references is missing.</exception>
    /// <exception cref="ArgumentException">A referenced time zone does not resolve on this host.</exception>
    public async ValueTask<ScheduleCalendar?> GetAsync(string? policyName, CancellationToken cancellationToken)
    {
        if (policyName is null)
        {
            return null;
        }

        var (policies, _) = await _SnapshotAsync(cancellationToken).ConfigureAwait(false);

        return _compiled.GetOrAdd(
            policyName,
            static (name, stored) => ScheduleCalendar.Compile(name, stored),
            policies
        );
    }

    /// <summary>The store's clock as of this pass's policy read.</summary>
    public async ValueTask<DateTimeOffset> GetStoreNowAsync(CancellationToken cancellationToken)
    {
        return (await _SnapshotAsync(cancellationToken).ConfigureAwait(false)).StoreNow;
    }

    private Task<(Dictionary<string, SchedulePolicy> Policies, DateTimeOffset StoreNow)> _SnapshotAsync(
        CancellationToken cancellationToken
    )
    {
        lock (_lock)
        {
            return _snapshot ??= _LoadAsync(cancellationToken);
        }
    }

    private async Task<(Dictionary<string, SchedulePolicy>, DateTimeOffset)> _LoadAsync(
        CancellationToken cancellationToken
    )
    {
        var snapshot = await read(cancellationToken).ConfigureAwait(false);

        return (snapshot.Policies.ToDictionary(x => x.Name, StringComparer.Ordinal), snapshot.StoreNow);
    }
}
